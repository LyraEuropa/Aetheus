// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Shared;
using Bunit;

namespace Aetheus.Front.Tests.Shared;

/// <summary>Registered grid defaults apply unless explicitly overridden on the instance.</summary>
public sealed class AetheusGridPresetsTests : BunitContext
{
    public AetheusGridPresetsTests() => BunitTestHelper.RegisterServices(this);

    [Fact]
    public void RawGrid_WithoutSettings_TakesTheSharedOnes()
    {
        var grid = Render<LyraDataGrid<string>>(parameters => parameters.Add(g => g.Items, ["a"])).Instance;

        Assert.True(grid.AllowSorting);
        Assert.True(grid.Filterable);
        Assert.Equal(LyraDataGridFilterMode.Simple, grid.FilterMode);
        Assert.Equal(LyraDataGridFilterPlacement.HeaderMenu, grid.FilterPlacement);
        Assert.True(grid.AllowColumnResize);
        Assert.True(grid.AllowAlternatingRows);
        Assert.Equal(LyraDensity.Compact, grid.Density);
        Assert.Equal(LyraDataGridHeaderWrap.Wrap, grid.HeaderWrap); // R-35: a title is never truncated
    }

    /// <summary>Raw grids expose Markdown export only when their footer bar is enabled, with
    /// instance opt-outs taking precedence.</summary>
    [Fact]
    public void RawGrid_HasNoExportBarByDefault_MarkdownOnlyWhenAsked_AndTheOptOutWins()
    {
        var grid = Render<LyraDataGrid<string>>(parameters => parameters.Add(g => g.Items, ["a"]));

        Assert.False(grid.Instance.ShowFooterBar);
        Assert.False(grid.Instance.ExportCsv);
        Assert.False(grid.Instance.ExportExcel);
        Assert.False(grid.Instance.ExportPdf);
        Assert.Empty(grid.FindAll(".lyra-data-grid__export-button"));

        var markdown = Render<LyraDataGrid<string>>(parameters => parameters
            .Add(g => g.Items, ["a"])
            .Add(g => g.ShowFooterBar, true));
        Assert.Equal(LyraButtonVariant.Primary, markdown.Instance.ExportVariants![LyraTableExportFormat.Markdown]);
        Assert.Contains("lyra-button--primary", Assert.Single(markdown.FindAll(".lyra-data-grid__bar--footer .lyra-data-grid__export-button")).ClassList);
        Assert.Equal(LyraDataGridBarExport.End, markdown.Instance.FooterBarExport);

        var optedOut = Render<LyraDataGrid<string>>(parameters => parameters
            .Add(g => g.Items, ["a"])
            .Add(g => g.ShowFooterBar, true)
            .Add(g => g.ExportMarkdown, false));
        Assert.Empty(optedOut.FindAll(".lyra-data-grid__export-button"));
    }

    [Fact]
    public void RawGrid_WrittenSetting_WinsOverThePreset()
    {
        var grid = Render<LyraDataGrid<string>>(parameters => parameters
            .Add(g => g.Items, ["a"])
            .Add(g => g.Density, LyraDensity.Comfortable)).Instance;

        Assert.Equal(LyraDensity.Comfortable, grid.Density);
        Assert.True(grid.AllowSorting);
    }
}
