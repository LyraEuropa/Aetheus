// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Services;

/// <summary>
/// AET-1: everything one or more roles grant within an organization, a right limited to one resource included, so two
/// sets can be compared: a caller gives, takes, writes or copies only what its own set covers.
/// </summary>
/// <param name="Levels">The Read, Write and Admin levels, on every resource of a type (no id) or on one.</param>
/// <param name="Actions">The action permissions, on the whole organization (no id) or on one resource.</param>
public sealed record RoleRights(IReadOnlyCollection<RoleRights.LevelRight> Levels, IReadOnlyCollection<RoleRights.ActionRight> Actions)
{
    /// <summary>A level on every resource of <paramref name="Type"/>, or on <paramref name="ResourceId"/> alone.</summary>
    public sealed record LevelRight(ResourceType Type, int? ResourceId, Permission Level);

    /// <summary>An action on the whole organization, or on <paramref name="ResourceId"/> alone.</summary>
    public sealed record ActionRight(string Key, int? ResourceId);

    /// <summary>No right at all.</summary>
    public static RoleRights None { get; } = new([], []);

    /// <summary>
    /// What belonging to an organization gives, as the product defines it: reading its resources, and the keys a Reader has
    /// by default. A level is measured against it, never against the role's name, so a Reader role a site Admin widened gives
    /// more than belonging, and a level narrowed down to this gives no more.
    /// </summary>
    public static RoleRights Belonging { get; } = Union(
    [
        new RoleRights([.. Enum.GetValues<ResourceType>().Select(type => new LevelRight(type, null, Permission.Read))], []),
        OfKeys(PermissionCatalog.DefaultKeysOf(RoleNames.Reader))
    ]);

    /// <summary>Every right of <paramref name="sets"/> as one set.</summary>
    public static RoleRights Union(IEnumerable<RoleRights> sets)
    {
        var all = sets.ToList();
        return new RoleRights([.. all.SelectMany(set => set.Levels)], [.. all.SelectMany(set => set.Actions)]);
    }

    /// <summary>The rights of permission <paramref name="keys"/> held on the whole organization: a level key is its level on
    /// every resource of its type, any other key an action (one the catalogue does not know is held by nobody).</summary>
    public static RoleRights OfKeys(IEnumerable<string> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var levels = new List<LevelRight>();
        var actions = new List<ActionRight>();
        foreach (var key in keys.Distinct(StringComparer.Ordinal))
        {
            if (PermissionCatalog.Find(key) is { Level: { } level, ResourceType: { } type })
                levels.Add(new LevelRight(type, null, level));
            else
                actions.Add(new ActionRight(key, null));
        }
        return new RoleRights(levels, actions);
    }

    /// <summary>The rights of the level entries of a request.</summary>
    public static RoleRights OfEntries(IEnumerable<ResourcePermissionEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        return new RoleRights([.. entries.Select(entry => new LevelRight(entry.ResourceType, entry.ResourceId, entry.Permission))], []);
    }

    /// <summary>
    /// True when every right of <paramref name="wanted"/> is held here on the same scope or a wider one: a right on the whole
    /// organization covers it on any resource, a right on one resource covers that resource only, a level covers the lower
    /// ones. A Docker level is left out: an organization's role grants nothing with it, and writing one is refused as invalid.
    /// </summary>
    public bool Covers(RoleRights wanted)
    {
        ArgumentNullException.ThrowIfNull(wanted);
        return wanted.Levels.Where(right => right.Type != ResourceType.Docker).All(right => Levels.Any(held =>
                held.Type == right.Type && held.Level >= right.Level && (held.ResourceId is null || held.ResourceId == right.ResourceId)))
            && wanted.Actions.All(right => Actions.Any(held =>
                string.Equals(held.Key, right.Key, StringComparison.Ordinal) && (held.ResourceId is null || held.ResourceId == right.ResourceId)));
    }
}
