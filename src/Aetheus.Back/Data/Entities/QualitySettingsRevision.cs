// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Data.Entities;

/// <summary>One saved version of a level's quality settings, never changed afterwards.</summary>
public sealed class QualitySettingsRevision
{
    public int Id { get; set; }
    public int QualitySettingsId { get; set; }
    public int Version { get; set; }
    public string DocumentJson { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public string CreatedBy { get; set; } = string.Empty;

    public QualitySettings QualitySettings { get; set; } = null!;
}
