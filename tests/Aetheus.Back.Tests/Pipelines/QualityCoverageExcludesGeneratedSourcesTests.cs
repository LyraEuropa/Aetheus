// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Services;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// Lot L19 (Lexaidos, 2026-11-25): the default quality commands measure only the solution's own non-test
/// assemblies, and inside them leave out the source-generated code ([LoggerMessage], [GeneratedRegex], the
/// OpenAPI XML comment support), whose sources live under <c>obj/</c>. The template's own default text runs on a
/// real bash in a workspace holding a solution; <c>dotnet</c> is a stand-in (as in
/// <see cref="CiAndQualityDefaultFailedTestRecapTests"/>) and so is <c>dotnet-coverage</c>, which keeps a copy of
/// the settings file it is handed. The copied settings are then applied the way dotnet-coverage applies them:
/// each entry is a .NET regular expression matched against a module or source path.
/// </summary>
public sealed class QualityCoverageExcludesGeneratedSourcesTests
{
    public static TheoryData<string> GeneratedSources => new()
    {
        "/agent/work/Demo/obj/Release/net11.0/Microsoft.Extensions.Logging.Generators/Microsoft.Extensions.Logging.Generators.LoggerMessageGenerator/LoggerMessage.g.cs",
        "/agent/work/Demo/obj/Release/net11.0/System.Text.RegularExpressions.Generator/System.Text.RegularExpressions.Generator.RegexGenerator/RegexGenerator.g.cs",
        @"C:\agent\work\Demo\obj\Release\net11.0\Microsoft.AspNetCore.OpenApi.SourceGenerators\Microsoft.AspNetCore.OpenApi.SourceGenerators.XmlCommentGenerator\OpenApiXmlCommentSupport.generated.cs"
    };

    public static TheoryData<string> HandWrittenSources => new()
    {
        "/agent/work/Demo/Services/Calculator.cs",
        "/agent/work/Demo/Pages/Hello.razor",
        "/agent/work/Demo/Migrations/20261125_Initial.cs",
        @"C:\agent\work\Demo\Objects\Order.cs"
    };

    [Theory]
    [MemberData(nameof(GeneratedSources))]
    public async Task GeneratedSource_IsExcludedFromTheMeasure(string source)
    {
        var settings = await RunDefaultAndCopySettingsAsync();

        Assert.Contains(SourceExclusions(settings), pattern => Regex.IsMatch(source, pattern));
    }

    [Theory]
    [MemberData(nameof(HandWrittenSources))]
    public async Task HandWrittenSource_StillCounts(string source)
    {
        var settings = await RunDefaultAndCopySettingsAsync();

        Assert.DoesNotContain(SourceExclusions(settings), pattern => Regex.IsMatch(source, pattern));
    }

    [Fact]
    public async Task SolutionModules_AreStillTheOnlyOnesMeasured()
    {
        var settings = await RunDefaultAndCopySettingsAsync();

        var includes = settings.Descendants("ModulePaths").Elements("Include").Elements("ModulePath").Select(e => e.Value).ToList();
        Assert.Contains(includes, pattern => Regex.IsMatch("/agent/work/Demo/bin/Release/net11.0/Demo.dll", pattern));
        Assert.Contains(includes, pattern => Regex.IsMatch(@"C:\agent\work\Demo\bin\Release\net11.0\Demo.dll", pattern));
        Assert.DoesNotContain(includes, pattern => Regex.IsMatch("/agent/work/Demo.Tests/bin/Release/net11.0/Testcontainers.dll", pattern));
    }

    private static List<string> SourceExclusions(XDocument settings) =>
        [.. settings.Descendants("Sources").Elements("Exclude").Elements("Source").Select(e => e.Value)];

    private static string ToShellPath(string path) =>
        OperatingSystem.IsWindows()
            ? "/" + char.ToLowerInvariant(path[0]) + path[2..].Replace('\\', '/')
            : path;

    private static async Task<XDocument> RunDefaultAndCopySettingsAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var commands = YamlParsingHelper.Deserializer
            .Deserialize<PipelineYamlDefinition>(DeliveryTemplateCatalog.ReadResource("generic/application-quality.yaml"))!
            .Variables["APPLICATION_QUALITY_COMMANDS"];
        var root = Directory.CreateTempSubdirectory("quality-generated-").FullName;
        var tools = Directory.CreateTempSubdirectory("quality-generated-tools-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "Demo.sln"), "Microsoft Visual Studio Solution File\n", ct);
            await File.WriteAllTextAsync(Path.Combine(root, "global.json"), QaDefaultFailedTestRecapTests.MtpGlobalJson, ct);
            Directory.CreateDirectory(Path.Combine(root, "Demo.Tests"));
            await File.WriteAllTextAsync(
                Path.Combine(root, "Demo.Tests", "Demo.Tests.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" /><PackageReference Include=\"xunit\" /></ItemGroup></Project>", ct);
            Directory.CreateDirectory(Path.Combine(root, "Demo"));
            await File.WriteAllTextAsync(Path.Combine(root, "Demo", "Demo.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />", ct);

            // The stand-in dotnet-coverage copies the --settings file it receives, then runs the command it wraps.
            var fakeDotnet = Path.Combine(tools, "fake-dotnet");
            const string fakeScript = """
                #!/bin/sh
                case "$1" in
                  test) echo "Test run summary: Passed!"; exit 0 ;;
                  sln) printf 'Project(s)\n----------\nDemo/Demo.csproj\nDemo.Tests/Demo.Tests.csproj\n' ;;
                  msbuild)
                    case "$2" in
                      *Tests*) printf '{"Properties":{"IsTestProject":"true","AssemblyName":"Demo.Tests"}}\n' ;;
                      *) printf '{"Properties":{"AssemblyName":"Demo"}}\n' ;;
                    esac ;;
                  tool)
                    while test "$#" -gt 0; do
                      if test "$1" = "--tool-path"; then TOOL_PATH="$2"; fi
                      shift
                    done
                    mkdir -p "$TOOL_PATH"
                    printf '#!/bin/sh\nwhile test "$#" -gt 0 && test "$1" != "$DOTNET"; do if test "$1" = "--settings"; then cp "$2" "$FAKE_SETTINGS_COPY"; fi; shift; done\nexec "$@"\n' > "$TOOL_PATH/dotnet-coverage"
                    chmod +x "$TOOL_PATH/dotnet-coverage" ;;
                  *) exit 0 ;;
                esac
                """;
            await File.WriteAllTextAsync(fakeDotnet, fakeScript.ReplaceLineEndings("\n") + "\n", new UTF8Encoding(false), ct);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(fakeDotnet, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var settingsCopy = Path.Combine(tools, "settings-copy.xml");
            // The commands go through a script file, not "bash -c": on Windows, Git bash's command-line parser
            // halves the backslashes of a quoted argument, and the settings hold regular expressions with them.
            var script = Path.Combine(tools, "quality-commands.sh");
            await File.WriteAllTextAsync(script, commands.ReplaceLineEndings("\n"), new UTF8Encoding(false), ct);

            var bash = ExecutableLocator.Require(
                "bash", OperatingSystem.IsWindows() ? @"C:\Program Files\Git\bin\bash.exe" : "/bin/bash");
            var startInfo = new ProcessStartInfo(bash)
            {
                WorkingDirectory = root,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("-eu");
            startInfo.ArgumentList.Add(ToShellPath(script));
            startInfo.Environment["DOTNET"] = ToShellPath(fakeDotnet);
            startInfo.Environment["FAKE_SETTINGS_COPY"] = ToShellPath(settingsCopy);
            using var process = Process.Start(startInfo)!;
            var standardOutput = process.StandardOutput.ReadToEndAsync(ct);
            var standardError = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            var errors = await standardError;
            Assert.True(process.ExitCode == 0, $"exit {process.ExitCode}\n{await standardOutput}\n{errors}");
            Assert.True(File.Exists(settingsCopy), $"dotnet-coverage was never handed a settings file\n{errors}");
            return XDocument.Parse(await File.ReadAllTextAsync(settingsCopy, ct));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(tools, recursive: true);
        }
    }
}
