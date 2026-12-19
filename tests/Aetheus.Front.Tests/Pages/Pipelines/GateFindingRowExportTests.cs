// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Analysis;

namespace Aetheus.Front.Tests.Pages.Pipelines;

/// <summary>R-13: the Gate finding row keeps its first seen date, branch, commit and detail columns when it becomes the
/// row the export reads.</summary>
public sealed class GateFindingRowExportTests
{
    [Fact]
    public void ToRow_KeepsTheDatesBranchCommitAndDetailColumns()
    {
        var firstSeen = new DateTime(2026, 11, 3, 8, 15, 0, DateTimeKind.Utc);

        var row = AnalysisFindingColumns.ToRow(new AnalysisRunGateFindingDto
        {
            FindingId = 7,
            RuleId = "CA3075",
            FirstSeenAt = firstSeen,
            Cwe = "CWE-611",
            HelpUri = "https://example.test/CA3075",
            ToolName = "roslyn",
            Symbol = "Xml.Load",
            BranchName = "develop",
            CommitHash = new string('b', 40)
        });

        Assert.Equal(firstSeen, row.FirstSeenAt);
        Assert.Equal("CWE-611", row.Cwe);
        Assert.Equal("https://example.test/CA3075", row.HelpUri);
        Assert.Equal("roslyn", row.LatestOccurrence!.ToolName);
        Assert.Equal("Xml.Load", row.LatestOccurrence.Symbol);
        Assert.Equal("develop", row.LatestOccurrence.BranchName);
        Assert.Equal(new string('b', 40), row.LatestOccurrence.CommitHash);
    }
}
