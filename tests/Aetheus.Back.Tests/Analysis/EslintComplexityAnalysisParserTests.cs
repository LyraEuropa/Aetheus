// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Analysis;
using Aetheus.Back.Exceptions;

namespace Aetheus.Back.Tests.Analysis;

/// <summary>The eslint-complexity scanner's report, turned into the complexity measures the quality grade reads
/// (grade.complexity.maximum) and the findings of the functions above the threshold of the C# step.</summary>
public sealed class EslintComplexityAnalysisParserTests
{
    /// <summary>A real report: the pinned ESLint and the configuration application-quality installs, run on the folder
    /// of the toto-typescript project (checkTitle 5, priorityOf 2, three test callbacks at 1; dist/ left out). It was
    /// recorded with that folder (toolchains/typescript) mounted at /src, hence its /src/src/... paths: it is not the
    /// output of the toto-typescript pipeline, which scans from the repository root (/src/toolchains/typescript/...)
    /// and also measures the other JavaScript of the Toto repository.</summary>
    [Fact]
    public void Parse_RealReportOfTheTypeScriptFixture_PublishesTheMeasuresOfEveryFunction()
    {
        var content = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "eslint-complexity", "toto-typescript.json"));

        var parsed = EslintComplexityAnalysisParser.Parse(content);

        var metrics = parsed.Metrics.ToDictionary(metric => metric.Key, metric => metric);
        Assert.Equal(5, metrics["complexity.cyclomatic.maximum"].Value);
        Assert.Equal(2, metrics["complexity.cyclomatic.average"].Value);
        Assert.Equal(5, metrics["complexity.methods.total"].Value);
        Assert.Equal(0, metrics["complexity.methods.high"].Value);
        Assert.All(parsed.Metrics, metric =>
        {
            Assert.Equal("ESLint", metric.ToolName);
            Assert.Equal("javascript", metric.Language);
            Assert.Equal("project", metric.Scope);
        });
        Assert.Equal(AnalysisMetricDirection.LowerIsBetter, metrics["complexity.cyclomatic.maximum"].Direction);
        Assert.Equal(AnalysisMetricDirection.Informational, metrics["complexity.methods.total"].Direction);
        Assert.Empty(parsed.Findings);
    }

    [Fact]
    public void Parse_FunctionAboveTheThreshold_IsAFindingIdentifiedByItsNameNotItsLine()
    {
        static string Report(int line, int complexity) => $$"""
            [{"filePath":"/src/src/shared/query.ts","messages":[
              {"ruleId":"complexity","severity":1,"message":"Function 'filterEntries' has a complexity of {{complexity}}. Maximum allowed is 0.","line":{{line}}},
              {"ruleId":"complexity","severity":1,"message":"Arrow function has a complexity of 3. Maximum allowed is 0.","line":90},
              {"ruleId":null,"severity":1,"message":"'/* eslint-disable */' has no effect because you have 'noInlineConfig' setting in your config.","line":1}
            ]}]
            """;

        var first = EslintComplexityAnalysisParser.Parse(Report(71, 18));
        var moved = EslintComplexityAnalysisParser.Parse(Report(75, 19));

        var finding = Assert.Single(first.Findings);
        Assert.Equal(EslintComplexityAnalysisParser.RuleId, finding.RuleId);
        Assert.Equal("src/shared/query.ts", finding.FilePath);
        Assert.Equal(71, finding.StartLine);
        Assert.Equal(AnalysisCategory.CodeQuality, finding.Category);
        Assert.Equal(AnalysisSeverity.Medium, finding.Severity);
        Assert.Equal("Function 'filterEntries' has a cyclomatic complexity of 18, above the threshold of 15.", finding.Message);
        Assert.Equal(finding.Fingerprint, Assert.Single(moved.Findings).Fingerprint);
        var metrics = first.Metrics.ToDictionary(metric => metric.Key, metric => metric.Value);
        Assert.Equal(18, metrics["complexity.cyclomatic.maximum"]);
        Assert.Equal(10.5, metrics["complexity.cyclomatic.average"]);
        Assert.Equal(2, metrics["complexity.methods.total"]);
        Assert.Equal(1, metrics["complexity.methods.high"]);
    }

    [Fact]
    public void Parse_ReportWithoutFunction_PublishesNoMeasure()
    {
        var parsed = EslintComplexityAnalysisParser.Parse("""[{"filePath":"/src/src/types.d.ts","messages":[]}]""");

        Assert.Empty(parsed.Metrics);
        Assert.Empty(parsed.Findings);
    }

    [Theory]
    [InlineData("""{"results":[]}""")]
    [InlineData("""[{"filePath":"/src/a.ts","messages":[{"ruleId":null,"fatal":true,"severity":2,"message":"Parsing error: ';' expected.","line":3}]}]""")]
    [InlineData("""[{"filePath":"/src/a.ts","messages":[{"ruleId":"complexity","severity":1,"message":"Function 'f' is too complex.","line":3}]}]""")]
    [InlineData("not json")]
    public void Parse_UnreadableOrUnmeasuredReport_IsRefused(string content) =>
        Assert.Throws<BadRequestException>(() => EslintComplexityAnalysisParser.Parse(content));
}
