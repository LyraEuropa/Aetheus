// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Git;
using Aetheus.Back.Components.GitGraph;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Projects;
using Aetheus.Back.Components.Releases;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Hubs;
using Aetheus.Back.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using NSubstitute;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// Recette R-32, on PostgreSQL: restoring an older release (lower id) to Deployed while a newer one is
/// Deployed must not trip the partial unique index "one Deployed release per project"
/// (<c>EnforceSingleDeployedReleasePerProject</c>). The index is checked row by row and EF orders the
/// updates by key, so the demotion has to be saved before the promotion. InMemory cannot see this.
/// </summary>
public sealed class ReleaseStatusRestoreIntegrationTests(PostgresFixture fixture) : RelationalTestBase(fixture)
{
    [Fact]
    public async Task R_32_RestoringAnOlderReleaseToDeployed_SupersedesTheNewerDeployedOne()
    {
        await ResetAndMigrateAsync();
        var ct = TestContext.Current.CancellationToken;
        int older, newer;
        await using (var seed = NewContext())
        {
            var organization = new Organization { Name = "Restore", Slug = $"restore-{Guid.NewGuid():N}" };
            seed.Organizations.Add(organization);
            await seed.SaveChangesAsync(ct);
            var project = new Project { Name = $"restore-{Guid.NewGuid():N}", OrganizationId = organization.Id };
            seed.Projects.Add(project);
            await seed.SaveChangesAsync(ct);
            var olderRelease = new Release { ProjectId = project.Id, Version = "c-202000", BranchName = "main", Status = ReleaseStatus.Superseded };
            seed.Releases.Add(olderRelease);
            await seed.SaveChangesAsync(ct);
            var newerRelease = new Release { ProjectId = project.Id, Version = "c-204000", BranchName = "main", Status = ReleaseStatus.Deployed };
            seed.Releases.Add(newerRelease);
            await seed.SaveChangesAsync(ct);
            older = olderRelease.Id;
            newer = newerRelease.Id;
        }
        Assert.True(older < newer);

        await using (var db = NewContext())
        {
            var releases = Substitute.For<IReleaseService>();
            releases.GetReleaseAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(call => db.Releases.AsNoTracking().Where(r => r.Id == call.Arg<int>())
                    .Select(r => new ReleaseDto { Id = r.Id, ProjectId = r.ProjectId, Version = r.Version, Status = r.Status })
                    .FirstOrDefault());
            var hub = Substitute.For<IHubContext<ReleaseHub>>();
            hub.Clients.Groups(Arg.Any<IReadOnlyList<string>>()).Returns(Substitute.For<IClientProxy>());
            await using var transaction = new DbTransactionScope(db);
            var service = new ReleaseStatusRestoreService(
                new ReleaseRepository(db), releases, hub, Substitute.For<IAuditService>(), transaction);

            var dto = await service.RestoreAsync(
                older, new RestoreReleaseStatusRequest { Status = ReleaseStatus.Deployed, Reason = "production serves the older one" }, ct);

            Assert.Equal(ReleaseStatus.Deployed, dto.Status);
        }

        await using var check = NewContext();
        Assert.Equal(ReleaseStatus.Deployed, (await check.Releases.SingleAsync(r => r.Id == older, ct)).Status);
        Assert.Equal(ReleaseStatus.Superseded, (await check.Releases.SingleAsync(r => r.Id == newer, ct)).Status);
    }

    [Fact]
    public async Task R_32_ASucceededRollbackToAnOlderRelease_DeploysItAndMarksTheNewerRolledBack()
    {
        await ResetAndMigrateAsync();
        var ct = TestContext.Current.CancellationToken;
        int older, newer, rollbackId;
        await using (var seed = NewContext())
        {
            var organization = new Organization { Name = "Rollback", Slug = $"rollback-{Guid.NewGuid():N}" };
            seed.Organizations.Add(organization);
            await seed.SaveChangesAsync(ct);
            var project = new Project { Name = $"rollback-{Guid.NewGuid():N}", OrganizationId = organization.Id };
            seed.Projects.Add(project);
            await seed.SaveChangesAsync(ct);
            var pipeline = new Pipeline { Name = "deploy", ProjectId = project.Id, YamlDefinition = "name: deploy\ntrigger: manual\nstages: []" };
            seed.Pipelines.Add(pipeline);
            var olderRelease = new Release { ProjectId = project.Id, Version = "c-202000", BranchName = "main", Status = ReleaseStatus.Superseded };
            seed.Releases.Add(olderRelease);
            await seed.SaveChangesAsync(ct);
            var newerRelease = new Release { ProjectId = project.Id, Version = "c-204000", BranchName = "main", Status = ReleaseStatus.Deployed };
            seed.Releases.Add(newerRelease);
            await seed.SaveChangesAsync(ct);
            var rollback = new ReleaseRollback
            {
                SourceReleaseId = newerRelease.Id,
                TargetReleaseId = olderRelease.Id,
                PipelineId = pipeline.Id,
                RequestedAt = DateTime.UtcNow
            };
            seed.ReleaseRollbacks.Add(rollback);
            await seed.SaveChangesAsync(ct);
            older = olderRelease.Id;
            newer = newerRelease.Id;
            rollbackId = rollback.Id;
        }
        Assert.True(older < newer);

        await using (var db = NewContext())
        {
            var hub = Substitute.For<IHubContext<ReleaseHub>>();
            hub.Clients.Groups(Arg.Any<IReadOnlyList<string>>()).Returns(Substitute.For<IClientProxy>());
            await using var transaction = new DbTransactionScope(db);
            var service = new ReleaseService(
                new ReleaseRepository(db), Substitute.For<IProjectService>(), Substitute.For<IGitCliService>(),
                Substitute.For<IPipelineLauncher>(), Substitute.For<IPipelineService>(), hub,
                Substitute.For<IGitGraphRecorder>(), TimeProvider.System, transaction: transaction);

            await service.NotifyRollbackDeploymentSucceededAsync(rollbackId, ct);
        }

        await using var check = NewContext();
        Assert.Equal(ReleaseStatus.Deployed, (await check.Releases.SingleAsync(r => r.Id == older, ct)).Status);
        Assert.Equal(ReleaseStatus.RolledBack, (await check.Releases.SingleAsync(r => r.Id == newer, ct)).Status);
        Assert.Equal(RollbackStatus.Succeeded, (await check.ReleaseRollbacks.SingleAsync(r => r.Id == rollbackId, ct)).Status);
    }
}
