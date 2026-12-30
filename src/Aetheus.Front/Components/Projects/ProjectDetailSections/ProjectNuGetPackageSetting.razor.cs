// SPDX-License-Identifier: EUPL-1.2
using System.Net.Http;
using System.Text.RegularExpressions;

namespace Aetheus.Front.Components.Projects.ProjectDetailSections;

public partial class ProjectNuGetPackageSetting
{
    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private NotifyHelper Toast { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    [Parameter, EditorRequired] public ProjectDetailDto Project { get; set; } = default!;

    /// <summary>Raised once saved, so the page reads the project again with the version the server read.</summary>
    [Parameter] public EventCallback OnSaved { get; set; }

    private string? _packageId;
    private (int Id, string? PackageId)? _shown;
    private bool _saving;

    private string Description => Project.NuGetPackage is { } package
        ? $"{L["ProjectNuGetPackageSettingHint"]} {ProjectNuGetPackageText.Describe(L, package)}"
        : L["ProjectNuGetPackageSettingHint"];

    // What the user is typing stays until the stored value changes.
    protected override void OnParametersSet()
    {
        var stored = (Project.Id, Project.NuGetPackage?.PackageId);
        if (_shown == stored) return;
        _shown = stored;
        _packageId = stored.PackageId;
    }

    private async Task SaveAsync()
    {
        var wanted = _packageId?.Trim();
        if (!string.IsNullOrEmpty(wanted) && !Regex.IsMatch(wanted, ProjectNuGetPackageLimits.PackageIdPattern, RegexOptions.None, TimeSpan.FromSeconds(1)))
        {
            Toast.Error("Error", "ProjectNuGetPackageInvalid");
            return;
        }

        _saving = true;
        try
        {
            if (!(await Api.Projects.SetNuGetPackageAsync(Project.Id, wanted)).Success)
            {
                Toast.Error("Error", "SaveFailed");
                return;
            }
            Toast.Success("Saved", "ProjectUpdated");
            await OnSaved.InvokeAsync();
        }
        catch (HttpRequestException)
        {
            Toast.Error("Error", "SaveFailed");
        }
        finally
        {
            _saving = false;
        }
    }
}
