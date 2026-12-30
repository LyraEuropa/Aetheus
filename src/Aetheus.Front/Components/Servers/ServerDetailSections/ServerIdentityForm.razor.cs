// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Servers.ServerDetailSections;

/// <summary>
/// D21-32: changes the server's name, type and tags on its Properties page. The fields follow the server as the page
/// receives it, except while the user has something typed and not saved.
/// </summary>
public partial class ServerIdentityForm
{
    private static readonly ServerType[] s_types = Enum.GetValues<ServerType>();

    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private NotifyHelper Toast { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    [Parameter, EditorRequired] public ServerDetailDto Server { get; set; } = default!;

    /// <summary>The page's loader, told of a saved change so the header and the other sections show it at once.</summary>
    [CascadingParameter(Name = "ServerLoader")] private ServerDetailLoader? Loader { get; set; }

    private string _name = string.Empty;
    private ServerType _type;
    private string _tags = string.Empty;
    private bool _saving;

    /// <summary>What the fields were last filled with: a field that differs is the user's.</summary>
    private Identity? _shown;

    private sealed record Identity(int Id, string Name, ServerType Type, string Tags);

    protected override void OnParametersSet()
    {
        var current = new Identity(Server.Id, Server.Name, Server.Type, string.Join(", ", Server.Tags));
        if (current == _shown || (_shown?.Id == Server.Id && _shown != new Identity(Server.Id, _name, _type, _tags)))
            return;
        Show(current);
    }

    private void Show(Identity identity)
    {
        _shown = identity;
        (_, _name, _type, _tags) = identity;
    }

    private async Task SaveAsync()
    {
        _saving = true;
        try
        {
            var updated = await Api.Servers.UpdateServerAsync(Server.Id, new UpdateServerRequest
            {
                Name = _name,
                Type = _type,
                Tags = [.. _tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)]
            });
            if (updated is null)
            {
                Toast.Error("Error", "ServerUpdateFailed");
                return;
            }

            Show(new Identity(updated.Id, updated.Name, updated.Type, string.Join(", ", updated.Tags)));
            Loader?.UpdateServerFields(updated.Name, updated.Type, updated.Tags);
            Toast.Success("Saved", "ServerUpdated");
        }
        finally
        {
            _saving = false;
        }
    }
}
