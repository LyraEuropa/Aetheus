// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Analysis;

namespace Aetheus.Back.Tests.Analysis;

public sealed class AnalysisGradeReasonsJsonTests
{
    [Fact]
    public void TheReasons_RoundTripThroughTheStoredForm()
    {
        var reasons = new[]
        {
            new AnalysisGradeReasonDto { Kind = AnalysisGradeReasonKind.FlakyTests, Subject = "unit", Detail = "A.T1", Count = 1 },
            new AnalysisGradeReasonDto { Kind = AnalysisGradeReasonKind.NotDeployable, Count = 2 }
        };

        var parsed = AnalysisGradeReasonsJson.Parse(AnalysisGradeReasonsJson.Serialize(reasons));

        Assert.Equal(2, parsed.Count);
        Assert.Equal(AnalysisGradeReasonKind.FlakyTests, parsed[0].Kind);
        Assert.Equal("unit", parsed[0].Subject);
        Assert.Equal(2, parsed[1].Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("null")]
    public void ANullOrBlankColumn_HasNoReason(string? json) => Assert.Empty(AnalysisGradeReasonsJson.Parse(json));

    [Theory]
    [InlineData("{not json")]
    [InlineData("[{\"Kind\":\"NoSuchKind\"}]")]
    [InlineData("{\"Kind\":\"FlakyTests\"}")]
    [InlineData("[1,2")]
    public void ACorruptColumn_DegradesToNoReason_InsteadOfThrowing(string json) =>
        Assert.Empty(AnalysisGradeReasonsJson.Parse(json));

    [Fact]
    public void ACorruptStoredVerdict_StillShowsAReasonOnTheDeployedGrade_NeverBreaksTheRead()
    {
        // The seal's letter is B but its stored reasons are corrupt: the empty list makes the qualification fall back
        // to the SealWithoutDetail reason, so the grade below A is still explained.
        var release = new DeployedRelease(
            1, 10, "1.6.0", null, AnalysisGrade.B, true, 0, 20, 5, AnalysisGradeReasonsJson.Parse("{corrupt"));

        var qualification = AnalysisDeployedQualification.Qualify(release);

        Assert.Equal(AnalysisGradeReasonKind.SealWithoutDetail, Assert.Single(qualification.Reasons).Kind);
    }
}
