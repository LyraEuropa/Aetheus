// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Front.Components.Shared;

/// <summary>
/// The front reads "now" from the injected <see cref="TimeProvider"/> (PRM001), never from the ambient
/// <c>DateTime</c> clocks. These two readings keep the <see cref="DateTimeKind"/> the old ambient calls had,
/// because the front compares them with API timestamps that arrive browser-local
/// (<see cref="UtcToLocalDateTimeConverter"/>) or UTC (SignalR payloads).
/// </summary>
internal static class ClockExtensions
{
    /// <summary>The browser's local wall-clock time, <see cref="DateTimeKind.Local"/>.</summary>
    public static DateTime LocalNow(this TimeProvider clock) => clock.GetUtcNow().LocalDateTime;

    /// <summary>The current UTC time, <see cref="DateTimeKind.Utc"/>.</summary>
    public static DateTime UtcNow(this TimeProvider clock) => clock.GetUtcNow().UtcDateTime;

    /// <summary>Now in the same <see cref="DateTimeKind"/> as <paramref name="reference"/>: UTC for a UTC value,
    /// local otherwise, so a subtraction never measures the browser's time-zone offset.</summary>
    public static DateTime NowLike(this TimeProvider clock, DateTime reference) =>
        reference.Kind == DateTimeKind.Utc ? clock.UtcNow() : clock.LocalNow();
}
