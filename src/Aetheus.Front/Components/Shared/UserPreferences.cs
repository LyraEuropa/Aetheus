// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Shared;

/// <summary>
/// <see cref="IUserPreferences"/> over LE's <see cref="LyraPreferences"/>, whose store is
/// <see cref="Users.ApiPreferenceStore"/>. Before sign-in LyraPreferences answers the defaults and keeps
/// what is written in memory only (<see cref="LyraPreferences.NoUserScope"/>); after a change of user
/// (<see cref="LyraPreferences.ResetUserAsync"/>) every key read in this page is raised again through
/// <see cref="Changed"/>, with the new user's value.
/// </summary>
public sealed class UserPreferences : IUserPreferences, IDisposable
{
    private readonly LyraPreferences _preferences;

    public UserPreferences(LyraPreferences preferences)
    {
        _preferences = preferences;
        _preferences.Changed += OnChangedAsync;
    }

    public event Func<string, Task>? Changed;

    public Task<T?> GetAsync<T>(string key, CancellationToken ct = default) => _preferences.GetAsync<T>(key, ct);

    public Task SetAsync<T>(string key, T value, CancellationToken ct = default) => _preferences.SetAsync(key, value, ct);

    public Task RemoveAsync(string key, CancellationToken ct = default) => _preferences.RemoveAsync(key, ct);

    public void Dispose() => _preferences.Changed -= OnChangedAsync;

    private Task OnChangedAsync(LyraPreferenceChangedEventArgs change) =>
        change.Origin == LyraPreferenceChangeOrigin.Local || Changed is not { } handlers
            ? Task.CompletedTask
            : Task.WhenAll(handlers.GetInvocationList().Cast<Func<string, Task>>().Select(handler => handler(change.Key)));
}
