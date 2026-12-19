// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Agent.Core.Configuration;

/// <summary>Operational defaults shared by agent services and their configuration binding.</summary>
public static class AgentRuntimeDefaults
{
    public const int PollingIntervalSeconds = 10;

    /// <summary>Polling interval while a task is running or one was claimed or completed within
    /// <see cref="ActivePollingWindow"/>. Short polling limits delays between successive
    /// stages.</summary>
    public static readonly TimeSpan ActivePollingInterval = TimeSpan.FromSeconds(2);

    /// <summary>How long after its last task activity the agent keeps the active interval. Covers the
    /// gap between two stages of the same run, including an artifact collection in between.</summary>
    public static readonly TimeSpan ActivePollingWindow = TimeSpan.FromMinutes(2);
    public const int HeartbeatIntervalSeconds = 30;
    public const int HeartbeatCollectionTimeoutSeconds = 15;
    public const int MaximumConcurrentTasks = 2;
    public const int LogRetentionDays = 30;
    public const int MinimumTaskTimeoutSeconds = 10;
    /// <summary>Upper bound of a task timeout (6 h). The longest step timeout the shipped pipeline templates and
    /// Aetheus's own pipelines declare is 18 000 s (5 h, project QA and nightly suites); the bound sits above it
    /// so a declared timeout is the one that applies. It was 3 600 s until 2026-12-04, which killed the 5 h QA
    /// step of Astranya run 4529 at 60 min without a word. A timeout above it is reduced and said in the task log
    /// (<see cref="StepTimeoutResolver"/>).</summary>
    public const int MaximumTaskTimeoutSeconds = 21_600;

    /// <summary>Timeout of an operation the agent starts on its own, with no step timeout to follow (the
    /// blue-green confirmation watchdog's revert). Kept at the former one-hour task maximum.</summary>
    public const int UnattendedOperationTimeoutSeconds = 3600;
    /// <summary>Default bound of the production browser smoke suite, far below the step timeout: the suite takes seconds, so a longer wait is a hang.</summary>
    public const int SmokeSuiteTimeoutSeconds = 600;
    public const int DeployReleasesToKeep = 3;
    public const int DeployMinimumFreeSpaceMiB = 512;
    public const int DeployUnpackRatioEstimate = 4;

    public static readonly TimeSpan CapabilityProbeTimeout = TimeSpan.FromSeconds(8);
    public static readonly TimeSpan ShellCommandTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan StartupRetryDelay = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan DockerInventoryTtl = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan SlowInventoryTtl = TimeSpan.FromSeconds(180);

    /// <summary>How long a Docker probe that timed out keeps the last confirmed availability (R-31):
    /// a daemon busy with builds answers late without being gone, but one that stays silent past this
    /// window is reported unavailable. About three slow-inventory probes.</summary>
    public static readonly TimeSpan DockerProbeIndeterminateHold = TimeSpan.FromMinutes(10);

    /// <summary>How long after the agent process started the Docker availability is probed again on every
    /// beat while Docker has not answered yet (R-61): after a host boot the agent may start before the
    /// daemon. Past this window, or once Docker answered, the slow-inventory period applies again.</summary>
    public static readonly TimeSpan DockerStartupReprobeWindow = TimeSpan.FromMinutes(10);

    /// <summary>How long after its pipeline task ended a Testcontainers reaper is still attributed to that
    /// run (R-33). Ryuk exits about ten seconds after its test process disconnects; one still present past
    /// this window is reported like any other privileged container.</summary>
    public static readonly TimeSpan PipelineContainerGrace = TimeSpan.FromMinutes(2);

    /// <summary>How often the storage measurement (<c>docker system df</c>, directory and journal
    /// sizes) is refreshed. It runs in the background, outside the heartbeat collection budget,
    /// because it takes minutes during builds; the sizes it reports move slowly, and the build
    /// state the deployment-only alert needs is read live on every beat instead.</summary>
    public static readonly TimeSpan StorageDiagnosticsTtl = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan LivenessCheckInterval = TimeSpan.FromSeconds(10);
    /// <summary>How long heartbeat or polling may stay stalled while a task process tree runs before the liveness
    /// watchdog kills that tree (incident of 2026-11-29). Long enough for a short control-plane outage to pass
    /// without failing the running task.</summary>
    public static readonly TimeSpan StalledTaskTreeAbortAfter = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan BackendRequestTimeout = TimeSpan.FromMinutes(10);
}
