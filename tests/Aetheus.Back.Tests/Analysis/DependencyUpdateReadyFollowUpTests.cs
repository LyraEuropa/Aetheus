// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Analysis;
using Aetheus.Back.Components.Analysis.DependencyUpdates;
using Aetheus.Back.Components.Notifications;
using Aetheus.Back.Components.Pipelines.Events;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Shared.Components.DependencyUpdates;
using Aetheus.Shared.Components.Git;
using Aetheus.Shared.Components.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests.Analysis;

/// <summary>
/// R-30 and the decision of 2026-12-09: a green CI and QA of a patch or minor update merges it into the integration branch and launches
/// the project's candidate there; a major one gets its pull request for review; a mirror repository is told to open it on its origin;
/// every problem marks the update as needing attention and notifies once, and the sweep of each pass tries again. Real EF rows (in
/// memory); the Git side, the candidate, the run launches and the notification service are doubles, so nothing here proves a real merge,
/// a real candidate run or a delivered mail: it proves what is asked of them, when, and how many times.
/// </summary>
public sealed class DependencyUpdateReadyFollowUpTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 9, 0, 0, TimeSpan.Zero);
    private const string Branch = "aetheus/deps/Newtonsoft.Json-13.0.3";
    private const int CiRunId = 1100;
    private const int QaRunId = 1400;

    private readonly AppDbContext _db;
    private readonly FakeMergeRequests _mergeRequests = new();
    private readonly FakeMerging _merging = new();
    private readonly FakeCandidate _candidate = new();
    private readonly Launcher _launcher = new();
    private readonly INotificationService _notifications = Substitute.For<INotificationService>();
    private readonly FakeTimeProvider _time = new(Now);
    private readonly DependencyUpdateReadyFollowUp _followUp;

    public DependencyUpdateReadyFollowUpTests()
    {
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options,
            new FakeTimeProvider(Now));
        var repository = new DependencyUpdateRepository(_db);
        var time = _time;
        var notices = new DependencyUpdateNotices(_notifications, repository);
        var autoMerge = new DependencyUpdateAutoMerge(repository, _mergeRequests, _merging, _candidate,
            new DependencyUpdateCiLaunch(repository, _launcher, time), notices, time, NullLogger<DependencyUpdateAutoMerge>.Instance);
        _followUp = new DependencyUpdateReadyFollowUp(repository, _mergeRequests, autoMerge, notices, time,
            NullLogger<DependencyUpdateReadyFollowUp>.Instance);
        _db.Projects.Add(new Project { Id = 3, Name = "Shop" });
        _db.Pipelines.AddRange(
            new Pipeline { Id = 11, ProjectId = 3, Name = "app-ci", TemplateReferenceName = "application-ci" },
            new Pipeline { Id = 14, ProjectId = 3, Name = "app-qa", TemplateReferenceName = "application-qa" });
        _db.PipelineRuns.AddRange(
            new PipelineRun { Id = CiRunId, PipelineId = 11, Status = PipelineStatus.Success },
            new PipelineRun { Id = QaRunId, PipelineId = 14, Status = PipelineStatus.Success });
        _db.DependencyUpdates.Add(Update(5));
        _db.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DependencyUpdate Update(int id) => new()
    {
        Id = id,
        OrganizationId = 2,
        ProjectId = 3,
        GitInternalRepoId = 7,
        Ecosystem = "NuGet",
        PackageName = "Newtonsoft.Json",
        FromVersion = "13.0.1",
        TargetVersion = "13.0.3",
        Advisory = "GHSA-xxxx",
        Status = DependencyUpdateStatus.BranchPushed,
        Branch = Branch,
        CommitSha = "abc123",
        CiPipelineId = 11,
        CiPipelineRunId = CiRunId,
        QaPipelineId = 14,
        QaPipelineRunId = QaRunId,
        CreatedAt = Now.UtcDateTime,
        UpdatedAt = Now.UtcDateTime
    };

    private DependencyUpdate Row(int id = 5) => _db.DependencyUpdates.AsNoTracking().Single(update => update.Id == id);

    private Task CompleteAsync(int runId, PipelineStatus status, bool refused = false) =>
        _followUp.HandleAsync(new PipelineRunCompletedEvent(runId, status, ResultRefused: refused), Ct);

    private Task SweepAsync() => _followUp.ResumeAsync(Ct);

    private async Task ChangeAsync(Action<DependencyUpdate> change, int id = 5)
    {
        change(await _db.DependencyUpdates.SingleAsync(update => update.Id == id, Ct));
        await _db.SaveChangesAsync(Ct);
    }

    private async Task SetRunAsync(int runId, PipelineStatus status, bool refused = false)
    {
        var target = await _db.PipelineRuns.SingleAsync(run => run.Id == runId, Ct);
        target.Status = status;
        target.ResultRefused = refused;
        await _db.SaveChangesAsync(Ct);
    }

    private List<(string EventType, JsonElement Payload)> Sent() =>
        [.. _notifications.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(INotificationService.SendEventAsync))
            .Select(call => ((string)call.GetArguments()[0]!, JsonSerializer.SerializeToElement(call.GetArguments()[1])))];

    private static string Outcome(JsonElement payload) => payload.GetProperty("Outcome").GetString()!;

    // ---- the merge and the candidate --------------------------------------------------------------------------------------------

    [Fact]
    public async Task CiAndQaGreen_MergesIntoDevelopThroughThePullRequest_LaunchesTheCandidateThere_AndNotifiesOnce()
    {
        await CompleteAsync(QaRunId, PipelineStatus.Success);

        var opened = Assert.Single(_mergeRequests.Opened);
        Assert.Equal((7, Branch, "develop"), (opened.RepositoryId, opened.Branch, opened.Target));
        Assert.Equal("Update Newtonsoft.Json to 13.0.3 (GHSA-xxxx)", opened.Title);
        Assert.Contains("Aetheus merges it into develop itself", opened.Description, StringComparison.Ordinal);
        Assert.Contains("production still waits for its approval", opened.Description, StringComparison.Ordinal);
        Assert.Equal([(7, 9, "olivia")], _merging.Merges);
        Assert.Equal([(FakeCandidate.PipelineId, "develop", "abc123", 5)], _candidate.Launches);
        var row = Row();
        Assert.Equal(DependencyUpdateStatus.Merged, row.Status);
        Assert.Equal(77, row.PullRequestId);
        Assert.Equal(Now.UtcDateTime, row.ReadyHandledAt);
        Assert.Contains("Merged into develop at abc123 (pull request #9) for 'olivia'.", row.Reason, StringComparison.Ordinal);
        Assert.Contains("run #2000 launched on develop at abc123", row.Reason, StringComparison.Ordinal);
        var (eventType, payload) = Assert.Single(Sent());
        Assert.Equal(NotificationEventTypes.DependencyUpdateReady, eventType);
        Assert.Equal("MergedCandidateLaunched", Outcome(payload));
        Assert.Contains("run #2000", payload.GetProperty("Detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(("Shop", "Newtonsoft.Json", "13.0.3", Branch, 3),
            (payload.GetProperty("ProjectName").GetString(), payload.GetProperty("PackageName").GetString(),
                payload.GetProperty("TargetVersion").GetString(), payload.GetProperty("Branch").GetString(), payload.GetProperty("ProjectId").GetInt32()));
    }

    [Fact]
    public async Task WhatTheBumpLeftBehind_IsToldInTheAttentionAndInTheReadyNotice_AndStaysOnTheRow()
    {
        const string leftBehind = "Left behind: Microsoft.Extensions.Http 9.0.4 is not published at 9.0.5 on nuget.org.";
        await ChangeAsync(update => update.Reason = leftBehind);
        _merging.MergeError = "Merge failed: the git service is down";

        await CompleteAsync(QaRunId, PipelineStatus.Success);
        _merging.MergeError = null;
        await SweepAsync();

        var sent = Sent();
        Assert.Equal(["MergeFailed", "MergedCandidateLaunched"], sent.Select(one => Outcome(one.Payload)));
        Assert.All(sent, one => Assert.EndsWith(leftBehind, one.Payload.GetProperty("Detail").GetString(), StringComparison.Ordinal));
        var reason = Row().Reason!;
        Assert.StartsWith("Merged into develop at abc123", reason, StringComparison.Ordinal);
        Assert.EndsWith(leftBehind, reason, StringComparison.Ordinal);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(reason, "Left behind: "));
    }

    [Fact]
    public async Task WithoutDevelop_TheDefaultBranchIsTheIntegrationBranch()
    {
        _merging.Integration = "main";

        await CompleteAsync(QaRunId, PipelineStatus.Success);

        Assert.Equal("main", Assert.Single(_mergeRequests.Opened).Target);
        Assert.Equal([(FakeCandidate.PipelineId, "main", "abc123", 5)], _candidate.Launches);
    }

    [Fact]
    public async Task TheQaCompletingTwice_AndTheSweepAfterIt_MergeOnceAndLaunchOneCandidate()
    {
        await CompleteAsync(QaRunId, PipelineStatus.Success);
        await CompleteAsync(QaRunId, PipelineStatus.Success);
        await SweepAsync();

        Assert.Single(_mergeRequests.Opened);
        Assert.Single(_merging.Merges);
        Assert.Single(_candidate.Launches);
        Assert.Single(Sent());
    }

    [Fact]
    public async Task LostQaEvent_TheSweepOfThePassMergesOnceBothRunsAreGreen()
    {
        await SetRunAsync(QaRunId, PipelineStatus.Running);
        await SweepAsync();
        Assert.Empty(_merging.Merges);

        await SetRunAsync(QaRunId, PipelineStatus.Success);
        await SweepAsync();
        await SweepAsync();

        Assert.Single(_merging.Merges);
        Assert.Single(_candidate.Launches);
        Assert.Equal(DependencyUpdateStatus.Merged, Row().Status);
    }

    // ---- the guards before the merge --------------------------------------------------------------------------------------------

    [Fact]
    public async Task AMajorUpdate_GetsItsPullRequestForReview_AndIsNeverMergedNorFollowedByACandidate()
    {
        await ChangeAsync(update => update.IsMajorUpgrade = true);

        await CompleteAsync(QaRunId, PipelineStatus.Success);
        await SweepAsync();

        var opened = Assert.Single(_mergeRequests.Opened);
        Assert.Contains("crosses a major version", opened.Description, StringComparison.Ordinal);
        Assert.Contains("Aetheus never merges it", opened.Description, StringComparison.Ordinal);
        Assert.Empty(_merging.Merges);
        Assert.Empty(_candidate.Launches);
        Assert.Equal(0, _candidate.Checks);
        Assert.NotNull(Row().ReadyHandledAt);
        Assert.Equal("PullRequestOpened", Outcome(Assert.Single(Sent()).Payload));
    }

    [Fact]
    public async Task MirrorRepository_OpensAndMergesNothing_ButRecordsAndNotifiesThatTheRequestMustBeOpenedOnTheOrigin()
    {
        _mergeRequests.IsMirror = true;

        await CompleteAsync(QaRunId, PipelineStatus.Success);
        await CompleteAsync(QaRunId, PipelineStatus.Success);

        Assert.Empty(_mergeRequests.Opened);
        Assert.Empty(_merging.Merges);
        Assert.Empty(_candidate.Launches);
        var row = Row();
        Assert.Null(row.PullRequestId);
        Assert.NotNull(row.ReadyHandledAt);
        Assert.Contains("has to be opened on the origin", row.Reason, StringComparison.Ordinal);
        var (eventType, payload) = Assert.Single(Sent());
        Assert.Equal(NotificationEventTypes.DependencyUpdateReady, eventType);
        Assert.Equal("PullRequestToOpenOnOrigin", Outcome(payload));
    }

    [Fact]
    public async Task TheIntegrationBranchMoved_ItIsMergedIntoTheUpdateBranchAndTheCiRunsAgain_NothingIsMergedIntoDevelopYet()
    {
        _merging.IntegrationIncluded = false;
        _merging.TakenCommit = "fresh1";

        await CompleteAsync(QaRunId, PipelineStatus.Success);

        Assert.Equal([(Branch, "develop")], _merging.Takes);
        Assert.Empty(_merging.Merges);
        Assert.Empty(_candidate.Launches);
        Assert.Equal([(11, Branch, "fresh1", 5)], _launcher.Launches);
        var row = Row();
        Assert.Equal(("fresh1", 5011, (int?)null), (row.CommitSha, row.CiPipelineRunId, row.QaPipelineRunId));
        Assert.Equal(DependencyUpdateStatus.BranchPushed, row.Status);
        Assert.Null(row.ReadyHandledAt);
        Assert.Contains("develop moved since", row.Reason, StringComparison.Ordinal);
        Assert.Empty(Sent());

        // The CI and the QA of the new head succeed: now it is merged, at the commit they tested.
        _merging.IntegrationIncluded = true;
        _merging.BranchHead = "fresh1";
        _db.PipelineRuns.AddRange(
            new PipelineRun { Id = 5011, PipelineId = 11, Status = PipelineStatus.Success },
            new PipelineRun { Id = 6014, PipelineId = 14, Status = PipelineStatus.Success });
        await _db.SaveChangesAsync(Ct);
        await ChangeAsync(update => update.QaPipelineRunId = 6014);
        await CompleteAsync(6014, PipelineStatus.Success);

        Assert.Single(_merging.Merges);
        Assert.Equal([(FakeCandidate.PipelineId, "develop", "fresh1", 5)], _candidate.Launches);
        Assert.Equal(DependencyUpdateStatus.Merged, Row().Status);
    }

    [Fact]
    public async Task TheBranchMovedByAPush_TheCiRunsAgainOnItsNewHead_BeforeAnyMerge()
    {
        _merging.BranchHead = "pushed1";

        await CompleteAsync(QaRunId, PipelineStatus.Success);

        Assert.Empty(_merging.Takes);
        Assert.Empty(_merging.Merges);
        Assert.Equal([(11, Branch, "pushed1", 5)], _launcher.Launches);
        Assert.Equal("pushed1", Row().CommitSha);
    }

    [Fact]
    public async Task NobodyMayMergeIt_NeedsAttentionOnce_ThePullRequestStaysOpen_AndTheNextPassMergesOnceItIsFixed()
    {
        _candidate.Refusal = "The project has no candidate pipeline (template application-candidate).";

        await CompleteAsync(QaRunId, PipelineStatus.Success);
        await SweepAsync();

        Assert.Single(_mergeRequests.Opened);
        Assert.Empty(_merging.Merges);
        var row = Row();
        Assert.Equal(DependencyUpdateStatus.NeedsAttention, row.Status);
        Assert.Null(row.ReadyHandledAt);
        Assert.Contains("no candidate pipeline", row.Reason, StringComparison.Ordinal);
        Assert.Contains("stays open", row.Reason, StringComparison.Ordinal);
        var (eventType, payload) = Assert.Single(Sent());
        Assert.Equal(NotificationEventTypes.DependencyUpdateAttention, eventType);
        Assert.Equal("MergeNotAuthorized", Outcome(payload));
        Assert.Contains("no candidate pipeline", payload.GetProperty("Detail").GetString(), StringComparison.Ordinal);

        _candidate.Refusal = null;
        await SweepAsync();

        Assert.Single(_mergeRequests.Opened);
        Assert.Single(_merging.Merges);
        Assert.Single(_candidate.Launches);
        Assert.Equal(DependencyUpdateStatus.Merged, Row().Status);
        Assert.Equal(["MergeNotAuthorized", "MergedCandidateLaunched"], Sent().Select(sent => Outcome(sent.Payload)));
    }

    // ---- problems: needs attention, not a failure ------------------------------------------------------------------------------

    [Fact]
    public async Task TheIntegrationBranchConflicts_NeedsAttentionOnce_KeepsTheBranch_AndIsTriedAgainAtEachPass()
    {
        _merging.IntegrationIncluded = false;
        _merging.TakeError = "Merge conflict: CONFLICT (content): Merge conflict in Shop.csproj";

        await CompleteAsync(QaRunId, PipelineStatus.Success);
        await SweepAsync();
        await SweepAsync();

        Assert.Equal(3, _merging.Takes.Count);
        Assert.Empty(_merging.Merges);
        Assert.Empty(_launcher.Launches);
        var row = Row();
        Assert.Equal(DependencyUpdateStatus.NeedsAttention, row.Status);
        Assert.Equal(Branch, row.Branch);
        Assert.Contains("CONFLICT (content)", row.Reason, StringComparison.Ordinal);
        Assert.Contains("Merge develop into", row.Reason, StringComparison.Ordinal);
        var (eventType, payload) = Assert.Single(Sent());
        Assert.Equal(NotificationEventTypes.DependencyUpdateAttention, eventType);
        Assert.Equal("IntegrationConflict", Outcome(payload));

        // Someone resolved it on develop: the next pass takes develop in and runs the CI again.
        _merging.TakeError = null;
        _merging.TakenCommit = "resolved1";
        await SweepAsync();

        Assert.Equal([(11, Branch, "resolved1", 5)], _launcher.Launches);
        Assert.Equal(DependencyUpdateStatus.BranchPushed, Row().Status);
    }

    [Fact]
    public async Task TheMergeFails_NeedsAttentionOnce_AndTheNextPassMergesIt()
    {
        _merging.MergeError = "Merge failed: Merge conflict: CONFLICT (content)";

        await CompleteAsync(QaRunId, PipelineStatus.Success);
        await SweepAsync();

        Assert.Empty(_candidate.Launches);
        Assert.Equal(DependencyUpdateStatus.NeedsAttention, Row().Status);
        Assert.Equal("MergeFailed", Outcome(Assert.Single(Sent()).Payload));

        _merging.MergeError = null;
        await SweepAsync();

        Assert.Single(_candidate.Launches);
        Assert.Equal(DependencyUpdateStatus.Merged, Row().Status);
    }

    [Fact]
    public async Task TheCandidateDoesNotStart_TheUpdateStaysMergedButNeedsAttention_AndOnlyTheLaunchIsTriedAgain()
    {
        _candidate.LaunchRefusal = "The owner 'olivia' of the pipeline is not Admin of every server it targets.";

        await CompleteAsync(QaRunId, PipelineStatus.Success);
        await SweepAsync();

        Assert.Single(_merging.Merges);
        var row = Row();
        Assert.Equal(DependencyUpdateStatus.NeedsAttention, row.Status);
        Assert.Null(row.ReadyHandledAt);
        Assert.Contains("is merged into develop, but the candidate did not start", row.Reason, StringComparison.Ordinal);
        Assert.Contains("not Admin of every server", row.Reason, StringComparison.Ordinal);
        Assert.Equal("CandidateNotStarted", Outcome(Assert.Single(Sent()).Payload));

        _candidate.LaunchRefusal = null;
        await SweepAsync();

        Assert.Single(_merging.Merges);
        Assert.Equal(3, _candidate.Launches.Count);
        Assert.All(_candidate.Launches, launch => Assert.Equal((FakeCandidate.PipelineId, "develop", "abc123"), (launch.PipelineId, launch.Branch, launch.Commit)));
        row = Row();
        Assert.Equal(DependencyUpdateStatus.Merged, row.Status);
        Assert.NotNull(row.ReadyHandledAt);
        Assert.Equal(["CandidateNotStarted", "MergedCandidateLaunched"], Sent().Select(sent => Outcome(sent.Payload)));
    }

    /// <summary>PIPE-28: a QA that ended Success with failing tests merges nothing.</summary>
    [Fact]
    public async Task PIPE28_QaSucceededWithFailedTests_MergesNothing_AndNeedsAttention()
    {
        await SetRunAsync(QaRunId, PipelineStatus.Success, refused: true);

        await CompleteAsync(QaRunId, PipelineStatus.Success, refused: true);
        await SweepAsync();

        Assert.Empty(_mergeRequests.Opened);
        Assert.Empty(_merging.Merges);
        Assert.Empty(_candidate.Launches);
        Assert.Equal(DependencyUpdateStatus.NeedsAttention, Row().Status);
    }

    [Theory]
    [InlineData(PipelineStatus.Failed)]
    [InlineData(PipelineStatus.Cancelled)]
    [InlineData(PipelineStatus.Partial)]
    [InlineData(PipelineStatus.Rejected)]
    public async Task QaNotGreen_NeedsAttentionOnce_NothingIsOpenedOrMerged_AndTheBranchIsKept(PipelineStatus status)
    {
        await SetRunAsync(QaRunId, status);

        await CompleteAsync(QaRunId, status);
        await SweepAsync();
        await SweepAsync();

        Assert.Empty(_mergeRequests.Opened);
        Assert.Empty(_merging.Merges);
        Assert.Empty(_candidate.Launches);
        var row = Row();
        Assert.Equal(DependencyUpdateStatus.NeedsAttention, row.Status);
        Assert.Equal(Branch, row.Branch);
        Assert.Null(row.ReadyHandledAt);
        Assert.Contains($"did not succeed: the QA run #{QaRunId} of {Branch} ended as {status}", row.Reason, StringComparison.Ordinal);
        var (eventType, payload) = Assert.Single(Sent());
        Assert.Equal(NotificationEventTypes.DependencyUpdateAttention, eventType);
        Assert.Equal("RunFailed", Outcome(payload));
    }

    [Fact]
    public async Task CiNotGreen_NeedsAttentionFromItsOwnCompletion_EvenWithoutAQaRun()
    {
        await ChangeAsync(update => update.QaPipelineRunId = null);
        await SetRunAsync(CiRunId, PipelineStatus.Failed);

        await CompleteAsync(CiRunId, PipelineStatus.Failed);
        await SweepAsync();

        var row = Row();
        Assert.Equal(DependencyUpdateStatus.NeedsAttention, row.Status);
        Assert.Contains($"did not succeed: the CI run #{CiRunId} of {Branch} ended as Failed", row.Reason, StringComparison.Ordinal);
        Assert.Equal("RunFailed", Outcome(Assert.Single(Sent()).Payload));
        Assert.Empty(_merging.Merges);
    }

    [Fact]
    public async Task ARedRun_IsTriedAgainByTheSweepOnceTheIntegrationBranchMoves()
    {
        await SetRunAsync(QaRunId, PipelineStatus.Failed);
        await CompleteAsync(QaRunId, PipelineStatus.Failed);
        await SweepAsync();
        Assert.Empty(_launcher.Launches);

        _merging.IntegrationIncluded = false;
        _merging.TakenCommit = "withfix1";
        await SweepAsync();

        Assert.Equal([(Branch, "develop")], _merging.Takes);
        Assert.Equal([(11, Branch, "withfix1", 5)], _launcher.Launches);
        var row = Row();
        Assert.Equal((DependencyUpdateStatus.BranchPushed, "withfix1", (int?)null), (row.Status, row.CommitSha, row.QaPipelineRunId));
        Assert.Single(Sent());
    }

    [Fact]
    public async Task RedAgainAfterEachMoveOfDevelop_IsToldOnce_AndTheCiRunsAgainOncePerNewHeadOfDevelop()
    {
        await SetRunAsync(QaRunId, PipelineStatus.Failed);
        await CompleteAsync(QaRunId, PipelineStatus.Failed);

        for (var move = 1; move <= 3; move++)
        {
            // develop moves: develop is taken into the branch and the CI runs again, then the new run is red too.
            _merging.IntegrationIncluded = false;
            _merging.TakenCommit = $"move{move}";
            await SweepAsync();
            _merging.IntegrationIncluded = true;
            _merging.BranchHead = $"move{move}";
            var ciRun = 5011 + move * 100;
            _db.PipelineRuns.Add(new PipelineRun { Id = ciRun, PipelineId = 11, Status = PipelineStatus.Failed });
            await _db.SaveChangesAsync(Ct);
            await ChangeAsync(update => update.CiPipelineRunId = ciRun);
            await CompleteAsync(ciRun, PipelineStatus.Failed);
            // develop did not move again: the next passes run nothing and tell nothing.
            await SweepAsync();
            await SweepAsync();

            var row = Row();
            Assert.Equal(DependencyUpdateStatus.NeedsAttention, row.Status);
            Assert.Contains($"the CI run #{ciRun} of {Branch} ended as Failed", row.Reason, StringComparison.Ordinal);
        }

        Assert.Equal(3, _launcher.Launches.Count);
        var (eventType, payload) = Assert.Single(Sent());
        Assert.Equal((NotificationEventTypes.DependencyUpdateAttention, "RunFailed"), (eventType, Outcome(payload)));
    }

    [Fact]
    public async Task ARedUpdateFromBeforeTheDecision_IsLeftAlone_NoLateNoticeAndNoCiRunAgain()
    {
        // Red for days, never marked by a completion event (the rows the platform held before the decision of 2026-12-09).
        await SetRunAsync(QaRunId, PipelineStatus.Failed);
        _time.Advance(TimeSpan.FromDays(10));
        _merging.IntegrationIncluded = false;

        await SweepAsync();
        await SweepAsync();

        Assert.Empty(Sent());
        Assert.Empty(_merging.Takes);
        Assert.Empty(_launcher.Launches);
        Assert.Equal(DependencyUpdateStatus.BranchPushed, Row().Status);
    }

    [Fact]
    public async Task ARedRunWhoseEventWasLost_IsStillToldByTheSweepWithinTheGrace()
    {
        await SetRunAsync(QaRunId, PipelineStatus.Failed);
        _time.Advance(TimeSpan.FromDays(2));

        await SweepAsync();

        Assert.Equal("RunFailed", Outcome(Assert.Single(Sent()).Payload));
    }

    [Fact]
    public async Task APullRequestIntoAnotherBranchThanTheIntegrationBranch_IsNotMerged_AndNeedsAttentionOnce()
    {
        _merging.Target = "main";

        await CompleteAsync(QaRunId, PipelineStatus.Success);
        await SweepAsync();

        Assert.Empty(_merging.Merges);
        Assert.Empty(_candidate.Launches);
        var row = Row();
        Assert.Equal(DependencyUpdateStatus.NeedsAttention, row.Status);
        Assert.Contains("targets main, not develop", row.Reason, StringComparison.Ordinal);
        Assert.Equal("MergeFailed", Outcome(Assert.Single(Sent()).Payload));
    }

    [Fact]
    public async Task ThePullRequestWasClosedByHand_NothingIsMergedAndTheUpdateStops()
    {
        _merging.PullRequests[77] = new DependencyUpdatePullRequest(77, 9, PullRequestStatus.Closed, null, "develop");
        await ChangeAsync(update => update.PullRequestId = 77);

        await CompleteAsync(QaRunId, PipelineStatus.Success);
        await SweepAsync();

        Assert.Empty(_merging.Merges);
        Assert.Empty(_candidate.Launches);
        var row = Row();
        Assert.NotNull(row.ReadyHandledAt);
        Assert.Contains("closed by hand", row.Reason, StringComparison.Ordinal);
        Assert.Empty(Sent());
    }

    [Fact]
    public async Task TheBranchIsGone_NeedsAttentionOnce_AndStops()
    {
        _merging.BranchHead = null;

        await CompleteAsync(QaRunId, PipelineStatus.Success);
        await SweepAsync();

        Assert.Empty(_mergeRequests.Opened);
        Assert.Empty(_merging.Merges);
        var row = Row();
        Assert.Equal(DependencyUpdateStatus.NeedsAttention, row.Status);
        Assert.NotNull(row.ReadyHandledAt);
        Assert.Equal("BranchGone", Outcome(Assert.Single(Sent()).Payload));
    }

    [Fact]
    public async Task ARunOfAnotherPipelineOrUpdate_IsIgnored()
    {
        await CompleteAsync(9999, PipelineStatus.Success);
        await CompleteAsync(9999, PipelineStatus.Failed);
        await CompleteAsync(CiRunId, PipelineStatus.Success);

        Assert.Empty(_mergeRequests.Opened);
        Assert.Empty(Sent());
    }

    [Fact]
    public async Task OpeningFails_TheSweepKeepsGoingAndTheUpdateIsRetriedWithoutAMail()
    {
        var second = Update(6);
        second.PackageName = "lodash";
        second.TargetVersion = "4.17.21";
        second.Branch = "aetheus/deps/lodash-4.17.21";
        second.CiPipelineRunId = 1200;
        second.QaPipelineRunId = 1500;
        _db.PipelineRuns.AddRange(
            new PipelineRun { Id = 1200, PipelineId = 11, Status = PipelineStatus.Success },
            new PipelineRun { Id = 1500, PipelineId = 14, Status = PipelineStatus.Success });
        _db.DependencyUpdates.Add(second);
        _mergeRequests.FailForBranch = Branch;
        await _db.SaveChangesAsync(Ct);

        await SweepAsync();

        // The update that cannot be opened is left for the next pass; the other one was merged.
        Assert.Equal(1, await _db.DependencyUpdates.CountAsync(update => update.ReadyHandledAt != null, Ct));
        Assert.Single(Sent());
        Assert.Null(Row(5).ReadyHandledAt);
        Assert.Equal(DependencyUpdateStatus.Merged, Row(6).Status);
    }

    private sealed class FakeMergeRequests : IDependencyUpdateMergeRequests
    {
        public bool IsMirror { get; set; }

        public string? FailForBranch { get; set; }

        public List<(int RepositoryId, string Branch, string Target, string Title, string Description)> Opened { get; } = [];

        public Task<CveRemediationRepositoryRow?> FindRepositoryAsync(int repositoryId, int projectId, CancellationToken ct) =>
            Task.FromResult<CveRemediationRepositoryRow?>(new CveRemediationRepositoryRow(
                new GitInternalRepo { Id = repositoryId, ProjectId = projectId, Slug = "shop", DefaultBranch = "main" }, IsMirror));

        public Task<int> OpenAsync(GitInternalRepo repository, string branch, string target, string title, string description, CancellationToken ct)
        {
            if (branch == FailForBranch) throw new InvalidOperationException("the git service is down");
            Opened.Add((repository.Id, branch, target, title, description));
            return Task.FromResult(77);
        }

        public Task<DependencyUpdateRetirement> RetireAsync(GitInternalRepo repository, string branch, int? pullRequestId, CancellationToken ct) =>
            throw new NotSupportedException("The ready step never retires a branch.");
    }

    /// <summary>The git side: the branches as configured, one pull request (#9, row 77) opened by the fake above, a merge that
    /// fast-forwards onto the branch head unless an error is set.</summary>
    private sealed class FakeMerging : IDependencyUpdateMerging
    {
        public string Integration { get; set; } = "develop";
        public string? BranchHead { get; set; } = "abc123";
        public bool IntegrationIncluded { get; set; } = true;
        public string? TakenCommit { get; set; } = "taken1";
        public string? TakeError { get; set; }
        public string? MergeError { get; set; }
        /// <summary>The branch the pull request merges into; null follows the integration branch (as the update opens it).</summary>
        public string? Target { get; set; }
        private string OpenedInto => Target ?? Integration;
        public Dictionary<int, DependencyUpdatePullRequest> PullRequests { get; } = [];
        public List<(string Branch, string Integration)> Takes { get; } = [];
        public List<(int RepositoryId, int Number, string Owner)> Merges { get; } = [];

        public Task<DependencyUpdateBranches> ReadBranchesAsync(GitInternalRepo repository, string branch, CancellationToken ct) =>
            Task.FromResult(new DependencyUpdateBranches(Integration, BranchHead, "dev1", IntegrationIncluded));

        public Task<DependencyUpdateGitStep> TakeIntegrationBranchAsync(
            GitInternalRepo repository, string branch, string integrationBranch, CancellationToken ct)
        {
            Takes.Add((branch, integrationBranch));
            return Task.FromResult(TakeError is null ? new DependencyUpdateGitStep(TakenCommit, null) : new DependencyUpdateGitStep(null, TakeError));
        }

        public Task<DependencyUpdatePullRequest?> GetPullRequestAsync(int pullRequestId, CancellationToken ct) =>
            Task.FromResult(PullRequests.TryGetValue(pullRequestId, out var found)
                ? found
                : pullRequestId == 77 ? new DependencyUpdatePullRequest(77, 9, PullRequestStatus.Open, null, OpenedInto) : null);

        public Task<DependencyUpdateGitStep> MergeAsync(GitInternalRepo repository, int pullRequestNumber, string owner, CancellationToken ct)
        {
            if (MergeError is { } error) return Task.FromResult(new DependencyUpdateGitStep(null, error));
            Merges.Add((repository.Id, pullRequestNumber, owner));
            PullRequests[77] = new DependencyUpdatePullRequest(77, pullRequestNumber, PullRequestStatus.Merged, BranchHead, OpenedInto);
            return Task.FromResult(new DependencyUpdateGitStep(BranchHead, null));
        }
    }

    private sealed class FakeCandidate : IDependencyUpdateCandidateRun
    {
        public const int PipelineId = 16;

        public string? Refusal { get; set; }
        public string? LaunchRefusal { get; set; }
        public int Checks { get; private set; }
        public List<(int PipelineId, string Branch, string Commit, int UpdateId)> Launches { get; } = [];

        public Task<DependencyUpdateCandidateReadiness> CheckAsync(int projectId, int repositoryId, string integrationBranch, CancellationToken ct)
        {
            Checks++;
            return Task.FromResult(Refusal is null
                ? new DependencyUpdateCandidateReadiness(PipelineId, "app-candidate", "olivia", null)
                : DependencyUpdateCandidateReadiness.Refused(Refusal));
        }

        public Task<DependencyUpdateLaunch> LaunchAsync(
            DependencyUpdateCandidateReadiness readiness, string branch, string commit, int updateId, CancellationToken ct)
        {
            Launches.Add((readiness.PipelineId!.Value, branch, commit, updateId));
            return Task.FromResult(LaunchRefusal is null ? new DependencyUpdateLaunch(2000, null) : new DependencyUpdateLaunch(null, LaunchRefusal));
        }
    }

    private sealed class Launcher : IDependencyUpdatePipelines
    {
        public List<(int PipelineId, string Branch, string Commit, int UpdateId)> Launches { get; } = [];

        public Task<DependencyUpdateLaunch> LaunchAsync(int pipelineId, string branch, string commit, int updateId, CancellationToken ct)
        {
            Launches.Add((pipelineId, branch, commit, updateId));
            return Task.FromResult(new DependencyUpdateLaunch(5000 + pipelineId, null));
        }
    }
}
