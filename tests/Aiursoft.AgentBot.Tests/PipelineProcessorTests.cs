using Aiursoft.AgentBot.Services;
using Aiursoft.AgentBot.Models;
using Aiursoft.NugetNinja.GitServerBase.Models;
using Aiursoft.NugetNinja.GitServerBase.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;
using System.Net;

namespace Aiursoft.AgentBot.Tests;

[TestClass]
public class PipelineProcessorTests
{
    private StubVersionControlService _versionControlMock = null!;
    private StubHttpClientFactory _httpClientFactoryMock = null!;
    private HttpWrapper _httpWrapper = null!;
    private ILogger<PipelineProcessor> _loggerMock = null!;
    private List<GitLabProjectDto> _starredProjects = new();
    private List<GitLabPipelineDto> _pipelines = new();
    private List<GitLabPipelineJobDto> _pipelineJobs = new();
    private List<GitLabIssueDto> _existingIssues = new();
    private GitLabUser _botUser = new();
    private List<GitLabMergeRequestDto> _relatedMRs = new();
    private HttpRequestMessage? _capturedPostRequest;
    private HttpRequestMessage? _capturedIssueCloseRequest;
    private HttpRequestMessage? _capturedMrCloseRequest;

    [TestInitialize]
    public void SetUp()
    {
        _versionControlMock = new StubVersionControlService();
        _loggerMock = NullLogger<PipelineProcessor>.Instance;
        _httpClientFactoryMock = new StubHttpClientFactory();
        _pipelineJobs = new List<GitLabPipelineJobDto>();

        var handler = new FakeHttpMessageHandler((req) =>
        {
            var url = req.RequestUri!.ToString();
            if (req.Method == HttpMethod.Get && url.Contains("projects?starred=true"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(_starredProjects))
                });
            }
            if (req.Method == HttpMethod.Get && url.Contains("/pipelines") && url.Contains("ref="))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(_pipelines))
                });
            }
            if (req.Method == HttpMethod.Get && url.Contains("/pipelines/") && url.Contains("/jobs"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(_pipelineJobs))
                });
            }
            if (req.Method == HttpMethod.Get && url.Contains("/issues") && url.Contains("search="))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(_existingIssues))
                });
            }
            if (req.Method == HttpMethod.Get && url.EndsWith("/api/v4/user"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(_botUser))
                });
            }
            if (req.Method == HttpMethod.Post && url.Contains("/issues"))
            {
                _capturedPostRequest = req;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent("{}")
                });
            }
            if (req.Method == HttpMethod.Put && url.Contains("/issues/") && !url.Contains("related_merge_requests"))
            {
                _capturedIssueCloseRequest = req;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{}")
                });
            }
            if (req.Method == HttpMethod.Get && url.Contains("related_merge_requests"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(_relatedMRs))
                });
            }
            if (req.Method == HttpMethod.Put && url.Contains("/merge_requests/"))
            {
                _capturedMrCloseRequest = req;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{}")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var client = new HttpClient(handler);
        _httpWrapper = new HttpWrapper(NullLogger<HttpWrapper>.Instance, client);
        _httpClientFactoryMock.Create = () => new HttpClient(handler);
    }

    [TestMethod]
    public async Task ProcessStarredProjectsAsync_FailingPipeline_CreatesIssue()
    {
        // Arrange
        var server = new Server
        {
            Provider = "GitLab",
            UserName = "bot-user",
            Token = "token",
            EndPoint = "https://gitlab.com"
        };

        _starredProjects = new List<GitLabProjectDto>
        {
            new GitLabProjectDto { Id = 101, Name = "Project1", DefaultBranch = "main" }
        };

        _pipelines = new List<GitLabPipelineDto>
        {
            new GitLabPipelineDto { Id = 555, Status = "failed" }
        };

        _pipelineJobs = new List<GitLabPipelineJobDto>
        {
            new GitLabPipelineJobDto
            {
                Id = 1,
                Name = "test",
                Stage = "validate",
                Status = "failed",
                FailureReason = "script_failure"
            }
        };

        _existingIssues = new List<GitLabIssueDto>();
        _botUser = new GitLabUser { Id = 123, Username = "bot-user" };

        _versionControlMock.GetJobLogHandler = (_, _, _, _) => Task.FromResult("Build error log");

        var processor = new PipelineProcessor(
            _versionControlMock,
            _httpWrapper,
            _httpClientFactoryMock,
            _loggerMock);

        // Act
        var result = await processor.ProcessStarredProjectsAsync(server);

        // Assert
        Assert.IsTrue(result.Success);
        Assert.IsNotNull(_capturedPostRequest);

        var body = await _capturedPostRequest.Content!.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        Assert.AreEqual("主分支的编译管道失败", root.GetProperty("title").GetString());
        StringAssert.Contains(root.GetProperty("description").GetString(), "Build error log");
        Assert.AreEqual(123, root.GetProperty("assignee_ids")[0].GetInt32());
    }

    [TestMethod]
    [DataRow("script_failure")]
    [DataRow("job_execution_timeout")]
    public async Task ProcessStarredProjectsAsync_DeployStageFailure_DoesNotCreateIssue(string failureReason)
    {
        var server = new Server
        {
            Provider = "GitLab",
            UserName = "bot-user",
            Token = "token",
            EndPoint = "https://gitlab.com"
        };

        _starredProjects =
        [
            new GitLabProjectDto { Id = 101, Name = "Project1", DefaultBranch = "master" }
        ];
        _pipelines =
        [
            new GitLabPipelineDto { Id = 555, Status = "failed" }
        ];
        _pipelineJobs =
        [
            new GitLabPipelineJobDto { Id = 1, Name = "build", Stage = "build", Status = "success" },
            new GitLabPipelineJobDto
            {
                Id = 2,
                Name = "deploy_docker_all",
                Stage = "deploy",
                Status = "failed",
                FailureReason = failureReason
            }
        ];

        var processor = new PipelineProcessor(
            _versionControlMock,
            _httpWrapper,
            _httpClientFactoryMock,
            _loggerMock);

        var result = await processor.ProcessStarredProjectsAsync(server);

        Assert.IsTrue(result.Success);
        Assert.IsNull(_capturedPostRequest);
    }

    [TestMethod]
    [DataRow("job_execution_timeout")]
    [DataRow("runner_system_failure")]
    [DataRow("server_timeout_running")]
    [DataRow("no_updates_running")]
    [DataRow("stuck_or_timeout_failure")]
    [DataRow("runner_provisioning_timeout")]
    public async Task ProcessStarredProjectsAsync_InfrastructureOrTimeoutFailure_DoesNotCreateIssue(string failureReason)
    {
        var server = new Server
        {
            Provider = "GitLab",
            UserName = "bot-user",
            Token = "token",
            EndPoint = "https://gitlab.com"
        };

        _starredProjects =
        [
            new GitLabProjectDto { Id = 101, Name = "Project1", DefaultBranch = "master" }
        ];
        _pipelines =
        [
            new GitLabPipelineDto { Id = 555, Status = "failed" }
        ];
        _pipelineJobs =
        [
            new GitLabPipelineJobDto
            {
                Id = 1,
                Name = "validate_docker",
                Stage = "validate",
                Status = "failed",
                FailureReason = failureReason
            }
        ];

        var processor = new PipelineProcessor(
            _versionControlMock,
            _httpWrapper,
            _httpClientFactoryMock,
            _loggerMock);

        var result = await processor.ProcessStarredProjectsAsync(server);

        Assert.IsTrue(result.Success);
        Assert.IsNull(_capturedPostRequest);
    }

    [TestMethod]
    public async Task ProcessStarredProjectsAsync_AllowFailureJobOnly_DoesNotCreateIssue()
    {
        var server = new Server
        {
            Provider = "GitLab",
            UserName = "bot-user",
            Token = "token",
            EndPoint = "https://gitlab.com"
        };

        _starredProjects =
        [
            new GitLabProjectDto { Id = 101, Name = "Project1", DefaultBranch = "master" }
        ];
        _pipelines =
        [
            new GitLabPipelineDto { Id = 555, Status = "failed" }
        ];
        _pipelineJobs =
        [
            new GitLabPipelineJobDto
            {
                Id = 1,
                Name = "optional_lint",
                Stage = "validate",
                Status = "failed",
                FailureReason = "script_failure",
                AllowFailure = true
            }
        ];

        var processor = new PipelineProcessor(
            _versionControlMock,
            _httpWrapper,
            _httpClientFactoryMock,
            _loggerMock);

        var result = await processor.ProcessStarredProjectsAsync(server);

        Assert.IsTrue(result.Success);
        Assert.IsNull(_capturedPostRequest);
    }

    [TestMethod]
    public async Task ProcessStarredProjectsAsync_NoFailedJobs_DoesNotCreateIssue()
    {
        var server = new Server
        {
            Provider = "GitLab",
            UserName = "bot-user",
            Token = "token",
            EndPoint = "https://gitlab.com"
        };

        _starredProjects =
        [
            new GitLabProjectDto { Id = 101, Name = "Project1", DefaultBranch = "master" }
        ];
        _pipelines =
        [
            new GitLabPipelineDto { Id = 555, Status = "failed" }
        ];
        _pipelineJobs = [];

        var processor = new PipelineProcessor(
            _versionControlMock,
            _httpWrapper,
            _httpClientFactoryMock,
            _loggerMock);

        var result = await processor.ProcessStarredProjectsAsync(server);

        Assert.IsTrue(result.Success);
        Assert.IsNull(_capturedPostRequest);
    }

    [TestMethod]
    public async Task ProcessStarredProjectsAsync_MixedFailures_IncludesOnlyActionableJobLogs()
    {
        var server = new Server
        {
            Provider = "GitLab",
            UserName = "bot-user",
            Token = "token",
            EndPoint = "https://gitlab.com"
        };

        _starredProjects =
        [
            new GitLabProjectDto { Id = 101, Name = "Project1", DefaultBranch = "master" }
        ];
        _pipelines =
        [
            new GitLabPipelineDto { Id = 555, Status = "failed" }
        ];
        _pipelineJobs =
        [
            new GitLabPipelineJobDto
            {
                Id = 10,
                Name = "test",
                Stage = "validate",
                Status = "failed",
                FailureReason = "script_failure"
            },
            new GitLabPipelineJobDto
            {
                Id = 11,
                Name = "validate_docker",
                Stage = "validate",
                Status = "failed",
                FailureReason = "no_updates_running"
            },
            new GitLabPipelineJobDto
            {
                Id = 12,
                Name = "deploy_docker_all",
                Stage = "deploy",
                Status = "failed",
                FailureReason = "job_execution_timeout"
            }
        ];
        _botUser = new GitLabUser { Id = 123, Username = "bot-user" };

        var fetchedJobIds = new List<int>();
        _versionControlMock.GetJobLogHandler = (_, _, _, jobId) =>
        {
            fetchedJobIds.Add(jobId);
            return Task.FromResult($"Log for job {jobId}");
        };

        var processor = new PipelineProcessor(
            _versionControlMock,
            _httpWrapper,
            _httpClientFactoryMock,
            _loggerMock);

        var result = await processor.ProcessStarredProjectsAsync(server);

        Assert.IsTrue(result.Success);
        CollectionAssert.AreEqual(new[] { 10 }, fetchedJobIds);
        Assert.IsNotNull(_capturedPostRequest);

        var body = await _capturedPostRequest.Content!.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        var description = doc.RootElement.GetProperty("description").GetString()!;
        StringAssert.Contains(description, "Log for job 10");
        Assert.IsFalse(description.Contains("deploy_docker_all", StringComparison.Ordinal));
        Assert.IsFalse(description.Contains("validate_docker", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ProcessStarredProjectsAsync_IssueAlreadyExists_DoesNotCreateNewOne()
    {
        // Arrange
        var server = new Server
        {
            Provider = "GitLab",
            UserName = "bot-user",
            Token = "token",
            EndPoint = "https://gitlab.com"
        };

        _starredProjects = new List<GitLabProjectDto>
        {
            new GitLabProjectDto { Id = 101, Name = "Project1", DefaultBranch = "main" }
        };

        _pipelines = new List<GitLabPipelineDto>
        {
            new GitLabPipelineDto { Id = 555, Status = "failed" }
        };

        _pipelineJobs = new List<GitLabPipelineJobDto>
        {
            new GitLabPipelineJobDto
            {
                Id = 1,
                Name = "test",
                Stage = "validate",
                Status = "failed",
                FailureReason = "script_failure"
            }
        };

        _existingIssues = new List<GitLabIssueDto>
        {
            new GitLabIssueDto { Iid = 1, Title = "主分支的编译管道失败", State = "opened" }
        };

        var processor = new PipelineProcessor(
            _versionControlMock,
            _httpWrapper,
            _httpClientFactoryMock,
            _loggerMock);

        // Act
        var result = await processor.ProcessStarredProjectsAsync(server);

        // Assert
        Assert.IsTrue(result.Success);
        Assert.IsNull(_capturedPostRequest);
    }

    [TestMethod]
    public async Task ProcessStarredProjectsAsync_SucceededPipeline_ClosesExistingIssue()
    {
        // Arrange
        var server = new Server
        {
            Provider = "GitLab",
            UserName = "bot-user",
            Token = "token",
            EndPoint = "https://gitlab.com"
        };

        _starredProjects = new List<GitLabProjectDto>
        {
            new GitLabProjectDto { Id = 101, Name = "Project1", DefaultBranch = "main" }
        };

        _pipelines = new List<GitLabPipelineDto>
        {
            new GitLabPipelineDto { Id = 555, Status = "success" }
        };

        _existingIssues = new List<GitLabIssueDto>
        {
            new GitLabIssueDto { Iid = 1, Title = "主分支的编译管道失败", State = "opened" }
        };

        _relatedMRs = new List<GitLabMergeRequestDto>();

        var processor = new PipelineProcessor(
            _versionControlMock,
            _httpWrapper,
            _httpClientFactoryMock,
            _loggerMock);

        // Act
        var result = await processor.ProcessStarredProjectsAsync(server);

        // Assert
        Assert.IsTrue(result.Success);
        Assert.IsNotNull(_capturedIssueCloseRequest);
        Assert.IsTrue(_capturedIssueCloseRequest!.RequestUri!.ToString().Contains("/issues/1"));
        Assert.IsNull(_capturedMrCloseRequest);
    }

    [TestMethod]
    public async Task ProcessStarredProjectsAsync_SucceededPipeline_ClosesIssueAndRelatedMR()
    {
        // Arrange
        var server = new Server
        {
            Provider = "GitLab",
            UserName = "bot-user",
            Token = "token",
            EndPoint = "https://gitlab.com"
        };

        _starredProjects = new List<GitLabProjectDto>
        {
            new GitLabProjectDto { Id = 101, Name = "Project1", DefaultBranch = "main" }
        };

        _pipelines = new List<GitLabPipelineDto>
        {
            new GitLabPipelineDto { Id = 555, Status = "success" }
        };

        _existingIssues = new List<GitLabIssueDto>
        {
            new GitLabIssueDto { Iid = 1, Title = "主分支的编译管道失败", State = "opened" }
        };

        _relatedMRs = new List<GitLabMergeRequestDto>
        {
            new GitLabMergeRequestDto { Iid = 42, Title = "Fix MR", SourceBranch = "fix", TargetBranch = "main" }
        };

        _capturedIssueCloseRequest = null;
        _capturedMrCloseRequest = null;

        var processor = new PipelineProcessor(
            _versionControlMock,
            _httpWrapper,
            _httpClientFactoryMock,
            _loggerMock);

        // Act
        var result = await processor.ProcessStarredProjectsAsync(server);

        // Assert
        Assert.IsTrue(result.Success);
        Assert.IsNotNull(_capturedIssueCloseRequest);
        Assert.IsTrue(_capturedIssueCloseRequest!.RequestUri!.ToString().Contains("/issues/1"));
        Assert.IsNotNull(_capturedMrCloseRequest);
        Assert.IsTrue(_capturedMrCloseRequest!.RequestUri!.ToString().Contains("/merge_requests/42"));
    }
}
