// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Data.Entities;

/// <summary>The quality settings one level changes (PLAN-004): the platform (no owner), an organization or a project, one
/// row each. A project's row names the project alone, so it follows the project whatever its organization.</summary>
public sealed class QualitySettings
{
    public int Id { get; set; }
    public int? OrganizationId { get; set; }
    public int? ProjectId { get; set; }

    /// <summary>The changed values only (<c>QualitySettingsDocument.ToJson</c>).</summary>
    public string DocumentJson { get; set; } = "{}";

    /// <summary>Raised by each save, and the concurrency token: of two saves of the same version, the second is refused.</summary>
    public int Version { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = string.Empty;

    public Organization? Organization { get; set; }
    public Project? Project { get; set; }
    public List<QualitySettingsRevision> Revisions { get; set; } = [];
}
