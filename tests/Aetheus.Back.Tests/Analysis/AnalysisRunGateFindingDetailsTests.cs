// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Analysis;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Tests.Analysis;

/// <summary>R-13: the Gate row carries what the stored finding and its latest occurrence hold (first seen date, CWE,
/// help link, tool, symbol, branch, commit), so the export and the grid do not show defaults.</summary>
public sealed class AnalysisRunGateFindingDetailsTests
{
    private static readonly DateTime FirstSeen = new(2026, 11, 3, 8, 15, 0, DateTimeKind.Utc);

    [Fact]
    public void GroupFindings_CarriesTheFindingDetailsAndTheLatestOccurrence()
    {
        var finding = new AnalysisFinding
        {
            Id = 7,
            RuleId = "CA3075",
            Title = "Insecure DTD",
            Message = "msg",
            Category = AnalysisCategory.Sast,
            Severity = AnalysisSeverity.High,
            Status = AnalysisFindingStatus.Open,
            FirstSeenAt = FirstSeen,
            Cwe = "CWE-611",
            HelpUri = "https://example.test/CA3075"
        };
        var older = new AnalysisFindingOccurrence
        {
            AnalysisFindingId = 7,
            AnalysisFinding = finding,
            ToolName = "old-tool",
            Symbol = "Old.Symbol",
            BranchName = "old-branch",
            CommitHash = new string('a', 40),
            CreatedAt = FirstSeen
        };
        var latest = new AnalysisFindingOccurrence
        {
            AnalysisFindingId = 7,
            AnalysisFinding = finding,
            ToolName = "roslyn",
            Symbol = "Xml.Load",
            BranchName = "develop",
            CommitHash = new string('b', 40),
            CreatedAt = FirstSeen.AddDays(5)
        };

        var row = Assert.Single(AnalysisRunResultRepository.GroupFindings(new[] { older, latest }.AsQueryable()));

        Assert.Equal(FirstSeen, row.FirstSeenAt);
        Assert.Equal("CWE-611", row.Cwe);
        Assert.Equal("https://example.test/CA3075", row.HelpUri);
        Assert.Equal("roslyn", row.ToolName);
        Assert.Equal("Xml.Load", row.Symbol);
        Assert.Equal("develop", row.BranchName);
        Assert.Equal(new string('b', 40), row.CommitHash);
    }

    /// <summary>L17: the row shows the message of the run's latest occurrence, not the one stored when the finding was
    /// first seen (Ikeiros run 4020 showed a 9-namespace cycle its own occurrence reported as 4), and falls back to the
    /// stored message when no occurrence carries one.</summary>
    [Fact]
    public void GroupFindings_ShowsTheLatestOccurrenceMessage_AndFallsBackToTheStoredOne()
    {
        var finding = new AnalysisFinding
        {
            Id = 9,
            RuleId = "architecture-cycle",
            Title = "Architecture dependency cycle",
            Message = "Namespace dependency cycle between 9 namespaces",
            Category = AnalysisCategory.Architecture,
            Severity = AnalysisSeverity.Medium,
            Status = AnalysisFindingStatus.Open,
            FirstSeenAt = FirstSeen
        };
        AnalysisFindingOccurrence Occurrence(string message, int days) => new()
        {
            AnalysisFindingId = 9,
            AnalysisFinding = finding,
            Message = message,
            CreatedAt = FirstSeen.AddDays(days)
        };

        var current = Assert.Single(AnalysisRunResultRepository.GroupFindings(new[]
        {
            Occurrence("Namespace dependency cycle between 9 namespaces", 0),
            Occurrence("Namespace dependency cycle between 4 namespaces", 1)
        }.AsQueryable()));
        var withoutMessage = Assert.Single(AnalysisRunResultRepository.GroupFindings(new[] { Occurrence("", 1) }.AsQueryable()));

        Assert.Equal("Namespace dependency cycle between 4 namespaces", current.Message);
        Assert.Equal("Namespace dependency cycle between 9 namespaces", withoutMessage.Message);
    }
}
