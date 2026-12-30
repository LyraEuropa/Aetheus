// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.Front.Tests.Helpers;

/// <summary>Every operator of the in-memory grid filter, on text, numbers and dates.</summary>
public sealed class GridClientFilterTests
{
    private static GridFilterDescriptor Filter(LyraDataGridFilterOperator op, object? value) => new("Column", value, op);

    [Theory]
    [InlineData(LyraDataGridFilterOperator.Equals, "alpha", true)]
    [InlineData(LyraDataGridFilterOperator.Equals, "ALPHA", true)]
    [InlineData(LyraDataGridFilterOperator.Equals, "beta", false)]
    [InlineData(LyraDataGridFilterOperator.NotEquals, "beta", true)]
    [InlineData(LyraDataGridFilterOperator.NotEquals, "alpha", false)]
    [InlineData(LyraDataGridFilterOperator.GreaterThan, "aaa", true)]
    [InlineData(LyraDataGridFilterOperator.GreaterThan, "alpha", false)]
    [InlineData(LyraDataGridFilterOperator.GreaterThanOrEquals, "alpha", true)]
    [InlineData(LyraDataGridFilterOperator.GreaterThanOrEquals, "zzz", false)]
    [InlineData(LyraDataGridFilterOperator.LessThan, "zzz", true)]
    [InlineData(LyraDataGridFilterOperator.LessThan, "alpha", false)]
    [InlineData(LyraDataGridFilterOperator.LessThanOrEquals, "alpha", true)]
    [InlineData(LyraDataGridFilterOperator.LessThanOrEquals, "aaa", false)]
    [InlineData(LyraDataGridFilterOperator.StartsWith, "AL", true)]
    [InlineData(LyraDataGridFilterOperator.StartsWith, "ph", false)]
    [InlineData(LyraDataGridFilterOperator.EndsWith, "HA", true)]
    [InlineData(LyraDataGridFilterOperator.EndsWith, "al", false)]
    [InlineData(LyraDataGridFilterOperator.Contains, "LPH", true)]
    [InlineData(LyraDataGridFilterOperator.Contains, "xyz", false)]
    [InlineData(LyraDataGridFilterOperator.DoesNotContain, "xyz", true)]
    [InlineData(LyraDataGridFilterOperator.DoesNotContain, "lph", false)]
    public void Text_IsComparedWithoutCase(LyraDataGridFilterOperator op, string expected, bool matches) =>
        Assert.Equal(matches, GridClientFilter.Matches("alpha", Filter(op, expected)));

    [Theory]
    [InlineData(LyraDataGridFilterOperator.Equals, "10", true)]
    [InlineData(LyraDataGridFilterOperator.GreaterThan, "9", true)]
    [InlineData(LyraDataGridFilterOperator.GreaterThan, "10", false)]
    [InlineData(LyraDataGridFilterOperator.LessThan, "100", true)]
    [InlineData(LyraDataGridFilterOperator.LessThanOrEquals, "10", true)]
    [InlineData(LyraDataGridFilterOperator.GreaterThanOrEquals, "11", false)]
    public void Numbers_AreComparedAsNumbersNotText(LyraDataGridFilterOperator op, string expected, bool matches) =>
        Assert.Equal(matches, GridClientFilter.Matches(10, Filter(op, expected)));

    [Fact]
    public void ANumberAgainstAFilterThatIsNotANumber_NeverMatches() =>
        Assert.False(GridClientFilter.Matches(10, Filter(LyraDataGridFilterOperator.Equals, "ten")));

    [Theory]
    [InlineData(LyraDataGridFilterOperator.GreaterThan, "2026-01-01", true)]
    [InlineData(LyraDataGridFilterOperator.LessThan, "2026-01-01", false)]
    [InlineData(LyraDataGridFilterOperator.Equals, "2026-03-05", true)]
    public void Dates_AreComparedAsDates(LyraDataGridFilterOperator op, string expected, bool matches)
    {
        var date = new DateTime(2026, 3, 5, 0, 0, 0, DateTimeKind.Unspecified);

        Assert.Equal(matches, GridClientFilter.Matches(date, Filter(op, expected)));
        Assert.False(GridClientFilter.Matches(date, Filter(op, "not a date")));
    }

    [Fact]
    public void DatesWithAnOffset_AreComparedAsInstants()
    {
        var instant = new DateTimeOffset(2026, 3, 5, 12, 0, 0, TimeSpan.Zero);

        Assert.True(GridClientFilter.Matches(instant, Filter(LyraDataGridFilterOperator.GreaterThan, "2026-03-05T11:00:00+00:00")));
        Assert.False(GridClientFilter.Matches(instant, Filter(LyraDataGridFilterOperator.LessThan, "2026-03-05T11:00:00+00:00")));
        Assert.False(GridClientFilter.Matches(instant, Filter(LyraDataGridFilterOperator.LessThan, "not a date")));
    }

    [Fact]
    public void NullAndEmptyOperators_LookAtTheValueNotTheFilterText()
    {
        Assert.True(GridClientFilter.Matches(null, Filter(LyraDataGridFilterOperator.IsNull, null)));
        Assert.False(GridClientFilter.Matches("x", Filter(LyraDataGridFilterOperator.IsNull, null)));
        Assert.True(GridClientFilter.Matches("x", Filter(LyraDataGridFilterOperator.IsNotNull, null)));
        Assert.False(GridClientFilter.Matches(null, Filter(LyraDataGridFilterOperator.IsNotNull, null)));
        Assert.True(GridClientFilter.Matches(string.Empty, Filter(LyraDataGridFilterOperator.IsEmpty, null)));
        Assert.True(GridClientFilter.Matches(null, Filter(LyraDataGridFilterOperator.IsEmpty, null)));
        Assert.False(GridClientFilter.Matches("x", Filter(LyraDataGridFilterOperator.IsEmpty, null)));
        Assert.True(GridClientFilter.Matches("x", Filter(LyraDataGridFilterOperator.IsNotEmpty, null)));
        Assert.False(GridClientFilter.Matches(string.Empty, Filter(LyraDataGridFilterOperator.IsNotEmpty, null)));
    }

    [Fact]
    public void ABlankFilterText_KeepsEveryRow_ButANullValueFailsAComparison()
    {
        Assert.True(GridClientFilter.Matches("x", Filter(LyraDataGridFilterOperator.Contains, string.Empty)));
        Assert.True(GridClientFilter.Matches(null, Filter(LyraDataGridFilterOperator.Contains, null)));
        Assert.False(GridClientFilter.Matches(null, Filter(LyraDataGridFilterOperator.Contains, "x")));
    }

    [Fact]
    public void MultiValuedOperators_MatchAnyOfTheListedValues()
    {
        var values = $"alpha{Aetheus.Shared.Components.Shared.GridFilter.ListSeparator}beta";

        Assert.True(GridClientFilter.Matches("ALPHA", Filter(LyraDataGridFilterOperator.In, values)));
        Assert.False(GridClientFilter.Matches("gamma", Filter(LyraDataGridFilterOperator.In, values)));
        Assert.True(GridClientFilter.Matches("gamma", Filter(LyraDataGridFilterOperator.NotIn, values)));
        Assert.False(GridClientFilter.Matches("beta", Filter(LyraDataGridFilterOperator.NotIn, values)));
    }

    [Fact]
    public void ASecondCondition_NarrowsTheFirst()
    {
        var range = new GridFilterDescriptor(
            "Column", "5", LyraDataGridFilterOperator.GreaterThanOrEquals,
            LyraDataGridFilterOperator.LessThanOrEquals, "9");

        Assert.True(GridClientFilter.Matches(7, range));
        Assert.False(GridClientFilter.Matches(4, range));
        Assert.False(GridClientFilter.Matches(10, range));
    }

    [Fact]
    public void AnUnknownOperator_IsRefusedRatherThanIgnored()
    {
        var unknown = (LyraDataGridFilterOperator)int.MaxValue;

        Assert.Throws<ArgumentOutOfRangeException>(() => GridClientFilter.Matches("x", Filter(unknown, "x")));
    }

    [Fact]
    public void Numbers_UseTheInvariantCulture()
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("fr-FR");
        try
        {
            Assert.True(GridClientFilter.Matches(1.5m, Filter(LyraDataGridFilterOperator.Equals, "1.5")));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }
}
