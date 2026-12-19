// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Operations;

namespace Aetheus.Agent.Core.Tests;

public sealed class GdscriptArchitectureAnalyzerTests
{
    [Fact]
    public void ClassNameAndPreloadReferences_BuildScriptFolderAndModuleGraphs()
    {
        IReadOnlyList<(string, string)> files =
        [
            ("scripts/combat/player.gd", "class_name Player\nextends Node\nvar target: Enemy\n"),
            ("scripts/combat/enemy.gd", "class_name Enemy\nextends Node\nconst Hud = preload(\"res://ui/hud.gd\")\n"),
            ("ui/hud.gd", "extends Control\n# Player is only named in a comment\nvar label := \"Player\"\n"),
        ];

        var report = GdscriptArchitectureAnalyzer.Analyze(files);

        Assert.Equal(
            ["scripts/combat/enemy.gd->ui/hud.gd", "scripts/combat/player.gd->scripts/combat/enemy.gd"],
            report.Graphs[GdscriptArchitectureAnalyzer.ScriptGraph].Edges.Select(edge => $"{edge.Source}->{edge.Target}"));
        Assert.Equal(
            ["scripts/combat->ui"],
            report.Graphs[GdscriptArchitectureAnalyzer.FolderGraph].Edges.Select(edge => $"{edge.Source}->{edge.Target}"));
        Assert.Equal(
            ["scripts->ui"],
            report.Graphs[GdscriptArchitectureAnalyzer.ModuleGraph].Edges.Select(edge => $"{edge.Source}->{edge.Target}"));
        Assert.Empty(report.Violations);
    }

    [Fact]
    public void MutualReferences_AreOneCycleFindingPerGraph_WithAStableIdentity()
    {
        IReadOnlyList<(string, string)> files =
        [
            ("scripts/player.gd", "class_name Player\nextends Node\nfunc hit(by: Enemy) -> void:\n\tpass\n"),
            ("ui/enemy.gd", "class_name Enemy\nextends \"res://scripts/player.gd\"\n"),
        ];

        var report = GdscriptArchitectureAnalyzer.Analyze(files);

        Assert.Single(report.Graphs[GdscriptArchitectureAnalyzer.ScriptGraph].Cycles);
        Assert.Single(report.Graphs[GdscriptArchitectureAnalyzer.ModuleGraph].Cycles);
        var script = Assert.Single(report.Violations, item => item.RuleId == "architecture-cycle-script");
        Assert.Equal("script:scripts/player.gd", script.Identity);
        Assert.Contains(report.Violations, item => item.RuleId == "architecture-cycle-module");
        Assert.Equal(3, report.Violations.Count);
    }
}
