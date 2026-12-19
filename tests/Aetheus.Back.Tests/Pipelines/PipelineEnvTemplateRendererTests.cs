// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Exceptions;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>The environment sample is rendered into the dotenv file Compose reads (ADR-057): every value
/// reaches Compose exactly as stored, and a value that is missing never becomes an empty setting.</summary>
public sealed class PipelineEnvTemplateRendererTests
{
    private static Dictionary<string, string> Variables(params (string Key, string Value)[] values) =>
        values.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void ValuesAreWrittenInDoubleQuotes_WithBackslashQuoteAndDollarEscaped()
    {
        var rendered = PipelineEnvTemplateRenderer.Render(
            "DB_PASSWORD=#{DB_PASSWORD}#\nPLAIN=#{PLAIN}#\n",
            Variables(("DB_PASSWORD", "a$b\"c#d\\e f"), ("PLAIN", "plain-value=with=equals")));

        Assert.Equal("DB_PASSWORD=\"a\\$b\\\"c#d\\\\e f\"\nPLAIN=\"plain-value=with=equals\"\n", rendered);
    }

    [Fact]
    public void ALineMixingTextAndPlaceholders_IsRenderedAndQuotedAsOneValue()
    {
        var rendered = PipelineEnvTemplateRenderer.Render(
            "ConnectionStrings__Default=Host=db;Password=#{DB_PASSWORD}#;User=#{DB_USER}#\n",
            Variables(("DB_PASSWORD", "p@ss"), ("DB_USER", "app")));

        Assert.Equal("ConnectionStrings__Default=\"Host=db;Password=p@ss;User=app\"\n", rendered);
    }

    [Fact]
    public void CommentsAndBlankLines_PassThroughUnchanged()
    {
        var rendered = PipelineEnvTemplateRenderer.Render(
            "# a comment naming #{NOT_A_VARIABLE}# is not read\n\nAPPNAME=#{APPNAME}#\n",
            Variables(("APPNAME", "wordmorrow")));

        Assert.Equal("# a comment naming #{NOT_A_VARIABLE}# is not read\n\nAPPNAME=\"wordmorrow\"\n", rendered);
    }

    [Fact]
    public void AnUndefinedVariable_FailsInsteadOfWritingAnEmptySetting()
    {
        var failure = Assert.Throws<BadRequestException>(() =>
            PipelineEnvTemplateRenderer.Render("JWT_KEY=#{JWT_KEY}#\n", Variables(("OTHER", "x"))));

        Assert.Contains("JWT_KEY", failure.Message, StringComparison.Ordinal);
        Assert.Contains("not defined", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryMissingAndEmptyVariable_IsReportedInTheSameRefusal()
    {
        var failure = Assert.Throws<BadRequestException>(() =>
            PipelineEnvTemplateRenderer.Render(
                "APPNAME=#{APPNAME}#\nDB_USER=#{DB_USER}#\nDB_NAME=#{DB_USER}#\nJWT_KEY=#{JWT_KEY}#\nADMIN=#{ADMIN_EMAIL}#\nOK=#{OK}#\n",
                Variables(("OK", "fine"), ("ADMIN_EMAIL", ""))));

        Assert.Contains("'APPNAME', 'DB_USER', 'JWT_KEY'", failure.Message, StringComparison.Ordinal);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(failure.Message, "'DB_USER'"));
        Assert.Contains("empty: 'ADMIN_EMAIL'", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("'OK'", failure.Message, StringComparison.Ordinal);
        Assert.Contains("vault", failure.Message, StringComparison.Ordinal);
        Assert.Contains("environment", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnEmptyVariable_Fails_BecauseComposeWouldReadItAsMissing()
    {
        var failure = Assert.Throws<BadRequestException>(() =>
            PipelineEnvTemplateRenderer.Render("ADMIN_EMAIL=#{ADMIN_EMAIL}#\n", Variables(("ADMIN_EMAIL", ""))));

        Assert.Contains("ADMIN_EMAIL", failure.Message, StringComparison.Ordinal);
        Assert.Contains("empty", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>R-64: every application runs without a mail server, so its settings left undefined or empty render
    /// empty and the deployment goes on; any other missing value is still refused.</summary>
    [Fact]
    public void AMailServerSettingUndefinedOrEmpty_RendersEmpty_InsteadOfRefusingTheDeployment()
    {
        var rendered = PipelineEnvTemplateRenderer.Render(
            "SMTP_HOST=#{SMTP_HOST}#\nSMTP_PASSWORD=#{SMTP_PASSWORD}#\nAPPNAME=#{APPNAME}#\n",
            Variables(("SMTP_HOST", ""), ("APPNAME", "wordmorrow")));

        Assert.Equal("SMTP_HOST=\"\"\nSMTP_PASSWORD=\"\"\nAPPNAME=\"wordmorrow\"\n", rendered);

        var failure = Assert.Throws<BadRequestException>(() => PipelineEnvTemplateRenderer.Render(
            "SMTP_PASSWORD=#{SMTP_PASSWORD}#\nJWT_KEY=#{JWT_KEY}#\n", Variables()));
        Assert.Contains("'JWT_KEY'", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("SMTP_PASSWORD", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AMailServerSettingWithALineBreak_IsStillRefused()
    {
        Assert.Throws<BadRequestException>(() =>
            PipelineEnvTemplateRenderer.Render("SMTP_HOST=#{SMTP_HOST}#\n", Variables(("SMTP_HOST", "a\nB=c"))));
    }

    [Theory]
    [InlineData("line one\nline two")]
    [InlineData("with\rreturn")]
    [InlineData("with\0nul")]
    public void AValueWithALineBreak_IsRefused_BecauseItCouldAddAnotherSetting(string value)
    {
        Assert.Throws<BadRequestException>(() =>
            PipelineEnvTemplateRenderer.Render("X=#{X}#\n", Variables(("X", value))));
    }

    [Theory]
    [InlineData("NOT A KEY=#{X}#")]
    [InlineData("=#{X}#")]
    [InlineData("just a line")]
    public void AMalformedLine_IsRefused(string line)
    {
        Assert.Throws<BadRequestException>(() =>
            PipelineEnvTemplateRenderer.Render(line + "\n", Variables(("X", "v"))));
    }

    [Fact]
    public void AnOptionalPlaceholderAbsentOrEmpty_RendersEmpty_WhileARequiredOneStaysRefused()
    {
        var rendered = PipelineEnvTemplateRenderer.Render(
            "ORS_API_KEY=#{ORS_API_KEY?}#\nMAPBOX_ACCESS_TOKEN=#{MAPBOX_ACCESS_TOKEN?}#\nAPPNAME=#{APPNAME}#\n",
            Variables(("MAPBOX_ACCESS_TOKEN", ""), ("APPNAME", "ikaeros")));

        Assert.Equal("ORS_API_KEY=\"\"\nMAPBOX_ACCESS_TOKEN=\"\"\nAPPNAME=\"ikaeros\"\n", rendered);

        // A typo in a required secret name still fails; an optional neighbour does not hide it.
        var failure = Assert.Throws<BadRequestException>(() => PipelineEnvTemplateRenderer.Render(
            "ORS_API_KEY=#{ORS_API_KEY?}#\nJWT_KEY=#{JWT_KEYY}#\n", Variables(("JWT_KEY", "x"))));
        Assert.Contains("'JWT_KEYY'", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("ORS_API_KEY", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnOptionalPlaceholderPresent_UsesItsValue()
    {
        var rendered = PipelineEnvTemplateRenderer.Render(
            "KNMI_API_KEY=#{KNMI_API_KEY?}#\n", Variables(("KNMI_API_KEY", "k$ey")));

        Assert.Equal("KNMI_API_KEY=\"k\\$ey\"\n", rendered);
    }

    [Fact]
    public void AnOptionalPlaceholderWithALineBreak_IsStillRefused()
    {
        Assert.Throws<BadRequestException>(() =>
            PipelineEnvTemplateRenderer.Render("X=#{X?}#\n", Variables(("X", "a\nB=c"))));
    }

    [Fact]
    public void ANameUsedBothMarkedAndUnmarked_StaysRequiredWhereItIsNotMarked()
    {
        Assert.Throws<BadRequestException>(() =>
            PipelineEnvTemplateRenderer.Render("A=#{X?}#\nB=#{X}#\n", Variables()));
    }

    [Theory]
    [InlineData("X=#{X??}#")]
    [InlineData("X=#{?X}#")]
    [InlineData("X=#{X ?}#")]
    public void AMalformedOptionalMarker_IsRefused(string line)
    {
        Assert.Throws<BadRequestException>(() =>
            PipelineEnvTemplateRenderer.Render(line + "\n", Variables()));
    }

    [Fact]
    public void TheReport_NamesTheOptionalPlaceholdersRenderedEmpty_AndNeverAValue()
    {
        var report = PipelineEnvTemplateRenderer.RenderWithReport(
            "A=#{ORS_API_KEY?}#\nB=#{MAPBOX_ACCESS_TOKEN?}#\nC=#{ORS_API_KEY?}#\nD=#{KNMI_API_KEY?}#\nE=#{SMTP_HOST}#\n",
            Variables(("MAPBOX_ACCESS_TOKEN", "mapbox-secret-value"), ("KNMI_API_KEY", "")));

        Assert.Equal(["ORS_API_KEY", "KNMI_API_KEY"], report.EmptyOptionalNames);
        Assert.Contains("mapbox-secret-value", report.Content, StringComparison.Ordinal);
        var notice = PipelineEnvFilePreparer.DescribeEmptyOptional(report.EmptyOptionalNames)!;
        Assert.Contains("ORS_API_KEY, KNMI_API_KEY", notice, StringComparison.Ordinal);
        Assert.DoesNotContain("mapbox", notice, StringComparison.OrdinalIgnoreCase);
        Assert.Null(PipelineEnvFilePreparer.DescribeEmptyOptional([]));
        Assert.Null(PipelineEnvFilePreparer.DescribeEmptyOptional(null));
    }

    [Fact]
    public void NoOptionalPlaceholder_MeansAnEmptyReport()
    {
        var report = PipelineEnvTemplateRenderer.RenderWithReport("A=#{A}#\n", Variables(("A", "x")));

        Assert.Empty(report.EmptyOptionalNames);
    }

    [Fact]
    public void RequiredAndOptionalNames_SplitTheMarkedPlaceholders_AndReferencedNamesKeepsBoth()
    {
        const string sample = "# #{IGNORED?}#\nA=#{DB_PASSWORD}#\nB=#{ORS_API_KEY?}#\nC=#{BOTH?}#\nD=#{BOTH}#\n";

        Assert.Equal(["DB_PASSWORD", "BOTH"], PipelineEnvTemplateRenderer.RequiredNames(sample));
        Assert.Equal(["ORS_API_KEY"], PipelineEnvTemplateRenderer.OptionalNames(sample));
        Assert.Equal(["DB_PASSWORD", "ORS_API_KEY", "BOTH"], PipelineEnvTemplateRenderer.ReferencedNames(sample));
    }

    [Fact]
    public void ReferencedNames_ListsTheNamesOfTheValueLinesOnly()
    {
        var names = PipelineEnvTemplateRenderer.ReferencedNames(
            "# not #{IGNORED}#\nA=#{DB_PASSWORD}#\nB=x#{DB_PASSWORD}#y#{JWT_KEY}#\n");

        Assert.Equal(["DB_PASSWORD", "JWT_KEY"], names);
    }
}
