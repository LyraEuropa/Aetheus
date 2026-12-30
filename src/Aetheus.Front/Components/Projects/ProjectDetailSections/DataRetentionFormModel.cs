// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Front.Components.Projects.ProjectDetailSections;

/// <summary>The « Conservation des données » form; an empty value keeps the profile's. Each display name is the resource key of
/// the field's label, so that a message names the field as the screen does.</summary>
public sealed class DataRetentionFormModel
{
    public DataRetentionProfile Profile { get; set; }

    [Range(DataRetentionProfiles.MinimumExportIntervalMinutes, DataRetentionProfiles.MaximumExportIntervalMinutes)]
    [Display(Name = "DataRetentionExportInterval")]
    public int? TelemetryExportIntervalMinutes { get; set; }

    [Range(DataRetentionProfiles.MinimumTelemetryDetailDays, DataRetentionProfiles.MaximumTelemetryDetailDays)]
    [Display(Name = "DataRetentionTelemetryDetail")]
    public int? TelemetryDetailRetentionDays { get; set; }

    [Range(DataRetentionProfiles.MinimumAggregateMonths, DataRetentionProfiles.MaximumAggregateMonths)]
    [Display(Name = "DataRetentionAggregates")]
    public int? TelemetryAggregateRetentionMonths { get; set; }

    [Range(DataRetentionProfiles.MinimumAnalysisDetailDays, DataRetentionProfiles.MaximumAnalysisDetailDays)]
    [Display(Name = "DataRetentionAnalysisDetail")]
    public int? AnalysisDetailRetentionDays { get; set; }

    [Range(DataRetentionProfiles.MinimumAppLogDays, DataRetentionProfiles.MaximumAppLogDays)]
    [Display(Name = "DataRetentionAppLogs")]
    public int? AppLogRetentionDays { get; set; }

    [Range(ProjectStorageDefaults.MinimumBudgetMegabytes, ProjectStorageDefaults.MaximumBudgetMegabytes)]
    [Display(Name = "DataRetentionStorageBudget")]
    public int? StorageBudgetMegabytes { get; set; }

    public static DataRetentionFormModel From(ProjectDataRetentionDto dto) => new()
    {
        StorageBudgetMegabytes = dto.StorageBudgetMegabytes,
        Profile = dto.Profile,
        TelemetryExportIntervalMinutes = dto.Overrides.TelemetryExportIntervalMinutes,
        TelemetryDetailRetentionDays = dto.Overrides.TelemetryDetailRetentionDays,
        TelemetryAggregateRetentionMonths = dto.Overrides.TelemetryAggregateRetentionMonths,
        AnalysisDetailRetentionDays = dto.Overrides.AnalysisDetailRetentionDays,
        AppLogRetentionDays = dto.Overrides.AppLogRetentionDays
    };

    public UpdateProjectDataRetentionRequest ToRequest() => new()
    {
        StorageBudgetMegabytes = StorageBudgetMegabytes,
        Profile = Profile,
        Overrides = new DataRetentionOverrides
        {
            TelemetryExportIntervalMinutes = TelemetryExportIntervalMinutes,
            TelemetryDetailRetentionDays = TelemetryDetailRetentionDays,
            TelemetryAggregateRetentionMonths = TelemetryAggregateRetentionMonths,
            AnalysisDetailRetentionDays = AnalysisDetailRetentionDays,
            AppLogRetentionDays = AppLogRetentionDays
        }
    };
}
