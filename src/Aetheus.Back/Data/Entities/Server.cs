// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel.DataAnnotations;

namespace Aetheus.Back.Data.Entities;

public class Server
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Hostname { get; set; } = string.Empty;
    public string OsDescription { get; set; } = string.Empty;

    /// <summary>
    /// Structured OS family derived from <see cref="OsDescription"/>. Set at registration and
    /// self-healed on heartbeat (when still <see cref="OsType.Unknown"/>). Pipeline stages with an
    /// <c>os:</c> requirement only resolve to servers whose <c>OsType</c> matches.
    /// </summary>
    public OsType OsType { get; set; } = OsType.Unknown;

    public string IpAddress { get; set; } = string.Empty;
    public string AgentVersion { get; set; } = string.Empty;
    public int? AgentProtocolVersion { get; set; }
    [MaxLength(8192)]
    public string? AgentCapabilitiesJson { get; set; }
    /// <summary>R-20 (ADR-063 as amended): the agent version an update installed from an archive with no signature,
    /// null when the last confirmed update was signed. The installed agent is marked "not signed" while
    /// <see cref="AgentVersion"/> still equals it, so any later change of version, by any path, clears the mark.</summary>
    [MaxLength(50)]
    public string? AgentUnsignedVersion { get; set; }
    public bool AgentUpdateReserved { get; set; }
    public DateTime? AgentUpdateReservedAt { get; set; }
    public ServerStatus Status { get; set; } = ServerStatus.Offline;
    public ServerType Type { get; set; } = ServerType.Normal;
    public DateTime LastHeartbeat { get; set; }
    /// <summary>Current agent process lifetime holding the exclusive polling lease.</summary>
    public string? AgentSessionId { get; set; }
    /// <summary>Monotone fencing token incremented whenever a different agent session acquires the lease.</summary>
    public long AgentSessionFencingToken { get; set; }
    /// <summary>
    /// ADR-060: the highest <see cref="ServerTask.Number"/> reserved on this server. Only moves under this
    /// row's lock, in the transaction that inserts the task (<c>ServerTaskNumbering</c>).
    /// </summary>
    public int TaskCounter { get; set; }
    /// <summary>UTC expiry of the current agent polling lease.</summary>
    public DateTime? AgentSessionLeaseExpiresAt { get; set; }
    public string Tags { get; set; } = string.Empty; // JSON array
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    /// <summary>
    /// UTC timestamp captured at the moment the agent binary was last installed or upgraded.
    /// Reported by the agent each heartbeat (read from <c>$WORK_DIR/.installed-at</c>, falling
    /// back to the assembly's last-write mtime). Null until the first heartbeat after upgrade
    /// - older agents simply omit the field.
    /// </summary>
    public DateTime? AgentInstalledAt { get; set; }

    /// <summary>PLAN-010 lot 1: classification of the backend's external TCP probe, run when the
    /// agent stopped heartbeating (stopped agent on a reachable host, unreachable host, or why it is
    /// unknown). Read only while the server is Offline.</summary>
    public ServerReachability ExternalProbe { get; set; }

    /// <summary>UTC time of the last external probe; null when never probed.</summary>
    public DateTime? ExternalProbeAt { get; set; }

    /// <summary>The address and port(s) the last external probe tried; null when none was probed.</summary>
    [MaxLength(128)]
    public string? ExternalProbeTarget { get; set; }

    /// <summary>
    /// Secure-by-default opt-in: when <c>false</c>, this server is invisible to the pipeline
    /// scheduler - no stage will ever resolve a target to it, even if its tags/pool/environment
    /// match. Defaults to <c>false</c> on enrollment; flipped to <c>true</c> by an admin via the
    /// server detail UI once they've confirmed the server is meant to run pipeline shell.
    /// Filtering happens at scheduling time only (<c>FindOnlineServer*</c> in the pipeline repo);
    /// the F-EXEC-1 authorization gate (<c>FindServerIds*</c>) is NOT filtered, so a user who
    /// flips this on cannot retroactively bypass the Server.Admin requirement.
    /// </summary>
    public bool PipelineRunnerEnabled { get; set; }

    /// <summary>
    /// Who turned the runner gate off: <c>true</c> when <see cref="PipelineRunnerEnabled"/> is <c>false</c> because
    /// the agent itself reported it could not run pipelines (a heartbeat or an enrollment that positively said the
    /// toolchain is missing, the protocol unsupported or <c>pipeline.build</c> absent). Only then does a later
    /// eligible heartbeat turn the gate back on. <c>false</c> while the runner is enabled, and when an administrator
    /// disabled it (or for a row disabled before this column existed): that decision is never overridden by a heartbeat.
    /// </summary>
    public bool PipelineRunnerAutoDisabled { get; set; }

    /// <summary>
    /// User decision 2026-12-21 (D21-27): how many pipeline runs may execute steps on this server at the same time.
    /// The claim (<c>PipelineRunPlaces</c>) hands out a step of a further run only while fewer runs than this have a step in
    /// progress here; the others wait, oldest run first. A run keeps its place from step to step, not until it ends: another
    /// one may take it between two of its stages. Steps of a run already executing here, server operations and deployments
    /// are not held, and a deployment that has begun to change the host keeps the server until it ends. 1 by default: steps of independent
    /// runs (CI, Quality, Security, QA children) never overlap on one machine; they run side by side only when several
    /// capable agents are online (the fair placement spreads them).
    /// Bounded by <see cref="ServerPipelineConcurrency.Minimum"/> and <see cref="ServerPipelineConcurrency.Maximum"/>.
    /// </summary>
    public int MaxConcurrentPipelineRuns { get; set; } = ServerPipelineConcurrency.Default;

    /// <summary>Auto-detected agent capability: the host has a working Docker CLI. Refreshed every
    /// heartbeat. Gates container-isolated pipeline stages - a <c>isolation: container</c> request
    /// resolves only to servers where this is true (otherwise the run is blocked, never downgraded).</summary>
    public bool DockerAvailable { get; set; }

    /// <summary>S-FEAT-W8KN: auto-detected agent capability - the server-management module's
    /// package-manage sudoers drop-in (<c>/etc/sudoers.d/aetheus-package</c>) is present, so the
    /// agent can install/uninstall OS packages via the controlled-sudo recipe. Derived every heartbeat
    /// from the reported sudoers hashes; gates the install/uninstall API so the UI never offers an
    /// action the agent could not perform.</summary>
    public bool PackageManagementAvailable { get; set; }

    /// <summary>ADR-024 4.1: auto-detected agent capability - the patch-manage sudoers drop-in
    /// (<c>/etc/sudoers.d/aetheus-patch</c>) is present, so the agent can APPLY pending OS updates via
    /// <c>apt-get upgrade</c> under the controlled-sudo recipe. Derived every heartbeat from the reported
    /// sudoers hashes (self-heals both ways); gates the Apply-updates API. Pending-update visibility does
    /// not require it (the dry-run probe is unprivileged).</summary>
    public bool PatchManagementAvailable { get; set; }

    /// <summary>ADR-024 4.2: auto-detected agent capability - the firewall-manage sudoers drop-in
    /// (<c>/etc/sudoers.d/aetheus-firewall</c>) is present, so the agent can mutate ufw rules via the
    /// root-owned helper. Derived every heartbeat from the reported sudoers hashes (self-heals both ways);
    /// gates the open/close/toggle API. Firewall visibility also depends on it (ufw status needs root).</summary>
    public bool FirewallManagementAvailable { get; set; }

    /// <summary>The agent publishes <c>ports.observe</c>, so it can report which TCP ports are
    /// listening. Derived every heartbeat from the published capabilities, not from a sudoers
    /// grant: the scan is unprivileged, and what actually varies is the agent version.</summary>
    public bool PortObservationAvailable { get; set; }

    /// <summary>When this host's listening ports were last observed; null when never scanned. Stored on
    /// the server because a host listening on nothing yields no reservation row, and the UI must still
    /// tell "scanned, nothing found" apart from "never scanned".</summary>
    public DateTime? PortsObservedAt { get; set; }

    /// <summary>Cross-agent deploy capability - the deployment module's sudoers drop-in
    /// (<c>/etc/sudoers.d/aetheus-deploy</c>) is present, so the agent can apply build artifacts
    /// (binary flip + root-owned restart helper, or container compose up) on this host. Derived every
    /// heartbeat from the reported sudoers hashes (self-heals both ways); gates deploy-stage targeting
    /// so the scheduler only dispatches a <c>type: deploy</c> step to a deployment-capable server.</summary>
    public bool DeploymentTargetAvailable { get; set; }

    /// <summary>S-FEAT-W8KN: auto-detected agent capability - the mail-setup sudoers drop-in
    /// (<c>/etc/sudoers.d/aetheus-mail</c>) is present, so the agent can run the root-owned mail-setup
    /// helper via the controlled-sudo recipe. Derived every heartbeat from the reported sudoers hashes
    /// (self-heals both ways); gates the mail-setup API so the UI never offers an action the agent could
    /// not perform.</summary>
    public bool MailSetupAvailable { get; set; }

    /// <summary>Auto-detected agent capability - the teamspeak-setup sudoers drop-in
    /// (<c>/etc/sudoers.d/aetheus-teamspeak</c>) is present, so the agent can run the root-owned
    /// teamspeak-setup helper (install the TS3 server) via the controlled-sudo recipe. Derived every
    /// heartbeat from the reported sudoers hashes (self-heals both ways); gates the teamspeak-install
    /// action so the UI never offers an install the agent could not perform.</summary>
    public bool TeamspeakSetupAvailable { get; set; }

    /// <summary>Admin policy: this runner only accepts container-isolated steps. Off by default.
    /// Enforced at scheduling time, independent of what a pipeline YAML requests.</summary>
    public bool RequireContainerIsolation { get; set; }

    /// <summary>User decision 2026-12-11: an admin declared this server a development workstation, where people run
    /// test suites by hand. Off by default. Three effects. A container risk is stored, shown and
    /// notified in the application, but sends no mail and no channel message (ALR-27, <c>DockerContainerRiskMonitor</c>).
    /// No "without a memory limit" alert is raised (<c>DockerContainerMemoryMonitor</c>). And a container the agent reports with every identity mark of
    /// Ryuk, the Testcontainers reaper, created less than six hours ago (<c>DockerContainerDto.TestcontainersReaperIdentity</c>),
    /// is explained as that role even when no pipeline task of the agent created it (<c>DevelopmentWorkstationContainers</c>).
    /// Any risk beyond privileged and the Docker socket, a container missing one of the marks, one older than six hours,
    /// and every server not declared so are reported as before. Accepted residual risk (security review 2026-12-11): the
    /// marks (image repository name, Testcontainers label, name pattern, <c>/bin/ryuk</c> process) can be copied by
    /// anyone who can already use the Docker socket of the workstation, so for its first six hours such a copy raises no
    /// container-risk alert and is left out of the container memory alerts, as a real Ryuk is.</summary>
    public bool DevelopmentWorkstation { get; set; }

    /// <summary>S-DES-23: agent reported it runs with TLS validation disabled (AllowInsecureCerts,
    /// dev only). Refreshed every heartbeat; surfaced as a discreet warning badge on the server card.</summary>
    public bool InsecureTls { get; set; }

    /// <summary>Stores compact JSON hashes of sudoers drop-ins from the first reporting heartbeat;
    /// later mismatches raise a drift alert. A heartbeat confirming an agent update refreshes this
    /// baseline because installation re-renders the drop-ins.</summary>
    [MaxLength(2048)]
    public string? SudoersBaseline { get; set; }

    /// <summary> SHA-256 hex fingerprint of the drifted sudoers state (file name and reported hash
    /// of every drop-in that differs from <see cref="SudoersBaseline"/>) that last raised a
    /// Sec-Audit alert. The same drifted state is alerted once, across heartbeats and backend
    /// restarts; a different drifted state alerts again. Null while the drop-ins match the
    /// baseline. </summary>
    [MaxLength(64)]
    public string? SudoersDriftAlertedFingerprint { get; set; }

    /// <summary>Records when the current sudoers drift fingerprint last raised an alert. Persistent
    /// drift raises a reminder after the configured interval; matching the baseline clears the
    /// timestamp.</summary>
    public DateTime? SudoersDriftAlertedAt { get; set; }

    /// <summary>PLAN-010 lot 1: boot id of the host when <see cref="OomKillCount"/> was read. A
    /// different id means the host rebooted and its kernel counter started again from 0.</summary>
    [MaxLength(64)]
    public string? OomKillBootId { get; set; }

    /// <summary>Last OOM kill counter the agent reported (kills since boot); new kills are the
    /// increase over it. Null while the agent does not measure it (Windows, older agent).</summary>
    public long? OomKillCount { get; set; }

    /// <summary>PLAN-010 lot 1: JSON map of container name to the fingerprint of its unexpected
    /// host-escape settings, image and command that last raised an alert and the time it was last listed (see
    /// <c>DockerContainerRiskMonitor</c>), kept for a bounded time after the container disappears. The same
    /// state stays quiet across heartbeats, restarts and recreations; a new container or a change alerts again.</summary>
    public string? DockerRiskAlertedJson { get; set; }

    /// <summary>User decision 2026-12-01: JSON map of container name to the memory state that last raised an alert
    /// (near its limit, killed at it, no limit) and the time it was last listed (see <c>DockerContainerMemoryMonitor</c>),
    /// so the same state stays quiet across heartbeats and redeployments and a new one alerts.</summary>
    public string? DockerMemoryAlertedJson { get; set; }

    /// <summary>Recette R-77: JSON map of production container name to the time it was first seen stopped or
    /// restarting, and whether that episode was alerted (see <c>DockerContainerStoppedMonitor</c>). A container that
    /// runs again or is no longer listed leaves the map.</summary>
    public string? DockerStoppedTrackedJson { get; set; }

    /// <summary>
    /// S-TECH-CDUI: the agent's most recent capability diagnostics (a drop-in present but unreadable, a
    /// sudo probe that failed, …), persisted so an operator can see WHY a capability is OFF from the UI -
    /// not only the backend log. Stored as a compact JSON array of strings; null/empty when the last
    /// heartbeat reported none (self-heals both ways every heartbeat).
    /// </summary>
    [MaxLength(4096)]
    public string? CapabilityDiagnosticsJson { get; set; }

    /// <summary>The non-secret agent configuration of the last heartbeat that carried one
    /// (<c>AgentConfigurationDto</c> as JSON, memory limits included). Null until an agent recent enough
    /// reports it; a heartbeat without it keeps the stored value.</summary>
    [MaxLength(8192)]
    public string? AgentConfigurationJson { get; set; }

    /// <summary> Fingerprint of each heartbeat inventory section as last written, with the time of
    /// the last full rewrite, so a heartbeat rewrites only the sections that changed. Written in
    /// the same transaction as the sections; null until the first heartbeat, and ignored once older
    /// than <c>HeartbeatInventoryFingerprints.FullRewriteInterval</c> (every section is then
    /// rewritten once). </summary>
    [MaxLength(2048)]
    public string? HeartbeatInventoryFingerprintsJson { get; set; }
    public string? ScannerCapabilitiesJson { get; set; }

    /// <summary>PLAN-010 lot 1: the last SSH snapshot the agent reported (<c>SshConfigStatusDto</c>
    /// as JSON) with the changes detected against it. Null until the first report, which is the
    /// baseline and raises nothing.</summary>
    public string? SshConfigStateJson { get; set; }

    /// <summary>Recette R-11: the reboots the machine decides by itself, as its agent last reported them
    /// (<c>MachineRebootDataDto</c> as JSON, read by the planner). Null until a heartbeat carried a completed reading;
    /// an empty list means the agent read the host and found none.</summary>
    public string? MachineRebootJson { get; set; }

    /// <summary>O-36: the agent's last reading says the root unit <c>aetheus-system-update.service</c> still runs (apt holds
    /// the dpkg lock and a reboot follows). Kept as a column, out of <see cref="MachineRebootJson"/>, so the runner choice
    /// filters on it (<c>RunnerLoadOrdering.WhereAvailableRunner</c>): no stage goes there while apt runs, even once the
    /// update order itself closed (an agent restart). An agent that stops beating takes the server offline, which the
    /// choice excludes anyway.</summary>
    public bool SystemUpdateRunning { get; set; }

    /// <summary>Recette R-27: the jobs the machine schedules by itself and its time zone, as its agent last reported them
    /// (<c>MachineJobsDataDto</c> as JSON, read by the planner). Null until a heartbeat carried a completed reading;
    /// an empty list means the agent read the host and found none.</summary>
    public string? MachineJobsJson { get; set; }

    /// <summary>The distinct filesystems of the last heartbeat (<c>DiskInfoDto</c> list as JSON), drawn
    /// one by one in the storage section. Null until a heartbeat carried disks.</summary>
    public string? DisksJson { get; set; }

    /// <summary>O-37: the zombie processes the agent last reported and the last report that held any
    /// (<c>ZombieProcessStatusDto</c> as JSON, shown on the server page). Null until a Linux agent reported one.</summary>
    public string? ZombieProcessesJson { get; set; }

    /// <summary>Records retirement in UTC: the row and links remain, but query filters hide the
    /// server and its agent tokens are revoked. Re-enrolling the machine clears retirement;
    /// explicit purge deletes the row.</summary>
    public DateTime? DeletedAt { get; set; }

    /// <summary>Stores a SHA-256 fingerprint of the stable host identity, matched before hostname
    /// on enrollment so a returning machine can revive its row. The raw identity stays on the host;
    /// agents without this field leave it null.</summary>
    [MaxLength(64)]
    public string? MachineIdHash { get; set; }

    /// <summary>ORG25-3: the retired row a server leaves in the organization it moved out of, to keep what it did there. Never
    /// the machine itself: an installation does not bring it back and it is not moved.</summary>
    public bool MovedAway { get; set; }

    public int OrganizationId { get; set; }
    public Organization Organization { get; set; } = null!;

    // Navigation
    public List<ServerToken> Tokens { get; set; } = [];
    public List<ServerTask> Tasks { get; set; } = [];
    public List<AgentUpdateRequest> AgentUpdateRequests { get; set; } = [];
    public List<ServerMetric> Metrics { get; set; } = [];
    public List<ServiceInfo> Services { get; set; } = [];
    public List<DockerContainer> DockerContainers { get; set; } = [];
    public List<DockerImage> DockerImages { get; set; } = [];
    public List<DockerComposeStack> DockerComposeStacks { get; set; } = [];
    public List<DockerNetwork> DockerNetworks { get; set; } = [];
    public List<DockerVolume> DockerVolumes { get; set; } = [];
    public ApacheState? ApacheState { get; set; }
    public List<ApacheModule> ApacheModules { get; set; } = [];
    public List<ApacheVirtualHost> ApacheVirtualHosts { get; set; } = [];
    public List<CertbotCertificate> CertbotCertificates { get; set; } = [];
    public CertbotState? CertbotState { get; set; }
    public MailState? MailState { get; set; }
    public List<MailDomain> MailDomains { get; set; } = [];
    public TeamspeakState? TeamspeakState { get; set; }
    public List<TeamspeakChannel> TeamspeakChannels { get; set; } = [];
    public List<TeamspeakClient> TeamspeakClients { get; set; } = [];
    public List<TeamspeakBan> TeamspeakBans { get; set; } = [];
    public PortsentryState? PortsentryState { get; set; }
    public List<PortsentryBlockedIp> PortsentryBlockedIps { get; set; } = [];
    public List<PortsentryWhitelistIp> PortsentryWhitelistIps { get; set; } = [];
    public RkhunterState? RkhunterState { get; set; }
    public ServerRebootSchedule? RebootSchedule { get; set; }
    public SecurityUpdatesState? SecurityUpdatesState { get; set; }
    public FirewallState? FirewallState { get; set; }
    public List<RkhunterWarning> RkhunterWarnings { get; set; } = [];
    public List<RkhunterScanResult> RkhunterScanResults { get; set; } = [];
    public List<ModuleLink> ModuleLinks { get; set; } = [];
    public List<ServerModule> Modules { get; set; } = [];
    public List<ServerApp> Apps { get; set; } = [];
    public List<ProjectServer> ProjectServers { get; set; } = [];
}
