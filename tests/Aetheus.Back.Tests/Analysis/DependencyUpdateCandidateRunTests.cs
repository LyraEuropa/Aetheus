// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Analysis.DependencyUpdates;
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Exceptions;
using Aetheus.Back.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Aetheus.Back.Tests.Analysis;

/// <summary>
/// Decision of 2026-12-09: an update is merged, and the candidate launched after it, only under the identity of the candidate
/// pipeline's OWNER: present, active, allowed to write the project, to run the candidate and to administer its servers. The accounts and
/// pipelines are real EF rows (in memory); the rights and the run service are doubles, so nothing here proves a real candidate run: it
/// proves every refusal, and what the launch asks of the run service (branch, commit, identity, one run per update and commit).
/// </summary>
public sealed class DependencyUpdateCandidateRunTests : IDisposable
{
    private const int CandidateId = 16;
    private const string Owner = "olivia";

    private readonly AppDbContext _db;
    private readonly IResourceAuthorizationService _authz = Substitute.For<IResourceAuthorizationService>();
    private readonly IPipelineRunService _runs = Substitute.For<IPipelineRunService>();
    private readonly ServiceProvider _provider;
    private readonly DependencyUpdateCandidateRun _candidate;
    private IAuditActor? _actorOfTheLaunchScope;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public DependencyUpdateCandidateRunTests()
    {
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options,
            new FakeTimeProvider(DateTimeOffset.UnixEpoch));
        _db.Pipelines.AddRange(
            new Pipeline { Id = 11, ProjectId = 3, Name = "shop-ci", TemplateReferenceName = "application-ci", CreatedByUsername = Owner },
            new Pipeline { Id = CandidateId, ProjectId = 3, Name = "shop-candidate", TemplateReferenceName = "application-candidate", CreatedByUsername = Owner });
        _db.Users.Add(new User { Id = 1, Username = Owner, IsActive = true });
        _db.SaveChanges();

        _authz.HasPermissionAsync(Owner, ResourceType.Project, 3, Permission.Write, Arg.Any<CancellationToken>()).Returns(true);
        _authz.HasPermissionAsync(Owner, PermissionKeys.PipelineRun, CandidateId, Arg.Any<CancellationToken>()).Returns(true);
        _authz.HasPermissionAsync(Owner, ResourceType.Server, Arg.Any<int?>(), Permission.Admin, Arg.Any<CancellationToken>()).Returns(true);
        _runs.PrepareRunAsync(CandidateId, "develop", Arg.Any<CancellationToken>()).Returns(Preparation(Owner));

        var services = new ServiceCollection();
        services.AddScoped<IAuditActor, AuditActor>();
        services.AddScoped(provider =>
        {
            _actorOfTheLaunchScope = provider.GetRequiredService<IAuditActor>();
            return _runs;
        });
        _provider = services.BuildServiceProvider();
        _candidate = new DependencyUpdateCandidateRun(new DependencyUpdateRepository(_db), _authz, _runs, _provider.GetRequiredService<IServiceScopeFactory>());
    }

    public void Dispose()
    {
        _provider.Dispose();
        _db.Dispose();
    }

    private static PipelineRunPreparation Preparation(string? owner) => new()
    {
        PipelineId = CandidateId,
        YamlSnapshot = "stages: []",
        TargetServerIds = [5],
        Pipeline = new Pipeline { Id = CandidateId, Name = "shop-candidate", CreatedByUsername = owner }
    };

    private Task<DependencyUpdateCandidateReadiness> CheckAsync() => _candidate.CheckAsync(3, 7, "develop", Ct);

    [Fact]
    public async Task OwnerActiveAndAllowed_ResolvesTheCandidateAndItsOwner()
    {
        var readiness = await CheckAsync();

        Assert.Equal((CandidateId, "shop-candidate", Owner, (string?)null), (readiness.PipelineId, readiness.PipelineName, readiness.Owner, readiness.Refusal));
    }

    [Fact]
    public async Task NoCandidatePipeline_IsRefused()
    {
        _db.Pipelines.Remove(await _db.Pipelines.SingleAsync(pipeline => pipeline.Id == CandidateId, Ct));
        await _db.SaveChangesAsync(Ct);

        var readiness = await CheckAsync();

        Assert.Null(readiness.PipelineId);
        Assert.Contains("no candidate pipeline", readiness.Refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACandidateNamedByTheWizard_IsFoundWithoutItsTemplate()
    {
        var pipeline = await _db.Pipelines.SingleAsync(one => one.Id == CandidateId, Ct);
        pipeline.TemplateReferenceName = null;
        await _db.SaveChangesAsync(Ct);

        Assert.Equal(CandidateId, (await CheckAsync()).PipelineId);
    }

    [Theory]
    [InlineData(null, "has no owner")]
    [InlineData("ghost", "no longer exists")]
    public async Task NoUsableOwner_IsRefusedWithNoOtherIdentityTried(string? owner, string expected)
    {
        var pipeline = await _db.Pipelines.SingleAsync(one => one.Id == CandidateId, Ct);
        pipeline.CreatedByUsername = owner;
        await _db.SaveChangesAsync(Ct);

        var readiness = await CheckAsync();

        Assert.Null(readiness.Owner);
        Assert.Contains(expected, readiness.Refusal, StringComparison.Ordinal);
        await _runs.DidNotReceive().PrepareRunAsync(Arg.Any<int>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ADisabledOwner_IsRefused()
    {
        (await _db.Users.SingleAsync(Ct)).IsActive = false;
        await _db.SaveChangesAsync(Ct);

        Assert.Contains("is disabled", (await CheckAsync()).Refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnOwnerWhoMayNotWriteTheProject_MayNotMerge()
    {
        _authz.HasPermissionAsync(Owner, ResourceType.Project, 3, Permission.Write, Arg.Any<CancellationToken>()).Returns(false);

        Assert.Contains("may not write the project's repository", (await CheckAsync()).Refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnOwnerWhoMayNotRunTheCandidate_IsRefused()
    {
        _authz.HasPermissionAsync(Owner, PermissionKeys.PipelineRun, CandidateId, Arg.Any<CancellationToken>()).Returns(false);

        Assert.Contains("may not run it", (await CheckAsync()).Refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnOwnerWhoIsNotAdminOfTheCandidateServers_IsRefused()
    {
        _authz.HasPermissionAsync(Owner, ResourceType.Server, 5, Permission.Admin, Arg.Any<CancellationToken>()).Returns(false);

        Assert.Contains("not Admin of every server", (await CheckAsync()).Refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACandidateThatCannotBePrepared_IsRefusedWithTheReason()
    {
        _runs.PrepareRunAsync(CandidateId, "develop", Arg.Any<CancellationToken>()).ThrowsAsync(new BadRequestException("invalid YAML"));

        Assert.Contains("cannot be prepared on develop: invalid YAML", (await CheckAsync()).Refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Launch_RunsTheCandidateOnTheIntegrationBranchAtTheMergeCommit_ForTheOwner_OncePerUpdateAndCommit()
    {
        Dictionary<string, string>? variables = null;
        PipelineRunPreparation? launched = null;
        string? key = null;
        _runs.PrepareAutomatedRunAsync(CandidateId, DependencyUpdateCandidateRun.TriggerSource, Arg.Any<Dictionary<string, string>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                variables = call.ArgAt<Dictionary<string, string>>(2);
                return Preparation(Owner);
            });
        _runs.TriggerPreparedRunAsync(Arg.Any<PipelineRunPreparation>(), Arg.Any<Dictionary<string, string>>(), Arg.Any<Dictionary<string, string>>(),
                Arg.Any<CancellationToken>(), Arg.Any<string>())
            .Returns(call =>
            {
                launched = call.ArgAt<PipelineRunPreparation>(0);
                key = call.ArgAt<string>(4);
                return new PipelineRunDto { Id = 2000 };
            });
        var commit = new string('a', 40);

        var launch = await _candidate.LaunchAsync(await CheckAsync(), "develop", commit, 5, Ct);

        Assert.Equal((2000, (string?)null), (launch.RunId, launch.Refusal));
        Assert.Equal("develop", variables![PipelineRunService.SourceBranchVariable]);
        Assert.Equal(commit, variables[PipelineRunService.SourceCommitVariable]);
        Assert.Equal("5", variables[DependencyUpdatePipelines.UpdateVariable]);
        Assert.Equal(Owner, launched!.InitiatedBy);
        Assert.Equal("dependency-update-candidate-5-aaaaaaaaaaaa", key);
        Assert.Equal(Owner, _actorOfTheLaunchScope!.Username);
    }

    [Fact]
    public async Task Launch_RefusedByTheAutomatedPath_ReturnsTheReasonInsteadOfThrowing()
    {
        _runs.PrepareAutomatedRunAsync(CandidateId, DependencyUpdateCandidateRun.TriggerSource, Arg.Any<Dictionary<string, string>>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new BadRequestException("The owner is not Admin of server 5."));

        var launch = await _candidate.LaunchAsync(await CheckAsync(), "develop", "abc123", 5, Ct);

        Assert.Equal((null, "The owner is not Admin of server 5."), (launch.RunId, launch.Refusal));
    }

    [Fact]
    public async Task Launch_WhenTheOwnerChangedSinceTheCheck_RecordsTheRefusalAndLaunchesNothing()
    {
        _runs.PrepareAutomatedRunAsync(CandidateId, DependencyUpdateCandidateRun.TriggerSource, Arg.Any<Dictionary<string, string>>(), Arg.Any<CancellationToken>())
            .Returns(Preparation("mallory"));

        var launch = await _candidate.LaunchAsync(await CheckAsync(), "develop", "abc123", 5, Ct);

        Assert.Null(launch.RunId);
        Assert.Contains("owner of the candidate pipeline changed", launch.Refusal, StringComparison.Ordinal);
        await _runs.Received(1).RecordRefusedAutomatedLaunchAsync(CandidateId, DependencyUpdateCandidateRun.TriggerSource, Arg.Any<string>(),
            Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>());
        await _runs.DidNotReceive().TriggerPreparedRunAsync(Arg.Any<PipelineRunPreparation>(), Arg.Any<Dictionary<string, string>>(),
            Arg.Any<Dictionary<string, string>>(), Arg.Any<CancellationToken>(), Arg.Any<string>());
    }
}
