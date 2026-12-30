// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Shared;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aetheus.Front.Tests.Layout;

/// <summary>STD-SHELL with LE 1.8.1 (R1-66): the real App's LyraThemeScope binds no appearance parameter and
/// follows LE's LyraAppearanceState, the user's appearance preference; it keeps the boot snapshot under
/// the key lyra-boot.js replays before the first paint.</summary>
public sealed class AppThemeScopeTests : BunitContext
{
    public AppThemeScopeTests()
    {
        var handler = BunitTestHelper.RegisterServices(this, authenticated: false);
        handler.SetResponse(HttpMethod.Get, "health/live", System.Net.HttpStatusCode.ServiceUnavailable);
        Services.AddScoped(sp => new TaskTrackerService(
            sp.GetRequiredService<ApiClient>(),
            sp.GetRequiredService<AuthStateProvider>(),
            sp.GetRequiredService<HubConnectionFactory>(),
            NullLogger<TaskTrackerService>.Instance));
    }

    private LyraAppearanceState State => Services.GetRequiredService<LyraAppearanceState>();

    /// application's default (R-42), and binds nothing itself.</summary>
    /// application's default, and binds nothing itself.</summary>
    [Fact]
    public void SignedOut_TheScopeFollowsTheSystemWithTheShippedLook_AndFollowsTheState()
    {
        var cut = Render<App>();

        cut.WaitForAssertion(() => Assert.Equal("system", cut.Find("#app-theme-scope").GetAttribute("data-lyra-theme")));
        Assert.Equal(LyraAppearance.System, State.Appearance);
        Assert.Null(State.Preset);
        Assert.Equal("comfortable", cut.Find("#app-theme-scope").GetAttribute("data-lyra-density"));
        // LE keeps the boot snapshot itself, under the key lyra-boot.js reads in index.html.
        Assert.Equal("aetheus:theme", cut.FindComponent<LyraThemeScope>().Instance.SnapshotKey);
        Assert.DoesNotContain(JSInterop.Invocations, call => call.Identifier is "Aetheus.setLyraTheme" or "Aetheus.followThemeScope");
    }

    /// <summary>A change made in the Theme window, the settings page or received for the user repaints the
    /// scope at once.</summary>
    [Fact]
    public async Task AChangeOfTheUsersAppearance_ReachesTheScope()
    {
        var cut = Render<App>();
        cut.WaitForAssertion(() => Assert.Equal("system", cut.Find("#app-theme-scope").GetAttribute("data-lyra-theme")));

        await cut.InvokeAsync(() => State.SetAppearanceAsync(LyraAppearance.Light));
        await cut.InvokeAsync(() => State.SetDensityAsync(LyraDensity.Compact));

        cut.WaitForAssertion(() =>
        {
            var element = cut.Find("#app-theme-scope");
            Assert.Equal("light", element.GetAttribute("data-lyra-theme"));
            Assert.Equal("compact", element.GetAttribute("data-lyra-density"));
            // The scope carries the resolved mode; nothing is copied on the document root by Aetheus.
            Assert.Equal("light", element.GetAttribute("data-lyra-theme-resolved"));
        });
    }
}
