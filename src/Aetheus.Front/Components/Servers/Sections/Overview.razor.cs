// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Servers.Sections;

public partial class Overview
{
    [Parameter] public int Id { get; set; }

    /// <summary>
    /// Cascaded from the layout. Section pages consume the loader to read the server detail
    /// + capability flags without duplicating the fetch.
    /// </summary>
    [CascadingParameter(Name = "ServerLoader")]
    public Aetheus.Front.Components.Shared.ServerDetailLoader? Loader { get; set; }

    protected override async Task OnParametersSetAsync()
    {
        // Idempotent - calls for the same Id no-op inside the loader (semaphore + id check).
        if (Loader is not null)
            await Loader.EnsureLoadedAsync(Id);
    }

    // R-101: a setting saved here goes to the loader, the page's single source: without it the next render of the
    // layout (a heartbeat) handed the section the loader's old value back and the change seemed undone.
    private void OnServerChanged(ServerDetailDto server) => Loader?.ApplySettings(server);
}
