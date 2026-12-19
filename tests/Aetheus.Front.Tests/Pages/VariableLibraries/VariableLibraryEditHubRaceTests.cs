// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.VariableLibraries;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Pages.VariableLibraries;

/// <summary>
/// The library page was left while its pipeline-change connection (R-64) was still starting: the start then
/// resumed and joined the entity updates group through a connection the page had already disposed.
/// </summary>
public class VariableLibraryEditHubRaceTests : BunitContext
{
    public VariableLibraryEditHubRaceTests()
    {
        var handler = BunitTestHelper.RegisterServices(this);
        handler.SetJsonResponse("api/projects", new PaginatedResult<ProjectDto>
        {
            Items = [new ProjectDto { Id = 1, Name = "App" }],
            TotalCount = 1
        });
        Services.AddSingleton(sp => new GatedHubConnectionFactory(sp.GetRequiredService<AuthStateProvider>()));
        Services.AddSingleton<HubConnectionFactory>(sp => sp.GetRequiredService<GatedHubConnectionFactory>());
    }

    private GatedHubConnectionFactory Hubs => Services.GetRequiredService<GatedHubConnectionFactory>();

    private async Task AssertNoUnhandledExceptionAsync()
    {
        var unhandled = Renderer.UnhandledException;
        var first = await Task.WhenAny(unhandled, Task.Delay(TimeSpan.FromSeconds(2), Xunit.TestContext.Current.CancellationToken));
        Assert.False(ReferenceEquals(unhandled, first), first == unhandled ? (await unhandled).ToString() : null);
    }

    [Fact]
    public async Task LeavingThePage_WhileTheHubStarts_JoinsNothing_AndDisposesTheConnection()
    {
        Render<VariableLibraryEdit>();
        await Hubs.WhenStartingAsync(0);
        var connection = Hubs.Created[0];

        await DisposeComponentsAsync();
        connection.ReleaseStart();

        await AssertNoUnhandledExceptionAsync();
        Assert.True(connection.Disposed);
        // The start resumed on a connection the page had already given up: it joins nothing.
        Assert.DoesNotContain(connection.Invoked, invocation => invocation.Method == "JoinEntityUpdates");
        Assert.Single(Hubs.Created);
    }
}
