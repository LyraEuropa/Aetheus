// SPDX-License-Identifier: EUPL-1.2
using Microsoft.Extensions.Time.Testing;

namespace Aetheus.Front.Tests.TestDoubles;

/// <summary>
/// The clock of a test that watches a grid's loading bar. LE times the bar on the host's
/// <see cref="TimeProvider"/>: from LyraEuropa.Blazor 1.1.0 (the local sources of a developer machine) it
/// is drawn only once a load has lasted, then runs to its end for a moment when the load is over; the 1.0.0
/// package (CI) draws and removes it at once. The test moves this clock, so it proves the same with both.
/// Register it as the <see cref="TimeProvider"/> before the grid renders.
/// </summary>
internal sealed class GridLoadingBarClock() : FakeTimeProvider(DateTimeOffset.UtcNow)
{
    /// <summary>Selects the bar of a grid while its load runs, not while it runs to its end.</summary>
    public const string ActiveBar = "thead > tr.lyra-data-grid__progress .lyra-loading-bar--active";

    /// <summary>Lets a running load reach the age at which LE draws its bar.</summary>
    public void LetTheLoadLast() => Advance(TimeSpan.FromMilliseconds(400));

    /// <summary>Lets the bar of a finished load reach its end and leave the table. Call it once the load is
    /// seen over (no <see cref="ActiveBar"/> left): LE starts timing the finish there.</summary>
    public void LetTheBarFinish() => Advance(TimeSpan.FromSeconds(1));
}
