// SPDX-License-Identifier: EUPL-1.2
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Playwright;

namespace Aetheus.E2E;

[Category("E2E")]
[Category("Projects")]
public class ProjectsTests : E2ETestBase
{
    protected override bool ShareBrowserContextAcrossTests => true;

    [SetUp]
    public async Task SetUp()
    {
        await LoginAsync();
    }

    [Test]
    [RollbackRelevant]
    public async Task Projects_NewProject_PersistsAndIsDeletedThroughTheUi()
    {
        var projectName = $"e2e-project-{Guid.NewGuid():N}";
        await NavigateToAsync("projects");
        try
        {
            await Page.Locator(".omni-page-header__actions").GetByRole(AriaRole.Button, new() { Name = "Create", Exact = true }).ClickAsync();
            var createDialog = Page.Locator(".omni-dialog");
            await Expect(createDialog).ToBeVisibleAsync(new() { Timeout = 10000 });
            await createDialog.Locator("#project-form-name").FillAsync(projectName);
            await createDialog.Locator("#Description").FillAsync("E2E persistence probe");
            await createDialog.GetByRole(AriaRole.Button, new()
            {
                NameRegex = new System.Text.RegularExpressions.Regex("Create$")
            }).ClickAsync();

            var createdDialog = Page.Locator(".omni-dialog").Filter(new() { HasText = "Project created" });
            await Expect(createdDialog).ToBeVisibleAsync(new() { Timeout = 10000 });
            // R-30: the secondary choice opens the new project's overview. The deployed baseline (V-1 gate, payload
            // only) still offers "Stay here", which keeps the list; this test proves the write path on both.
            var openProject = createdDialog.GetByRole(AriaRole.Button, new() { Name = "Open project", Exact = true });
            System.Text.RegularExpressions.Match idMatch;
            if (NewSinceDeployedBaselineAttribute.TargetIsPayloadOnlyPrevious && await openProject.CountAsync() == 0)
            {
                await createdDialog.GetByRole(AriaRole.Button, new() { Name = "Stay here", Exact = true }).ClickAsync();
                var projectCard = Page.Locator("a.project-card-name").Filter(new() { HasText = projectName });
                await Expect(projectCard).ToBeVisibleAsync(new() { Timeout = 10000 });
                idMatch = System.Text.RegularExpressions.Regex.Match(await projectCard.GetAttributeAsync("href") ?? string.Empty, @"/projects/(\d+)");
            }
            else
            {
                await openProject.ClickAsync();
                await Expect(Page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex(@"/projects/\d+(/overview)?/?$"), new() { Timeout = 10000 });
                idMatch = System.Text.RegularExpressions.Regex.Match(Page.Url, @"/projects/(\d+)");
            }
            Assert.That(idMatch.Success, Is.True, "The new project's id must be readable from its page or its card.");
            var projectId = int.Parse(idMatch.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);

            await NavigateToAsync($"projects/{projectId}/edit");
            await Expect(Page.Locator("#oe-pages-projects-projectdetailsections-projecteditsection-1")).ToHaveValueAsync(projectName, new() { Timeout = 10000 });
            await Page.GetByRole(AriaRole.Button, new()
            {
                NameRegex = new System.Text.RegularExpressions.Regex("Delete$")
            }).ClickAsync();
            // The deletion counts what it removes and asks for the project's name before its Delete
            // button wakes up.
            var deleteDialog = Page.GetByRole(AriaRole.Dialog, new() { Name = "Delete the project", Exact = true });
            await Expect(deleteDialog).ToBeVisibleAsync(new() { Timeout = 5000 });
            var submit = deleteDialog.Locator("#project-delete-submit");
            await Expect(submit).ToBeDisabledAsync(new() { Timeout = 10000 });
            await deleteDialog.Locator("#project-delete-confirm").FillAsync(projectName);
            await Expect(submit).ToBeEnabledAsync(new() { Timeout = 5000 });
            await submit.ClickAsync();

            // R-74: the dialog closes at once on the projects list and the deletion runs in the background, its tile
            // showing it until the project is gone. The deployed baseline (V-1 gate) may still end the deletion in its
            // dialog (R-50), whose single Close button leads back to the list.
            if (NewSinceDeployedBaselineAttribute.TargetIsPayloadOnlyPrevious)
            {
                var closeReport = deleteDialog.Locator(".dialog-footer").GetByRole(AriaRole.Button, new() { Name = "Close", Exact = true });
                var createOnList = Page.Locator(".omni-page-header__actions").GetByRole(AriaRole.Button, new() { Name = "Create", Exact = true });
                await Expect(closeReport.Or(createOnList)).ToBeVisibleAsync(new() { Timeout = 30000 });
                if (await closeReport.IsVisibleAsync())
                    await closeReport.ClickAsync();
            }

            await Expect(deleteDialog).ToBeHiddenAsync(new() { Timeout = 10000 });
            await Expect(Page).ToHaveURLAsync(
                new System.Text.RegularExpressions.Regex(@"/projects/?$"),
                new() { Timeout = 10000 });
            await Expect(Page.Locator("a.project-card-name").Filter(new() { HasText = projectName }))
                .ToHaveCountAsync(0, new() { Timeout = 30000 });
        }
        finally
        {
            // Failure-safe cleanup: if an assertion above interrupted the UI path after persistence,
            // remove the uniquely named probe through the authenticated browser session.
            await Page.EvaluateAsync(
                """
                async ({ backendUrl, projectName }) => {
                    const token = localStorage.getItem('aetheus_auth_token');
                    const headers = { 'Authorization': `Bearer ${token}` };
                    const list = await fetch(
                        `${backendUrl}/api/projects?page=1&pageSize=200&search=${encodeURIComponent(projectName)}`,
                        { headers });
                    if (!list.ok) throw new Error(`Project cleanup lookup failed: HTTP ${list.status}`);
                    const page = await list.json();
                    // R-74: a project whose background deletion already runs is left to it; deleting it again
                    // answers 409, which the browser logs as a console error and fails the test.
                    for (const project of page.items.filter(item => item.name === projectName && !item.deletionStartedAt)) {
                        const response = await fetch(`${backendUrl}/api/projects/${project.id}`, {
                            method: 'DELETE',
                            headers
                        });
                        // R-74: 202 starts the background deletion, 409 means one already runs.
                        if (response.status !== 202 && response.status !== 204 && response.status !== 404 && response.status !== 409)
                            throw new Error(`Project cleanup failed: HTTP ${response.status}`);
                    }
                }
                """,
                new { backendUrl = BackendUrl, projectName });
        }
    }

    /// <summary>D19-8: typing "ik" in the search field of the real page finds the project at once, in any case, without asking the
    /// server again, without losing the focus or the caret and without moving the clear control.</summary>
    [Test]
    [NewSinceDeployedBaseline("D19-8")]
    public async Task Projects_SearchTypedInTheRealField_FiltersAtOnce_KeepsFocus_AndNothingMoves()
    {
        var projectName = $"zz-Ikeiros-e2e-{Guid.NewGuid():N}"[..28];
        // The probe is created and removed through the API with the suite's own token, not through the page: the cleanup
        // then works whatever the page shows (about:blank, an error page, another origin) and never leaves the zz- dummy.
        using var api = CreateAuthenticatedApiClient();

        // A live push (a project changed, a pipeline run started or ended, an approval) reloads the list on its own: that
        // reload is the page following the server, not the typing. Each hub message the page receives is timed so that a
        // list read can be attributed to it; a read with no push before it can only come from the typing.
        var pushTimestamps = new System.Collections.Concurrent.ConcurrentQueue<long>();
        void WatchHub(object? sender, IWebSocket socket)
        {
            if (!socket.Url.Contains("/hubs/", StringComparison.Ordinal)) return;
            // Opening a hub connection (a first start or a reconnect) also reloads the list.
            pushTimestamps.Enqueue(System.Diagnostics.Stopwatch.GetTimestamp());
            // SignalR JSON protocol: an invocation from the server is a record of type 1; pings (type 6) change nothing.
            socket.FrameReceived += (_, frame) =>
            {
                if (frame.Text is { } text && text.Contains("\"type\":1", StringComparison.Ordinal))
                    pushTimestamps.Enqueue(System.Diagnostics.Stopwatch.GetTimestamp());
            };
        }
        Page.WebSocket += WatchHub;
        try
        {
            using (var created = await api.PostAsJsonAsync(
                $"{BackendUrl}/api/projects", new { name = projectName, description = "E2E search probe" }))
                created.EnsureSuccessStatusCode();

            await NavigateToAsync("projects");
            var search = Page.Locator("input.project-list-search");
            var clear = Page.Locator(".project-list-clear");
            var probeTile = Page.Locator("a.project-card-name").Filter(new() { HasText = projectName });
            await Expect(search).ToBeVisibleAsync(new() { Timeout = 30000 });
            await Expect(probeTile).ToBeVisibleAsync(new() { Timeout = 30000 });
            await Expect(clear).ToBeDisabledAsync();
            var clearBefore = await clear.BoundingBoxAsync();
            var searchBefore = await search.BoundingBoxAsync();
            Assert.That(clearBefore, Is.Not.Null);
            Assert.That(searchBefore, Is.Not.Null);

            var listReadTimestamps = new System.Collections.Concurrent.ConcurrentQueue<long>();
            void CountProjectReads(object? sender, IRequest request)
            {
                if (request.Method == "GET" && request.Url.Contains("/api/projects", StringComparison.Ordinal)
                    && !request.Url.Contains("/api/projects/", StringComparison.Ordinal))
                    listReadTimestamps.Enqueue(System.Diagnostics.Stopwatch.GetTimestamp());
            }
            Page.Request += CountProjectReads;
            try
            {
                // A push reaches the list through a trailing coalescer of one second (Projects.razor.cs): a read up to that
                // long after a push, with margin, is the push's. Only a typing window with a list read and no push in or
                // just before it fails; a window spoiled by a push is typed again, at most three times.
                var pushReach = System.Diagnostics.Stopwatch.Frequency * 3;
                const int maxWindows = 3;
                for (var window = 1; ; window++)
                {
                    var readsBefore = listReadTimestamps.Count;

                    await search.ClickAsync();
                    // Key by key, as a person types: "I" then "K" in capitals must find the same project as "ik".
                    await search.PressSequentiallyAsync("IK", new() { Delay = 80 });

                    await Expect(probeTile).ToBeVisibleAsync(new() { Timeout = 5000 });
                    // Every tile left has "ik" in its name or its description; a tile without it would be a filter that does nothing.
                    var shownTexts = await Page.EvaluateAsync<string[]>(
                        """
                        () => [...document.querySelectorAll("[data-testid='project-item']")].map(tile =>
                            (tile.querySelector(".project-card-name")?.textContent ?? "") + " " + (tile.querySelector(".project-card-desc")?.textContent ?? ""))
                        """);
                    Assert.That(shownTexts, Is.Not.Empty);
                    Assert.That(shownTexts.All(text => text.Contains("ik", StringComparison.OrdinalIgnoreCase)), Is.True, string.Join(" / ", shownTexts));

                    // The focus and the caret stay in the field: the next characters land in it.
                    await Expect(search).ToBeFocusedAsync();
                    await Page.Keyboard.PressAsync("Backspace");
                    await Expect(search).ToHaveValueAsync("I");
                    await Page.Keyboard.TypeAsync("k");
                    await Expect(search).ToHaveValueAsync("Ik");
                    await Expect(search).ToBeFocusedAsync();

                    // The clear control did not move, and is now usable; the field kept its place and its height.
                    await Expect(clear).ToBeEnabledAsync();
                    var clearAfter = await clear.BoundingBoxAsync();
                    var searchAfter = await search.BoundingBoxAsync();
                    Assert.That(clearAfter!.X, Is.EqualTo(clearBefore!.X).Within(0.5));
                    Assert.That(clearAfter.Y, Is.EqualTo(clearBefore.Y).Within(0.5));
                    Assert.That(searchAfter!.Y, Is.EqualTo(searchBefore!.Y).Within(0.5));
                    Assert.That(searchAfter.Height, Is.EqualTo(searchBefore.Height).Within(0.5));

                    var readsInWindow = listReadTimestamps.Skip(readsBefore).ToList();
                    if (readsInWindow.Count == 0)
                        break;

                    // No project list may be asked of the server because of the typing: every read seen here must
                    // follow a live push closely enough to be its reload.
                    var pushes = pushTimestamps.ToList();
                    var unexplained = readsInWindow.Count(read => !pushes.Any(push => push <= read && read - push <= pushReach));
                    Assert.That(unexplained, Is.Zero,
                        $"{unexplained} project list read(s) while typing with no live push before them.");
                    Assert.That(window, Is.LessThan(maxWindows),
                        $"Live pushes reloaded the list during each of {maxWindows} typing windows; no quiet window could be observed.");

                    await TestContext.Out.WriteLineAsync(
                        $"D19-8 typing window {window} spoiled by a live push ({readsInWindow.Count} list read(s), all after a push); typing again.");
                    // Back to the empty field, its layout the one measured, then let the push's reload end before typing again.
                    await search.ClickAsync();
                    await Page.Keyboard.PressAsync("Control+A");
                    await Page.Keyboard.PressAsync("Delete");
                    await Expect(search).ToHaveValueAsync(string.Empty);
                    await Expect(clear).ToBeDisabledAsync();
                    await Page.WaitForTimeoutAsync(1500);
                }
            }
            finally
            {
                Page.Request -= CountProjectReads;
            }

            await clear.ClickAsync();
            await Expect(search).ToHaveValueAsync(string.Empty);
            await Expect(clear).ToBeDisabledAsync();
        }
        finally
        {
            Page.WebSocket -= WatchHub;
            await DeleteProbeProjectsAsync(api, projectName);
        }
    }

    /// <summary>Removes every project named <paramref name="projectName"/> whose deletion has not started yet; a deletion
    /// already running (409, recette R-74) or a project already gone (404) is fine.</summary>
    private static async Task DeleteProbeProjectsAsync(HttpClient api, string projectName)
    {
        var page = await api.GetFromJsonAsync<ProjectPageEvidence>(
            $"{BackendUrl}/api/projects?page=1&pageSize=200&search={Uri.EscapeDataString(projectName)}")
            ?? throw new InvalidOperationException("The project cleanup lookup returned no page.");
        foreach (var project in page.Items.Where(item => item.Name == projectName && item.DeletionStartedAt is null))
        {
            using var response = await api.DeleteAsync($"{BackendUrl}/api/projects/{project.Id}");
            if (response.StatusCode is not (System.Net.HttpStatusCode.Accepted or System.Net.HttpStatusCode.NoContent
                or System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Conflict))
                throw new InvalidOperationException($"Project cleanup failed: HTTP {(int)response.StatusCode}");
        }
    }

    /// <summary>An HTTP client carrying the suite's administrator token, read from the authenticated state of the global setup.</summary>
    private static HttpClient CreateAuthenticatedApiClient()
    {
        var http = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true
        });
        using var storageState = JsonDocument.Parse(E2EAuthSession.StorageStateJson
            ?? throw new InvalidOperationException("The E2E global setup did not create the authenticated state."));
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

    [Test]
    [NewSinceDeployedBaseline("R-455")]
    public async Task TotoMonitoring_ShowsPersistedTelemetryAudienceAndPerformance()
    {
        var evidence = await SeedTotoMonitoringEvidenceAsync();

        await NavigateToAsync($"projects/{evidence.ProjectId}/monitoring?tab=telemetry");
        // A project section uses its section title and a linked project ancestor in the breadcrumb.
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "Monitoring", Exact = true }))
            .ToBeVisibleAsync(new() { Timeout = 10000 });
        // The trail is OmniPageHeader's own, an OmniBreadcrumb navigation landmark named by OE.
        var projectCrumb = Page.GetByRole(AriaRole.Navigation, new() { Name = "Breadcrumb", Exact = true })
            .GetByRole(AriaRole.Link, new() { Name = evidence.ProjectName, Exact = true });
        await Expect(projectCrumb).ToBeVisibleAsync(new() { Timeout = 10000 });
        await Expect(projectCrumb).ToHaveAttributeAsync("href", $"/projects/{evidence.ProjectId}/overview");
        // The "Telemetry" heading was removed on purpose (R-23): the telemetry panel is now identified by its
        // application picker field, which only renders once the project's telemetry is loaded.
        await Expect(Page.GetByTestId("telemetry-app-field"))
            .ToBeVisibleAsync(new() { Timeout = 10000 });

        var applicationDropdown = Page.Locator("select.omni-drop-down").First;
        await applicationDropdown.SelectOptionAsync(new SelectOptionValue { Label = evidence.ApplicationName });
        await Expect(applicationDropdown).ToHaveValueAsync(new System.Text.RegularExpressions.Regex(".+"));

        await Expect(Page.GetByText("Unique visitors today", new() { Exact = true }))
            .ToBeVisibleAsync(new() { Timeout = 10000 });
        await Expect(Page.GetByText("Browser performance samples (30 days)", new() { Exact = true }))
            .ToBeVisibleAsync();
        await Expect(Page.GetByText("Average browser navigation", new() { Exact = true }))
            .ToBeVisibleAsync();

        // Top-page telemetry has its own dedicated test so this scenario remains applicable to a
        // preceding release without that tab.

        // Open the Performance metric disclosure before inspecting its lazily rendered chart.
        await Page.GetByRole(AriaRole.Tab, new() { Name = "Performance", Exact = true }).ClickAsync();
        await Page.Locator("summary.omni-fieldset__summary", new() { HasText = "Explore a metric" }).ClickAsync();
        var metricChart = Page.Locator(".omni-chart:visible").First;
        await Expect(metricChart.GetByRole(AriaRole.Img, new() { Name = "aetheus.e2e.real.browser", Exact = true }))
            .ToBeVisibleAsync(new() { Timeout = 10000 });
        await Expect(metricChart).ToBeVisibleAsync(new() { Timeout = 10000 });

        await Page.GetByRole(AriaRole.Tab, new() { Name = "Logs", Exact = true }).ClickAsync();
        await Expect(Page.GetByText(evidence.LogMarker, new() { Exact = true }))
            .ToBeVisibleAsync(new() { Timeout = 10000 });
    }

    [Test]
    [NewSinceDeployedBaseline("R-355")]
    public async Task TotoMonitoring_TopPagesHaveTheirOwnTelemetryTab()
    {
        var evidence = await SeedTotoMonitoringEvidenceAsync();

        await NavigateToAsync($"projects/{evidence.ProjectId}/monitoring?tab=telemetry");
        var applicationDropdown = Page.Locator("select.omni-drop-down").First;
        await Expect(applicationDropdown).ToBeVisibleAsync(new() { Timeout = 10000 });
        await applicationDropdown.SelectOptionAsync(new SelectOptionValue { Label = evidence.ApplicationName });
        await Expect(Page.GetByText("Unique visitors today", new() { Exact = true }))
            .ToBeVisibleAsync(new() { Timeout = 10000 });

        await Page.GetByRole(AriaRole.Tab, new() { Name = "Top pages", Exact = true }).ClickAsync();
        // The Visitors tab now also lists each visitor's entry page (R-22), so the route is scoped to the Top pages panel.
        await Expect(Page.GetByRole(AriaRole.Tabpanel, new() { Name = "Top pages" })
                .GetByText("/e2e/real-observability", new() { Exact = true }))
            .ToBeVisibleAsync(new() { Timeout = 10000 });
    }

    private static object RouteGauge(string name, string unit, double value, long timeUnixNano) => new
    {
        name,
        unit,
        gauge = new
        {
            dataPoints = new[]
            {
                new
                {
                    asDouble = value,
                    timeUnixNano = timeUnixNano.ToString(),
                    attributes = new[]
                    {
                        new { key = "http.route", value = new { stringValue = "/e2e/real-performance" } },
                        new { key = "http.request.method", value = new { stringValue = "GET" } }
                    }
                }
            }
        }
    };

    private static async Task<TotoMonitoringEvidence> SeedTotoMonitoringEvidenceAsync()
    {
        using var http = CreateAuthenticatedApiClient();

        var projects = await http.GetFromJsonAsync<ProjectPageEvidence>(
            $"{BackendUrl}/api/projects?page=1&pageSize=200&search=Toto");
        var project = projects?.Items.FirstOrDefault(item =>
                item.Name.Contains("Toto", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("The seeded Toto project was not found.");
        var apps = await http.GetFromJsonAsync<List<MonitoredAppEvidence>>(
            $"{BackendUrl}/api/appmonitoring/projects/{project.Id}/apps");
        var app = apps?.FirstOrDefault(item => item.Name == "toto-accept")
            ?? throw new InvalidOperationException("Toto's monitored application 'toto-accept' was not found.");

        using var keyResponse = await http.PostAsync(
            $"{BackendUrl}/api/appmonitoring/apps/{app.Id}/ingest-key",
            content: null);
        keyResponse.EnsureSuccessStatusCode();
        var ingestKey = await keyResponse.Content.ReadFromJsonAsync<IngestKeyEvidence>()
            ?? throw new InvalidOperationException("An ingestion key was not returned.");
        ArgumentException.ThrowIfNullOrWhiteSpace(ingestKey.Key);

        using var configurationResponse = await http.PutAsJsonAsync(
            $"{BackendUrl}/api/appmonitoring/apps/{app.Id}/web-analytics/configuration",
            new
            {
                enabled = true,
                publicIngestEnabled = true,
                siteId = app.Name,
                allowedOrigins = new[] { "https://e2e.aetheus.invalid" },
                storageBudgetBytes = 104_857_600
            });
        configurationResponse.EnsureSuccessStatusCode();
        var configuration = await configurationResponse.Content
            .ReadFromJsonAsync<WebAnalyticsConfigurationEvidence>()
            ?? throw new InvalidOperationException("Web analytics configuration was not returned.");
        Assert.That(configuration.PseudonymKeyVersion, Is.GreaterThan(0));

        var now = DateTimeOffset.UtcNow;
        var nowNanos = now.ToUnixTimeMilliseconds() * 1_000_000L;
        await SendIngestAsync(
            "api/ingest/otlp/v1/metrics",
            new
            {
                resourceMetrics = new[]
                {
                    new
                    {
                        scopeMetrics = new[]
                        {
                            new
                            {
                                metrics = new[]
                                {
                                    new
                                    {
                                        name = "aetheus.e2e.real.browser",
                                        unit = "ms",
                                        gauge = new
                                        {
                                            dataPoints = new[]
                                            {
                                                new { asDouble = 187, timeUnixNano = (nowNanos - 1_000_000_000L).ToString() },
                                                new { asDouble = 191, timeUnixNano = nowNanos.ToString() }
                                            }
                                        }
                                    },
                                    // Aetheus.Telemetry's per-route gauges: the Performance tab only offers its
                                    // metric explorer once a route measurement exists (R-26).
                                    RouteGauge("aetheus.http.server.request.count", "1", 12, nowNanos),
                                    RouteGauge("aetheus.http.server.request.duration.p50", "ms", 40, nowNanos),
                                    RouteGauge("aetheus.http.server.request.duration.p95", "ms", 120, nowNanos),
                                    RouteGauge("aetheus.http.server.request.duration.p99", "ms", 150, nowNanos),
                                    RouteGauge("aetheus.http.server.request.duration.max", "ms", 190, nowNanos)
                                }
                            }
                        }
                    }
                }
            });

        var logMarker = $"toto-e2e-real-{Guid.NewGuid():N}";
        await SendIngestAsync(
            "api/ingest/otlp/v1/logs",
            new
            {
                resourceLogs = new[]
                {
                    new
                    {
                        scopeLogs = new[]
                        {
                            new
                            {
                                logRecords = new[]
                                {
                                    new
                                    {
                                        timeUnixNano = nowNanos.ToString(),
                                        severityNumber = 9,
                                        severityText = "Information",
                                        body = new { stringValue = logMarker }
                                    }
                                }
                            }
                        }
                    }
                }
            });

        var seed = Guid.NewGuid().ToString("N");
        var daily = Hash($"daily:{seed}");
        var weekly = Hash($"weekly:{seed}");
        var monthly = Hash($"monthly:{seed}");
        var session = Hash($"session:{seed}");
        await SendIngestAsync("api/ingest/visitors", new { visitorId = daily });
        await SendIngestAsync(
            "api/ingest/web-analytics/v1/events",
            new[]
            {
                new WebAnalyticsEventEvidence
                {
                    SchemaVersion = 1,
                    ApplicationId = app.Id,
                    SiteId = app.Name,
                    EventId = Guid.NewGuid(),
                    OccurredAtUtc = now.UtcDateTime,
                    Kind = "page_view",
                    Route = "/e2e/real-observability",
                    DailyPseudonym = daily,
                    WeeklyPseudonym = weekly,
                    MonthlyPseudonym = monthly,
                    SessionPseudonym = session,
                    KeyVersion = configuration.PseudonymKeyVersion
                },
                new WebAnalyticsEventEvidence
                {
                    SchemaVersion = 1,
                    ApplicationId = app.Id,
                    SiteId = app.Name,
                    EventId = Guid.NewGuid(),
                    OccurredAtUtc = now.UtcDateTime,
                    Kind = "browser_performance",
                    Route = "/e2e/real-observability",
                    DurationMs = 187,
                    DailyPseudonym = daily,
                    WeeklyPseudonym = weekly,
                    MonthlyPseudonym = monthly,
                    SessionPseudonym = session,
                    KeyVersion = configuration.PseudonymKeyVersion
                }
            });

        return new TotoMonitoringEvidence(project.Id, project.Name, app.Name, logMarker);

        async Task SendIngestAsync(string path, object payload)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{BackendUrl}/{path}")
            {
                Content = JsonContent.Create(payload)
            };
            request.Headers.Add("x-aetheus-ingest-key", ingestKey.Key);
            using var response = await http.SendAsync(request);
            response.EnsureSuccessStatusCode();
        }

        static string Hash(string value) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))
                .ToLowerInvariant();
    }

    private sealed record TotoMonitoringEvidence(
        int ProjectId,
        string ProjectName,
        string ApplicationName,
        string LogMarker);

    private sealed record ProjectPageEvidence
    {
        public List<ProjectEvidence> Items { get; init; } = [];
    }

    private sealed record ProjectEvidence
    {
        public int Id { get; init; }
        public string Name { get; init; } = string.Empty;
        public DateTime? DeletionStartedAt { get; init; }
    }

    private sealed record MonitoredAppEvidence
    {
        public int Id { get; init; }
        public string Name { get; init; } = string.Empty;
    }

    private sealed record IngestKeyEvidence
    {
        public string Key { get; init; } = string.Empty;
    }

    private sealed record WebAnalyticsConfigurationEvidence
    {
        public int PseudonymKeyVersion { get; init; }
    }

    private sealed record WebAnalyticsEventEvidence
    {
        public int SchemaVersion { get; init; }
        public int ApplicationId { get; init; }
        public string SiteId { get; init; } = string.Empty;
        public Guid EventId { get; init; }
        public DateTime OccurredAtUtc { get; init; }
        public string Kind { get; init; } = string.Empty;
        public string Route { get; init; } = string.Empty;
        public int? DurationMs { get; init; }
        public string DailyPseudonym { get; init; } = string.Empty;
        public string WeeklyPseudonym { get; init; } = string.Empty;
        public string MonthlyPseudonym { get; init; } = string.Empty;
        public string SessionPseudonym { get; init; } = string.Empty;
        public int KeyVersion { get; init; }
    }
}
