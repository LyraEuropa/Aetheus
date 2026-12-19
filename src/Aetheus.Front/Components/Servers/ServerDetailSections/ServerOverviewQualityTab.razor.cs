// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Net.Http;
using Aetheus.Shared.Components.VulnerabilityWatch;

namespace Aetheus.Front.Components.Servers.ServerDetailSections;

/// <summary>R15-7: reads the host quality of one server (grade, counts, fixable and no-fix tables) for the Quality tab of its
/// overview; the findings themselves stay on the server's Quality page, which the tiles and the button open.</summary>
public partial class ServerOverviewQualityTab : ComponentBase
{
    private static readonly string[] QualityTabSlugs = ["overview", "findings", "nofix"];

    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Inject] private NavigationManager Nav { get; set; } = default!;

    [Parameter, EditorRequired] public int ServerId { get; set; }

    private ServerQualityDto? _quality;
    private bool _loaded;
    private bool _loadFailed;
    private int? _loadedServerId;

    protected override async Task OnParametersSetAsync()
    {
        if (_loadedServerId == ServerId) return;
        _loadedServerId = ServerId;
        await LoadAsync();
    }

    internal async Task LoadAsync()
    {
        _loadFailed = false;
        try
        {
            var servers = await Api.Security.GetHostQualityAsync(ServerId);
            _quality = servers.FirstOrDefault(server => server.ServerId == ServerId);
        }
        catch (HttpRequestException)
        {
            _quality = null;
            _loadFailed = true;
        }
        _loaded = true;
    }

    /// <summary>The server's Quality page, on one of its tabs (null: its overview).</summary>
    internal string QualityPage(int? tab)
    {
        var page = string.Create(CultureInfo.InvariantCulture, $"servers/{ServerId}/quality");
        return tab is { } index and > 0 and < 3 ? $"{page}?tab={QualityTabSlugs[index]}" : page;
    }

    /// <summary>The tiles of the card are shortcuts to the tabs of the Quality page.</summary>
    private void OpenQualityTab(int tab) => Nav.NavigateTo(QualityPage(tab));
}
