// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json.Nodes;

namespace Aetheus.E2E;

/// <summary> A status count badge is a number badge (recette R-44, rule of 2026-10-25): the number and
/// the status name, no icon, while its tile is wide; R14-6 (2026-12-14): in a narrow tile (a phone) the name gives
/// way to an icon and the badges stay on one line. Measured on the dashboard's Monitored
/// applications tile, whose counts are fixed here (the rest of the summary is the real response).
/// </summary>
[Category("E2E")]
[Category("Dashboard")]
[NonParallelizable]
public sealed class StatusCountBadgeLayoutTests : E2ETestBase
{
    protected override bool ShareBrowserContextAcrossTests => true;

    [SetUp]
    public async Task SetUp()
    {
        await LoginAsync();
        await Page.RouteAsync("**/api/appmonitoring/summary", async route =>
        {
            var response = await route.FetchAsync();
            var summary = JsonNode.Parse(await response.TextAsync())!.AsObject();
            summary["upCount"] = 20;
            summary["downCount"] = 5;
            summary["degradedCount"] = 0;
            summary["unknownCount"] = 0;
            await route.FulfillAsync(new() { Response = response, Body = summary.ToJsonString() });
        });
    }

    [TestCase(1920)]
    public async Task StatusCountBadge_ShowsTheNumberAndTheName_WithoutIcon_WhileTheTileIsWide(int width)
    {
        await Page.SetViewportSizeAsync(width, 812);
        await NavigateToAsync("");

        var tile = Page.Locator(".dashboard-tile").Filter(new() { Has = Page.GetByRole(Microsoft.Playwright.AriaRole.Heading, new() { Name = "Monitored applications" }) });
        var badges = tile.Locator("[data-testid=status-count-badge]");
        await Expect(badges).ToHaveCountAsync(2, new() { Timeout = 15000 });
        var json = await badges.EvaluateAllAsync<string>("""
            badges => JSON.stringify(badges.map(badge => {
                const label = badge.querySelector('.status-count-badge__label').getBoundingClientRect();
                return {
                    text: badge.textContent.trim().replace(/\s+/g, ' '),
                    title: badge.getAttribute('title'),
                    iconCount: badge.querySelectorAll('.lyra-icon').length,
                    labelWidth: label.width,
                    top: badge.getBoundingClientRect().top
                };
            }))
            """);
        var measured = System.Text.Json.JsonSerializer.Deserialize<BadgeLayout[]>(
            json, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;

        Assert.Multiple(() =>
        {
            foreach (var badge in measured)
            {
                Assert.That(badge.Title, Is.Not.Empty, "The status name is the tooltip.");
                Assert.That(badge.Text, Does.EndWith(badge.Title!), "The status name is the visible text.");
                Assert.That(badge.IconCount, Is.EqualTo(0), "A badge that carries a number has no icon.");
                Assert.That(badge.LabelWidth, Is.GreaterThan(1), "The status name stays visible while the tile is wide.");
            }
            Assert.That(measured.Select(b => b.Text), Is.EquivalentTo(new[] { "20 Up", "5 Down" }));
            // The two badges share one line instead of wrapping under the title.
            Assert.That(measured.Select(b => b.Top).Distinct().Count(), Is.EqualTo(1));
        });
    }

    /// <summary>R14-6: on a phone the tile is narrower than 40rem, so the badges are the number and an icon, the
    /// status name is only their title and aria-label, and they share one line.</summary>
    [TestCase(375)]
    public async Task StatusCountBadge_ShowsTheNumberAndAnIcon_AndKeepsTheName_WhenTheTileIsNarrow(int width)
    {
        await Page.SetViewportSizeAsync(width, 812);
        await NavigateToAsync("");

        var tile = Page.Locator(".dashboard-tile").Filter(new() { Has = Page.GetByRole(Microsoft.Playwright.AriaRole.Heading, new() { Name = "Monitored applications" }) });
        var narrow = tile.Locator("[data-testid=status-count-badge-narrow]");
        await Expect(narrow).ToHaveCountAsync(2, new() { Timeout = 15000 });
        await Expect(tile.Locator("[data-testid=status-count-badge]").First).ToBeHiddenAsync();
        var json = await narrow.EvaluateAllAsync<string>("""
            badges => JSON.stringify(badges.map(badge => ({
                text: badge.textContent.trim(),
                title: badge.getAttribute('title'),
                label: badge.getAttribute('aria-label'),
                iconCount: badge.querySelectorAll('.lyra-icon').length,
                top: badge.getBoundingClientRect().top
            })))
            """);
        var measured = System.Text.Json.JsonSerializer.Deserialize<NarrowBadge[]>(
            json, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;

        Assert.Multiple(() =>
        {
            Assert.That(measured.Select(b => b.Text), Is.EquivalentTo(new[] { "20", "5" }));
            Assert.That(measured.Select(b => b.Label), Is.EquivalentTo(new[] { "20 Up", "5 Down" }));
            Assert.That(measured.Select(b => b.Title), Is.EquivalentTo(new[] { "Up", "Down" }));
            Assert.That(measured.All(b => b.IconCount == 1), "Each narrow badge carries its icon.");
            Assert.That(measured.Select(b => b.Top).Distinct().Count(), Is.EqualTo(1), "The badges share one line.");
        });
    }

    private sealed record NarrowBadge(string Text, string? Title, string? Label, int IconCount, double Top);

    private sealed record BadgeLayout(string Text, string? Title, int IconCount, double LabelWidth, double Top);
}
