// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Plugins;

// X4D8: the plugin-register form, extracted from PluginManagement's inline panel into a dialog so the
// management page is a clean full-height grid (consistent with Alerts/AlertEditDialog). Closes with
// the registered plugin on success so the list draws it at once (R-10); dismiss leaves it untouched.
public partial class PluginRegisterDialog
{
    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private ActiveOrganizationService Organizations { get; set; } = default!;
    [Inject] private NotifyHelper Toast { get; set; } = default!;
    [Inject] private LyraDialogService Dialog { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    private readonly RegisterPluginRequest _model = new();
    private bool _busy;
    private int? _organizationId;
    private bool _organizationMissing;

    private List<LyraOption<PluginType>> TypeOptions => Enum.GetValues<PluginType>()
        .Select(t => new LyraOption<PluginType>(t, L.Localize(t)))
        .ToList();

    private async Task SubmitAsync()
    {
        _organizationMissing = Organizations.MustBeNamed(_organizationId);
        if (_organizationMissing) return;
        _busy = true;
        try
        {
            var result = await Api.Settings.RegisterPluginAsync(_model with { OrganizationId = _organizationId });
            if (result is not null)
            {
                Toast.Success("Registered", "PluginRegistered");
                Dialog.Close(result);
            }
            else
            {
                Toast.Error("Error", "SaveFailed");
            }
        }
        finally
        {
            _busy = false;
        }
    }

    private void Cancel() => Dialog.Close(false);

    public static LyraDialogOptions LyraDialogOptions() =>
        new() { Width = "640px", CloseDialogOnOverlayClick = false };
}
