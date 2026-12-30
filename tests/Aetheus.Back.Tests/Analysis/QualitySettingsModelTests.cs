// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;

namespace Aetheus.Back.Tests.Analysis;

/// <summary>PLAN-004, lot 1: the levels merge setting by setting with their origin, and the validator refuses one error at a
/// time, each naming the setting and what is expected.</summary>
public sealed class QualitySettingsModelTests
{
    private const string Minimum = QualitySettingKeys.LineCoverageMinimum;

    [Fact]
    public void NoLevel_GivesTheValuesOfAetheus()
    {
        var settings = QualitySettingsMerge.Merge([]);

        Assert.Equal(new QualityGradeScale(85, 65, 55, 40, null, true), settings.LineCoverage);
        Assert.Equal(new QualityGradeScale(3, 5, 8, 12, 20, false), settings.Duplication);
        Assert.Equal(new QualityGradeScale(15, 20, 25, 35, 50, false), settings.Complexity);
        Assert.Equal(new QualityGradeScale(0, 1, 2, 4, 8, false), settings.Cycles);
        Assert.Equal(new QualityGradeScale(0, 5, 20, null, null, false), settings.BuildWarnings);
        Assert.Null(settings.BranchCoverageMinimum);
        Assert.Equal((15, 50), (settings.DuplicationBlockIgnoredBelow, settings.DuplicationBlockCostsAFrom));
        Assert.Equal(["**/GlobalUsings.cs", "**/*.g.cs", "**/*.Designer.cs"], settings.DuplicationExclude);
        Assert.False(settings.LineCoverageBlocks || settings.DuplicationBlocks || settings.ComplexityBlocks);
        Assert.Equal((AnalysisGrade.F, AnalysisGrade.D, 5, AnalysisGrade.F), (settings.CriticalFindingGrade,
            settings.HighFindingGrade, settings.OtherFindingsUpToB, settings.MinimumDeliveryGrade));
        Assert.All(settings.Settings, setting => Assert.Equal(AnalysisPolicyScope.System, setting.Scope));
        Assert.Equal(QualitySettingsCatalog.Definitions.Count, settings.Settings.Count);
    }

    [Fact]
    public void EveryValueOfAetheus_IsAcceptedByTheValidator_AndInOrder()
    {
        var errors = QualitySettingsValidator.TryRead(
            QualitySettingsCatalog.Definitions.Select(definition => KeyValuePair.Create(definition.Key, definition.AetheusValue)),
            out var document);

        Assert.Empty(errors);
        Assert.Equal(QualitySettingsCatalog.Definitions.Count, document!.Values.Count);
        Assert.All(QualitySettingsMerge.Merge([]).Settings, setting => Assert.Null(setting.BroughtBackFrom));
    }

    [Theory]
    [InlineData(AnalysisPolicyScope.Global, 81)]
    [InlineData(AnalysisPolicyScope.Organization, 82)]
    [InlineData(AnalysisPolicyScope.Project, 83)]
    [InlineData(AnalysisPolicyScope.Pipeline, 84)]
    public void TheMostPreciseLevel_Wins_AndGivesItsOrigin(AnalysisPolicyScope last, double expected)
    {
        // The levels are given out of order on purpose: the scope decides, not the position.
        QualitySettingsLevel[] levels =
        [
            Level(AnalysisPolicyScope.Pipeline, "toto-quality", 0, (Minimum, 84)),
            Level(AnalysisPolicyScope.Global, null, 4, (Minimum, 81)),
            Level(AnalysisPolicyScope.Project, "Toto", 6, (Minimum, 83)),
            Level(AnalysisPolicyScope.Organization, "Mon organisation", 5, (Minimum, 82))
        ];
        var applied = levels.Where(level => level.Scope <= last).ToList();

        var setting = QualitySettingsMerge.Merge(applied)[Minimum];

        var origin = applied.Single(level => level.Scope == last);
        Assert.Equal(expected, setting.Value.GetDouble());
        Assert.Equal((last, origin.Name, origin.Version), (setting.Scope, setting.Name, setting.Version));
    }

    [Fact]
    public void AKeyTakenOut_GoesBackToTheInheritedValue_AndTheOthersStay()
    {
        var organization = Level(AnalysisPolicyScope.Organization, "Org", 1, (Minimum, 90), (QualitySettingKeys.ComplexityMaximum, 12));
        var before = QualitySettingsMerge.Merge([organization,
            Level(AnalysisPolicyScope.Project, "Toto", 1, (Minimum, 95), (QualitySettingKeys.DuplicationMaximum, 1))]);
        var after = QualitySettingsMerge.Merge([organization,
            Level(AnalysisPolicyScope.Project, "Toto", 2, (QualitySettingKeys.DuplicationMaximum, 1))]);

        Assert.Equal(95, before.LineCoverage.A);
        Assert.Equal((90, AnalysisPolicyScope.Organization), (after.LineCoverage.A, after[Minimum].Scope));
        Assert.Equal((1, 12), (after.Duplication.A, after.Complexity.A));
    }

    [Fact]
    public void AList_ReplacesTheOneAbove_EvenEmpty()
    {
        var organization = Level(AnalysisPolicyScope.Organization, "Org", 1, (QualitySettingKeys.DuplicationExclude, new[] { "a/**", "b/**" }));

        Assert.Equal(["c/**"], QualitySettingsMerge.Merge([organization,
            Level(AnalysisPolicyScope.Project, "Toto", 1, (QualitySettingKeys.DuplicationExclude, new[] { "c/**" }))]).DuplicationExclude);
        Assert.Empty(QualitySettingsMerge.Merge([organization,
            Level(AnalysisPolicyScope.Project, "Toto", 1, (QualitySettingKeys.DuplicationExclude, Array.Empty<string>()))]).DuplicationExclude);
    }

    [Fact]
    public void AMinimumUnderTheLimitsOfTheLowerGrades_BringsThemBackToIt_WithItsOrigin()
    {
        var settings = QualitySettingsMerge.Merge([Level(AnalysisPolicyScope.Project, "Toto", 3, (Minimum, 60))]);

        Assert.Equal(new QualityGradeScale(60, 60, 55, 40, null, true), settings.LineCoverage);
        var b = settings[QualitySettingKeys.LineCoverageB];
        Assert.Equal((60d, 65d, AnalysisPolicyScope.Project, 3),
            (b.Value.GetDouble(), b.BroughtBackFrom!.Value.GetDouble(), b.Scope, b.Version));
        Assert.Null(settings[QualitySettingKeys.LineCoverageC].BroughtBackFrom);
        Assert.Equal(AnalysisGrade.A, settings.LineCoverage.GradeOf(60));
        Assert.Equal(AnalysisGrade.C, settings.LineCoverage.GradeOf(59.9));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    [InlineData(64)]
    [InlineData(85)]
    [InlineData(100)]
    public void WhateverTheMinimum_ALineCoverage_IsNeverWorseThanE(double minimum)
    {
        var scale = QualitySettingsMerge.Merge([Level(AnalysisPolicyScope.Project, "Toto", 1, (Minimum, minimum))]).LineCoverage;
        var grades = Enumerable.Range(0, 1001).Select(tenth => scale.GradeOf(tenth / 10d)).ToList();

        Assert.All(grades, grade => Assert.InRange(grade, AnalysisGrade.A, AnalysisGrade.E));
        // Never better with less coverage: the limits in force are in order.
        Assert.Equal(grades.OrderByDescending(grade => grade), grades);
        Assert.Equal(AnalysisGrade.A, scale.GradeOf(minimum));
    }

    [Fact]
    public void MaximumsPastTheLowerLimits_AndLimitsOfTwoLevels_StayInOrder()
    {
        var settings = QualitySettingsMerge.Merge([
            Level(AnalysisPolicyScope.Organization, "Org", 1, (QualitySettingKeys.DuplicationC, 4), (QualitySettingKeys.HighFinding, "E")),
            Level(AnalysisPolicyScope.Project, "Toto", 1, (QualitySettingKeys.ComplexityMaximum, 30),
                (QualitySettingKeys.DuplicationBlockIgnoredBelow, 60), (QualitySettingKeys.CriticalFinding, "B"))]);

        Assert.Equal(new QualityGradeScale(30, 30, 30, 35, 50, false), settings.Complexity);
        // The B at 5 of Aetheus is above the C at 4 of the organization: the C takes 5.
        Assert.Equal(new QualityGradeScale(3, 5, 5, 12, 20, false), settings.Duplication);
        Assert.Equal((60, 60), (settings.DuplicationBlockIgnoredBelow, settings.DuplicationBlockCostsAFrom));
        Assert.Equal(AnalysisGrade.E, settings.CriticalFindingGrade);
    }

    [Theory]
    [InlineData(0, AnalysisGrade.A)]
    [InlineData(5, AnalysisGrade.B)]
    [InlineData(20, AnalysisGrade.C)]
    [InlineData(21, AnalysisGrade.D)]
    [InlineData(5000, AnalysisGrade.D)]
    public void BuildWarnings_StopAtD(double count, AnalysisGrade expected) =>
        Assert.Equal(expected, QualitySettingsMerge.Merge([]).BuildWarnings.GradeOf(count));

    [Fact]
    public void ALevelTwice_OrAetheusAsALevel_IsRefused()
    {
        var project = Level(AnalysisPolicyScope.Project, "Toto", 1);

        Assert.Throws<ArgumentException>(() => QualitySettingsMerge.Merge([project, project]));
        Assert.Throws<ArgumentException>(() => QualitySettingsMerge.Merge([project with { Scope = AnalysisPolicyScope.System }]));
    }

    [Theory]
    [InlineData("""{"coverage.line.minimum":850}""", Minimum, QualitySettingError.OutOfBounds, "must be between 0 and 100, not 850")]
    [InlineData("""{"coverage.line.minimum":-1}""", Minimum, QualitySettingError.OutOfBounds, "must be between 0 and 100, not -1")]
    [InlineData("""{"coverage.line.minimum":"90"}""", Minimum, QualitySettingError.WrongType, "must be a number")]
    [InlineData("""{"coverage.line.minimum":null}""", Minimum, QualitySettingError.WrongType, "must be a number")]
    [InlineData("""{"complexity.maximum":12.5}""", "complexity.maximum", QualitySettingError.WrongType, "must be a whole number")]
    [InlineData("""{"complexity.maximum":0}""", "complexity.maximum", QualitySettingError.OutOfBounds, "must be between 1 and 100000, not 0")]
    [InlineData("""{"complexity.blocking":"yes"}""", "complexity.blocking", QualitySettingError.WrongType, "must be true or false")]
    [InlineData("""{"findings.high":"G"}""", "findings.high", QualitySettingError.WrongType, "must be a grade from A to F")]
    [InlineData("""{"findings.high":3}""", "findings.high", QualitySettingError.WrongType, "must be a grade from A to F")]
    [InlineData("""{"duplication.exclude":"a/**"}""", "duplication.exclude", QualitySettingError.WrongType, "must be a list of path patterns")]
    [InlineData("""{"duplication.exclude":[" "]}""", "duplication.exclude", QualitySettingError.InvalidList, "at most 100 patterns of 1 to 300 characters")]
    [InlineData("""{"coverage.ligne":90}""", "coverage.ligne", QualitySettingError.UnknownKey, "Possible here: line, branch.")]
    [InlineData("""{"coverage.line":90}""", "coverage.line", QualitySettingError.UnknownKey, "Possible here: minimum, grades, blocking.")]
    // User decision 2026-12-27: the coverage has no F, so no limit of the E to set.
    [InlineData("""{"coverage.line.grades.e":30}""", "coverage.line.grades.e", QualitySettingError.UnknownKey, "Possible here: b, c, d.")]
    [InlineData("""{"coverage.line.grades.b":50,"coverage.line.grades.d":60}""", "coverage.line.grades.d", QualitySettingError.OutOfOrder,
        "must be at most 50, the value of coverage.line.grades.b, not 60")]
    [InlineData("""{"duplication.grades.b":9,"duplication.grades.c":8}""", "duplication.grades.c", QualitySettingError.OutOfOrder,
        "must be at least 9, the value of duplication.grades.b, not 8")]
    [InlineData("""{"duplication.block.ignored_below":60,"duplication.block.costs_a_from":50}""", "duplication.block.costs_a_from",
        QualitySettingError.OutOfOrder, "must be at least 60")]
    [InlineData("""{"findings.critical":"B","findings.high":"D"}""", "findings.critical", QualitySettingError.OutOfOrder, "must be at least D")]
    public void AWrongValue_IsOneError_NamingTheSettingAndWhatIsExpected(string json, string key, string code, string message)
    {
        var errors = QualitySettingsValidator.TryRead(JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!, out var document);

        var error = Assert.Single(errors);
        Assert.Equal((key, code), (error.Key, error.Code));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        Assert.Equal(key, error.ToProblem().Parameters["key"]);
        Assert.Null(document);
    }

    [Fact]
    public void SeveralWrongValues_AreAllReported()
    {
        var errors = QualitySettingsValidator.TryRead(JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            """{"coverage.line.minimum":850,"nothing":1,"duplication.blocking":1,"complexity.maximum":10}""")!, out var document);

        Assert.Equal([Minimum, "nothing", "duplication.blocking"], errors.Select(error => error.Key));
        Assert.Null(document);
    }

    [Fact]
    public void AStoredText_IsCanonical_AndReadsBack()
    {
        var document = Document(("findings.high", "e"), (Minimum, 95.0), (QualitySettingKeys.DuplicationExclude, new[] { " a/** ", "a/**" }));

        const string text = """{"coverage.line.minimum":95,"duplication.exclude":["a/**"],"findings.high":"E"}""";
        Assert.Equal(text, document.ToJson());
        Assert.Empty(QualitySettingsDocument.FromJson(text).ChangedKeys(document));
        Assert.Equal([Minimum, "findings.high"], document.ChangedKeys(Document((Minimum, 90), (QualitySettingKeys.DuplicationExclude, new[] { "a/**" }))));
    }

    /// <summary>A return to this version after a later one stored what this one does not know: an unknown key, a value it does
    /// not accept, limits in an order it refuses. The text is read, applies what it can, and loses nothing.</summary>
    [Fact]
    public void AStoredText_OfALaterVersion_IsRead_AndKeepsWhatThisOneCannotUse()
    {
        const string text = """{"coverage.line.minimum":95,"complexity.maximum":"auto","later.setting":{"a":[1]}}""";

        var document = QualitySettingsDocument.FromJson(text);

        Assert.Equal([Minimum], document.Values.Keys);
        Assert.Equal(["complexity.maximum", "later.setting"], document.Unread.Keys);
        Assert.Equal(text, document.ToJson());
        var settings = QualitySettingsMerge.Merge([new(AnalysisPolicyScope.Project, "Toto", 1, document),
            new(AnalysisPolicyScope.Organization, "Org", 1, QualitySettingsDocument.FromJson("""{"duplication.grades.b":9,"duplication.grades.c":8}"""))]);
        Assert.Equal((95, 15), (settings.LineCoverage.A, settings.Complexity.A));
        Assert.Equal((9, 9), (settings.Duplication.B, settings.Duplication.C));
        // The next document keeps the unread values, except the one it writes itself.
        Assert.Equal("""{"complexity.maximum":12,"later.setting":{"a":[1]}}""",
            Document((QualitySettingKeys.ComplexityMaximum, 12)).KeepingUnreadOf(document).ToJson());
    }

    /// <summary>Half a surrogate pair is no text: a refusal like the others, not an exception.</summary>
    [Theory]
    [InlineData("""{"duplication.exclude":["a/\ud800"]}""", "duplication.exclude")]
    [InlineData("""{"findings.high":"\udc00"}""", "findings.high")]
    public void HalfASurrogatePair_IsAWrongType(string json, string key)
    {
        var error = Assert.Single(QualitySettingsValidator.TryRead(JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!, out _));

        Assert.Equal((key, QualitySettingError.WrongType), (error.Key, error.Code));
    }

    private static QualitySettingsLevel Level(AnalysisPolicyScope scope, string? name, int version, params (string Key, object Value)[] values) =>
        new(scope, name, version, Document(values));

    private static QualitySettingsDocument Document(params (string Key, object Value)[] values)
    {
        var errors = QualitySettingsValidator.TryRead(
            values.Select(value => KeyValuePair.Create(value.Key, JsonSerializer.SerializeToElement(value.Value))), out var document);
        Assert.Empty(errors);
        return document!;
    }
}
