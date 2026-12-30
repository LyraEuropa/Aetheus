// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Front.Components.Analysis;

/// <summary>
/// The loads of a CVE watch view (<see cref="CveWatchTab"/>, <see cref="ProjectCveWatchPanel"/>): only the latest load
/// applies its result, so an answer that arrives after a newer request (a filter or a page changed meanwhile) is dropped.
/// <see cref="Busy"/> stays on until the latest load ends; <see cref="Failed"/> says whether it could not reach the API.
/// </summary>
internal sealed class LatestLoad
{
    private int _version;

    public bool Busy { get; private set; }

    public bool Failed { get; private set; }

    /// <param name="fetch">Reads what the view shows and returns how to apply it, called only while that load is still the
    /// latest.</param>
    /// <param name="started">Called once <see cref="Busy"/> is on, before the reads (a view that renders its veil at once).</param>
    public async Task RunAsync(Func<Task<Action>> fetch, Action? started = null)
    {
        var version = ++_version;
        Busy = true;
        Failed = false;
        started?.Invoke();
        try
        {
            var apply = await fetch();
            if (version == _version) apply();
        }
        catch (HttpRequestException)
        {
            if (version == _version) Failed = true;
        }
        finally
        {
            if (version == _version) Busy = false;
        }
    }
}
