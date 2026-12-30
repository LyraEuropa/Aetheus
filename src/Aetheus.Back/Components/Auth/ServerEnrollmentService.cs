// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Shared;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Hubs;
using Microsoft.AspNetCore.SignalR;

namespace Aetheus.Back.Components.Auth;

// Agent/server enrollment - extracted from AuthService into a focused collaborator (removes the
// former AuthService.ServerRegistration.cs partial split). Shares token primitives with AuthService
// via AuthTokenHelper.
public class ServerEnrollmentService(
    IAuthRepository repo,
    IConfiguration config,
    IAuditService audit,
    IHubContext<ServerHub> serverHub,
    IAdminChangeNotifier adminNotifier,
    TokenHashKeys tokenHashKeys,
    TimeProvider timeProvider) : IServerEnrollmentService
{
    public async Task<EnrollmentRefusal?> CheckRegistrationAsync(RegistrationTokenCheckRequest request, CancellationToken ct = default)
    {
        var (regToken, refusal) = await ResolveTokenAsync(request.RegistrationToken, ct).ConfigureAwait(false);
        if (regToken is null || string.IsNullOrWhiteSpace(request.Hostname)) return refusal;
        return (await FindEnrollmentMatchAsync(regToken.OrganizationId, request.Hostname, request.MachineIdHash, ct)
            .ConfigureAwait(false)).Refusal;
    }

    public async Task<ServerEnrollmentResult> RegisterServerAsync(ServerRegistrationRequest request, CancellationToken ct = default)
    {
        var (regToken, tokenRefusal) = await ResolveTokenAsync(request.RegistrationToken, ct).ConfigureAwait(false);
        if (regToken is null) return new(null, tokenRefusal);

        var (server, matchedBy, refusal) = await FindEnrollmentMatchAsync(
            regToken.OrganizationId, request.Hostname, request.MachineIdHash, ct).ConfigureAwait(false);
        if (refusal is not null) return new(null, refusal);

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var revived = server?.DeletedAt is not null;
        if (server is null)
            server = NewServer(request, regToken.OrganizationId, now);
        else
            ApplyReenrollment(server, request, now);
        // A name is unique among active servers. An active one keeps its own; a new or revived one may find it taken.
        if (revived || server.Id == 0)
            server.Name = await repo.FindFreeServerNameAsync(server.Name, server.Id, ct).ConfigureAwait(false);
        var bearerToken = AuthTokenHelper.GenerateSecureToken();
        var tokenHash = tokenHashKeys.Hash(TokenHashPurpose.ServerToken, bearerToken);
        var ttlDays = config.GetValue("AgentToken:TtlDays", 365);
        var serverToken = new ServerToken
        {
            Server = server,
            TokenHash = tokenHash,
            ExpiresAt = timeProvider.GetUtcNow().UtcDateTime.AddDays(ttlDays)
        };
        if (!await repo.TryPersistServerEnrollmentAsync(
                regToken.Id,
                server,
                serverToken,
                ct)
            .ConfigureAwait(false))
            return new(null, await RefusalOfLostEnrollmentAsync(request, ct).ConfigureAwait(false));

        if (revived)
            await audit.LogAsync("Revived", "Server", server.Id,
                $"{server.Name} ({request.Hostname}) revived on re-enrollment, matched by {matchedBy}; links and settings kept",
                ct).ConfigureAwait(false);
        else
            await audit.LogAsync("Registered", "Server", server.Id, server.Hostname, ct).ConfigureAwait(false);
        // S-FEAT-RT2W: the token just flipped to used - refresh any open admin token list in realtime.
        await adminNotifier.BroadcastAsync(AdminEntities.RegistrationToken, regToken.Id, EntityChangeOps.Updated, ct).ConfigureAwait(false);

        // RBAC scoping (audit 360): every target group is access-filtered by the F-05 fan-out in
        // ServerHub.JoinAllServers - admins (full access) sit in AllServers, server-{id} only contains
        // connections that passed a Read check on this server, and server-org-{org} only contains members
        // of this server's organization (org membership grants Read on every org server). The org group
        // is what reaches a non-admin member in realtime, since server-{id} is empty for a brand-new
        // server. So this broadcast never reaches an unauthorized subscriber. The payload omits IpAddress.
        await serverHub.Clients.Groups([HubGroups.AllServers, HubGroups.Server(server.Id), HubGroups.ServerOrg(server.OrganizationId)]).SendAsync("ServerRegistered", new ServerDto
        {
            Id = server.Id,
            Name = server.Name,
            Hostname = server.Hostname,
            OsDescription = server.OsDescription,
            AgentVersion = server.AgentVersion,
            Status = server.Status,
            Type = server.Type,
            LastHeartbeat = server.LastHeartbeat,
            Tags = TagsHelper.DeserializeTags(server.Tags),
            CreatedAt = server.CreatedAt,
            OrganizationId = server.OrganizationId,
            AgentInstalledAt = server.AgentInstalledAt
        }, ct).ConfigureAwait(false);

        return new(new ServerRegistrationResponse
        {
            ServerId = server.Id,
            BearerToken = bearerToken
        }, null);
    }

    // Hardening (High #6): the lookup compares hashes, not plaintext, so a database read yields no usable token.
    // Used and expired are told only to a caller who holds the real token; everything else is one same "unknown".
    private async Task<(RegistrationToken? Token, EnrollmentRefusal? Refusal)> ResolveTokenAsync(string plaintext, CancellationToken ct)
    {
        var hashes = tokenHashKeys.HashCandidates(TokenHashPurpose.RegistrationToken, plaintext);
        var valid = await repo.FindValidRegistrationTokenAsync(hashes, ct).ConfigureAwait(false);
        if (valid is not null) return (valid, null);
        var known = await repo.FindRegistrationTokenByHashAsync(hashes, ct).ConfigureAwait(false);
        return (null, known switch
        {
            null => EnrollmentRefusal.TokenUnknown,
            { IsUsed: true } => EnrollmentRefusal.TokenUsed,
            _ => EnrollmentRefusal.TokenExpired
        });
    }

    // The token was valid when read and nothing was written: another enrollment took it, it expired meanwhile, or, when it is
    // still valid, the server itself changed (moved to another organization, retired).
    private async Task<EnrollmentRefusal> RefusalOfLostEnrollmentAsync(ServerRegistrationRequest request, CancellationToken ct)
    {
        var (token, refusal) = await ResolveTokenAsync(request.RegistrationToken, ct).ConfigureAwait(false);
        if (token is null) return refusal ?? EnrollmentRefusal.TokenUsed;
        return await repo.IsHostnameActiveElsewhereAsync(token.OrganizationId, request.Hostname, ct).ConfigureAwait(false)
            ? EnrollmentRefusal.ServerActiveElsewhere
            : EnrollmentRefusal.ServerChanged;
    }

    // Machine identity first, then hostname, both within the token's organization and retired rows included, so the same
    // server comes back with its links. Another organization's row is never a match: a retired one is ignored (the
    // machine becomes a new server here), an active one refuses the installation (INST-27).
    private async Task<(Server? Server, string? MatchedBy, EnrollmentRefusal? Refusal)> FindEnrollmentMatchAsync(
        int organizationId, string hostname, string? machineIdHash, CancellationToken ct)
    {
        Server? server = null;
        var matchedBy = "machine-id";
        if (!string.IsNullOrEmpty(machineIdHash))
            server = await repo.FindServerByMachineIdHashAsync(organizationId, machineIdHash, hostname, ct).ConfigureAwait(false);
        if (server is null)
        {
            matchedBy = "hostname";
            server = await repo.FindServerByHostnameAsync(organizationId, hostname, ct).ConfigureAwait(false);
        }

        // An active server of this organization owns its hostname already. A new or revived one must find it free: the
        // revived row keeps the hostname it had, which another organization may have installed since.
        if (server is not { DeletedAt: null }
            && await repo.IsHostnameActiveElsewhereAsync(organizationId, server?.Hostname ?? hostname, ct).ConfigureAwait(false))
            return (null, null, EnrollmentRefusal.ServerActiveElsewhere);
        return (server, server is null ? null : matchedBy, null);
    }

    // Updates the runtime facts the agent reports and revives a retired row. The row's identity (Name,
    // Hostname: a machine-id match may come with a new hostname that another row already owns),
    // everything an admin set (Tags, type, PipelineRunnerEnabled, RequireContainerIsolation, DevelopmentWorkstation) and every
    // link stay as they were: the pipeline-runner gate follows the admin, while the reported
    // capabilities below still decide what the scheduler may dispatch here.
    private static void ApplyReenrollment(Server server, ServerRegistrationRequest request, DateTime now)
    {
        server.DeletedAt = null;
        server.OsDescription = request.OsDescription;
        server.OsType = OsTypeHelper.FromDescription(request.OsDescription);
        server.IpAddress = request.IpAddress;
        server.AgentVersion = request.AgentVersion;
        server.AgentProtocolVersion = request.AgentProtocolVersion;
        server.AgentCapabilitiesJson = SerializeCapabilities(request);
        server.AgentInstalledAt = request.AgentInstalledAt;
        server.DockerAvailable = request.DockerAvailable;
        server.InsecureTls = request.InsecureTls;
        server.MachineIdHash = request.MachineIdHash ?? server.MachineIdHash;
        server.Status = ServerStatus.Online;
        server.LastHeartbeat = now;
        server.UpdatedAt = now;
    }

    private static Server NewServer(ServerRegistrationRequest request, int organizationId, DateTime now) => new()
    {
        Name = request.Hostname,
        Hostname = request.Hostname,
        OsDescription = request.OsDescription,
        OsType = OsTypeHelper.FromDescription(request.OsDescription),
        IpAddress = request.IpAddress,
        AgentVersion = request.AgentVersion,
        AgentProtocolVersion = request.AgentProtocolVersion,
        AgentCapabilitiesJson = SerializeCapabilities(request),
        AgentInstalledAt = request.AgentInstalledAt,
        DockerAvailable = request.DockerAvailable,
        InsecureTls = request.InsecureTls,
        MachineIdHash = request.MachineIdHash,
        Status = ServerStatus.Online,
        LastHeartbeat = now,
        OrganizationId = organizationId,
        // Default the runner gate from the reported toolchain instead of authorising every box. A
        // request without the current capability contract is not eligible to execute pipelines.
        PipelineRunnerEnabled = IsPipelineRunnerEligible(request),
        // Not an administrator's decision: the first eligible heartbeat turns the gate on.
        PipelineRunnerAutoDisabled = !IsPipelineRunnerEligible(request)
    };

    private static string? SerializeCapabilities(ServerRegistrationRequest request) =>
        request.AgentCapabilities is null
            ? null
            : JsonSerializer.Serialize(request.AgentCapabilities
                .Where(capability => !string.IsNullOrWhiteSpace(capability))
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal));

    private static bool IsPipelineRunnerEligible(ServerRegistrationRequest request) =>
        request.PipelineRunnerAvailable == true
        && request.AgentProtocolVersion is { } protocol
        && AgentProtocol.IsSupported(protocol)
        && request.AgentCapabilities?.Contains(AgentCapabilities.PipelineBuild, StringComparer.Ordinal) == true;
}
