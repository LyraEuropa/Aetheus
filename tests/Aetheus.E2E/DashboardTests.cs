// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json.Nodes;

namespace Aetheus.E2E;

[Category("E2E")]
[Category("Dashboard")]
public class DashboardTests : E2ETestBase
{
    protected override bool ShareBrowserContextAcrossTests => true;

    [Test]
    public async Task InitialLoading_KeepsAllFourGridHeadersUnderOeLoadingBar()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pattern = new System.Text.RegularExpressions.Regex(@"/api/(monitoring/dashboard|appmonitoring/summary)(\?|$)");
        await Page.RouteAsync(pattern, async route =>
        {
            await release.Task;
            await route.ContinueAsync();
        });
        try
        {
            await Page.ReloadAsync(new() { WaitUntil = WaitUntilState.DOMContentLoaded });
            // Every tile shows LE's loading bar under its headers, on the table only, no veil.
            var bars = Page.Locator(".dashboard-tile thead > tr.lyra-data-grid__progress .lyra-loading-bar--active");
            // The reload cold-boots the WASM frontend, which on a loaded QA agent exceeds the default
            // 5s expect budget (nightly 2697: 0 bars after 5s). The dashboard calls stay held above,
            // so the bars cannot clear while we wait: the boot budget only removes the timing guess.
            await Expect(bars).ToHaveCountAsync(4, new() { Timeout = PlaywrightConfig.AppReadyTimeoutMs });
            for (var index = 0; index < 4; index++)
            {
                var grid = bars.Nth(index).Locator("xpath=ancestor::table[1]");
                // The data column headers, not LE's control cells: the runs grid collapses its
                // expand column while no row can expand, so that cell is hidden by design.
                await Expect(grid.Locator("thead th:not([data-lyra-control])").First).ToBeVisibleAsync();
            }
            await Expect(Page.Locator(".dashboard-tile .lyra-logo-loader")).ToHaveCountAsync(0);
        }
        finally
        {
            release.TrySetResult();
        }
        await WaitForNoSpinnerAsync();
        await Expect(Page.Locator(".dashboard-tile .lyra-data-grid__progress")).ToHaveCountAsync(0);
    }

    /// <summary>D23-9: a tile has one size from the loading state on, whatever its rows and however many times the page
    /// reads them again. The overview is served with more rows than a tile can show, then with a different count at
    /// every return to the page, and each tile is measured in the browser every time.</summary>
    [TestCase(1920, 1080)]
    [TestCase(1366, 768)]
    [TestCase(768, 1024)]
    [TestCase(390, 844)]
    public async Task Tiles_KeepOneSize_FromTheLoadingStateThroughEveryReload(int width, int height)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var generation = 0;
        var rows = 60;
        await Page.RouteAsync(new System.Text.RegularExpressions.Regex(@"/api/monitoring/dashboard(\?|$)"), async route =>
        {
            await release.Task;
            var response = await route.FetchAsync();
            var overview = JsonNode.Parse(await response.TextAsync())!.AsObject();
            overview["servers"] = Servers(generation, rows);
            overview["recentRuns"] = FinishedRuns(rows);
            await route.FulfillAsync(new() { Response = response, Body = overview.ToJsonString() });
        });

        await Page.SetViewportSizeAsync(width, height);
        float[] atLoad;
        try
        {
            await Page.ReloadAsync(new() { WaitUntil = WaitUntilState.DOMContentLoaded });
            await Expect(Page.Locator(".dashboard-tile thead > tr.lyra-data-grid__progress .lyra-loading-bar--active"))
                .ToHaveCountAsync(4, new() { Timeout = PlaywrightConfig.AppReadyTimeoutMs });
            atLoad = await TileSizesAsync();
        }
        finally
        {
            release.TrySetResult();
        }

        // Width then height of each of the five tiles: one height for all of them.
        Assert.That(atLoad, Has.Length.EqualTo(10));
        Assert.That(atLoad.Where((_, index) => index % 2 == 1), Is.All.EqualTo(atLoad[1]).Within(0.5f));

        await ExpectGenerationAsync(generation);
        Assert.That(await TileSizesAsync(), Is.EqualTo(atLoad).Within(0.5f), "after the data arrived");

        // The rows that do not fit are read by scrolling the table inside its tile (servers, then recent runs).
        foreach (var index in new[] { 0, 1 })
        {
            var viewport = Page.Locator(".dashboard-tile").Nth(index).Locator(".lyra-data-grid__viewport");
            var shown = await viewport.EvaluateAsync<int[]>("element => [element.clientHeight, element.scrollHeight]");
            Assert.That(shown[0], Is.InRange(100, (int)atLoad[1]), "the table must keep a readable height in its tile");
            Assert.That(shown[1], Is.GreaterThan(shown[0]), "the hidden rows must be reachable by scrolling");
            // The table stops inside its tile: its own rows scroll, the card body around it does not (the ten-row
            // floor of other virtualized grids is taller than a tile).
            var body = Page.Locator(".dashboard-tile").Nth(index).Locator(".lyra-card__body");
            Assert.That(await body.EvaluateAsync<int>("element => element.scrollHeight - element.clientHeight"), Is.LessThanOrEqualTo(1));
        }

        for (generation = 1; generation <= 10; generation++)
        {
            rows = generation % 2 == 0 ? 2 : 20 + (generation * 5);
            await NavigateInsideTheApplicationAsync("dashboards");
            await NavigateInsideTheApplicationAsync("");
            await ExpectGenerationAsync(generation);
            Assert.That(await TileSizesAsync(), Is.EqualTo(atLoad).Within(0.5f), $"reload {generation} with {rows} rows");
        }
    }

    private async Task ExpectGenerationAsync(int generation)
    {
        await Expect(Page.Locator(".dashboard-tile").GetByText($"e2e-host-{generation:00}-001"))
            .ToBeVisibleAsync(new() { Timeout = PlaywrightConfig.AppReadyTimeoutMs });
        await WaitForNoSpinnerAsync();
    }

    private Task<float[]> TileSizesAsync() => Page.EvaluateAsync<float[]>("""
        () => [...document.querySelectorAll('.dashboard-tile')].flatMap(tile => {
            const box = tile.getBoundingClientRect();
            return [box.width, box.height];
        })
        """);

    private static JsonArray Servers(int generation, int count) => new([.. Enumerable.Range(1, count).Select(index => new JsonObject
    {
        ["id"] = index,
        ["name"] = $"e2e-host-{generation:00}-{index:000}",
        ["hostname"] = $"e2e-host-{generation:00}-{index:000}",
        ["status"] = "Online",
        ["lastHeartbeat"] = DateTime.UtcNow
    })]);

    private static JsonArray FinishedRuns(int count) => new([.. Enumerable.Range(1, count).Select(index => new JsonObject
    {
        ["id"] = index,
        ["pipelineId"] = 1,
        ["pipelineName"] = "e2e-tile-size",
        ["buildNumber"] = index,
        ["status"] = "Success",
        ["startedAt"] = DateTime.UtcNow.AddMinutes(-index - 1),
        ["completedAt"] = DateTime.UtcNow.AddMinutes(-index)
    })]);

    [SetUp]
    public async Task SetUp()
    {
        await LoginAsync();
        await NavigateToAsync("");
    }
}
