// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.AgentUpdate;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;

namespace Aetheus.Back.Tests.AgentUpdate;

/// <summary>An agent release reaches every server, so only the artifact of a successful run of the
/// agent pipeline, owned by an active site administrator, is a published release (ADR-062).</summary>
public sealed class PublishedAgentReleaseRepositoryTests : IDisposable
{
    private const string AgentPipeline = "aetheus-agent";
    private const string FastPipeline = "aetheus-agent-release-fast";
    private static readonly string[] SourcePipelines = [AgentPipeline, FastPipeline];
    private const string ArtifactName = "AgentRelease-artifacts";
    private static readonly DateTime Now = new(2026, 11, 16, 8, 0, 0, DateTimeKind.Utc);
    private static readonly string[] Protected = ["develop", "main"];

    // The context stamps CreatedAt from its clock when a row is added.
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(Now.AddDays(-1)));
    private readonly AppDbContext _db;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public PublishedAgentReleaseRepositoryTests()
    {
        _db = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options,
            _clock);
        _db.Roles.AddRange(
            new Role { Id = 1, Name = RoleNames.Admin },
            new Role { Id = 2, Name = RoleNames.Admin, OrganizationId = 7 },
            new Role { Id = 3, Name = RoleNames.Reader });
        _db.Users.AddRange(
            new User { Id = 1, Username = "site-admin", IsActive = true },
            new User { Id = 2, Username = "retired-admin", IsActive = false },
            new User { Id = 3, Username = "org-admin", IsActive = true },
            new User { Id = 4, Username = "reader", IsActive = true });
        _db.UserRoles.AddRange(
            new UserRole { UserId = 1, RoleId = 1 },
            new UserRole { UserId = 2, RoleId = 1 },
            new UserRole { UserId = 3, RoleId = 2 },
            new UserRole { UserId = 4, RoleId = 3 });
        _db.GitInternalRepos.Add(new GitInternalRepo { Id = 1, ProjectId = 5, Slug = "aetheus", Name = "Aetheus" });
    }

    [Fact]
    public async Task ARunOnAnUnprotectedBranch_IsNotPublished()
    {
        Publish(30, AgentPipeline, "site-admin", PipelineStatus.Success, ArtifactName, branch: "feature/x");
        Publish(31, AgentPipeline, "site-admin", PipelineStatus.Success, ArtifactName, branch: null);
        Publish(32, AgentPipeline, "site-admin", PipelineStatus.Success, ArtifactName, branch: "main");
        await _db.SaveChangesAsync(Ct);

        var published = await new PublishedAgentReleaseRepository(_db)
            .GetPublishedAsync(SourcePipelines, ArtifactName, Protected, 10, Ct);

        var release = Assert.Single(published);
        Assert.Equal(32, release.ArtifactId);
        Assert.Equal("main", release.Branch);
        Assert.Equal(5, release.SourceProjectId);
        Assert.Equal("aetheus", release.SourceRepositorySlug);
        Assert.Equal(Sha(32), release.Sha256);
        Assert.Equal(3200, release.SizeBytes);
    }

    [Fact]
    public async Task ARunNotStartedByAnActiveSiteAdmin_IsNotPublished_EvenOnAnAdminOwnedPipeline()
    {
        // Anybody with pipeline.run may start the admin-owned pipeline: the initiator must be an admin too.
        Publish(40, AgentPipeline, "site-admin", PipelineStatus.Success, ArtifactName, initiator: "reader");
        Publish(41, AgentPipeline, "site-admin", PipelineStatus.Success, ArtifactName, initiator: "system");
        Publish(42, AgentPipeline, "site-admin", PipelineStatus.Success, ArtifactName, initiator: "retired-admin");
        Publish(43, AgentPipeline, "site-admin", PipelineStatus.Success, ArtifactName, initiator: null);
        Publish(44, AgentPipeline, "site-admin", PipelineStatus.Success, ArtifactName);
        await _db.SaveChangesAsync(Ct);

        var published = await new PublishedAgentReleaseRepository(_db)
            .GetPublishedAsync(SourcePipelines, ArtifactName, Protected, 10, Ct);

        Assert.Equal(44, Assert.Single(published).ArtifactId);
    }

    [Fact]
    public async Task AnArtifactWithoutRecordedHashOrSourceRepository_IsNotPublished()
    {
        Publish(50, AgentPipeline, "site-admin", PipelineStatus.Success, ArtifactName, sha256: false);
        Publish(51, AgentPipeline, "site-admin", PipelineStatus.Success, ArtifactName, sourceRepository: false);
        Publish(52, AgentPipeline, "site-admin", PipelineStatus.Success, ArtifactName);
        await _db.SaveChangesAsync(Ct);

        var published = await new PublishedAgentReleaseRepository(_db)
            .GetPublishedAsync(SourcePipelines, ArtifactName, Protected, 10, Ct);

        Assert.Equal(52, Assert.Single(published).ArtifactId);
    }

    [Fact]
    public async Task OnlySuccessfulRunsOfTheAgentPipelineOwnedByAnActiveSiteAdmin_ArePublished()
    {
        Publish(10, AgentPipeline, "site-admin", PipelineStatus.Success, ArtifactName);
        Publish(11, AgentPipeline, "retired-admin", PipelineStatus.Success, ArtifactName);
        Publish(12, AgentPipeline, "org-admin", PipelineStatus.Success, ArtifactName);
        Publish(13, AgentPipeline, "reader", PipelineStatus.Success, ArtifactName);
        Publish(14, AgentPipeline, "site-admin", PipelineStatus.Failed, ArtifactName);
        Publish(15, "aetheus-ci", "site-admin", PipelineStatus.Success, ArtifactName);
        Publish(16, AgentPipeline, "site-admin", PipelineStatus.Success, "AgentTestEvidence-artifacts");
        await _db.SaveChangesAsync(Ct);

        var published = await new PublishedAgentReleaseRepository(_db)
            .GetPublishedAsync(SourcePipelines, ArtifactName, Protected, 10, Ct);

        var release = Assert.Single(published);
        Assert.Equal(10, release.ArtifactId);
        Assert.Equal(Commit(10), release.Commit);
    }

    [Fact]
    public async Task TheFastReleasePipeline_IsASourceToo_UnderEveryOtherRule()
    {
        // The agent fast release is a second source; it is held to the same owner, initiator and status rules.
        Publish(60, FastPipeline, "site-admin", PipelineStatus.Success, ArtifactName);
        Publish(61, FastPipeline, "reader", PipelineStatus.Success, ArtifactName);
        Publish(62, FastPipeline, "site-admin", PipelineStatus.Failed, ArtifactName);
        Publish(63, FastPipeline, "site-admin", PipelineStatus.Success, ArtifactName, initiator: "reader");
        Publish(64, "aetheus-revert-prod", "site-admin", PipelineStatus.Success, ArtifactName);
        await _db.SaveChangesAsync(Ct);

        var published = await new PublishedAgentReleaseRepository(_db)
            .GetPublishedAsync(SourcePipelines, ArtifactName, Protected, 10, Ct);

        Assert.Equal(60, Assert.Single(published).ArtifactId);
    }

    [Fact]
    public async Task APipelineOutsideTheGivenSources_IsNotPublished()
    {
        Publish(70, FastPipeline, "site-admin", PipelineStatus.Success, ArtifactName);
        await _db.SaveChangesAsync(Ct);

        var published = await new PublishedAgentReleaseRepository(_db)
            .GetPublishedAsync([AgentPipeline], ArtifactName, Protected, 10, Ct);

        Assert.Empty(published);
    }

    [Fact]
    public async Task TheNewestComeFirst_BoundedByTheRequestedCount()
    {
        foreach (var (id, hoursAgo) in new[] { (20, 3), (22, 2), (21, 1) })
        {
            _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(-hoursAgo)));
            Publish(id, AgentPipeline, "site-admin", PipelineStatus.Success, ArtifactName);
            await _db.SaveChangesAsync(Ct);
        }

        var published = await new PublishedAgentReleaseRepository(_db)
            .GetPublishedAsync(SourcePipelines, ArtifactName, Protected, 2, Ct);

        Assert.Equal([21, 22], published.Select(release => release.ArtifactId));
    }

    private void Publish(
        int id, string pipelineName, string owner, PipelineStatus status, string artifactName,
        string? branch = "develop", string? initiator = "site-admin", bool sha256 = true, bool sourceRepository = true)
    {
        _db.Pipelines.Add(new Pipeline
        {
            Id = id,
            Name = pipelineName,
            CreatedByUsername = owner,
            SourceRepositoryId = sourceRepository ? 1 : null
        });
        _db.PipelineRuns.Add(new PipelineRun
        {
            Id = id,
            PipelineId = id,
            Status = status,
            CommitHash = Commit(id),
            BranchName = branch
        });
        _db.PipelineArtifacts.Add(new PipelineArtifact
        {
            Id = id,
            PipelineId = id,
            PipelineRunId = id,
            Name = artifactName,
            FilePath = $"artifacts/{id}.zip",
            Sha256 = sha256 ? Sha(id) : null,
            SizeBytes = id * 100
        });
        if (initiator is not null)
            _db.AuditLogs.Add(new AuditLog { Action = "Triggered", EntityType = "PipelineRun", EntityId = id, Username = initiator });
    }

    private static string Sha(int id) => id.ToString("x64", System.Globalization.CultureInfo.InvariantCulture);

    private static string Commit(int id) => id.ToString("x40", System.Globalization.CultureInfo.InvariantCulture);

    public void Dispose() => _db.Dispose();
}
