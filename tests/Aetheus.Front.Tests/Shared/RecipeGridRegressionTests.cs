// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using LyraEuropa.Blazor.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Shared;

public class RecipeGridRegressionTests : BunitContext
{
    public RecipeGridRegressionTests() => BunitTestHelper.RegisterServices(this);

    private static DateTime LocalTime => new(2026, 9, 23, 14, 0, 0, DateTimeKind.Local);

    [Fact]
    public void DateBounds_AreConvertedFromBrowserTimeToUtc()
    {
        var start = LocalTime;
        var args = new GridLoadArgs
        {
            Filters = [new("Timestamp", start.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
            LyraDataGridFilterOperator.GreaterThanOrEquals, LyraDataGridFilterOperator.LessThan,
            start.AddHours(1).ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture))]
        };
        var filter = Assert.Single(args.ToApiFilters());
        Assert.Equal(start.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss'Z'", CultureInfo.InvariantCulture), filter.Value);
        Assert.Equal(start.AddHours(1).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss'Z'", CultureInfo.InvariantCulture), filter.SecondValue);
    }

    [Theory]
    [InlineData(LyraDataGridFilterOperator.Equals, 1)]
    [InlineData(LyraDataGridFilterOperator.GreaterThanOrEquals, 2)]
    [InlineData(LyraDataGridFilterOperator.NotIn, 1)]
    public void NumericFilters_RespectTheirOperator(LyraDataGridFilterOperator operation, int count)
    {
        var args = new GridLoadArgs { Filters = [new("Count", "1", operation)] };
        var rows = new[] { new { Count = 1 }, new { Count = 10 } };
        Assert.Equal(count, args.ToClientPage(rows).Count);
        Assert.Equal(count, args.ClientFilteredCount(rows));
    }

    [Fact]
    public void PipelineGrid_KeepsHeadersUnderOeLoadingBar_ThenShowsEmptyState()
    {
        var clock = new GridLoadingBarClock();
        Services.AddSingleton<TimeProvider>(clock);
        var cut = Render<PipelineRunsGrid>(p => p.Add(x => x.IsLoading, true));
        Assert.NotEmpty(cut.FindAll("thead th"));
        clock.LetTheLoadLast();
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(GridLoadingBarClock.ActiveBar)));
        Assert.Empty(cut.FindAll(".aetheus-loader"));
        Assert.Empty(cut.FindAll(".empty-state"));
        cut.Render(p => p.Add(x => x.IsLoading, false));
        Assert.Empty(cut.FindAll(GridLoadingBarClock.ActiveBar));
        clock.LetTheBarFinish();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".lyra-data-grid__progress")));
        Assert.NotEmpty(cut.FindAll(".lyra-data-grid__state"));
    }
}
