// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Organizations;
using Aetheus.Back.Components.Projects;
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Components.Shared;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Exceptions;
using Aetheus.Back.Services;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;

namespace Aetheus.Back.Tests;

public class ProjectServiceTests
{
    private readonly IProjectRepository _repo = Substitute.For<IProjectRepository>();
    private readonly IServerLifecycleService _serverService = Substitute.For<IServerLifecycleService>();
    private readonly Aetheus.Back.Components.Notifications.IUserNotificationService _userNotifications =
        Substitute.For<Aetheus.Back.Components.Notifications.IUserNotificationService>();
    private readonly Aetheus.Back.Components.AppMonitoring.IAppMonitoringService _appMonitoring =
        Substitute.For<Aetheus.Back.Components.AppMonitoring.IAppMonitoringService>();
    private readonly ProjectService _sut;

    public ProjectServiceTests()
    {
        // No git activity by default; the projects-list test overrides this with a specific date.
        _repo.GetLastGitUpdatesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, DateTime?>());
        _repo.GetInternalRepositoryIdsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, int>());
        _repo.GetProjectListInsightsAsync(
                Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, ProjectListInsight>());
        _repo.GetActiveRunStepLabelsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, string>());
        _sut = new ProjectService(_repo, Substitute.For<IAuditService>(), Substitute.For<IEntityChangeNotifier>(), _serverService, TimeProvider.System, Substitute.For<IMemoryCache>(), Substitute.For<Aetheus.Back.Components.PortRegistry.IPortRegistryService>(), _userNotifications, _appMonitoring, Substitute.For<IDbTransactionScope>());
    }

    [Fact]
    public async Task GetProjectsAsync_AProjectNeverDeployed_ShowsNoAudienceCounter()
    {
        // User decision 2026-12-17: a project with no deployed release (none, or only a candidate) is not in service.
        var projects = new List<Project>
        {
            new() { Id = 1, Name = "Deployed", Pipelines = [] },
            new() { Id = 2, Name = "CandidateOnly", Pipelines = [] },
            new() { Id = 3, Name = "NoRelease", Pipelines = [] }
        };
        _repo.GetProjectsPagedAsync(null, null, false, 1, 25, null, ct: TestContext.Current.CancellationToken)
            .Returns((projects, 3));
        _repo.GetProjectVersionsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, ProjectVersionInfo>
            {
                [1] = new("1.8.0", null, false),
                [2] = new("1.9.0", null, true)
            });
        var eventAt = new DateTime(2026, 12, 16, 8, 0, 0, DateTimeKind.Utc);
        ProjectListInsight Insight(int id) => new(
            id, null, null, null, null, null, null, null, null, null, ProjectProductionStatus.Online, 4,
            OnlineUserState: OnlineAudienceState.Measured, OnlineUserLastEventAt: eventAt);
        _repo.GetProjectListInsightsAsync(
                Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, ProjectListInsight> { [1] = Insight(1), [2] = Insight(2), [3] = Insight(3) });

        var result = await _sut.GetProjectsAsync(new ProjectPaginationRequest { Page = 1, PageSize = 25 }, ct: TestContext.Current.CancellationToken);

        Assert.Equal(OnlineAudienceState.Measured, result.Items[0].OnlineUserState);
        Assert.Equal(4, result.Items[0].OnlineUserCount);
        foreach (var neverDeployed in result.Items.Skip(1))
        {
            Assert.Equal(OnlineAudienceState.Unavailable, neverDeployed.OnlineUserState);
            Assert.Null(neverDeployed.OnlineUserCount);
            Assert.Null(neverDeployed.OnlineUserLastEventAt);
        }
        // The production status and the rest of the insight are untouched.
        Assert.All(result.Items, item => Assert.Equal(ProjectProductionStatus.Online, item.ProductionStatus));
    }

    [Fact]
    public async Task GetProjectsAsync_ReturnsPaginatedResult()
    {
        var projects = new List<Project>
        {
            new() { Id = 1, Name = "Proj1", Pipelines = [] },
            new() { Id = 2, Name = "Proj2", Pipelines = [] }
        };
        _repo.GetProjectsPagedAsync(null, null, false, 1, 25, null, ct: TestContext.Current.CancellationToken)
            .Returns((projects, 2));
        var gitDate = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        _repo.GetLastGitUpdatesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, DateTime?> { [1] = gitDate });
        _repo.GetInternalRepositoryIdsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, int> { [1] = 41 });
        var deployedAt = new DateTime(2026, 12, 10, 9, 30, 0, DateTimeKind.Utc);
        var candidateAt = new DateTime(2026, 12, 12, 7, 0, 0, DateTimeKind.Utc);
        _repo.GetProjectVersionsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, ProjectVersionInfo>
            {
                [1] = new("1.8.0", deployedAt, false),
                [2] = new("1.9.0", candidateAt, true)
            });
        _repo.GetProjectListInsightsAsync(
                Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, ProjectListInsight>
            {
                [1] = new(
                    1, 81, "0123456789abcdef", "Ship portfolio view", gitDate,
                    91, "Deploy", PipelineStatus.Success, gitDate.AddMinutes(1),
                    AnalysisGrade.B, ProjectProductionStatus.Online, 7, OnlineUserState: OnlineAudienceState.Measured, OnlineUserLastEventAt: gitDate.AddMinutes(2))
            });

        var result = await _sut.GetProjectsAsync(new ProjectPaginationRequest { Page = 1, PageSize = 25 }, ct: TestContext.Current.CancellationToken);

        Assert.Equal(2, result.TotalCount);
        Assert.Equal(2, result.Items.Count);
        Assert.Equal("Proj1", result.Items[0].Name);
        // The latest git activity is grafted onto the matching project; others stay null.
        Assert.Equal(gitDate, result.Items[0].LastGitUpdateAt);
        Assert.Equal(41, result.Items[0].InternalRepositoryId);
        Assert.Equal(81, result.Items[0].LastCommitId);
        Assert.Equal(91, result.Items[0].LastRunId);
        Assert.Equal(AnalysisGrade.B, result.Items[0].LatestGateGrade);
        Assert.Equal(ProjectProductionStatus.Online, result.Items[0].ProductionStatus);
        Assert.Equal(7, result.Items[0].OnlineUserCount);
        Assert.Equal(OnlineAudienceState.Measured, result.Items[0].OnlineUserState);
        Assert.Equal(gitDate.AddMinutes(2), result.Items[0].OnlineUserLastEventAt);
        Assert.Equal(OnlineAudienceState.Unavailable, result.Items[1].OnlineUserState);
        Assert.Null(result.Items[1].LastGitUpdateAt);
        // The deployed version is grafted onto the project that has one; the other shows none, never a made-up value.
        Assert.Equal("1.8.0", result.Items[0].DeployedVersion);
        Assert.Equal(deployedAt, result.Items[0].DeployedVersionAt);
        Assert.Null(result.Items[0].CandidateVersion);
        // A project never deployed carries its candidate, never as a deployed version.
        Assert.Null(result.Items[1].DeployedVersion);
        Assert.Null(result.Items[1].DeployedVersionAt);
        Assert.Equal("1.9.0", result.Items[1].CandidateVersion);
        Assert.Equal(candidateAt, result.Items[1].CandidateVersionAt);
    }

    [Theory]
    [InlineData("1.7.0", true, null, "1.7.0")]
    [InlineData("1.8.0", false, "1.8.0", null)]
    public async Task GetProjectDetailAsync_TellsADeployedVersionApartFromAPublishedReleaseNeverDeployed(
        string version, bool candidate, string? deployed, string? published)
    {
        // A desktop application publishes its release and no deployment takes it: the overview shows that release.
        _repo.GetProjectDetailAsync(45, TestContext.Current.CancellationToken)
            .Returns(new Project { Id = 45, Name = "Orpheus", Pipelines = [] });
        _repo.GetProjectVersionsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, ProjectVersionInfo> { [45] = new(version, null, candidate) });

        var result = await _sut.GetProjectDetailAsync(45, ct: TestContext.Current.CancellationToken);

        Assert.Equal(deployed, result!.DeployedVersion);
        Assert.Equal(published, result.CandidateVersion);
        Assert.Null(result.NuGetPackage);
    }

    [Fact]
    public async Task GetProjectDetailAsync_ALibrary_CarriesWhatWasReadOnNuGet()
    {
        var checkedAt = new DateTime(2026, 12, 28, 9, 0, 0, DateTimeKind.Utc);
        _repo.GetProjectDetailAsync(30, TestContext.Current.CancellationToken).Returns(new Project
        {
            Id = 30,
            Name = "LE",
            Pipelines = [],
            NuGetPackageId = "LyraEuropa.Blazor",
            NuGetVersion = "1.2.0",
            NuGetVersionCheckedAt = checkedAt,
            NuGetVersionState = NuGetVersionState.Published
        });

        var result = await _sut.GetProjectDetailAsync(30, ct: TestContext.Current.CancellationToken);

        Assert.Equal(
            new ProjectNuGetPackageDto { PackageId = "LyraEuropa.Blazor", Version = "1.2.0", CheckedAt = checkedAt, State = NuGetVersionState.Published },
            result!.NuGetPackage);
    }

    [Fact]
    public async Task UpdateProjectAsync_ARename_CarriesTheSupervisedApplicationsAlong()
    {
        var project = new Project { Id = 30, Name = "OE", Pipelines = [] };
        _repo.FindProjectWithPipelinesAsync(30, TestContext.Current.CancellationToken).Returns(project);

        await _sut.UpdateProjectAsync(30, new UpdateProjectRequest { Name = "LE" }, TestContext.Current.CancellationToken);

        await _appMonitoring.Received(1).FollowProjectRenameAsync(30, "OE", "LE", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetProjectDetailAsync_Found_ReturnsDetailWithPipelines()
    {
        var project = new Project
        {
            Id = 1,
            Name = "My Project",
            Description = "Desc",
            RepositoryUrl = "https://github.com/test",
            DefaultBranch = "main",
            Status = ProjectStatus.Active,
            Tags = "[\"web\",\"api\"]",
            Pipelines =
            [
                new Pipeline
                {
                    Id = 10,
                    Name = "CI",
                    YamlDefinition = "yaml",
                    TriggerType = PipelineTriggerType.Manual,
                    Runs = [new PipelineRun { Id = 100, Status = PipelineStatus.Success, StartedAt = DateTime.UtcNow }]
                }
            ]
        };
        _repo.GetProjectDetailAsync(1, TestContext.Current.CancellationToken).Returns(project);
        _repo.GetLatestGateGradeAsync(1, Arg.Any<CancellationToken>())
            .Returns(new AnalysisGradeSummaryDto { OverallGrade = AnalysisGrade.C, PipelineRunId = 2478 });
        _repo.GetProjectVersionsAsync(Arg.Is<IReadOnlyCollection<int>>(ids => ids.SequenceEqual(new[] { 1 })), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, ProjectVersionInfo> { [1] = new("1.8.0", null, false) });

        var result = await _sut.GetProjectDetailAsync(1, ct: TestContext.Current.CancellationToken);

        // The detail reads the grade alone, not the list's whole insight.
        await _repo.DidNotReceiveWithAnyArgs().GetProjectListInsightsAsync(default!, default, TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal("My Project", result.Name);
        Assert.Single(result.Pipelines);
        Assert.Equal(PipelineStatus.Success, result.Pipelines[0].LastRunStatus);
        Assert.Equal(2, result.Tags.Count);
        Assert.Equal(AnalysisGrade.C, result.LatestGateGrade);
        Assert.Equal(2478, result.LatestGateGradeRunId);
        Assert.Equal("1.8.0", result.DeployedVersion);
    }

    [Fact]
    public async Task GetProjectDetailAsync_NamesTheInternalRepository_TheProjectSourceWithoutARepositoryUrl()
    {
        // R-25 (prod, Astranya 32): the wizard linked an internal repository, the overview read RepositoryUrl (null by
        // design for an internal source) and said "Aucun dépôt lié".
        _repo.GetProjectDetailAsync(32, TestContext.Current.CancellationToken)
            .Returns(new Project { Id = 32, Name = "Astranya", RepositoryUrl = null, Pipelines = [] });
        _repo.GetInternalRepositoryIdsAsync(
                Arg.Is<IReadOnlyCollection<int>>(ids => ids.Contains(32)), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, int> { [32] = 32 });

        var result = await _sut.GetProjectDetailAsync(32, ct: TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Null(result.RepositoryUrl);
        Assert.Equal(32, result.InternalRepositoryId);
    }

    [Fact]
    public async Task GetProjectDetailAsync_CarriesTheBuildGradeAndTheDeployedGrade_EachWithItsRunPipelineAndItsReasons()
    {
        _repo.GetProjectDetailAsync(1, TestContext.Current.CancellationToken).Returns(new Project { Id = 1, Name = "Project", Pipelines = [] });
        var buildReason = new AnalysisGradeReasonDto { Kind = AnalysisGradeReasonKind.LimitingDomain, Subject = "Security", Grade = AnalysisGrade.F };
        var deployedReason = new AnalysisGradeReasonDto { Kind = AnalysisGradeReasonKind.FlakyTests, Subject = "currentIntegration", Detail = "A.T1", Count = 1 };
        _repo.GetLatestGateGradeAsync(1, Arg.Any<CancellationToken>())
            .Returns(new AnalysisGradeSummaryDto
            {
                OverallGrade = AnalysisGrade.F,
                PipelineRunId = 3391,
                Reasons = [buildReason],
                Qualification = new AnalysisQualificationDto
                {
                    State = AnalysisQualificationState.DeployedSealed,
                    Grade = AnalysisGrade.B,
                    PipelineRunId = 3377,
                    Reasons = [deployedReason]
                }
            });
        _repo.GetRunPipelineAsync(3391, Arg.Any<CancellationToken>()).Returns(new RunPipelineRef(12, "Nightly"));
        _repo.GetRunPipelineAsync(3377, Arg.Any<CancellationToken>()).Returns(new RunPipelineRef(7, "Candidate"));

        var result = await _sut.GetProjectDetailAsync(1, ct: TestContext.Current.CancellationToken);

        Assert.Equal(AnalysisGrade.F, result!.LatestGateGrade);
        Assert.Equal(12, result.LatestGateGradePipelineId);
        Assert.Equal("Nightly", result.LatestGateGradePipelineName);
        Assert.Equal([buildReason], result.LatestGateGradeReasons);
        Assert.Equal(AnalysisGrade.B, result.DeployedGradeQualification!.Grade);
        Assert.Equal(7, result.DeployedGradePipelineId);
        Assert.Equal("Candidate", result.DeployedGradePipelineName);
        Assert.Equal([deployedReason], result.DeployedGradeQualification.Reasons);
    }

    [Fact]
    public async Task GetProjectDetailAsync_ReadsNoPipeline_WhenNoRunGivesAGrade_AndNoReleaseIsDeployed()
    {
        _repo.GetProjectDetailAsync(1, TestContext.Current.CancellationToken).Returns(new Project { Id = 1, Name = "Project", Pipelines = [] });
        _repo.GetLatestGateGradeAsync(1, Arg.Any<CancellationToken>()).Returns((AnalysisGradeSummaryDto?)null);

        var result = await _sut.GetProjectDetailAsync(1, ct: TestContext.Current.CancellationToken);

        Assert.Null(result!.LatestGateGrade);
        Assert.Null(result.LatestGateGradePipelineName);
        Assert.Null(result.DeployedGradeQualification);
        Assert.Empty(result.LatestGateGradeReasons);
        await _repo.DidNotReceive().GetRunPipelineAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetProjectDetailAsync_CarriesTheProductionAddressTheRepositoryReads()
    {
        _repo.GetProjectDetailAsync(1, TestContext.Current.CancellationToken)
            .Returns(new Project { Id = 1, Name = "Project", Pipelines = [] });
        _repo.GetProductionAddressAsync(1, Arg.Any<CancellationToken>())
            .Returns(new PipelineRunDeployedAddressDto { AppUrl = "https://app.example.test", ApiUrl = "https://api.example.test" });

        var result = await _sut.GetProjectDetailAsync(1, ct: TestContext.Current.CancellationToken);

        Assert.Equal("https://app.example.test", result!.ProductionAddress!.AppUrl);
        Assert.Equal("https://api.example.test", result.ProductionAddress.ApiUrl);
    }

    [Fact]
    public async Task GetProjectDetailAsync_WithoutAProductionDeployment_HasNoProductionAddress()
    {
        _repo.GetProjectDetailAsync(1, TestContext.Current.CancellationToken)
            .Returns(new Project { Id = 1, Name = "Project", Pipelines = [] });
        _repo.GetProductionAddressAsync(1, Arg.Any<CancellationToken>()).Returns((PipelineRunDeployedAddressDto?)null);

        var result = await _sut.GetProjectDetailAsync(1, ct: TestContext.Current.CancellationToken);

        Assert.Null(result!.ProductionAddress);
    }

    [Fact]
    public async Task GetProjectDetailAsync_NotFound_ReturnsNull()
    {
        _repo.GetProjectDetailAsync(99, TestContext.Current.CancellationToken).Returns((Project?)null);

        var result = await _sut.GetProjectDetailAsync(99, ct: TestContext.Current.CancellationToken);

        Assert.Null(result);
    }

    [Fact]
    public async Task GetProjectDetailAsync_UsesActiveStepProjection()
    {
        var run = new PipelineRun
        {
            Id = 100,
            Status = PipelineStatus.Running,
            StartedAt = DateTime.UtcNow
        };
        var project = new Project
        {
            Id = 1,
            Name = "Project",
            Pipelines = [new Pipeline { Id = 10, Name = "CI", Runs = [run] }]
        };
        _repo.GetProjectDetailAsync(1, TestContext.Current.CancellationToken).Returns(project);
        _repo.GetActiveRunStepLabelsAsync(1, TestContext.Current.CancellationToken)
            .Returns(new Dictionary<int, string> { [100] = "Build · Tests" });

        var result = await _sut.GetProjectDetailAsync(1, ct: TestContext.Current.CancellationToken);

        Assert.Equal("Build · Tests", Assert.Single(Assert.Single(result!.Pipelines).RecentRuns).CurrentStep);
    }

    [Fact]
    public async Task CreateProjectAsync_AddsProjectAndReturnsDto()
    {
        _repo.AddProjectAsync(Arg.Any<Project>(), TestContext.Current.CancellationToken)
            .Returns(Task.CompletedTask)
            .AndDoes(ci => ci.Arg<Project>().Id = 5);

        var result = await _sut.CreateProjectAsync(new CreateProjectRequest
        {
            Name = "New Proj",
            Description = "new",
            RepositoryUrl = "https://repo",
            DefaultBranch = "main",
            Tags = ["tag1"],
            OrganizationId = 1
        }, creatorUserId: null, ct: TestContext.Current.CancellationToken);

        Assert.Equal(5, result.Id);
        Assert.Equal("New Proj", result.Name);
        await _repo.Received(1).AddProjectAsync(Arg.Any<Project>(), TestContext.Current.CancellationToken);
        // No user row behind the caller: nobody is subscribed.
        await _userNotifications.DidNotReceive().SubscribeAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task R2034_CreateProjectAsync_SubscribesTheCreatorToTheNewProject()
    {
        _repo.AddProjectAsync(Arg.Any<Project>(), TestContext.Current.CancellationToken)
            .Returns(Task.CompletedTask)
            .AndDoes(ci => ci.Arg<Project>().Id = 9);

        await _sut.CreateProjectAsync(new CreateProjectRequest { Name = "Followed", OrganizationId = 1 }, 42, TestContext.Current.CancellationToken);

        await _userNotifications.Received(1).SubscribeAsync(42, 9, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task UpdateProjectAsync_Found_UpdatesAndReturnsDto()
    {
        var project = new Project { Id = 1, Name = "Old", Pipelines = [] };
        _repo.FindProjectWithPipelinesAsync(1, TestContext.Current.CancellationToken).Returns(project);

        var result = await _sut.UpdateProjectAsync(1, new UpdateProjectRequest
        {
            Name = "Updated",
            Description = "Desc",
            Status = ProjectStatus.Archived,
            Tags = ["updated"]
        }, ct: TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal("Updated", result.Name);
        Assert.Equal(ProjectStatus.Archived, result.Status);
        await _repo.Received(1).SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task UpdateProjectAsync_NotFound_ReturnsNull()
    {
        _repo.FindProjectWithPipelinesAsync(99, TestContext.Current.CancellationToken).Returns((Project?)null);

        var result = await _sut.UpdateProjectAsync(99, new UpdateProjectRequest { Name = "X" }, ct: TestContext.Current.CancellationToken);

        Assert.Null(result);
    }

    /// <summary>R-31: the wizard's branch ("main") becomes the project's DefaultBranch (what the overview card reads),
    /// trimmed, nothing else changed, and the change is saved, audited and broadcast.</summary>
    [Fact]
    public async Task SetDefaultBranchAsync_Found_WritesOnlyTheTrimmedBranch()
    {
        var project = new Project { Id = 1, Name = "Wordmorrow", DefaultBranch = "develop", Description = "keep", Pipelines = [] };
        _repo.FindProjectWithPipelinesAsync(1, TestContext.Current.CancellationToken).Returns(project);

        var result = await _sut.SetDefaultBranchAsync(1, " main ", TestContext.Current.CancellationToken);

        Assert.Equal("main", project.DefaultBranch);
        Assert.Equal("main", result!.DefaultBranch);
        Assert.Equal("Wordmorrow", project.Name);
        Assert.Equal("keep", project.Description);
        await _repo.Received(1).SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task SetDefaultBranchAsync_NotFound_ReturnsNullAndSavesNothing()
    {
        _repo.FindProjectWithPipelinesAsync(99, TestContext.Current.CancellationToken).Returns((Project?)null);

        Assert.Null(await _sut.SetDefaultBranchAsync(99, "main", TestContext.Current.CancellationToken));
        await _repo.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task SetDefaultBranchAsync_BlankBranch_IsRefusedBeforeAnyRead(string branch)
    {
        await Assert.ThrowsAsync<BadRequestException>(
            () => _sut.SetDefaultBranchAsync(1, branch, TestContext.Current.CancellationToken));
        await _repo.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SetDefaultBranchAsync_ProjectWaitingForItsServerCleanup_IsRefused()
    {
        var project = new Project { Id = 1, Name = "Deleted", DeletionRequestedAt = DateTime.UtcNow, Pipelines = [] };
        _repo.FindProjectWithPipelinesAsync(1, TestContext.Current.CancellationToken).Returns(project);

        await Assert.ThrowsAsync<ConflictException>(
            () => _sut.SetDefaultBranchAsync(1, "main", TestContext.Current.CancellationToken));
        Assert.Null(project.DefaultBranch);
    }

    /// <summary>R-13: the expand/contract model of a project (its migration gate) is written alone, saved, and read back by the detail.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SetMigrationGateEnabledAsync_Found_WritesOnlyTheSetting(bool enabled)
    {
        var project = new Project { Id = 1, Name = "Atlas", Description = "keep", MigrationGateEnabled = !enabled, Pipelines = [] };
        _repo.FindProjectWithPipelinesAsync(1, TestContext.Current.CancellationToken).Returns(project);

        Assert.True(await _sut.SetMigrationGateEnabledAsync(1, enabled, TestContext.Current.CancellationToken));

        Assert.Equal(enabled, project.MigrationGateEnabled);
        Assert.Equal("keep", project.Description);
        await _repo.Received(1).SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task SetMigrationGateEnabledAsync_NotFound_ReturnsFalseAndSavesNothing()
    {
        _repo.FindProjectWithPipelinesAsync(99, TestContext.Current.CancellationToken).Returns((Project?)null);

        Assert.False(await _sut.SetMigrationGateEnabledAsync(99, true, TestContext.Current.CancellationToken));
        await _repo.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SetMigrationGateEnabledAsync_ProjectWaitingForItsServerCleanup_IsRefused()
    {
        var project = new Project { Id = 1, Name = "Deleted", DeletionRequestedAt = DateTime.UtcNow, Pipelines = [] };
        _repo.FindProjectWithPipelinesAsync(1, TestContext.Current.CancellationToken).Returns(project);

        await Assert.ThrowsAsync<ConflictException>(
            () => _sut.SetMigrationGateEnabledAsync(1, true, TestContext.Current.CancellationToken));
        Assert.False(project.MigrationGateEnabled);
    }

    [Fact]
    public async Task GetProjectDetailAsync_ReportsTheMigrationGateSetting()
    {
        var project = new Project { Id = 1, Name = "Atlas", MigrationGateEnabled = true, Pipelines = [] };
        _repo.GetProjectDetailAsync(1, TestContext.Current.CancellationToken).Returns(project);

        var result = await _sut.GetProjectDetailAsync(1, ct: TestContext.Current.CancellationToken);

        Assert.True(result!.MigrationGateEnabled);
    }

    [Fact]
    public async Task GetProjectDetailAsync_WithNoPipelineRuns_ReturnsNullLastRun()
    {
        var project = new Project
        {
            Id = 1,
            Name = "No Runs",
            Pipelines = [new Pipeline { Id = 10, Name = "CI", Runs = [] }]
        };
        _repo.GetProjectDetailAsync(1, TestContext.Current.CancellationToken).Returns(project);

        var result = await _sut.GetProjectDetailAsync(1, ct: TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Null(result.Pipelines[0].LastRunStatus);
    }

    // --- GetProjectsWithRepoUrlAsync ---

    [Fact]
    public async Task GetProjectsWithRepoUrlAsync_ReturnsMappedList()
    {
        _repo.GetAllProjectsWithRepoUrlAsync(Arg.Any<CancellationToken>())
            .Returns([new Project { Id = 1, Name = "P1", RepositoryUrl = "https://github.com/test", Pipelines = [] }]);

        var result = await _sut.GetProjectsWithRepoUrlAsync(ct: TestContext.Current.CancellationToken);

        Assert.Single(result);
        Assert.Equal("https://github.com/test", result[0].RepositoryUrl);
    }

    // --- GetProjectServersAsync ---

    [Fact]
    public async Task GetProjectServersAsync_ReturnsMappedList()
    {
        _repo.GetProjectServersAsync(1, Arg.Any<CancellationToken>())
            .Returns([
                new ProjectServerRow
                {
                    Id = 1, ProjectId = 1, Type = ProjectServerType.AgentServer, ServerId = 5,
                    DisplayName = "web-01", Host = "web-01.local",
                    ServerName = "web-01", ServerHostname = "web-01.local", ServerStatus = ServerStatus.Online
                },
                new ProjectServerRow
                {
                    Id = 0, ProjectId = 1, Type = ProjectServerType.AgentServer, ServerId = 6,
                    DisplayName = "web-02", Host = "web-02.local", ViaEnvironmentId = 3, ViaEnvironmentName = "prod"
                }
            ]);

        var result = await _sut.GetProjectServersAsync(1, ct: TestContext.Current.CancellationToken);

        Assert.Equal(2, result.Count);
        Assert.Equal("web-01", result[0].DisplayName);
        Assert.Equal(ServerStatus.Online, result[0].ServerStatus);
        Assert.Null(result[0].ViaEnvironmentName);
        Assert.Equal(0, result[1].Id);
        Assert.Equal(3, result[1].ViaEnvironmentId);
        Assert.Equal("prod", result[1].ViaEnvironmentName);
    }

    // --- GetProjectTasksAsync ---

    [Fact]
    public async Task GetProjectTasksAsync_ReturnsPaginatedResult()
    {
        var tasks = new List<ServerTask>
        {
            new() { Id = 1, ServerId = 1, Name = "build", Command = "dotnet build", Server = new Server { Name = "build-01" } }
        };
        _repo.GetTasksPagedAsync(
                1, null, null, false, 1, 10, Arg.Any<CancellationToken>())
            .Returns((tasks, 1));

        var result = await _sut.GetProjectTasksAsync(1, new PaginationRequest { Page = 1, PageSize = 10 }, ct: TestContext.Current.CancellationToken);

        Assert.Equal(1, result.TotalCount);
        Assert.Equal("build", result.Items[0].Name);
        Assert.Equal("build-01", result.Items[0].ServerName);
    }

    // --- GetProjectLogsAsync ---

    [Fact]
    public async Task GetProjectLogsAsync_ReturnsPaginatedResult()
    {
        var logs = new List<TaskLog>
        {
            new() { Id = 1, TaskId = 1, Level = TaskLogLevel.Info, Message = "Done" }
        };
        _repo.GetLogsPagedAsync(
                1, null, null, false, 1, 10, Arg.Any<CancellationToken>())
            .Returns((logs, 1));

        var result = await _sut.GetProjectLogsAsync(1, new PaginationRequest { Page = 1, PageSize = 10 }, ct: TestContext.Current.CancellationToken);

        Assert.Single(result.Items);
        Assert.Equal("Done", result.Items[0].Message);
    }

    // --- GetProjectActivityAsync ---

    [Fact]
    public async Task GetProjectActivityAsync_CombinesTasksAndRuns()
    {
        _repo.GetRecentTasksAsync(1, 20, Arg.Any<CancellationToken>())
            .Returns([new ServerTask { Id = 1, Name = "deploy", Server = new Server { Name = "web-01" }, CreatedAt = DateTime.UtcNow }]);
        _repo.GetRecentPipelineRunsAsync(1, 20, Arg.Any<CancellationToken>())
            .Returns([new PipelineRun { Id = 1, Pipeline = new Pipeline { Name = "CI" }, Status = PipelineStatus.Success, StartedAt = DateTime.UtcNow }]);

        var result = await _sut.GetProjectActivityAsync(1, ct: TestContext.Current.CancellationToken);

        Assert.Equal(2, result.Count);
        Assert.Contains(result, a => a.Type == "task");
        Assert.Contains(result, a => a.Type == "pipeline");
    }
}
