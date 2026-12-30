// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Shared;

/// <summary>Register shared grid settings once through the LyraEuropa preset so tables inherit a
/// consistent baseline; keep virtualization per grid because it requires bounded layout and a
/// runtime switch.</summary>
public static class AetheusGridPresets
{
    public const string Default = "aetheus";

    /// <summary>Idempotent, like AddLyraEuropaBlazor: a host (or a test) that wires twice registers once.</summary>
    public static IServiceCollection AddAetheusGridPresets(this IServiceCollection services) =>
        services.Any(d => d.ServiceType == typeof(LyraPresetRegistry))
            ? services
            : services.AddLyraEuropaPreset(typeof(LyraDataGrid<>), Default, new Dictionary<string, object?>
            {
                [nameof(LyraDataGrid<object>.AllowSorting)] = true,
                [nameof(LyraDataGrid<object>.Filterable)] = true,
                [nameof(LyraDataGrid<object>.FilterMode)] = LyraDataGridFilterMode.Simple,
                [nameof(LyraDataGrid<object>.FilterPlacement)] = LyraDataGridFilterPlacement.HeaderMenu,
                [nameof(LyraDataGrid<object>.AllowColumnResize)] = true,
                // Enable column-edge double-click autofit so users can size columns to their
                // content.
                [nameof(LyraDataGrid<object>.AllowColumnAutoFit)] = true,
                // R-69: size every column to its content so a narrower page tightens the columns
                // without ever cutting a value; a declared Width is ignored, MinWidth stays a floor.
                [nameof(LyraDataGrid<object>.ColumnSizing)] = LyraDataGridColumnSizing.Content,
                [nameof(LyraDataGrid<object>.AllowAlternatingRows)] = true,
                [nameof(LyraDataGrid<object>.HighlightRowOnHover)] = true,
                [nameof(LyraDataGrid<object>.Density)] = LyraDensity.Compact,
                // Keep the footer hidden by default and offer Markdown only, with actions at the
                // footer's end; raw grids export all Items, while ExportMarkdown=false forbids
                // export under GridExportCoverageAuditTests.
                [nameof(LyraDataGrid<object>.FooterBarExport)] = LyraDataGridBarExport.End,
                [nameof(LyraDataGrid<object>.ExportCsv)] = false,
                [nameof(LyraDataGrid<object>.ExportExcel)] = false,
                [nameof(LyraDataGrid<object>.ExportPdf)] = false,
                [nameof(LyraDataGrid<object>.ExportVariants)] = AetheusGrid.ExportVariants,
            }, isDefault: true);
}
