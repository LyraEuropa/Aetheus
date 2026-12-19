// SPDX-License-Identifier: EUPL-1.2
using Bunit;
using Microsoft.Extensions.Localization;

namespace Aetheus.Front.Tests.Shared;

/// <summary>R-23, user request 2026-12-17: the online counter always shows a number (a plain 0 when nothing is
/// measured: stale data, no data ever received) and keeps the reason in its « ? » help; only disabled analytics draws nothing.</summary>
public sealed class OnlineAudienceValueTests : BunitContext
{
    private static readonly DateTime LastEvent = new(2026, 11, 5, 10, 38, 0, DateTimeKind.Utc);

    private IRenderedComponent<OnlineAudienceValue> RenderCounter(
        OnlineAudienceState state, int? count, DateTime? lastEventAt = null)
    {
        BunitTestHelper.RegisterServices(this);
        return Render<OnlineAudienceValue>(parameters => parameters
            .Add(c => c.State, state)
            .Add(c => c.Count, count)
            .Add(c => c.LastEventAt, lastEventAt));
    }

    [Fact]
    public void FreshWithVisitors_ShowsTheCount_NotTheWaitingWords()
    {
        var cut = RenderCounter(OnlineAudienceState.Measured, 3, LastEvent);

        Assert.Equal("3", cut.Find("[data-testid='online-audience-count']").TextContent.Trim());
        Assert.Empty(cut.FindAll("[data-testid='online-audience-waiting']"));
        // A measured count tells when the last data arrived, never the "not a measured zero" sentence.
        Assert.DoesNotContain("OnlineUsersWaitingHint", cut.Find("[data-testid='online-audience-help']").GetAttribute("aria-label"), StringComparison.Ordinal);
    }

    [Fact]
    public void FreshWithNobody_ShowsAMeasuredZero()
    {
        var cut = RenderCounter(OnlineAudienceState.Measured, 0, LastEvent);

        Assert.Equal("0", cut.Find("[data-testid='online-audience-count']").TextContent.Trim());
        Assert.Empty(cut.FindAll("[data-testid='online-audience-waiting']"));
    }

    [Fact]
    public void StaleData_ShowsAPlainZero_NotTheWaitingWords_AndKeepsTheLastDataTimeInTheHelp()
    {
        var cut = RenderCounter(OnlineAudienceState.Waiting, 0, LastEvent);

        Assert.Equal("0", cut.Find("[data-testid='online-audience-count']").TextContent.Trim());
        Assert.Empty(cut.FindAll("[data-testid='online-audience-waiting']"));
        Assert.DoesNotContain("OnlineUsersWaiting\"", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("OnlineUsersWaitingHint", cut.Find("[data-testid='online-audience-help']").GetAttribute("aria-label"), StringComparison.Ordinal);
        var help = cut.Find("[data-testid='online-audience-help']").GetAttribute("aria-label");
        Assert.Contains("OnlineUsersWaitingLast", help, StringComparison.Ordinal);
        Assert.DoesNotContain("OnlineUsersWaitingNever", help, StringComparison.Ordinal);
    }

    [Fact]
    public void NoDataEverReceived_ShowsAPlainZero_AndTheHelpSaysWhatToCheck()
    {
        var cut = RenderCounter(OnlineAudienceState.NoDataReceived, 0);

        Assert.Equal("0", cut.Find("[data-testid='online-audience-count']").TextContent.Trim());
        Assert.Empty(cut.FindAll("[data-testid='online-audience-no-data']"));
        Assert.Empty(cut.FindAll("[data-testid='online-audience-waiting']"));
        var help = cut.Find("[data-testid='online-audience-help']").GetAttribute("aria-label");
        Assert.Contains("OnlineUsersNoDataHint", help, StringComparison.Ordinal);
        Assert.DoesNotContain("OnlineUsersWaitingHint", help, StringComparison.Ordinal);
    }

    [Fact]
    public void Labeled_WaitingAndNoData_SayOnlineZeroLikeAMeasuredZero()
    {
        BunitTestHelper.RegisterServices(this);
        foreach (var state in new[] { OnlineAudienceState.Waiting, OnlineAudienceState.NoDataReceived })
        {
            var cut = Render<OnlineAudienceValue>(parameters => parameters
                .Add(c => c.State, state)
                .Add(c => c.Count, 0)
                .Add(c => c.Labeled, true));

            Assert.Equal("OnlineUsersZero", cut.Find("[data-testid='online-audience-count']").TextContent.Trim());
        }
    }

    [Fact]
    public void MeasuredZeroBetweenVisits_TellsWhenTheLastDataArrived()
    {
        var cut = RenderCounter(OnlineAudienceState.Measured, 0, LastEvent);

        var help = cut.Find("[data-testid='online-audience-help']").GetAttribute("aria-label");
        Assert.Contains("OnlineUsersWaitingLast", help, StringComparison.Ordinal);
        Assert.DoesNotContain("OnlineUsersWaitingHint", help, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, "OnlineUsersZero")]
    [InlineData(1, "OnlineUsersOne")]
    [InlineData(3, "OnlineUsers")]
    public void Labeled_SaysOnlineWithTheVisitorCount_AMeasuredZeroIncluded(int count, string key)
    {
        BunitTestHelper.RegisterServices(this);
        var cut = Render<OnlineAudienceValue>(parameters => parameters
            .Add(c => c.State, OnlineAudienceState.Measured)
            .Add(c => c.Count, count)
            .Add(c => c.Labeled, true));

        Assert.Equal(key, cut.Find("[data-testid='online-audience-count']").TextContent.Trim());
    }

    [Theory]
    [InlineData("fr-FR", 0, "En ligne, 0 visiteur")]
    [InlineData("fr-FR", 1, "En ligne, 1 visiteur")]
    [InlineData("fr-FR", 4, "En ligne, 4 visiteurs")]
    [InlineData("en", 0, "Online, 0 visitors")]
    [InlineData("en", 1, "Online, 1 visitor")]
    [InlineData("en", 4, "Online, 4 visitors")]
    public void TheLabeledWording_ComesFromTheResources(string culture, int count, string expected)
    {
        var resources = new System.Resources.ResourceManager(typeof(Aetheus.Front.Resources.AppStrings));
        var key = count switch { 0 => "OnlineUsersZero", 1 => "OnlineUsersOne", _ => "OnlineUsers" };
        var format = resources.GetString(key, new System.Globalization.CultureInfo(culture));

        Assert.Equal(expected, string.Format(System.Globalization.CultureInfo.InvariantCulture, format!, count));
    }

    [Fact]
    public void Unavailable_DrawsNothing()
    {
        var cut = RenderCounter(OnlineAudienceState.Unavailable, null);

        Assert.Empty(cut.FindAll("[data-testid='online-audience']"));
    }

    [Fact]
    public void TheWaitingHint_CarriesTheLocalTimeOfTheLastData_OrSaysNothingArrived()
    {
        var localizer = new FormatLocalizer();

        var since = OnlineAudienceText.WaitingHint(localizer, LastEvent);
        var never = OnlineAudienceText.WaitingHint(localizer, null);

        Assert.Contains($"last:{LastEvent.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture)}", since, StringComparison.Ordinal);
        Assert.Contains("hint", since, StringComparison.Ordinal);
        Assert.Contains("never", never, StringComparison.Ordinal);
        Assert.DoesNotContain("last:", never, StringComparison.Ordinal);
    }

    private sealed class FormatLocalizer : IStringLocalizer
    {
        public LocalizedString this[string name] => new(name, name switch
        {
            "OnlineUsersWaitingHint" => "hint",
            "OnlineUsersWaitingNever" => "never",
            _ => name
        });

        public LocalizedString this[string name, params object[] arguments] => new(name, name == "OnlineUsersWaitingLast"
            ? $"last:{arguments[0]}"
            : name);

        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
    }
}
