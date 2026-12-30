// SPDX-License-Identifier: EUPL-1.2
using System.Security.Cryptography;
using System.Text;

namespace Aetheus.Front.Components.Users;

/// <summary>
/// The partition of the browser cache of LyraPreferences that belongs to the signed-in user: a hash of
/// the user id, so the storage keys carry no personal data. It remembers the scope last handed to
/// LyraPreferences, so the store never answers for one account with the cache of another: between a
/// change of account and <see cref="LyraPreferences.ResetUserAsync"/> (which asks for the scope again),
/// the store refuses every call.
/// </summary>
public sealed class PreferenceScope(AuthStateProvider auth)
{
    private string? _opened;

    /// <summary>The scope of the signed-in user, or null without a user row. Null too while a forced password
    /// change holds every other request (SITE-SEC-001): the server answers 403 to the preferences until the
    /// password is changed, so LyraPreferences keeps the defaults in memory and reads the user's values once
    /// the new token arrives (the scope then changes and <see cref="LyraPreferences.ResetUserAsync"/> runs).</summary>
    public string? Current =>
        auth.IsAuthenticated && !auth.MustChangePassword && auth.UserId is { } userId ? For(userId) : null;

    /// <summary>
    /// True when the scope last handed to LyraPreferences is not the signed-in user's (an account changed
    /// and the preferences have not been reset for it yet).
    /// </summary>
    public bool OpenedForAnotherUser =>
        _opened is not null && !string.Equals(_opened, Current ?? LyraPreferences.NoUserScope, StringComparison.Ordinal);

    /// <summary>Records the scope handed to LyraPreferences (<see cref="LyraPreferences.NoUserScope"/> without a user).</summary>
    internal void MarkOpened(string scope) => _opened = scope;

    /// <summary>A stable, opaque value per user id, without a colon (LyraPreferences' storage key separator).</summary>
    internal static string For(int userId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("aetheus-preferences:" + userId.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        return "u" + Convert.ToHexStringLower(hash.AsSpan(0, 12));
    }
}
