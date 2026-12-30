// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Text;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Services;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// Which project files the generic CI, quality and QA take for test projects. The three carry the same reading, so a
/// project the CI tests is never one the quality or the QA leaves out: comments are no declaration, a comment that is
/// never closed hides nothing, a package id is read whatever its letter case. The CI and the quality run their real
/// defaults in the demo repository (<see cref="DemoSolutionRun"/>), the QA its real default and its real browser step.
/// </summary>
public sealed class TestProjectDetectionTests
{
    private const string TestProject = "Demo.Core.Tests.csproj";

    /// <summary>The default of each template, on the whole solution and on a filter of it: the two lists it can read.</summary>
    private static readonly (string Template, string SolutionFile)[] EveryList =
        [("ci", ""), ("ci", "Demo.Linux.slnf"), ("quality", ""), ("quality", "Demo.Linux.slnf")];

    /// <summary>A comment is no declaration (CI1). A project that only names xunit in a comment is no test project, on one
    /// line or over several.</summary>
    [Fact]
    public async Task AProjectThatNamesATestFrameworkInACommentOnly_IsNotTested()
    {
        foreach (var list in EveryList)
        {
            var run = await RunAsync(list, core: """
                <Project Sdk="Microsoft.NET.Sdk">
                  <!-- tested by xunit --> <PropertyGroup><Nullable>enable</Nullable></PropertyGroup> <!-- Microsoft.NET.Test.Sdk
                       and MSTest live in tests/,
                       never here: <IsTestProject>true</IsTestProject> -->
                </Project>
                """);

            Assert.False(Tested(run, "Demo.Core.csproj"), $"{list}");
            Assert.True(Tested(run, TestProject), $"{list}");
        }
    }

    /// <summary>The browser test projects of the fleet (Ats, Atlas, Lexaidos) name their framework by the package
    /// Microsoft.Playwright.NUnit only: test projects, built and not run, with a warning.</summary>
    [Theory]
    [InlineData("Microsoft.Playwright.NUnit")]
    [InlineData("microsoft.playwright.mstest")]
    public async Task ABrowserTestProjectNamedByItsPlaywrightPackageOnly_IsBuiltAndNotRun_WithAWarning(string package)
    {
        foreach (var list in EveryList)
        {
            var run = await RunAsync(list, coreTests:
                $"<Project Sdk=\"Microsoft.NET.Sdk\"><!-- its runner --><ItemGroup><PackageReference Include=\"{package}\" /></ItemGroup></Project>");

            Assert.True(run.Errors.Contains($"{TestProject} is a browser end-to-end test project", StringComparison.Ordinal), $"{list}: {run.Errors}");
            Assert.False(Tested(run, TestProject), $"{list}");
        }
    }

    /// <summary>What stands in a comment, or in a CDATA section, takes no test project out of the tests; a comment or a section
    /// that is never closed hides nothing of the file, and is said.</summary>
    [Theory]
    [InlineData("<!-- <IsTestProject>false</IsTestProject> -->", false)]
    [InlineData("<!-- no Microsoft.Playwright here:\n the browser tests are elsewhere -->", false)]
    [InlineData("<!-- never closed", true)]
    [InlineData("<Description><![CDATA[ never closed </Description>", true)]
    [InlineData("<Description><![CDATA[ starts with <!-- in the file ]]></Description>", false)]
    [InlineData("<Description><![CDATA[ <IsTestProject>false</IsTestProject> ]]></Description>", false)]
    [InlineData("<!-- <![CDATA[ --><!--> <IsTestProject>false</IsTestProject> -->", false)]
    public async Task ACommentOrACDataSection_NeverTakesATestProjectOut(string before, bool warned)
    {
        foreach (var list in new[] { EveryList[0], EveryList[3] })
        {
            var run = await RunAsync(list, coreTests:
                $"<Project Sdk=\"Microsoft.NET.Sdk\">\n{before}\n<ItemGroup><PackageReference Include=\"xunit\" /></ItemGroup>\n</Project>");

            Assert.True(Tested(run, TestProject), $"{list}: {run.Errors}");
            Assert.Equal(warned, run.Errors.Contains($"{TestProject} holds an XML comment or CDATA section that is never closed", StringComparison.Ordinal));
        }
    }

    /// <summary>What a project really declares decides: IsTestProject false is built, not run (R-35). The letter case is read
    /// on references only, so a description that says xUnit makes no test project.</summary>
    [Theory]
    [InlineData("<!-- a benchmark --><PropertyGroup><IsTestProject>false</IsTestProject></PropertyGroup><ItemGroup><PackageReference Include=\"xunit\" /></ItemGroup>", false)]
    [InlineData("<PropertyGroup><Description>Helpers for xUnit and NUnit</Description></PropertyGroup>", false)]
    [InlineData("<ItemGroup><PackageReference Include=\"Opportunity.Client\" /></ItemGroup>", false)]
    [InlineData("<ItemGroup><PackageReference Include=\"XUNIT.V3\" /></ItemGroup>", true)]
    [InlineData("<ItemGroup><PackageReference Include='NUnit' /></ItemGroup>", true)]
    [InlineData("<Sdk Name=\"Other\" /><Import Project=\"Sdk.props\" Sdk=\"mstest.sdk\" />", true)]
    public async Task ADeclarationDecides_AndAReferenceIsReadWhateverItsLetterCase(string content, bool isTest)
    {
        foreach (var list in new[] { EveryList[0], EveryList[3] })
        {
            var run = await RunAsync(list, core: $"<Project Sdk=\"Microsoft.NET.Sdk\">{content}</Project>");

            Assert.True(isTest == Tested(run, "Demo.Core.csproj"), $"{list}: {run.Errors}");
        }
    }

    /// <summary>The QA default reads the project files of the sealed source the same way.</summary>
    [Theory]
    [InlineData("<!-- xunit --><PropertyGroup />", "holds no test project this QA can run")]
    [InlineData("<ItemGroup><PackageReference Include=\"Microsoft.Playwright.NUnit\" /></ItemGroup>", "Demo.Tests.csproj is a browser end-to-end test project")]
    [InlineData("<!-- <IsTestProject>false</IsTestProject> --><ItemGroup><PackageReference Include=\"xunit\" /></ItemGroup>", null)]
    [InlineData("<!-- no Microsoft.Playwright --><ItemGroup><PackageReference Include=\"xunit\" /></ItemGroup>", null)]
    [InlineData("<!-- never closed <ItemGroup><PackageReference Include=\"NUnit\" /></ItemGroup>", null)]
    public async Task TheQaDefault_ReadsTheProjectsAsTheCi(string content, string? notRun)
    {
        var run = await QaDefaultFailedTestRecapTests.RunQaDefaultAsync(
            QaDefaultFailedTestRecapTests.MtpGlobalJson, $"<Project Sdk=\"Microsoft.NET.Sdk\">{content}</Project>",
            "Test run summary: Passed!\n  total: 2\n", exitCode: 0);

        Assert.Equal(notRun is null, run.Output.Contains("Test run summary: Passed!", StringComparison.Ordinal));
        if (notRun is null) Assert.True(run.ExitCode == 0, run.Errors);
        else Assert.Contains(notRun, run.Errors, StringComparison.Ordinal);
    }

    /// <summary>The QA refuses to be green without the browser tests its source holds: it finds them by the same reading.</summary>
    [Theory]
    [InlineData("<ItemGroup><PackageReference Include=\"Microsoft.Playwright.NUnit\" /></ItemGroup>", true)]
    [InlineData("<!-- <IsTestProject>false</IsTestProject> --><ItemGroup><PackageReference Include=\"microsoft.playwright.xunit\" /></ItemGroup>", true)]
    [InlineData("<!-- <PackageReference Include=\"Microsoft.Playwright.NUnit\" /> --><ItemGroup><PackageReference Include=\"xunit\" /></ItemGroup>", false)]
    [InlineData("<ItemGroup><PackageReference Include=\"Microsoft.Playwright\" /></ItemGroup>", false)]
    public async Task TheBrowserStepOfTheQa_FindsTheBrowserTestProjects(string content, bool found)
    {
        var definition = YamlParsingHelper.Deserializer.Deserialize<PipelineYamlDefinition>(
            DeliveryTemplateCatalog.ReadResource("generic/application-qa.yaml"))!;
        var shell = Assert.Single(
            definition.Stages.SelectMany(stage => stage.Steps), step => step.Name == "Run the project's browser tests against V").Shell;
        var root = Directory.CreateTempSubdirectory("qa-browser-").FullName;
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, ".qa-v", "tests", "Demo.E2E")).FullName;
            await File.WriteAllTextAsync(
                Path.Combine(project, "Demo.E2E.csproj"), $"<Project Sdk=\"Microsoft.NET.Sdk\">{content}</Project>", TestContext.Current.CancellationToken);

            // No browser command is declared: the step fails when the source holds such a project, warns when it holds none.
            var (exitCode, errors) = await RunShellAsync(shell, root);

            Assert.True(found == (exitCode != 0), errors);
            Assert.Contains(
                found ? "holds a browser test project (tests/Demo.E2E)" : "no browser end-to-end command is declared", errors, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>A template cannot call another one, so the reading is written four times: it must stay the same text.</summary>
    [Fact]
    public void TheCi_TheQuality_AndTheQa_CarryTheSameReading()
    {
        string[] places = [.. new[] { "ci", "quality", "qa" }.SelectMany(template =>
            DeliveryTemplateCatalog.ReadResource($"generic/application-{template}.yaml").ReplaceLineEndings("\n").Split("project_text() {").Skip(1))];

        var readings = places.Select(text => string.Join('\n', text.Split('\n').Select(line => line.Trim()).TakeWhile(line => !line.StartsWith("! printf", StringComparison.Ordinal))));

        Assert.Equal(4, places.Length);
        Assert.Single(readings.Distinct(StringComparer.Ordinal));
    }

    private static bool Tested(DemoSolutionRun.Run run, string project) =>
        run.Calls.Any(call => call.StartsWith("test ", StringComparison.Ordinal) && call.Contains($"/{project} ", StringComparison.Ordinal));

    private static async Task<DemoSolutionRun.Run> RunAsync(
        (string Template, string SolutionFile) list, string? core = null, string? coreTests = null)
    {
        // Without a Windows-only project, the quality measures the whole solution on the system of any host.
        var run = await DemoSolutionRun.RunAsync(
            list.Template,
            list.SolutionFile.Length == 0 ? new() : new Dictionary<string, string> { ["APPLICATION_SOLUTION_FILE"] = list.SolutionFile },
            core, coreTests, windowsTests: "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        Assert.True(run.ExitCode == 0, $"{list}: {run.Errors}");
        return run;
    }

    private static async Task<(int ExitCode, string Errors)> RunShellAsync(string shell, string root)
    {
        var ct = TestContext.Current.CancellationToken;
        var script = Path.Combine(root, "step.sh");
        await File.WriteAllTextAsync(script, shell.ReplaceLineEndings("\n"), new UTF8Encoding(false), ct);
        var startInfo = new ProcessStartInfo(ExecutableLocator.Require(
            "bash", OperatingSystem.IsWindows() ? @"C:\Program Files\Git\bin\bash.exe" : "/bin/bash"))
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("step.sh");
        startInfo.Environment["WORKSPACE"] = ".";
        startInfo.Environment["APPLICATION_QA_E2E_COMMANDS"] = string.Empty;
        using var process = Process.Start(startInfo)!;
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var errors = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        await output;
        return (process.ExitCode, await errors);
    }
}
