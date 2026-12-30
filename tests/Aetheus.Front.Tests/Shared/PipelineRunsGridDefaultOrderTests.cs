// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Front.Components.Shared;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using NSubstitute;

namespace Aetheus.Front.Tests.Shared;

/// <summary>
/// D23-1: a runs grid opens with the runs in progress first, then the most recently finished, whatever sort the user chose on an
/// earlier visit; a click on a column then sorts plainly. Through the real preference chain: LE's <c>PersistGridState</c>,
/// <see cref="ApiPreferenceStore"/> and the per-user API, which is where a chosen sort used to come back from.
/// </summary>
public sealed class PipelineRunsGridDefaultOrderTests : BunitContext
{
    private const int AliceId = 11;
    private static readonly DateTime Now = new(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan RenderWait = TimeSpan.FromSeconds(10);

    private const string Key = "omni.grid.pipeline-runs";
    private const string SortedByCompleted = """{"version":4,"filters":{},"sorts":[{"key":"CompletedAt","descending":true}],"columnWidths":{}}""";
    private const string OnlyRunFour = """{"version":4,"filters":{"BuildNumber":{"operator":1,"value":"4","logicalOperator":0,"secondOperator":0,"secondValue":""}},"sorts":[],"columnWidths":{}}""";

    private readonly AuthStateProvider _auth;
    private readonly PerUserPreferenceServer _server;

    private LyraPreferences Preferences => Services.GetRequiredService<LyraPreferences>();

    public PipelineRunsGridDefaultOrderTests()
    {
        var handler = BunitTestHelper.RegisterServices(this, authenticated: false);
        Services.AddSingleton<IJSRuntime>(new PreferenceStorageBrowser(JSInterop.JSRuntime));
        _auth = new AuthStateProvider(Substitute.For<IJSRuntime>(), NullLogger<AuthStateProvider>.Instance);
        Services.AddSingleton(_auth);
        _server = new PerUserPreferenceServer(() => _auth.UserId, handler);
        Services.AddSingleton(new ApiClient(new HttpClient(_server) { BaseAddress = new Uri("http://test/") }));
        Services.AddLyraEuropaPreferences<ApiPreferenceStore>(options =>
        {
            options.SyncInterval = Timeout.InfiniteTimeSpan;
            options.PersistGridState = true;
        });
        // The application's own preferences read the same LE cache as the grids do (FrontHostSetup).
        Services.AddScoped<IUserPreferences, UserPreferences>();
    }

    private static string Token(int userId, string name)
    {
        static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var claims = new Dictionary<string, object>
        {
            ["unique_name"] = name,
            ["nameid"] = userId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["exp"] = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()
        };
        return $"{Encode("{\"alg\":\"HS256\"}"u8.ToArray())}.{Encode(JsonSerializer.SerializeToUtf8Bytes(claims))}.sig";
    }

    private static PipelineRunDto Run(int number, PipelineStatus status, DateTime startedAt, DateTime? completedAt = null) => new()
    {
        Id = number,
        BuildNumber = number,
        PipelineId = 1,
        PipelineName = "pipeline",
        Status = status,
        StartedAt = startedAt,
        CompletedAt = completedAt
    };

    // 1 is running, 2 waits for an approval; 3, 4 and 5 are finished, and their start order differs from their end order.
    private static List<PipelineRunDto> Runs() =>
    [
        Run(3, PipelineStatus.Success, Now.AddHours(-3), Now.AddHours(-2.5)),
        Run(1, PipelineStatus.Running, Now.AddMinutes(-20)),
        Run(4, PipelineStatus.Failed, Now.AddHours(-9), Now.AddHours(-1)),
        Run(2, PipelineStatus.WaitingForApproval, Now.AddHours(-6)),
        Run(5, PipelineStatus.Success, Now.AddHours(-2), Now.AddHours(-1.5))
    ];

    private static readonly int[] DefaultOrder = [1, 2, 4, 5, 3];

    private async Task<IRenderedComponent<PipelineRunsGrid>> OpenPageAsync(int expectedRows = 5)
    {
        if (!_auth.UserId.HasValue)
            await _auth.LoginAsync(Token(AliceId, "alice"));
        Services.GetRequiredService<NavigationManager>().NavigateTo("/");
        var cut = Render<PipelineRunsGrid>(parameters => parameters.Add(component => component.Items, Runs()));
        cut.WaitForAssertion(() => Assert.Equal(expectedRows, RowNumbers(cut).Count), RenderWait);
        return cut;
    }

    private static List<int> RowNumbers(IRenderedComponent<PipelineRunsGrid> cut) =>
        cut.FindAll("tr[data-lyra-row-index] td.pipeline-run-id-column a")
            .Select(link => int.Parse(link.TextContent.Trim().TrimStart('#'), System.Globalization.CultureInfo.InvariantCulture))
            .ToList();

    private static void AssertRows(IRenderedComponent<PipelineRunsGrid> cut, params int[] expected) =>
        cut.WaitForAssertion(() => Assert.Equal(expected, RowNumbers(cut)), RenderWait);

    /// <summary>The rows once every state from elsewhere has been applied: LE applies it without the preferences waiting for it.</summary>
    private static async Task AssertRowsStayAsync(IRenderedComponent<PipelineRunsGrid> cut, params int[] expected)
    {
        for (var turn = 0; turn < 20; turn++)
        {
            await cut.InvokeAsync(() => Task.Delay(10, Xunit.TestContext.Current.CancellationToken));
        }
        Assert.Equal(expected, RowNumbers(cut));
    }

    private static Task ClickCompletedHeaderAsync(IRenderedComponent<PipelineRunsGrid> cut) =>
        cut.InvokeAsync(() => cut.Find("th[data-lyra-col='CompletedAt'] button.lyra-data-grid__sort").Click());

    [Fact]
    public async Task OnOpening_TheRunsInProgressComeFirst_ThenTheMostRecentlyFinished()
    {
        var cut = await OpenPageAsync();

        AssertRows(cut, DefaultOrder);
    }

    [Fact]
    public async Task ALiveUpdate_KeepsTheRunsInProgressFirst()
    {
        var cut = await OpenPageAsync();
        AssertRows(cut, DefaultOrder);

        // 1 has finished and 6 has started.
        var updated = Runs();
        updated[1] = Run(1, PipelineStatus.Success, Now.AddMinutes(-20), Now);
        updated.Add(Run(6, PipelineStatus.Pending, Now));
        cut.Render(parameters => parameters.Add(component => component.Items, updated));

        AssertRows(cut, 6, 2, 1, 4, 5, 3);
    }

    [Fact]
    public async Task ClickingCompleted_SortsPlainlyBothWays_WithoutKeepingTheRunsInProgressOnTop()
    {
        var cut = await OpenPageAsync();

        await ClickCompletedHeaderAsync(cut);
        // Ascending: a run without an end date counts before every end date.
        AssertRows(cut, 1, 2, 3, 5, 4);

        await ClickCompletedHeaderAsync(cut);
        AssertRows(cut, 4, 5, 3, 1, 2);
    }

    [Fact]
    public async Task OpeningThePageAgain_AfterASortByCompleted_BringsBackTheDefaultOrder()
    {
        var first = await OpenPageAsync();
        await ClickCompletedHeaderAsync(first);
        await ClickCompletedHeaderAsync(first);
        AssertRows(first, 4, 5, 3, 1, 2);
        await DisposeComponentsAsync();

        var second = await OpenPageAsync();

        AssertRows(second, DefaultOrder);
        Assert.Null(second.Find("th[data-lyra-col='CompletedAt']").GetAttribute("aria-sort"));
    }

    /// <summary>A sort saved on another device, by a version that still saved it, while this browser holds an older copy
    /// without one: LE opens on the copy, then applies what the server answers.</summary>
    [Fact]
    public async Task ASortSavedOnAnotherDevice_DoesNotComeBack_WhenThisBrowserHoldsAnOlderCopy()
    {
        await _auth.LoginAsync(Token(AliceId, "alice"));
        await Preferences.SetAsync(Key, JsonSerializer.Deserialize<JsonElement>("""{"version":4,"filters":{},"sorts":[],"columnWidths":{}}"""), Xunit.TestContext.Current.CancellationToken);
        _server.SeedRaw(AliceId, Key, SortedByCompleted, DateTimeOffset.UtcNow.AddMinutes(1));

        var cut = await OpenPageAsync();
        await cut.InvokeAsync(() => Preferences.SyncAsync(Xunit.TestContext.Current.CancellationToken));

        await AssertRowsStayAsync(cut, DefaultOrder);
    }

    [Fact]
    public async Task ASortLeftInThisBrowser_IsForgotten_AndTheFilterSavedSinceOnAnotherDeviceIsKept()
    {
        await _auth.LoginAsync(Token(AliceId, "alice"));
        await Preferences.SetAsync(Key, JsonSerializer.Deserialize<JsonElement>(SortedByCompleted), Xunit.TestContext.Current.CancellationToken);
        _server.SeedRaw(AliceId, Key, OnlyRunFour, DateTimeOffset.UtcNow.AddMinutes(1));

        var cut = await OpenPageAsync(expectedRows: 1);

        await AssertRowsStayAsync(cut, 4);
        Assert.Contains("BuildNumber", _server.Value(AliceId, Key), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AChosenSort_IsNeverSavedOnTheServer_AndHoldsWhenAnotherDeviceChangesTheFilters()
    {
        var cut = await OpenPageAsync();
        await ClickCompletedHeaderAsync(cut);
        await ClickCompletedHeaderAsync(cut);
        AssertRows(cut, 4, 5, 3, 1, 2);
        cut.WaitForAssertion(() => Assert.NotNull(_server.Value(AliceId, Key)), RenderWait);
        Assert.Null(RunsGridState.SortsOf(_server.Value(AliceId, Key)));

        _server.SeedRaw(AliceId, Key, """{"version":4,"filters":{},"sorts":[],"columnWidths":{"PipelineName":"321px"}}""",
            DateTimeOffset.UtcNow.AddMinutes(1));
        await cut.InvokeAsync(() => Preferences.SyncAsync(Xunit.TestContext.Current.CancellationToken));

        cut.WaitForAssertion(() => Assert.Contains("321px", cut.Markup, StringComparison.Ordinal), RenderWait);
        await AssertRowsStayAsync(cut, 4, 5, 3, 1, 2);
    }

    [Fact]
    public async Task AStateHoldingItsSortsTwice_OpensInTheDefaultOrder()
    {
        await _auth.LoginAsync(Token(AliceId, "alice"));
        _server.SeedRaw(AliceId, Key,
            """{"version":4,"filters":{},"sorts":[],"sorts":[{"key":"CompletedAt","descending":true}],"columnWidths":{}}""",
            DateTimeOffset.UtcNow);

        var cut = await OpenPageAsync();

        await AssertRowsStayAsync(cut, DefaultOrder);
    }

    [Fact]
    public async Task EveryRunInProgressIsListed_EvenBeyondTheNumberOfGroups()
    {
        await _auth.LoginAsync(Token(AliceId, "alice"));

        var one = Render<PipelineRunsGrid>(parameters => parameters
            .Add(component => component.Items, Runs()).Add(component => component.MaxGroups, 1));
        AssertRows(one, 1, 2);

        var three = Render<PipelineRunsGrid>(parameters => parameters
            .Add(component => component.Items, Runs()).Add(component => component.MaxGroups, 3));
        AssertRows(three, 1, 2, 4);
    }

    /// <summary>The script that keeps the other tabs' states away from a list on screen names the key the grid is saved under,
    /// and is loaded before Blazor, hence before the library listens.</summary>
    [Fact]
    public void TheOtherTabsListener_NamesTheRunsGridKey_AndIsLoadedBeforeBlazor()
    {
        var root = Aetheus.Front.Tests.Architecture.RepositoryScan.Root;
        var script = File.ReadAllText(Path.Combine(root, "src", "Aetheus.Front", "wwwroot", "js", "layout.js"));
        var index = File.ReadAllText(Path.Combine(root, "src", "Aetheus.Front", "wwwroot", "index.html"));

        Assert.Contains($"':{RunsGridState.PreferenceKey(RunsGridState.StateKeyPrefix)}'", script, StringComparison.Ordinal);
        Assert.InRange(index.IndexOf("js/layout.js", StringComparison.Ordinal), 0, index.IndexOf("_framework/blazor.webassembly", StringComparison.Ordinal));
    }
}
