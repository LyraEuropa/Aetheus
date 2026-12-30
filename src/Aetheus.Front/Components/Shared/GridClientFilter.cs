// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.Front.Components.Shared;

internal static class GridClientFilter
{
    public static bool Matches(object? value, GridFilterDescriptor filter) =>
        MatchesCondition(value, filter.Operator, filter.FilterValue?.ToString())
        && (filter.SecondOperator is not { } second || MatchesCondition(value, second, filter.SecondValue));

    private static bool MatchesCondition(object? value, LyraDataGridFilterOperator operation, string? expected)
    {
        var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        if (operation == LyraDataGridFilterOperator.IsNull) return value is null;
        if (operation == LyraDataGridFilterOperator.IsNotNull) return value is not null;
        if (operation == LyraDataGridFilterOperator.IsEmpty) return text.Length == 0;
        if (operation == LyraDataGridFilterOperator.IsNotEmpty) return text.Length > 0;
        if (string.IsNullOrEmpty(expected)) return true;
        if (LyraDataGridFilterValues.IsMultiValued(operation))
        {
            var found = LyraDataGridFilterValues.Split(expected).Contains(text, StringComparer.OrdinalIgnoreCase);
            return operation == LyraDataGridFilterOperator.In ? found : !found;
        }
        if (value is null) return false;
        return TryCompare(value, text, expected, out var comparison) && Evaluate(operation, comparison, text, expected);
    }

    /// <summary>Compares a typed value (date, date with offset, number) with the filter text parsed to the
    /// same type; any other value compares as text. False when the filter text does not parse.</summary>
    private static bool TryCompare(object value, string text, string expected, out int comparison) => value switch
    {
        DateTime date => TryCompareDate(date, expected, out comparison),
        DateTimeOffset offset => TryCompareOffset(offset, expected, out comparison),
        _ when IsNumber(value) => TryCompareNumber(value, expected, out comparison),
        _ => CompareText(text, expected, out comparison)
    };

    private static bool TryCompareDate(DateTime date, string expected, out int comparison)
    {
        var parsed = DateTime.TryParse(expected, CultureInfo.InvariantCulture, DateTimeStyles.None, out var bound);
        comparison = parsed ? date.CompareTo(bound) : 0;
        return parsed;
    }

    private static bool TryCompareOffset(DateTimeOffset offset, string expected, out int comparison)
    {
        var parsed = DateTimeOffset.TryParse(expected, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var bound);
        comparison = parsed ? offset.CompareTo(bound) : 0;
        return parsed;
    }

    private static bool TryCompareNumber(object value, string expected, out int comparison)
    {
        var parsed = decimal.TryParse(expected, NumberStyles.Float, CultureInfo.InvariantCulture, out var bound);
        comparison = parsed ? Convert.ToDecimal(value, CultureInfo.InvariantCulture).CompareTo(bound) : 0;
        return parsed;
    }

    private static bool CompareText(string text, string expected, out int comparison)
    {
        comparison = string.Compare(text, expected, StringComparison.OrdinalIgnoreCase);
        return true;
    }

    private static bool IsNumber(object value) =>
        value is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal;

    private static bool Evaluate(LyraDataGridFilterOperator operation, int comparison, string text, string expected) =>
        operation switch
        {
            LyraDataGridFilterOperator.Equals => comparison == 0,
            LyraDataGridFilterOperator.NotEquals => comparison != 0,
            LyraDataGridFilterOperator.GreaterThan => comparison > 0,
            LyraDataGridFilterOperator.GreaterThanOrEquals => comparison >= 0,
            LyraDataGridFilterOperator.LessThan => comparison < 0,
            LyraDataGridFilterOperator.LessThanOrEquals => comparison <= 0,
            LyraDataGridFilterOperator.StartsWith => text.StartsWith(expected, StringComparison.OrdinalIgnoreCase),
            LyraDataGridFilterOperator.EndsWith => text.EndsWith(expected, StringComparison.OrdinalIgnoreCase),
            LyraDataGridFilterOperator.DoesNotContain => !text.Contains(expected, StringComparison.OrdinalIgnoreCase),
            LyraDataGridFilterOperator.Contains => text.Contains(expected, StringComparison.OrdinalIgnoreCase),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
}
