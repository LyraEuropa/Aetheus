// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Releases;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Pages.Releases;

/// <summary>
/// E2E OtherSecondaryMobilePages (pre-push of develop 40c9bd2bd + af543bd15): the page was left while its
/// realtime connection was still starting. DisposeAsync took the connection and cleared the field; the start
/// then resumed and joined the project group through the cleared field, and the ArgumentNullException of
/// <c>InvokeAsync(null, ...)</c> reached the error boundary of the next page (/dashboards).
/// </summary>
public class ReleaseDetailHubRaceTests : BunitContext
{
    private readonly BunitTestHelper.TestHandler _handler;

    public ReleaseDetailHubRaceTests()
    {
        _handler = BunitTestHelper.RegisterServices(this);
        _handler.SetPaginatedJsonResponse("api/git/repos", Array.Empty<GitLightRepoDto>());
        Services.AddSingleton(sp => new GatedHubConnectionFactory(sp.GetRequiredService<AuthStateProvider>()));
        Services.AddSingleton<HubConnectionFactory>(sp => sp.GetRequiredService<GatedHubConnectionFactory>());
    }

    private GatedHubConnectionFactory Hubs => Services.GetRequiredService<GatedHubConnectionFactory>();

    private static ReleaseDto Sample(int id, int projectId) => new()
    {
        Id = id,
        ProjectId = projectId,
        ProjectName = "Demo",
        Version = $"v1.0.{id}",
        BranchName = "main",
        DetectedAt = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc),
        CommitHash = "abcdef1234567890",
        Changelog = "- feat: add dashboard"
    };

    private async Task AssertNoUnhandledExceptionAsync()
    {
        var unhandled = Renderer.UnhandledException;
        var first = await Task.WhenAny(unhandled, Task.Delay(TimeSpan.FromSeconds(2), Xunit.TestContext.Current.CancellationToken));
        Assert.False(ReferenceEquals(unhandled, first), first == unhandled ? (await unhandled).ToString() : null);
    }

    [Fact]
    public async Task LeavingThePage_WhileTheHubStarts_RaisesNoUnhandledException_AndDisposesTheConnection()
    {
        _handler.SetJsonResponse("api/releases/7", Sample(7, projectId: 1));
        Render<ReleaseDetail>(p => p.Add(c => c.ReleaseId, 7));
        await Hubs.WhenStartingAsync(0);
        var connection = Hubs.Created[0];

        await DisposeComponentsAsync();
        connection.ReleaseStart();

        await AssertNoUnhandledExceptionAsync();
        Assert.True(connection.Disposed);
        // The start resumed on a connection the page had already given up: it joins nothing.
        Assert.DoesNotContain(connection.Invoked, invocation => invocation.Method == "JoinProjectGroup");
        Assert.Single(Hubs.Created);
    }

    [Fact]
    public async Task ChangingTheRelease_WhileTheHubStarts_RaisesNoUnhandledException_AndJoinsOnlyTheNewProject()
    {
        _handler.SetJsonResponse("api/releases/7", Sample(7, projectId: 1));
        var secondRelease = new TaskCompletionSource<ReleaseDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.SetAsyncJsonResponse(HttpMethod.Get, "api/releases/8", _ => secondRelease.Task);
        var cut = Render<ReleaseDetail>(p => p.Add(c => c.ReleaseId, 7));
        await Hubs.WhenStartingAsync(0);
        var first = Hubs.Created[0];

        // The second release is still loading: the parameter change has stopped the first connection.
        cut.Render(p => p.Add(c => c.ReleaseId, 8));
        cut.WaitForAssertion(() => Assert.True(first.Disposed));
        first.ReleaseStart();
        await AssertNoUnhandledExceptionAsync();

        secondRelease.SetResult(Sample(8, projectId: 2));
        await Hubs.WhenStartingAsync(1);
        var second = Hubs.Created[1];
        second.ReleaseStart();
        cut.WaitForAssertion(() => Assert.Contains(second.Invoked, invocation =>
            invocation.Method == "JoinProjectGroup" && Equals(invocation.Args[0], 2)));

        Assert.DoesNotContain(first.Invoked, invocation => invocation.Method == "JoinProjectGroup");
        Assert.False(second.Disposed);
        Assert.Equal(2, Hubs.Created.Count);
        await AssertNoUnhandledExceptionAsync();
    }

    [Fact]
    public async Task FastChanges_7_8_9_TheStaleStartOf7_NeverStopsTheConnectionOf9()
    {
        _handler.SetJsonResponse("api/releases/7", Sample(7, projectId: 1));
        var eighthRelease = new TaskCompletionSource<ReleaseDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.SetAsyncJsonResponse(HttpMethod.Get, "api/releases/8", _ => eighthRelease.Task);
        _handler.SetJsonResponse("api/releases/9", Sample(9, projectId: 3));
        var cut = Render<ReleaseDetail>(p => p.Add(c => c.ReleaseId, 7));
        await Hubs.WhenStartingAsync(0);
        var ofSeven = Hubs.Created[0];

        // 8 is still loading when 9 is asked: 9 loads at once and starts its own connection while the start
        // of 7 is still pending.
        cut.Render(p => p.Add(c => c.ReleaseId, 8));
        cut.WaitForAssertion(() => Assert.True(ofSeven.Disposed));
        cut.Render(p => p.Add(c => c.ReleaseId, 9));
        await Hubs.WhenStartingAsync(1);
        var ofNine = Hubs.Created[1];

        // The start of 7 resumes in a generation that is no longer current. Before the fix its
        // "if (!IsCurrent()) await StopHubAsync()" stopped whatever the field held: the connection of 9.
        ofSeven.ReleaseStart();
        await AssertNoUnhandledExceptionAsync();
        Assert.False(ofNine.Disposed);

        ofNine.ReleaseStart();
        cut.WaitForAssertion(() => Assert.Contains(ofNine.Invoked, invocation =>
            invocation.Method == "JoinProjectGroup" && Equals(invocation.Args[0], 3)));
        eighthRelease.SetResult(Sample(8, projectId: 2));
        await AssertNoUnhandledExceptionAsync();

        Assert.False(ofNine.Disposed);
        Assert.DoesNotContain(ofSeven.Invoked, invocation => invocation.Method == "JoinProjectGroup");
        Assert.Equal(2, Hubs.Created.Count);
    }
}
