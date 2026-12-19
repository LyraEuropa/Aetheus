// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.Front.Components.Pipelines;

/// <summary>The kinds of source the planner's genre filters name, as they are written in the URL (<c>?show=</c>,
/// <c>?hide=</c>, the legacy <c>?kind=</c>) and in the bar. The restore-check of a backup policy goes with the backups.</summary>
internal static class ScheduleGenres
{
    internal const string Pipeline = "pipeline";
    internal const string Scan = "scan";
    internal const string AiTask = "ai";
    internal const string Backup = "backup";
    internal const string CveWatch = "cve";
    internal const string Reboot = "reboot";
    internal const string MachineJob = "machine";

    /// <summary>The genres of the bar, in order.</summary>
    internal static readonly string[] All = [Pipeline, Scan, AiTask, Backup, CveWatch, Reboot, MachineJob];

    /// <summary>Whether a genre is drawn while the reader has not chosen anything for it: every genre but the machine jobs,
    /// which are hundreds of host cron and timer occurrences that drown the calendar.</summary>
    internal static bool IsShownByDefault(string genre) => genre != MachineJob;

    /// <summary>The genre a server action belongs to.</summary>
    internal static string Of(ServerActionKind kind) => kind switch
    {
        ServerActionKind.RkhunterScan => Scan,
        ServerActionKind.AiTask => AiTask,
        ServerActionKind.AppBackup or ServerActionKind.RestoreCheck => Backup,
        ServerActionKind.CveWatch => CveWatch,
        ServerActionKind.ServerReboot or ServerActionKind.MachineReboot => Reboot,
        ServerActionKind.MachineJob => MachineJob,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Every kind of action belongs to a genre.")
    };
}

/// <summary>What the reader chose for one genre: always show it, hide it, or leave it to the page's default
/// (<see cref="ScheduleGenres.IsShownByDefault"/>). A click on the genre button cycles Default, Shown, Hidden, Default.</summary>
internal enum ScheduleGenreState
{
    Default,
    Shown,
    Hidden
}

/// <summary>The state chosen for each genre. Immutable; a genre that is in neither list is in the Default state. Public only
/// because the filter bar takes it as a component parameter; every member is internal.</summary>
public sealed class ScheduleGenreSelection
{
    /// <summary>Nothing chosen: every genre in its default visibility.</summary>
    internal static readonly ScheduleGenreSelection Defaults = new([], []);

    private readonly HashSet<string> _shown;
    private readonly HashSet<string> _hidden;

    internal ScheduleGenreSelection(IEnumerable<string> shown, IEnumerable<string> hidden)
    {
        _shown = [.. shown];
        // A genre named both ways is shown: the explicit choice to see it wins.
        _hidden = [.. hidden.Where(genre => !_shown.Contains(genre))];
    }

    /// <summary>True when no genre is forced either way.</summary>
    internal bool IsDefault => _shown.Count == 0 && _hidden.Count == 0;

    /// <summary>The URL value of <c>?show=</c> (genres separated by commas, in bar order), null when none is forced shown.</summary>
    internal string? ShowValue => Join(_shown);

    /// <summary>The URL value of <c>?hide=</c>, null when none is hidden.</summary>
    internal string? HideValue => Join(_hidden);

    /// <summary>A value that is equal for two selections that choose the same, to tell whether the drawn plan must be rebuilt.</summary>
    internal string Key => $"{ShowValue}|{HideValue}";

    internal ScheduleGenreState StateOf(string genre) =>
        _shown.Contains(genre) ? ScheduleGenreState.Shown : _hidden.Contains(genre) ? ScheduleGenreState.Hidden : ScheduleGenreState.Default;

    /// <summary>Whether the genre is drawn: forced shown, or in its default visibility when nothing is chosen for it.</summary>
    internal bool IsVisible(string genre) => StateOf(genre) switch
    {
        ScheduleGenreState.Shown => true,
        ScheduleGenreState.Hidden => false,
        _ => ScheduleGenres.IsShownByDefault(genre)
    };

    /// <summary>The state a click on the genre button leads to.</summary>
    internal static ScheduleGenreState Next(ScheduleGenreState state) => state switch
    {
        ScheduleGenreState.Default => ScheduleGenreState.Shown,
        ScheduleGenreState.Shown => ScheduleGenreState.Hidden,
        _ => ScheduleGenreState.Default
    };

    /// <summary>This selection with one genre put in the given state.</summary>
    internal ScheduleGenreSelection With(string genre, ScheduleGenreState state) => new(
        _shown.Where(g => g != genre).Concat(state == ScheduleGenreState.Shown ? [genre] : []),
        _hidden.Where(g => g != genre).Concat(state == ScheduleGenreState.Hidden ? [genre] : []));

    private static string? Join(HashSet<string> genres) =>
        genres.Count == 0 ? null : string.Join(',', ScheduleGenres.All.Where(genres.Contains));
}

/// <summary>
/// The planner's genre and server filters (recette R-8, mockup <c>planificateur-actions-serveur-maquette.html</c>), kept in the
/// URL like the view. Genres: <c>?show=pipeline,scan</c> lists the genres forced shown, <c>?hide=ai,backup</c> the genres hidden,
/// and a genre in neither list follows the page's default (everything shown but the machine jobs, see
/// <see cref="ScheduleGenres.IsShownByDefault"/>); the old <c>?kind=&lt;genre&gt;</c> link still works and reads as that genre
/// shown and every other hidden (it applies only while <c>show</c> and <c>hide</c> are absent, and the next click on a genre
/// button replaces it). Server: <c>?server=&lt;id&gt;</c>. A missing or unreadable value means "not chosen". A filter hides
/// sources from the calendar and the cards only: the overlap minutes the server filled and the tiles stay those of the whole
/// plan, since a pipeline and an action overlap whatever the server. A pipeline belongs to no server, so choosing a server
/// hides every pipeline, as the mockup does; so does it for an action with no server (the CVE watch, an AI task owned by a
/// project).
/// </summary>
internal static class PipelineScheduleFilter
{
    internal const string KindKey = "kind";
    internal const string ShowKey = "show";
    internal const string HideKey = "hide";
    internal const string ServerKey = "server";

    /// <summary>The genre named by the URL, or null when absent or not one of the genres.</summary>
    internal static string? ParseKind(string? value) => ScheduleGenres.All.Contains(value, StringComparer.Ordinal) ? value : null;

    /// <summary>The genre states the URL names: <paramref name="show"/> and <paramref name="hide"/> (comma separated, unknown
    /// words ignored), or, when both name nothing, the legacy <paramref name="kind"/> (that genre shown, the others hidden).</summary>
    internal static ScheduleGenreSelection ParseGenres(string? kind, string? show, string? hide)
    {
        var shown = ParseList(show);
        var hidden = ParseList(hide);
        if (shown.Count == 0 && hidden.Count == 0)
            return ParseKind(kind) is { } only
                ? new ScheduleGenreSelection([only], ScheduleGenres.All.Where(genre => genre != only))
                : ScheduleGenreSelection.Defaults;
        return new ScheduleGenreSelection(shown, hidden);
    }

    private static List<string> ParseList(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? []
            : [.. value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(ParseKind).OfType<string>().Distinct()];

    /// <summary>The server id named by the URL, or null when absent or not a positive number.</summary>
    internal static int? ParseServer(string? value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;

    /// <summary>The plan reduced to the visible genres and the chosen server; the same plan, unchanged, when nothing is hidden.</summary>
    internal static SchedulePlanDto Apply(SchedulePlanDto plan, ScheduleGenreSelection genres, int? serverId)
    {
        var tasksShown = genres.IsVisible(ScheduleGenres.Pipeline) && serverId is null;
        var actions = plan.ServerActions
            .Where(action => genres.IsVisible(ScheduleGenres.Of(action.Kind)) && (serverId is null || action.ServerId == serverId))
            .ToList();
        if ((tasksShown || plan.Tasks.Count == 0) && actions.Count == plan.ServerActions.Count) return plan;
        return plan with { Tasks = tasksShown ? plan.Tasks : [], ServerActions = actions };
    }

    /// <summary>The servers the plan's actions run on, by name: what the "Serveur" list offers.</summary>
    internal static IReadOnlyList<(int Id, string Name)> Servers(SchedulePlanDto plan) =>
    [
        .. plan.ServerActions
            .Where(action => action.ServerId > 0)
            .GroupBy(action => action.ServerId)
            .Select(group => (Id: group.Key, Name: group.First().ServerName))
            .OrderBy(server => server.Name, StringComparer.CurrentCultureIgnoreCase)
    ];

    /// <summary>The genres the bar offers for a plan: the CVE watch, the reboots and the machine jobs only when the plan holds
    /// them (the CVE watch for site administrators, a reboot once a server Admin schedules one) or when the URL forces them
    /// shown, so the bar never hides the choice of an entry it lacks (a genre that is hidden and absent changes nothing).</summary>
    internal static IReadOnlyList<string> Genres(SchedulePlanDto plan, ScheduleGenreSelection chosen) =>
    [
        .. ScheduleGenres.All.Where(genre => !IsOnDemand(genre) || chosen.StateOf(genre) == ScheduleGenreState.Shown
            || plan.ServerActions.Any(action => ScheduleGenres.Of(action.Kind) == genre))
    ];

    // The reboots genre holds both the reboots Aetheus orders and the ones the machine decides itself.
    private static bool IsOnDemand(string genre) => genre is ScheduleGenres.CveWatch or ScheduleGenres.Reboot or ScheduleGenres.MachineJob;
}
