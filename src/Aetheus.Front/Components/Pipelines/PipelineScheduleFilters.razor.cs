// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.Front.Components.Pipelines;

/// <summary>The genre and "Serveur" filters of the build planner (recette R-8, three-state genres since 2026-11-21). The page
/// hands over the plan (for the servers it can offer and the genres that exist) and the choice it read from the URL; a click
/// navigates, which is the only place the choice is kept. Each genre button cycles Default, Shown, Hidden (see
/// <see cref="PipelineScheduleFilter"/> for the URL).</summary>
public partial class PipelineScheduleFilters
{
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Inject] private NavigationManager Nav { get; set; } = default!;

    /// <summary>The plan the page read: the servers and genres the filters offer come from it.</summary>
    [Parameter, EditorRequired] public SchedulePlanDto Plan { get; set; } = default!;

    /// <summary>The state of every genre, read from the URL.</summary>
    [Parameter, EditorRequired] public ScheduleGenreSelection Genres { get; set; } = ScheduleGenreSelection.Defaults;

    /// <summary>The server chosen in the URL, null for all.</summary>
    [Parameter] public int? Server { get; set; }

    /// <summary>R-39: the tasks the reader hid, kept per user (not in the URL).</summary>
    [Parameter] public IReadOnlyList<HiddenScheduleTask> Hidden { get; set; } = [];

    /// <summary>Shows one hidden task again, by its key.</summary>
    [Parameter] public EventCallback<string> OnShow { get; set; }

    /// <summary>Shows every hidden task again.</summary>
    [Parameter] public EventCallback OnShowAll { get; set; }

    private string HiddenLabel => L["ScheduleHiddenTasksCount", Hidden.Count].Value;

    private IReadOnlyList<string> GenreList => PipelineScheduleFilter.Genres(Plan, Genres);

    private IReadOnlyList<OmniOption<int?>> ServerOptions
    {
        get
        {
            var servers = PipelineScheduleFilter.Servers(Plan).Select(server => new OmniOption<int?>(server.Id, server.Name)).ToList();
            // A server named by the URL that the plan does not list is still shown as chosen, never as "all".
            if (Server is { } chosen && servers.All(option => option.Value != chosen))
                servers.Add(new OmniOption<int?>(chosen, string.Create(CultureInfo.CurrentCulture, $"{L["Server"].Value} {chosen}")));
            return servers;
        }
    }

    private static string GenreKey(string genre) => genre switch
    {
        ScheduleGenres.Pipeline => "ScheduleGenrePipeline",
        ScheduleGenres.Scan => "ScheduleGenreScan",
        ScheduleGenres.AiTask => "ScheduleGenreAiTask",
        ScheduleGenres.Backup => "ScheduleGenreBackup",
        ScheduleGenres.CveWatch => "ScheduleGenreCveWatch",
        ScheduleGenres.Reboot => "ScheduleGenreReboot",
        ScheduleGenres.MachineJob => "ScheduleGenreMachineJob",
        _ => throw new ArgumentOutOfRangeException(nameof(genre), genre, "Every genre has its own label.")
    };

    // The three states differ by icon (eye, struck eye, sliders for "the page decides"), by fill (framed for Shown, plain
    // otherwise) and by a struck-through name for Hidden. Info and Warning are not button colours (STD-BTN) and the page's
    // one Primary button is its main action.
    private static OmniIconName StateIcon(ScheduleGenreState state) => state switch
    {
        ScheduleGenreState.Shown => OmniIconName.Eye,
        ScheduleGenreState.Hidden => OmniIconName.EyeSlash,
        _ => OmniIconName.Sliders
    };

    private static OmniButtonVariant VariantOf(ScheduleGenreState state) =>
        state == ScheduleGenreState.Shown ? OmniButtonVariant.Secondary : OmniButtonVariant.Ghost;

    private static string? ClassOf(ScheduleGenreState state) => state == ScheduleGenreState.Hidden ? "schedule-filter-genre--hidden" : null;

    // aria-pressed is true when the genre is forced shown, "mixed" when the page decides, false when it is hidden.
    private static string PressedOf(ScheduleGenreState state) => state switch
    {
        ScheduleGenreState.Shown => "true",
        ScheduleGenreState.Hidden => "false",
        _ => "mixed"
    };

    private static string StateName(ScheduleGenreState state) => state.ToString().ToLowerInvariant();

    private string StateText(string genre, ScheduleGenreState state) => L[state switch
    {
        ScheduleGenreState.Shown => "ScheduleFilterStateShown",
        ScheduleGenreState.Hidden => "ScheduleFilterStateHidden",
        _ => ScheduleGenres.IsShownByDefault(genre) ? "ScheduleFilterStateDefaultShown" : "ScheduleFilterStateDefaultHidden"
    }].Value;

    private string NextText(ScheduleGenreState state) => L[ScheduleGenreSelection.Next(state) switch
    {
        ScheduleGenreState.Shown => "ScheduleFilterNextShown",
        ScheduleGenreState.Hidden => "ScheduleFilterNextHidden",
        _ => "ScheduleFilterNextDefault"
    }].Value;

    /// <summary>The accessible name: the genre and its current state.</summary>
    private string LabelOf(string genre, ScheduleGenreState state) => L["ScheduleFilterGenreLabel", L[GenreKey(genre)].Value, StateText(genre, state)].Value;

    /// <summary>The tooltip: the current state and what the next click does.</summary>
    private string TooltipOf(string genre, ScheduleGenreState state) => L["ScheduleFilterGenreTooltip", StateText(genre, state), NextText(state)].Value;

    private void OnGenreClicked(string genre) =>
        GoTo(Genres.With(genre, ScheduleGenreSelection.Next(Genres.StateOf(genre))), Server);

    private void OnServerChanged(int? server) => GoTo(Genres, server);

    private void GoTo(ScheduleGenreSelection genres, int? server) =>
        Nav.NavigateTo(Nav.GetUriWithQueryParameters(new Dictionary<string, object?>
        {
            // The legacy ?kind= is replaced by the explicit states, so it never fights them.
            [PipelineScheduleFilter.KindKey] = null,
            [PipelineScheduleFilter.ShowKey] = genres.ShowValue,
            [PipelineScheduleFilter.HideKey] = genres.HideValue,
            [PipelineScheduleFilter.ServerKey] = server is { } id ? id.ToString(CultureInfo.InvariantCulture) : null
        }));
}
