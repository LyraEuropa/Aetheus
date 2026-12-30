// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Analysis.Quality;

/// <summary>The level whose settings are read or saved: the platform, one organization or one project.</summary>
public readonly record struct QualitySettingsTarget
{
    private QualitySettingsTarget(int? organizationId, int? projectId) => (OrganizationId, ProjectId) = (organizationId, projectId);

    public int? OrganizationId { get; }
    public int? ProjectId { get; }

    public static QualitySettingsTarget Platform => default;
    public static QualitySettingsTarget Organization(int organizationId) => new(organizationId, null);
    public static QualitySettingsTarget Project(int projectId) => new(null, projectId);

    public AnalysisPolicyScope Scope => ProjectId.HasValue
        ? AnalysisPolicyScope.Project
        : OrganizationId.HasValue ? AnalysisPolicyScope.Organization : AnalysisPolicyScope.Global;

    /// <summary>The level as the audit log names it.</summary>
    public override string ToString() => ProjectId.HasValue
        ? $"project:{ProjectId}"
        : OrganizationId.HasValue ? $"organization:{OrganizationId}" : "platform";
}
