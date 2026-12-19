// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Artifacts;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;

namespace Aetheus.Front.Tests.Pages.Artifacts;

/// <summary>
/// O-20: the page of an artifact follows its releases while it is open. A release of the artifact that changes status
/// (pushed as ReleaseStatusChanged to the project's release group) shows its new status without a read; a release
/// created in the project reads the artifact again (it may be the one taken). The page leaves the group when it closes.
/// </summary>
public sealed class ArtifactDetailLiveTests : BunitContext
{
    private readonly BunitTestHelper.TestHandler _handler;

    public ArtifactDetailLiveTests()
    {
        _handler = BunitTestHelper.RegisterServices(this);
        this.UseInMemoryHubs();
        _handler.SetJsonResponse("api/artifacts/5", Artifact(ReleaseStatus.Building));
    }

    private InMemoryHubServer Releases => this.Hub("releases");

    private static PipelineArtifactDto Artifact(ReleaseStatus status, params ReleaseLinkDto[] more) => new()
    {
        Id = 5,
        Name = "build-output",
        ProjectId = 1,
        ProjectName = "Demo",
        FilePath = "/srv/aetheus/artifacts/build-output.zip",
        CreatedAt = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc),
        Releases = [new ReleaseLinkDto { Id = 70, Version = "1.4.0", Status = status }, .. more]
    };

    private int ArtifactReads() =>
        _handler.RequestsSnapshot().Count(r => r.Method == "GET" && r.Url.EndsWith("api/artifacts/5", StringComparison.Ordinal));

    private async Task<IRenderedComponent<ArtifactDetail>> OpenAsync()
    {
        var cut = Render<ArtifactDetail>(p => p.Add(c => c.ArtifactId, 5));
        cut.WaitForState(() => cut.Markup.Contains("build-output"));
        await Releases.WhenInvokedAsync("JoinProjectGroup");
        Assert.Equal([1], Releases.IntArguments("JoinProjectGroup"));
        return cut;
    }

    [Fact]
    public async Task AReleaseOfTheArtifact_ShowsItsNewStatus_WithoutAReload()
    {
        var cut = await OpenAsync();
        Assert.Contains("Building", cut.Markup);
        var reads = ArtifactReads();

        await Releases.PushAsync("ReleaseStatusChanged", new ReleaseDto { Id = 70, ProjectId = 1, Version = "1.4.0", Status = ReleaseStatus.Deployed });

        cut.WaitForAssertion(() => Assert.Contains("Deployed", cut.Markup));
        Assert.DoesNotContain("Building", cut.Markup);
        Assert.Equal(reads, ArtifactReads());
    }

    [Fact]
    public async Task AnotherRelease_LeavesTheArtifactAsItIs()
    {
        var cut = await OpenAsync();

        await Releases.PushAsync("ReleaseStatusChanged", new ReleaseDto { Id = 71, ProjectId = 1, Version = "1.5.0", Status = ReleaseStatus.Deployed });

        Assert.Contains("Building", cut.Markup);
        Assert.DoesNotContain("Deployed", cut.Markup);
    }

    [Fact]
    public async Task AReleaseCreatedInTheProject_ReadsTheArtifactAgain_AndShowsIt()
    {
        var cut = await OpenAsync();
        var reads = ArtifactReads();
        _handler.SetJsonResponse("api/artifacts/5", Artifact(ReleaseStatus.Building,
            new ReleaseLinkDto { Id = 72, Version = "1.6.0", Status = ReleaseStatus.Building }));

        await Releases.PushAsync("ReleaseCreated", new ReleaseDto { Id = 72, ProjectId = 1, Version = "1.6.0" });

        await _handler.WhenGetAsync("api/artifacts/5", reads + 1);
        cut.WaitForAssertion(() => Assert.Contains("1.6.0", cut.Markup));
    }

    [Fact]
    public async Task ClosingThePage_LeavesTheProjectsReleaseGroup()
    {
        await OpenAsync();

        await DisposeComponentsAsync();

        await Releases.WhenInvokedAsync("LeaveProjectGroup");
        Assert.Equal([1], Releases.IntArguments("LeaveProjectGroup"));
    }
}
