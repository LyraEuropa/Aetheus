// SPDX-License-Identifier: EUPL-1.2
using LyraEuropa.Blazor.Components;

namespace Aetheus.Front.Components.Shared;

internal static class LyraChartData
{
    internal static IReadOnlyList<LyraChartPoint> Indexed<T>(
        IReadOnlyList<T> items,
        Func<T, double> value,
        Func<T, string> label) => items
        .Select((item, index) => new LyraChartPoint(index, value(item), label(item)))
        .ToArray();

    /// <summary>Points placed by rank with no text of their own: a column's data label and its hover
    /// text then write the value (a point <see cref="LyraChartPoint.Label"/> replaces it in both), and
    /// the categories are named by the category axis.</summary>
    internal static IReadOnlyList<LyraChartPoint> IndexedValues<T>(
        IReadOnlyList<T> items,
        Func<T, double> value) => items
        .Select((item, index) => new LyraChartPoint(index, value(item)))
        .ToArray();

    internal static IReadOnlyList<LyraChartPoint> Timed<T>(
        IReadOnlyList<T> items,
        Func<T, DateTime> timestamp,
        Func<T, double> value,
        Func<T, string> label) => items
        .Select(item => new LyraChartPoint(timestamp(item).Ticks, value(item), label(item)))
        .ToArray();

    internal static IReadOnlyList<string> Labels(IReadOnlyList<LyraChartPoint> points) =>
        points.Select(point => point.Label ?? string.Empty).ToArray();
}
