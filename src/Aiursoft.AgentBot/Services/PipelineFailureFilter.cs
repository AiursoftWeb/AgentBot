using Aiursoft.AgentBot.Models;
using Aiursoft.NugetNinja.GitServerBase.Models.Abstractions;

namespace Aiursoft.AgentBot.Services;

public static class PipelineFailureFilter
{
    private static readonly HashSet<string> NonActionableStages = new(StringComparer.OrdinalIgnoreCase)
    {
        "deploy"
    };

    private static readonly HashSet<string> NonActionableFailureReasons = new(StringComparer.OrdinalIgnoreCase)
    {
        "job_execution_timeout",
        "stuck_or_timeout_failure",
        "runner_system_failure",
        "runner_unsupported",
        "server_timeout_running",
        "no_updates_running",
        "api_failure",
        "scheduler_failure",
        "data_integrity_failure",
        "stale_schedule",
        "archived_failure",
        "job_router_failure",
        "runner_provisioning_timeout",
        "unknown_failure"
    };

    public static bool IsNonActionableStage(string? stage) =>
        !string.IsNullOrWhiteSpace(stage) && NonActionableStages.Contains(stage.Trim());

    public static bool IsNonActionableFailureReason(string? failureReason)
    {
        if (string.IsNullOrWhiteSpace(failureReason))
        {
            return false;
        }

        var normalized = failureReason.Trim();
        return NonActionableFailureReasons.Contains(normalized)
               || normalized.Contains("timeout", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsActionableFailure(GitLabPipelineJobDto job)
    {
        if (!string.Equals(job.Status, "failed", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (job.AllowFailure)
        {
            return false;
        }

        if (IsNonActionableStage(job.Stage))
        {
            return false;
        }

        if (IsNonActionableFailureReason(job.FailureReason))
        {
            return false;
        }

        return true;
    }

    public static bool IsActionableFailure(PipelineJob job) =>
        string.Equals(job.Status, "failed", StringComparison.OrdinalIgnoreCase)
        && !IsNonActionableStage(job.Stage);

    public static string FormatJobSummary(GitLabPipelineJobDto job) =>
        $"{job.Name} (stage={job.Stage}, reason={job.FailureReason ?? "unspecified"}, allow_failure={job.AllowFailure})";
}
