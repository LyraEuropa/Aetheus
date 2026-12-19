// SPDX-License-Identifier: EUPL-1.2
using OmniEurope.Blazor.Components;

namespace Aetheus.Front.Components.Shared;

internal static class OmniChartData
{
    internal static IReadOnlyList<OmniChartPoint> Indexed<T>(
        IReadOnlyList<T> items,
        Func<T, double> value,
        Func<T, string> label) => items
        .Select((item, index) => new OmniChartPoint(index, value(item), label(item)))
        .ToArray();

    /// <summary>Points placed by rank with no text of their own: a column's data label and its hover
    /// text then write the value (a point <see cref="OmniChartPoint.Label"/> replaces it in both), and
    /// the categories are named by the category axis.</summary>
    internal static IReadOnlyList<OmniChartPoint> IndexedValues<T>(
        IReadOnlyList<T> items,
        Func<T, double> value) => items
        .Select((item, index) => new OmniChartPoint(index, value(item)))
        .ToArray();

    internal static IReadOnlyList<OmniChartPoint> Timed<T>(
        IReadOnlyList<T> items,
        Func<T, DateTime> timestamp,
        Func<T, double> value,
        Func<T, string> label) => items
        .Select(item => new OmniChartPoint(timestamp(item).Ticks, value(item), label(item)))
        .ToArray();

    internal static IReadOnlyList<string> Labels(IReadOnlyList<OmniChartPoint> points) =>
        points.Select(point => point.Label ?? string.Empty).ToArray();
}
