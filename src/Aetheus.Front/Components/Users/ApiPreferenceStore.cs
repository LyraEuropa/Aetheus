// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Users;

/// <summary>
/// LyraPreferences' durable store (recette R1-66): every LE preference (appearance, grid layouts) and
/// every Aetheus preference goes to <c>api/users/me/preferences</c> for the signed-in user, and the
/// browser cache follows the server. Without a signed-in user (or for an identity without a user row)
/// the scope is <see cref="LyraPreferences.NoUserScope"/>: LyraPreferences then answers the defaults and
/// keeps what is written in memory, without calling the store. A call that still arrives without a user,
/// or for an account other than the one the cache was opened for, throws: LyraPreferences logs it and
/// keeps the value in its cache. A value over the server's bounds is refused here, before the request,
/// so it is never sent again and again. The grid keys LE derives from the route travel through
/// <see cref="PreferenceKeyCodec"/>, the only keys whose stored name differs from LE's (O-12). The sort of a runs
/// list never reaches the server nor comes from it (<see cref="RunsGridState"/>, D23-1): LE is answered the sort this tab shows.
/// </summary>
public sealed class ApiPreferenceStore(ApiClient api, PreferenceScope scope, RunsGridVisitSorts visitSorts) : ILyraPreferenceStore
{
    public async Task<LyraPreference?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        RequireUser();
        return ToLyra(await api.Preferences.GetAsync(PreferenceKeyCodec.ToServer(key), cancellationToken).ConfigureAwait(false));
    }

    public async Task<IReadOnlyList<LyraPreference>> GetChangedSinceAsync(DateTimeOffset? since, CancellationToken cancellationToken = default)
    {
        RequireUser();
        var changed = await api.Preferences.GetChangedSinceAsync(since, cancellationToken).ConfigureAwait(false);
        return changed.Select(preference => ToLyra(preference)!).ToList();
    }

    public async Task<LyraPreference> SaveAsync(LyraPreference preference, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preference);
        RequireUser();
        var serverKey = PreferenceKeyCodec.ToServer(preference.Key);
        if (!UserPreferenceRules.IsValidKey(serverKey))
            throw new ArgumentException($"The preference key '{preference.Key}' is not accepted by the server (stored as '{serverKey}').", nameof(preference));
        var isRunsGrid = RunsGridState.Owns(preference.Key);
        if (isRunsGrid)
            visitSorts.Set(preference.Key, RunsGridState.SortsOf(preference.Value));
        var value = isRunsGrid ? RunsGridState.WithSorts(preference.Value, null) : preference.Value;
        if (value is { Length: > UserPreferenceRules.MaxValueLength })
            throw new ArgumentException($"The preference '{preference.Key}' is longer than {UserPreferenceRules.MaxValueLength} characters.", nameof(preference));
        // The server is the authority for dates: LyraPreferences replaces its cached entry with this answer.
        var kept = await api.Preferences.SaveAsync(serverKey,
            new SaveUserPreferenceRequest { Value = value, UpdatedAt = preference.UpdatedAt }, cancellationToken).ConfigureAwait(false);
        // The very value LE sent when the server kept it: any other text would read as a change made elsewhere.
        return kept.Value == value
            ? new LyraPreference(preference.Key, preference.Value, kept.UpdatedAt)
            : ToLyra(kept)!;
    }

    /// <summary>The signed-in user's scope, or <see cref="LyraPreferences.NoUserScope"/> while nobody with a user row is signed in.</summary>
    public ValueTask<string> GetScopeAsync(CancellationToken cancellationToken = default)
    {
        var current = scope.Current ?? LyraPreferences.NoUserScope;
        scope.MarkOpened(current);
        return ValueTask.FromResult(current);
    }

    // The cache opened for another user (an account changed and the preferences are not reset yet)
    // never meets this user's server values: neither side is read or written until the reset.
    private void RequireUser()
    {
        if (scope.OpenedForAnotherUser)
            throw new InvalidOperationException("The preference cache belongs to the previous user until the preferences are reset for the new one.");
        if (scope.Current is null)
            throw new InvalidOperationException("No signed-in user: the preferences stay in memory until one signs in.");
    }

    private LyraPreference? ToLyra(UserPreferenceDto? preference)
    {
        if (preference is null)
            return null;
        var key = PreferenceKeyCodec.FromServer(preference.Key);
        var value = RunsGridState.Owns(key) ? RunsGridState.WithSorts(preference.Value, visitSorts.Current(key)) : preference.Value;
        return new LyraPreference(key, value, preference.UpdatedAt);
    }
}
