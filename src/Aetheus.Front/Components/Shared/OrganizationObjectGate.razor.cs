// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Shared.Components.Organizations;
using Microsoft.AspNetCore.Components.Routing;

namespace Aetheus.Front.Components.Shared;

/// <summary>
/// Around every page: while the site is limited to one organization, asks which one owns the object the address opens and
/// replaces the page when it is another (ORG25-1). The page shows at once and is replaced on the answer, so an object of
/// the chosen organization, the usual case, waits for nothing. This is a display matter only: the server answers by the
/// rights of the caller whatever is chosen.
/// </summary>
public partial class OrganizationObjectGate : IDisposable
{
    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private ActiveOrganizationService Orgs { get; set; } = default!;
    [Inject] private NavigationManager Nav { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Inject] private ILogger<OrganizationObjectGate> Logger { get; set; } = default!;

    [Parameter] public RenderFragment? ChildContent { get; set; }

    private OrganizationObjectRoute? _route;
    private OrganizationOwnerDto? _foreignOwner;
    private CancellationTokenSource? _reading;

    protected override Task OnInitializedAsync()
    {
        Nav.LocationChanged += OnLocationChanged;
        return CheckAsync();
    }

    private void OnLocationChanged(object? sender, LocationChangedEventArgs e) => _ = InvokeAsync(CheckAsync);

    private async Task CheckAsync()
    {
        var route = OrganizationObjectRoute.Resolve(Nav.ToBaseRelativePath(Nav.Uri));
        // Another tab or filter of the same object.
        if (route is not null && _route is not null && route.Kind == _route.Kind && route.Id == _route.Id) return;
        _route = route;
        _reading?.Cancel();
        _reading?.Dispose();
        _reading = null;
        if (_foreignOwner is not null)
        {
            _foreignOwner = null;
            StateHasChanged();
        }
        if (route is null || Orgs.Active is not { } chosen) return;

        _reading = new CancellationTokenSource();
        var token = _reading.Token;
        try
        {
            var owner = await Api.Servers.GetOrganizationOwnerAsync(route.Kind, route.Id, token);
            if (token.IsCancellationRequested || owner is null || owner.OrganizationId == chosen.Id) return;
            _foreignOwner = owner;
            StateHasChanged();
        }
        catch (OperationCanceledException)
        {
            Logger.LogCancelled("OrganizationObjectGate.CheckAsync");
        }
        catch (HttpRequestException exception)
        {
            // The page itself reports an unreachable server; without an answer it stays as it is.
            Logger.LogReadKept(exception, "OrganizationObjectGate.CheckAsync");
        }
    }

    public void Dispose()
    {
        Nav.LocationChanged -= OnLocationChanged;
        _reading?.Cancel();
        _reading?.Dispose();
        _reading = null;
    }
}
