// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Servers;

/// <summary>
/// One pass of a scheduler over the enabled reboot schedules (<see cref="ServerRebootScheduler"/>,
/// <see cref="ServerSystemUpdateScheduler"/>): each schedule is handled in turn, at the instant read from the clock just
/// before it, so a slow schedule does not age the instant the next one is judged at.
/// </summary>
internal static class EnabledRebootSchedulePass
{
    public static async Task RunAsync(
        IServerRebootRepository repository,
        TimeProvider clock,
        Func<ServerRebootSchedule, DateTime, CancellationToken, Task> handle,
        CancellationToken ct)
    {
        var schedules = await repository.GetEnabledAsync(ct).ConfigureAwait(false);
        foreach (var schedule in schedules)
        {
            await handle(schedule, clock.GetUtcNow().UtcDateTime, ct).ConfigureAwait(false);
        }
    }
}
