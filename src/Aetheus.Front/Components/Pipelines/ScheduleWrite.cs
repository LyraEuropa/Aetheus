// SPDX-License-Identifier: EUPL-1.2
using System.Net;

namespace Aetheus.Front.Components.Pipelines;

/// <summary>
/// A schedule write of the planner's dialogs (the fixed time, "Start after..."), under the veil: the saved pipeline,
/// or the refusal the dialog says in place (the API's status and message, or "could not reach the server"). Both
/// dialogs share it so they answer a refusal the same way.
/// </summary>
internal static class ScheduleWrite
{
    /// <summary><see cref="Pipeline"/> when the write was saved; <see cref="Refusal"/> when it was refused or the
    /// server could not be reached; neither when the veil did not run the write.</summary>
    public readonly record struct Outcome(PipelineDto? Pipeline, (HttpStatusCode Status, string? Message)? Refusal);

    public static async Task<Outcome> RunAsync(
        BusyVeil veil, IStringLocalizer<AppStrings> localizer, Func<Task<ScheduleCall<PipelineDto>>> write)
    {
        ArgumentNullException.ThrowIfNull(veil);
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(write);
        ScheduleCall<PipelineDto>? call = null;
        try
        {
            await veil.RunAsync(async () => call = await write());
        }
        catch (HttpRequestException)
        {
            return new(null, (default, localizer["ScheduleLoadFailed"].Value));
        }

        if (call is null) return default;
        return call.IsSuccess ? new(call.Value, null) : new(null, (call.Status, call.Message));
    }
}
