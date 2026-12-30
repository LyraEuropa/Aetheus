// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Shared.Components.Organizations;
namespace Aetheus.Front.Components.Organizations;

public partial class OrganizationDialog
{
    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private LyraDialogService Dialog { get; set; } = default!;
    [Inject] private NotifyHelper Notify { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    /// <summary>Null for a creation dialog; the existing organization when editing.</summary>
    [Parameter] public OrganizationDto? Organization { get; set; }

    private bool _isNew => Organization is null;
    private bool _saving;
    private string? _error;
    private OrganizationFormModel _model = new();

    protected override void OnInitialized()
    {
        if (Organization is not null)
        {
            _model = new OrganizationFormModel
            {
                Name = Organization.Name,
                Slug = Organization.Slug,
                Description = Organization.Description
            };
        }
    }

    private async Task OnSubmit()
    {
        _saving = true;
        _error = null;

        try
        {
            var outcome = _isNew
                ? await Api.Servers.CreateOrganizationAsync(_model.ToCreateRequest())
                : await Api.Servers.UpdateOrganizationAsync(Organization!.Id, _model.ToUpdateRequest());

            if (outcome.Value is { } result)
            {
                Notify.Success("Saved");
                Dialog.Close(result);
                return;
            }

            // O-21: the dialog stays open and says why (a name or slug already used), in the user's language.
            _error = outcome.LocalizedErrorMessage(L) is { Length: > 0 } reason ? reason : L["SaveFailed"].Value;
        }
        catch (HttpRequestException)
        {
            _error = L["Error"].Value;
        }
        _saving = false;
    }

    private void Cancel() => Dialog.Close(null);
}
