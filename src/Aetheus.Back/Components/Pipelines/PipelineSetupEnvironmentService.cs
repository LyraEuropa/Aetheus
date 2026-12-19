// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Environments;
using Aetheus.Shared.Components.Environments;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// User decision 2026-12-11 (option a): a project whose production deployment the setup wizard creates gets a production
/// environment with its production server, like the platform's own <c>prod</c>, so its overview's "Create an environment"
/// step is done and its deployment goes through that environment (its servers, approval, lock and checks), the wizard
/// writing the environment's name in the deployment's <c>deployEnvironment</c> parameter.
/// Idempotent: a project that already has its own production environment (<c>prod</c>, else <c>production</c>) keeps it as
/// it is, never edited; the deployment is bound to it only when it holds the production server, since an environment
/// selector wins over the server chosen and would otherwise move the deployment elsewhere.
/// </summary>
public interface IPipelineSetupEnvironmentService
{
    /// <summary>Creates or reuses the production environment of <paramref name="projectId"/> for the server
    /// <paramref name="serverId"/>, attached to the project. The caller has checked the rights.</summary>
    Task<PipelineSetupEnvironmentResultDto> EnsureAsync(int projectId, int serverId, CancellationToken ct = default);

    /// <summary>The id of the agent server attached to the project under <paramref name="name"/>; null when it holds none.</summary>
    Task<int?> FindProjectServerIdAsync(int projectId, string name, CancellationToken ct = default);
}

public sealed class PipelineSetupEnvironmentService(
    IPipelineEnvironmentReader environments,
    IEnvironmentService environmentService,
    IPipelineSetupServerRepository servers,
    ILogger<PipelineSetupEnvironmentService> logger) : IPipelineSetupEnvironmentService
{
    /// <summary>The name of the environment created, the platform's own production name.</summary>
    internal const string ProductionName = "prod";

    /// <summary>The names the project's production environment goes by, as the production setup and the release gate read them.</summary>
    private static readonly string[] ProductionEnvironmentNames = [ProductionName, "production"];

    public Task<int?> FindProjectServerIdAsync(int projectId, string name, CancellationToken ct = default) =>
        servers.FindProjectServerIdAsync(projectId, name, ct);

    public async Task<PipelineSetupEnvironmentResultDto> EnsureAsync(int projectId, int serverId, CancellationToken ct = default)
    {
        foreach (var name in ProductionEnvironmentNames)
        {
            var existing = await environments.FindEnvironmentByNameAsync(name, projectId, ct).ConfigureAwait(false);
            // A shared environment of the same name (no project) is not the project's own production.
            if (existing?.ProjectId != projectId) continue;
            var holdsServer = existing.Servers.Exists(link => link.ServerId == serverId);
            logger.LogInformation(
                "Pipeline setup of project {ProjectId}: production environment {Environment} kept, {Binding}.",
                projectId, existing.Name, holdsServer ? "bound" : "not bound (it does not hold the production server)");
            return new PipelineSetupEnvironmentResultDto
            {
                Name = existing.Name,
                Outcome = holdsServer ? PipelineSetupEnvironmentOutcome.Reused : PipelineSetupEnvironmentOutcome.NotBound
            };
        }

        // No approval of its own: the deployment's approval is the wizard's option (APPLICATION_DEPLOY_REQUIRE_APPROVAL,
        // R-60), asked by the template's single approval stage; an environment approval as well would ask twice.
        var created = await environmentService.CreateEnvironmentAsync(new CreateEnvironmentRequest
        {
            Name = ProductionName,
            Description = "Production, created by the pipeline setup wizard with the production server.",
            Type = EnvironmentType.Production,
            ProjectId = projectId,
            RequireApproval = false,
            ServerIds = [serverId]
        }, ct).ConfigureAwait(false);
        logger.LogInformation(
            "Pipeline setup of project {ProjectId}: production environment {Environment} ({EnvironmentId}) created with server {ServerId}.",
            projectId, created.Name, created.Id, serverId);
        return new PipelineSetupEnvironmentResultDto { Name = created.Name, Outcome = PipelineSetupEnvironmentOutcome.Created };
    }
}
