// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Settings;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Pages.Settings;

/// <summary> The user menu's "Theme" opens LE's appearance window with the site's theme, palette,
/// text size, density and control size, read from and written to LE's LyraAppearanceState (the user
/// preference omni.appearance, R1-66), the same source as the settings page, which the application's
/// LyraThemeScope paints at once.
/// </summary>
public sealed class SiteAppearanceWindowTests : BunitContext
{
    public SiteAppearanceWindowTests() => BunitTestHelper.RegisterServices(this);

    private LyraAppearanceState State => Services.GetRequiredService<LyraAppearanceState>();

    [Theory]
    [InlineData(LyraDensity.Compact, "compact")]
    [InlineData(LyraDensity.Comfortable, "comfortable")]
    [InlineData(LyraDensity.Spacious, "spacious")]
    public void FormerDensities_ReadBackUnderTheNamesAetheusStored(LyraDensity density, string stored) =>
        Assert.Equal(density, SiteAppearance.ParseDensity(stored));

    [Fact]
    public async Task Open_ShowsTheUsersAppearance_AndEveryRowAetheusApplies_ContentWidthIncluded()
    {
        var theme = LyraThemePresets.All[1];
        await State.SetPresetAsync(theme);
        await State.SetDensityAsync(LyraDensity.Compact);
        await State.SetTextSizeLevelAsync(7);
        await State.SetControlSizeLevelAsync(3);
        var cut = Render<SiteAppearanceWindow>();
        Assert.Empty(cut.FindAll(".lyra-appearance-window"));

        await cut.InvokeAsync(cut.Instance.OpenAsync);

        var window = cut.Find(".lyra-appearance-window");
        // LE 1.14 lays the window out in three sections, one row per setting: Style (mode, theme, palette,
        // backdrop, animation), Text (font, size) and Layout (density, controls, width). Every row Aetheus binds
        // is shown: the backdrop since the window binds BackdropChanged, the content width (R1-25) since it
        // binds FullWidthChanged.
        var rows = window.QuerySelectorAll(".lyra-appearance-settings--window .lyra-appearance-settings__row");
        Assert.Equal(10, rows.Length);
        var shown = cut.FindComponent<LyraAppearanceWindow>().Instance;
        Assert.Equal(7, shown.TextSizeLevel);
        Assert.Equal(3, shown.ControlSizeLevel);
        Assert.Contains(rows, row => row.QuerySelectorAll("option").Length == LyraThemeBackdrops.All.Count);
        var densities = rows[7].QuerySelectorAll(".lyra-select-bar__item");
        Assert.Equal(3, densities.Length);
        Assert.Contains("lyra-select-bar__item--selected", densities[0].ClassList);
    }

    /// <summary>R1-25: the window offers the content width, shows the state's value and keeps the choice
    /// in the user's appearance, which the main area of the shell follows.</summary>
    [Fact]
    public async Task TheContentWidth_IsOffered_ShowsTheStateValue_AndTheChoiceIsKept()
    {
        await State.SetFullWidthAsync(true);
        var cut = Render<SiteAppearanceWindow>();
        await cut.InvokeAsync(cut.Instance.OpenAsync);

        var window = cut.FindComponent<LyraAppearanceWindow>().Instance;
        Assert.True(window.FullWidthChanged.HasDelegate);
        Assert.True(window.FullWidth);

        await cut.InvokeAsync(() => window.FullWidthChanged.InvokeAsync(false));

        Assert.False(State.FullWidth);
        Assert.False(cut.FindComponent<LyraAppearanceWindow>().Instance.FullWidth);
    }

    /// <summary>Decision of 2026-10-06: under a theme that moves its field the window offers to hold it
    /// still, and the choice is kept in the user's appearance.</summary>
    [Fact]
    public async Task UnderTrouNoir_TheMovingFieldCanBeHeldStill_AndTheChoiceIsKept()
    {
        await State.SetPresetAsync(LyraThemePresets.All.Single(preset => preset.Name == "Trou noir"));
        var cut = Render<SiteAppearanceWindow>();
        await cut.InvokeAsync(cut.Instance.OpenAsync);

        var window = cut.Find(".lyra-appearance-window");
        var rows = window.QuerySelectorAll(".lyra-appearance-settings--window .lyra-appearance-settings__row");
        Assert.Equal(10, rows.Length);
        // LE 1.14: the switch has its own Animation row, right under the backdrop.
        var track = rows[4].QuerySelector(".lyra-switch__track");
        Assert.NotNull(track);

        await cut.InvokeAsync(() => cut.FindComponent<LyraAppearanceWindow>().Instance.BackdropMotionChanged.InvokeAsync(false));

        Assert.False(State.BackdropMotion);
    }

    /// <summary>LE 1.14: the window offers the theme's backdrop and keeps the choice in the user's appearance,
    /// which the application's LyraThemeScope paints and lyra-boot.js replays.</summary>
    [Fact]
    public async Task TheBackdrop_IsOffered_AndTheChoiceIsKept()
    {
        var cut = Render<SiteAppearanceWindow>();
        await cut.InvokeAsync(cut.Instance.OpenAsync);

        var window = cut.FindComponent<LyraAppearanceWindow>().Instance;
        Assert.True(window.BackdropChanged.HasDelegate);
        var chosen = LyraThemeBackdrops.All.Last();

        await cut.InvokeAsync(() => window.BackdropChanged.InvokeAsync(chosen));

        Assert.Equal(chosen.Name, State.Backdrop?.Name);
        Assert.Equal(chosen.Name, cut.FindComponent<LyraAppearanceWindow>().Instance.Backdrop?.Name);
    }

    /// <summary>Use the LE theme catalogue, with Essentiel as the default and no
    /// application-specific theme.</summary>
    [Fact]
    public async Task TheThemeList_IsOesOwn_WithoutAnAetheusEntry()
    {
        var cut = Render<SiteAppearanceWindow>();
        await cut.InvokeAsync(cut.Instance.OpenAsync);

        var themes = cut.Find(".lyra-appearance-window select").QuerySelectorAll("option").Select(option => option.TextContent).ToList();
        Assert.StartsWith(LyraThemePresets.All[0].Name, themes[0], StringComparison.Ordinal);
        Assert.Equal(LyraThemePresets.All.Count, themes.Count);
        Assert.DoesNotContain("Aetheus", themes);
    }

    [Fact]
    public async Task ChangingTheDensity_KeepsItInTheUsersAppearance()
    {
        var cut = Render<SiteAppearanceWindow>();
        await cut.InvokeAsync(cut.Instance.OpenAsync);

        // LE shows the three densities as a bar of choices: the third is Spacious.
        cut.FindAll(".lyra-appearance-settings--window .lyra-select-bar__item")[2].Click();

        // STD-SHELL: the application's LyraThemeScope paints it from the shared state (AppThemeScopeTests).
        Assert.Equal(LyraDensity.Spacious, State.Density);
    }

    [Fact]
    public async Task ChangingTheTextAndControlSizes_KeepsThemInTheUsersAppearance()
    {
        var cut = Render<SiteAppearanceWindow>();
        await cut.InvokeAsync(cut.Instance.OpenAsync);

        cut.FindAll(".lyra-appearance-settings--window input[type=range]")[0].Input("8");
        cut.FindAll(".lyra-appearance-settings--window input[type=range]")[1].Input("2");

        // The theme scope that follows the state sets data-oe-text-size and data-oe-control-size itself.
        Assert.Equal(8, State.TextSizeLevel);
        Assert.Equal(2, State.ControlSizeLevel);
        Assert.DoesNotContain(JSInterop.Invocations, call => call.Identifier is "Aetheus.setTextSize" or "Aetheus.setControlSize");
    }

    [Theory]
    [InlineData(null, 5)]
    [InlineData("", 5)]
    [InlineData("0", 5)]
    [InlineData("11", 5)]
    [InlineData("-3", 5)]
    [InlineData("x", 5)]
    [InlineData("1", 1)]
    [InlineData("10", 10)]
    public void AFormerScaleLevel_OutOfRange_ReadsAsDrawn(string? stored, int expected)
        => Assert.Equal(expected, SiteAppearance.ParseLevel(stored));
}
