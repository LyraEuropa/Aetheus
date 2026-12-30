// SPDX-License-Identifier: EUPL-1.2
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace Aetheus.E2E;

/// <summary>R-27: on the project overview, only the selected tab panel takes room. The overview panel holds the pipeline runs grid,
/// whose full-height rule once beat the hidden attribute of the panels, so the hidden overview stayed displayed above the selected
/// one and two nested areas scrolled. This measures the layout instead of reading the markup.</summary>
[Category("E2E")]
[Category("Projects")]
public sealed class ProjectOverviewTabPanelsTests : E2ETestBase
{
    private const string MeasureScript = """
        () => {
            const panels = [...document.querySelectorAll('.lyra-tabs__panel')]
                .map(panel => ({ hidden: panel.hidden, height: panel.getBoundingClientRect().height, runsGrid: panel.querySelector('.pipeline-runs-grid') !== null }));
            const visible = [...document.querySelectorAll('.lyra-tabs__panel:not([hidden])')].find(panel => panel.getBoundingClientRect().height > 0);
            const scrolling = [];
            for (let node = visible; node; node = node.parentElement) {
                const style = getComputedStyle(node);
                const scrollsY = ['auto', 'scroll'].includes(style.overflowY) && node.scrollHeight > node.clientHeight + 1;
                if (scrollsY) scrolling.push(node.tagName.toLowerCase() + '.' + [...node.classList].join('.'));
            }
            const root = document.scrollingElement;
            if (root && root.scrollHeight > root.clientHeight + 1) scrolling.push('document');
            return { panels, scrolling };
        }
        """;

    // True once some panel has a height and the hidden state and height of every panel are the same as at the previous
    // poll: the layout settled, whatever it settled to (a defect that leaves two panels shown settles too, and the
    // measurement then reports it instead of this wait timing out).
    private const string LayoutSettledScript = """
        () => {
            const panels = [...document.querySelectorAll('.lyra-tabs__panel')];
            const signature = panels.map(panel => panel.hidden + ':' + Math.round(panel.getBoundingClientRect().height)).join('|');
            const settled = window.__tabPanelSignature === signature && panels.some(panel => panel.getBoundingClientRect().height > 0);
            window.__tabPanelSignature = signature;
            return settled;
        }
        """;

    [SetUp]
    public async Task SetUp()
    {
        await LoginAsync();
    }

    [Test]
    [NewSinceDeployedBaseline("R-27")]
    public async Task OverviewTabs_OnlyTheSelectedPanelTakesRoom_AndOnlyOneAreaScrolls_WithTheRunsGridInTheOverview()
    {
        using var http = AuthorizedClient();
        var projects = await http.GetFromJsonAsync<JsonElement>($"{BackendUrl}/api/projects?page=1&pageSize=1");
        var items = projects.GetProperty("items");
        Assert.That(items.GetArrayLength(), Is.GreaterThan(0), "The E2E database must hold a project.");
        var projectId = items[0].GetProperty("id").GetInt32();

        // The expand/contract tab is offered once the project's migration gate is on; its value is put back afterwards.
        var detail = await http.GetFromJsonAsync<JsonElement>($"{BackendUrl}/api/projects/{projectId}");
        var gateWasEnabled = detail.GetProperty("migrationGateEnabled").GetBoolean();
        using (var enable = await http.PutAsJsonAsync($"{BackendUrl}/api/projects/{projectId}/migration-gate", new { enabled = true }))
            enable.EnsureSuccessStatusCode();
        try
        {
            await NavigateToAsync($"projects/{projectId}/overview?tab=expand-contract");
            var expandContractTab = Page.Locator("[role='tab'][data-key='expand-contract']");
            await Expect(expandContractTab).ToHaveAttributeAsync("aria-selected", "true", new() { Timeout = 15000 });

            await AssertSinglePanelAsync("opened on the expand/contract tab", requireRunsGrid: false);

            await Page.Locator("[role='tab'][data-key='overview']").ClickAsync();
            await Expect(Page.Locator("[role='tab'][data-key='overview']")).ToHaveAttributeAsync("aria-selected", "true", new() { Timeout = 10000 });
            await AssertSinglePanelAsync("back on the overview tab");

            await expandContractTab.ClickAsync();
            await Expect(expandContractTab).ToHaveAttributeAsync("aria-selected", "true", new() { Timeout = 10000 });
            await Expect(Page).ToHaveURLAsync(new Regex(@"tab=expand-contract"), new() { Timeout = 10000 });
            await AssertSinglePanelAsync("selected again by a click");
        }
        finally
        {
            using var disable = await http.PutAsJsonAsync($"{BackendUrl}/api/projects/{projectId}/migration-gate", new { enabled = gateWasEnabled });
        }
    }

    private async Task AssertSinglePanelAsync(string moment, bool requireRunsGrid = true)
    {
        // Forget the previous signature so a layout that has not moved yet is never taken for a settled one.
        await Page.EvaluateAsync("() => { delete window.__tabPanelSignature; }");
        await Page.WaitForFunctionAsync(LayoutSettledScript, null, new() { PollingInterval = 100, Timeout = 10000 });
        var measure = await Page.EvaluateAsync<JsonElement>(MeasureScript);
        var panels = measure.GetProperty("panels").EnumerateArray().ToList();
        var shown = panels.Where(panel => panel.GetProperty("height").GetDouble() > 0).ToList();
        var description = string.Join("; ", panels.Select(panel =>
            $"hidden={panel.GetProperty("hidden").GetBoolean()} height={panel.GetProperty("height").GetDouble():0} runsGrid={panel.GetProperty("runsGrid").GetBoolean()}"));
        if (requireRunsGrid)
            Assert.That(panels.Any(panel => panel.GetProperty("runsGrid").GetBoolean()), Is.True,
                $"{moment}: a panel must hold the pipeline runs grid for this test to prove anything ({description}).");
        Assert.That(shown, Has.Count.EqualTo(1), $"{moment}: exactly one tab panel must have a height ({description}).");
        Assert.That(shown[0].GetProperty("hidden").GetBoolean(), Is.False, $"{moment}: the panel with a height must not be hidden ({description}).");
        var scrolling = measure.GetProperty("scrolling").EnumerateArray().Select(element => element.GetString()).ToList();
        Assert.That(scrolling, Has.Count.LessThanOrEqualTo(1), $"{moment}: a single scrolling container is allowed, found {string.Join(", ", scrolling)} ({description}).");
    }

    private static HttpClient AuthorizedClient()
    {
        var http = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true
        });
        using var storageState = JsonDocument.Parse(E2EAuthSession.StorageStateJson!);
        var token = storageState.RootElement.GetProperty("origins")[0]
            .GetProperty("localStorage")
            .EnumerateArray()
            .Single(item => item.GetProperty("name").GetString() == "aetheus_auth_token")
            .GetProperty("value")
            .GetString();
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return http;
    }
}
