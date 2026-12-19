// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Shared.Components.Alerts;

namespace Aetheus.Shared.Components.Notifications;

/// <summary>
/// Every event type the backend raises through the notification service, with the per-user default
/// that applies while the user has saved no preference for it. The list is read from the emitting
/// code, not invented: a type is here because something calls <c>SendEventAsync</c> with it.
/// <see cref="NotificationEventTypeDescriptor.CarriesProjectId"/> says whether its payload names a
/// project; only those can reach a user, because the recipients of an event are the subscribers of
/// its project. A type whose payload carries no project is still listed so the choice is visible, but
/// it produces no per-user notification.
/// </summary>
public static class NotificationEventTypes
{
    public const string PipelineFailed = "pipeline.failed";
    public const string PipelineSucceeded = "pipeline.succeeded";
    /// <summary>Recette R1-77: a run an assurance seal rejected, as a final result of its own beside failed and succeeded.</summary>
    public const string PipelineRejected = "pipeline.rejected";
    public const string PipelineApprovalRequested = "pipeline.approval-requested";
    /// <summary>An automated trigger (schedule, push, upstream run) whose launch the configuration
    /// checks refused. Nobody is there to read the refusal: it is recorded as a failed run carrying
    /// the reason (PipelineRefusedLaunchRecorder), and this notification tells the
    /// subscribers.</summary>
    public const string PipelineLaunchRefused = "pipeline.launch-refused";
    /// <summary>A release recorded as deployed (a deploy step past its health gate, or a <c>type:
    /// release</c> step with <c>deployed: true</c>), for the subscribers of its project.</summary>
    public const string ReleaseDeployed = "release.deployed";
    /// <summary>An agent update the agent's heartbeat confirmed, for the subscribers of every
    /// project the server is attached to. A server attached to no project notifies
    /// nobody.</summary>
    public const string AgentUpdateCompleted = "agent-update.completed";
    /// <summary>An agent update that failed (failure reported by the agent, wrong version, deadline
    /// passed), for the subscribers of every project the server is attached to.</summary>
    public const string AgentUpdateFailed = "agent-update.failed";
    /// <summary>Recette R3-16: a run of an AI task finished, with a link to it on the task's results page,
    /// for the subscribers of its project (or of the projects its server is attached to).</summary>
    public const string AiTaskCompleted = "ai-task.completed";
    /// <summary>Recette R1-77, a switch rather than an event (nothing is raised with it): a subscriber who enables it
    /// is also e-mailed the result of the pipelines started by another pipeline; off by default, the e-mail goes
    /// only for the root run. Their in-app notifications are unchanged.</summary>
    public const string PipelineChildResults = "pipeline.child-results";

    /// <summary>Recette R-69: a certificate reached one of the alert lead times the administrator set (one per
    /// certificate, expiry date and lead time). Carries no project, so it reaches the notification rules only.</summary>
    public const string CertificateExpiring = "certbot.certificate-expiring";

    /// <summary>PLAN-004: the vulnerability watch found, for one project and in one matching pass, packages
    /// affected by a Critical, High (published) or exploited (KEV) advisory. One event per project and pass,
    /// never repeated for a match already announced; a match that comes back is announced again.</summary>
    public const string CveDetected = "analysis.cve.detected";

    /// <summary>R-30, decision of 2026-12-09: the CI and the QA of an automatic dependency update both succeeded. A patch or minor
    /// update was merged into the integration branch and the project's candidate launched (internal repository); a major one has its
    /// pull request opened for review; a mirror repository has it to open on the origin. Once per update.</summary>
    public const string DependencyUpdateReady = "analysis.dependency-update.ready";

    /// <summary>Decision of 2026-12-09: an automatic dependency update stopped on its way to the merge (a red CI or QA, a conflict
    /// with the integration branch, a merge or a candidate that could not start). Not a failure: its branch is kept and the
    /// notification says what went wrong and what the platform retries or needs. Once per problem.</summary>
    public const string DependencyUpdateAttention = "analysis.dependency-update.attention";

    /// <summary>R-30: the vulnerability an automatic dependency update fixes is closed, and its branch was deleted (internal repository),
    /// or was kept and has to be deleted on the origin by the user (mirror repository). Once per update.</summary>
    public const string DependencyUpdateClosed = "analysis.dependency-update.closed";

    /// <summary>O-23: a vulnerable dependency Aetheus cannot move on its own (no fixed version yet, a bump or a pin refused, a branch that
    /// could not be written, a package NuGet audit flags that the inventory does not hold). The notification names the package, its version,
    /// the advisory, the fixed version when there is one, and the exact edit to make by hand. Once per state of the update.</summary>
    public const string DependencyUpdateManual = "analysis.dependency-update.manual";

    /// <summary>
    /// The fixed severity of an event type follows the colour its e-mail banner already gives it
    /// (NotificationEmailComposer): a red status (failed, blocked, down, refused) is Critical, an amber one
    /// (warning, expiring, quota, drift) Warning, a green one (succeeded, recovered, completed) Info. A type
    /// with none (approval requested, report completed, AI task completed) has no severity and shows no
    /// badge; <c>alert.triggered</c> carries its own in its payload.
    /// </summary>
    public static IReadOnlyList<NotificationEventTypeDescriptor> All { get; } =
    [
        new(PipelineFailed, DefaultEnabled: true, CarriesProjectId: true, Severity: AlertSeverity.Critical),
        new(PipelineSucceeded, DefaultEnabled: false, CarriesProjectId: true, Severity: AlertSeverity.Info),
        new(PipelineRejected, DefaultEnabled: true, CarriesProjectId: true, Severity: AlertSeverity.Critical),
        new(PipelineApprovalRequested, DefaultEnabled: true, CarriesProjectId: true),
        new(PipelineLaunchRefused, DefaultEnabled: true, CarriesProjectId: true, Severity: AlertSeverity.Critical),
        new(ReleaseDeployed, DefaultEnabled: true, CarriesProjectId: true, Severity: AlertSeverity.Info),
        new(AgentUpdateCompleted, DefaultEnabled: false, CarriesProjectId: true, Severity: AlertSeverity.Info),
        new(AgentUpdateFailed, DefaultEnabled: true, CarriesProjectId: true, Severity: AlertSeverity.Critical),
        // Recette R3-16: in the inbox only for now, the owner wants no e-mail for it yet.
        new(AiTaskCompleted, DefaultEnabled: true, CarriesProjectId: true, SentByEmail: false),
        new(PipelineChildResults, DefaultEnabled: false, CarriesProjectId: true, SentByEmail: false),
        new("analysis.report.completed", DefaultEnabled: false, CarriesProjectId: true),
        new("analysis.gate.warning", DefaultEnabled: false, CarriesProjectId: true, Severity: AlertSeverity.Warning),
        new("analysis.gate.blocked", DefaultEnabled: false, CarriesProjectId: true, Severity: AlertSeverity.Critical),
        new("analysis.gate.error", DefaultEnabled: false, CarriesProjectId: true, Severity: AlertSeverity.Critical),
        new("analysis.cve-sync.failed", DefaultEnabled: false, CarriesProjectId: true, Severity: AlertSeverity.Critical),
        // On by default: the owner asked for an immediate mail on Critical, High and exploited vulnerabilities.
        new(CveDetected, DefaultEnabled: true, CarriesProjectId: true, Severity: AlertSeverity.Warning),
        // R-30: the owner asked to be told by e-mail what an automatic update did with its branch.
        new(DependencyUpdateReady, DefaultEnabled: true, CarriesProjectId: true, Severity: AlertSeverity.Info),
        new(DependencyUpdateClosed, DefaultEnabled: true, CarriesProjectId: true, Severity: AlertSeverity.Info),
        // O-23: the owner wants to be told exactly what to do when Aetheus cannot fix a vulnerable dependency itself.
        new(DependencyUpdateManual, DefaultEnabled: true, CarriesProjectId: true, Severity: AlertSeverity.Warning),
        // Decision of 2026-12-09: the owner wants to be told when an automatic update needs attention instead of a silent failure.
        new(DependencyUpdateAttention, DefaultEnabled: true, CarriesProjectId: true, Severity: AlertSeverity.Warning),
        new("analysis.governance.expiring", DefaultEnabled: false, CarriesProjectId: true, Severity: AlertSeverity.Warning),
        new("analysis.operational.cve-sync-failed", DefaultEnabled: false, CarriesProjectId: true, Severity: AlertSeverity.Critical),
        // Raised per project (stale sync), per server (stale Trivy database) and for the site (stale vulnerability
        // feeds); only the first reaches users, the others reach channel rules.
        new("analysis.operational.cve-db-stale", DefaultEnabled: false, CarriesProjectId: true, Severity: AlertSeverity.Warning),
        new("analysis.operational.storage-drift", DefaultEnabled: false, CarriesProjectId: true, Severity: AlertSeverity.Warning),
        new("analysis.operational.scanner-obsolete", DefaultEnabled: false, CarriesProjectId: false, Severity: AlertSeverity.Warning),
        new("analysis.operational.workspace-residual", DefaultEnabled: false, CarriesProjectId: false, Severity: AlertSeverity.Warning),
        new("analysis.operational.scanner-unavailable", DefaultEnabled: false, CarriesProjectId: false, Severity: AlertSeverity.Critical),
        new("app.down", DefaultEnabled: false, CarriesProjectId: true, Severity: AlertSeverity.Critical),
        new("app.recovered", DefaultEnabled: false, CarriesProjectId: true, Severity: AlertSeverity.Info),
        new("app.analytics.quota", DefaultEnabled: false, CarriesProjectId: true, Severity: AlertSeverity.Warning),
        new("project.storage.quota", DefaultEnabled: false, CarriesProjectId: true, Severity: AlertSeverity.Warning),
        new("app.metric.threshold", DefaultEnabled: false, CarriesProjectId: true, Severity: AlertSeverity.Warning),
        new("alert.triggered", DefaultEnabled: false, CarriesProjectId: false),
        new("certbot.renewal-check.failed", DefaultEnabled: false, CarriesProjectId: false, Severity: AlertSeverity.Critical),
        new(CertificateExpiring, DefaultEnabled: false, CarriesProjectId: false, Severity: AlertSeverity.Warning),
        // Carries the project owning the vault; a vault of a shared environment has none.
        new("SecretExpiring", DefaultEnabled: false, CarriesProjectId: true, Severity: AlertSeverity.Warning)
    ];

    /// <summary>The catalogue entry for <paramref name="eventType"/>, or null for an unknown type.</summary>
    public static NotificationEventTypeDescriptor? Find(string eventType) =>
        All.FirstOrDefault(descriptor => string.Equals(descriptor.EventType, eventType, StringComparison.Ordinal));
}
