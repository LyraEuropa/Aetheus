// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using NSubstitute;

namespace Aetheus.Front.Tests.Shared;

/// <summary>
/// O-12: every grid keeps the user's sorts, filters and layout on the server, per user (R1-66), through the
/// real chain: LE's <c>PersistGridState</c> (the option FrontHostSetup turns on, FrontHostSetupTests), the
/// key LE derives from the route and the grid's id, <see cref="ApiPreferenceStore"/> and the per-user API,
/// played by <see cref="PerUserPreferenceServer"/>, which refuses a key outside the backend's alphabet.
/// </summary>
public sealed class AetheusDataGridStatePersistenceTests : BunitContext
{
    private const int AliceId = 11;
    private const int BobId = 22;

    // LE's key "omni.grid.route:/servers/*#id:main", as the API stores it (PreferenceKeyCodec).
    private const string StoredKey = "omni.grid.route:_sservers_s_a_hid:main";

    private readonly AuthStateProvider _auth;
    private readonly PerUserPreferenceServer _server;

    public AetheusDataGridStatePersistenceTests()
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
    }

    private sealed record Row(int Id, string Name, int Amount);

    private static readonly List<Row> Rows = [new(1, "alpha", 3), new(2, "beta", 1), new(3, "gamma", 2)];

    private static readonly RenderFragment Columns = builder =>
    {
        foreach (var property in new[] { nameof(Row.Name), nameof(Row.Amount) })
        {
            builder.OpenComponent<LyraDataGridColumn<Row>>(0);
            builder.AddAttribute(1, nameof(LyraDataGridColumn<Row>.Property), property);
            builder.AddAttribute(2, nameof(LyraDataGridColumn<Row>.Title), property);
            builder.CloseComponent();
        }
    };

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

    private IRenderedComponent<AetheusDataGrid<Row>> RenderGrid(string route)
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo(route);
        return Render<AetheusDataGrid<Row>>(parameters => parameters
            .Add(p => p.Data, Rows)
            .Add(p => p.Count, Rows.Count)
            .Add(p => p.ExportMarkdown, false)
            .AddUnmatched("Id", "main")
            .Add(p => p.Columns, Columns));
    }

    private static string[] Names(IRenderedComponent<AetheusDataGrid<Row>> grid) =>
        [.. grid.FindAll("tbody tr[data-lyra-row-index] td[data-lyra-col='Name']").Select(cell => cell.TextContent.Trim())];

    [Fact]
    public async Task SortingAGrid_SavesItsState_OnTheServer_ForTheSignedInUserOnly()
    {
        await _auth.LoginAsync(Token(AliceId, "alice"));
        var grid = RenderGrid("/servers/12");
        grid.WaitForAssertion(() => Assert.Equal(["alpha", "beta", "gamma"], Names(grid)));
        // The column chooser is hidden by default on every grid (user decisions 2026-11-28 and 2026-12-16): no separate
        // header bar above the column headers; the sort is saved all the same.
        var omni = grid.FindComponent<LyraDataGrid<Row>>().Instance;
        Assert.False(omni.AllowColumnFreeze);
        Assert.False(omni.ShowResetLayout);
        Assert.DoesNotContain(grid.FindComponents<LyraPopover>(), p => p.Instance.Class == "lyra-data-grid__chooser");

        await grid.InvokeAsync(() => grid.Find("thead th[data-lyra-col='Amount'] .lyra-data-grid__sort").Click());

        grid.WaitForAssertion(() => Assert.NotNull(_server.Value(AliceId, StoredKey)), BunitTestHelper.AsyncRenderWait);
        using var state = JsonDocument.Parse(_server.Value(AliceId, StoredKey)!);
        Assert.Equal("Amount", state.RootElement.GetProperty("sorts")[0].GetProperty("key").GetString());
        Assert.All(_server.Keys(AliceId), key => Assert.True(UserPreferenceRules.IsValidKey(key), key));
        Assert.Empty(_server.Keys(BobId));
    }

    [Fact]
    public async Task AStateSavedOnTheServer_IsReloaded_OnTheSameRouteOfAnotherRecord()
    {
        _server.Seed(AliceId, StoredKey, new { version = 3, sorts = new[] { new { key = "Amount", descending = true } } });
        await _auth.LoginAsync(Token(AliceId, "alice"));

        var grid = RenderGrid("/servers/34");

        grid.WaitForAssertion(() => Assert.Equal(["alpha", "gamma", "beta"], Names(grid)), BunitTestHelper.AsyncRenderWait);
        Assert.Contains(_server.Requests, request => request is { User: AliceId, Method: "GET" }
            && request.Path.EndsWith("/" + Uri.EscapeDataString(StoredKey), StringComparison.Ordinal));
    }
}
