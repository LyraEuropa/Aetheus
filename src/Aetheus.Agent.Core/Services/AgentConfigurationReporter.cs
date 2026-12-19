// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Agent.Core.Services;

/// <summary>
/// Builds the non-secret configuration the heartbeat reports, so an operator reads from the server page
/// what the agent really runs with (its backend URL, directories, account, posture stamp and, on Linux, the
/// memory limits of its own cgroup). Every value is bounded to the length the backend accepts: a value that
/// does not fit is dropped (null), never sent to have the whole heartbeat refused.
/// </summary>
public sealed class AgentConfigurationReporter(AetheusAgentOptions options, Func<string, string[]> readAllLines)
{
    /// <summary>The installer's posture stamp (<c>AGENT_POSTURE_VERSION_FILE</c> of install-agent-linux.sh).</summary>
    public const string PostureVersionFile = "/etc/aetheus-agent-posture-version";

    private readonly AgentCgroupMemory _cgroup = new(readAllLines);

    /// <summary>The configuration, with whether steps run in their own cgroup (<paramref name="taskIsolation"/>, the
    /// task scope's report, read only when the cgroup is) beside the memory limits.</summary>
    public AgentConfigurationDto Build(Func<(bool Isolated, string? MemoryHigh, string? Reason)>? taskIsolation = null) => new()
    {
        ServerUrl = Bounded(WithoutCredentials(options.ServerUrl), 500),
        InstallDirectory = Bounded(AppContext.BaseDirectory, 500),
        WorkDirectory = Bounded(options.WorkDirectory, 500),
        RunAsUser = Bounded(Environment.UserName, 100),
        PostureVersion = Bounded(ReadFirstLine(PostureVersionFile), 50),
        HeartbeatIntervalSeconds = options.HeartbeatIntervalSeconds is >= 1 and <= 86400
            ? options.HeartbeatIntervalSeconds
            : null,
        MemoryLimits = WithTaskIsolation(_cgroup.ReadLimits(), taskIsolation)
    };

    private static AgentMemoryLimitsDto? WithTaskIsolation(
        AgentMemoryLimitsDto? limits, Func<(bool Isolated, string? MemoryHigh, string? Reason)>? taskIsolation)
    {
        if (limits is null || taskIsolation is null)
            return limits;
        var (isolated, memoryHigh, reason) = taskIsolation();
        return limits with
        {
            TasksIsolated = isolated,
            TaskMemoryHigh = memoryHigh,
            TaskIsolationReason = reason is null ? null : reason.Length <= 500 ? reason : reason[..497] + "..."
        };
    }

    /// <summary>A URL carrying a user name or password is not reported at all: the heartbeat is stored and logged.</summary>
    private static string? WithoutCredentials(string? url) =>
        url is not null && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.UserInfo.Length > 0 ? null : url;

    private string? ReadFirstLine(string file)
    {
        try
        {
            return readAllLines(file) is [var first, ..] ? first.Trim() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? Bounded(string? value, int maxLength) =>
        string.IsNullOrWhiteSpace(value) || value.Length > maxLength ? null : value;
}
