// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Artifacts;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.IntegrationTests;

/// <summary>R-22 on PostgreSQL: the agent access query (terminal-status list, nullable completion time,
/// grace bound) translates and answers the same as on the in-memory provider.</summary>
public sealed class PipelineRunAgentAccessIntegrationTests(PostgresFixture fixture) : RelationalTestBase(fixture)
{
    [Fact]
    public async Task IsServerAssignedToRunAsync_AcceptsActiveAndRecentlyEndedRunsOnly()
    {
        await ResetAndMigrateAsync();
        var ct = TestContext.Current.CancellationToken;
        var now = new DateTime(2026, 11, 19, 12, 0, 0, DateTimeKind.Utc);
        await using var db = NewContext();

        var organization = new Organization { Name = "Agent access", Slug = $"agent-access-{Guid.NewGuid():N}" };
        db.Organizations.Add(organization);
        await db.SaveChangesAsync(ct);
        var server = new Server
        {
            Name = "access-server",
            Hostname = "access-host",
            OrganizationId = organization.Id,
            Status = ServerStatus.Online
        };
        var other = new Server
        {
            Name = "other-server",
            Hostname = "other-host",
            OrganizationId = organization.Id,
            Status = ServerStatus.Online
        };
        var pipeline = new Pipeline { Name = $"agent-access-{Guid.NewGuid():N}" };
        db.Servers.AddRange(server, other);
        db.Pipelines.Add(pipeline);
        await db.SaveChangesAsync(ct);

        PipelineRun Run(PipelineStatus status, DateTime? completedAt) => new()
        {
            PipelineId = pipeline.Id,
            Status = status,
            StartedAt = now.AddHours(-1),
            CompletedAt = completedAt,
            StepRuns = [new PipelineStepRun { StageName = "build", StepName = "compile", ServerId = server.Id }]
        };
        var active = Run(PipelineStatus.Running, null);
        var recent = Run(PipelineStatus.Cancelled, now - PipelineRunAgentAccess.EndedRunGrace + TimeSpan.FromSeconds(1));
        var old = Run(PipelineStatus.Success, now - PipelineRunAgentAccess.EndedRunGrace - TimeSpan.FromSeconds(1));
        var undated = Run(PipelineStatus.Failed, null);
        db.PipelineRuns.AddRange(active, recent, old, undated);
        await db.SaveChangesAsync(ct);

        var repository = new ArtifactRepository(db, new FixedClock(new DateTimeOffset(now)));

        Assert.True(await repository.IsServerAssignedToRunAsync(active.Id, server.Id, ct));
        Assert.True(await repository.IsServerAssignedToRunAsync(recent.Id, server.Id, ct));
        Assert.False(await repository.IsServerAssignedToRunAsync(old.Id, server.Id, ct));
        Assert.False(await repository.IsServerAssignedToRunAsync(undated.Id, server.Id, ct));
        Assert.False(await repository.IsServerAssignedToRunAsync(active.Id, other.Id, ct));
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
