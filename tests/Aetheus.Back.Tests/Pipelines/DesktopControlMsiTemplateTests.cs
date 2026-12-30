// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Text;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Services;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// D18-24f: the Linux pipeline of a desktop application (<c>&lt;app&gt;-ci</c>) builds a control MSI with
/// <c>lyra-installer msi</c> and reads it back with msitools in a container; the Windows pipeline builds the setup
/// (<see cref="DesktopInstallerTemplateTests"/>). The template is resolved by the real <see cref="PipelineTemplateResolver"/>
/// and the two commands are the template's own text run by the real bash. What is a stand-in: dotnet and lyra-installer (they
/// write the files they are asked for), and apk and msiinfo for the validation, which print the tables the real msitools
/// 0.103 prints (same layout, checked on a real MSI: two header lines, then the table name, one tab-separated line per
/// row). The real lyra-installer on Linux is not exercised here. APPLICATION_INSTALLER_LINUX_TOOL_VERSION is empty by
/// default and the build fails saying so.
/// </summary>
public sealed class DesktopControlMsiTemplateTests
{
    private const string Build = "Desktop control MSI";
    private const string Validate = "Validate desktop control MSI";
    private const string Sha = "0123456789abcdef0123456789abcdef01234567";
    private const string ControlDirectory = ".pipeline-test-results/desktop-control-msi";
    private const string UpgradeCode = "{6D3B8A52-5C2E-4F5B-9C8E-2B1A7E0F4D11}";

    [Fact]
    public async Task WithoutAControlProject_BothStagesAreSkipped_SoEveryExistingPipelineRunsAsBefore()
    {
        var (stages, variables) = await ResolveCiAsync(control: false);

        Assert.Equal(string.Empty, variables["APPLICATION_DESKTOP_CONTROL_PROJECT"]);
        Assert.False(ShippedTemplateResolution.Met(Assert.Single(stages, stage => stage.Name == Build).Condition, variables));
        Assert.False(ShippedTemplateResolution.Met(Assert.Single(stages, stage => stage.Name == Validate).Condition, variables));
    }

    [Fact]
    public async Task WithAControlProject_TheMsiIsBuiltThenReadBackInAPinnedMsitoolsContainer_BeforeThePayloadIsSealed()
    {
        var (stages, variables) = await ResolveCiAsync(control: true);

        var build = Assert.Single(stages, stage => stage.Name == Build);
        var validate = Assert.Single(stages, stage => stage.Name == Validate);
        Assert.True(ShippedTemplateResolution.Met(build.Condition, variables));
        Assert.True(ShippedTemplateResolution.Met(validate.Condition, variables));
        Assert.Equal(["Build"], build.DependsOn);
        Assert.Equal([Build], validate.DependsOn);
        Assert.Contains(Validate, Assert.Single(stages, stage => stage.Name == "Seal inputs").DependsOn);
        Assert.True(validate.Isolation?.IsContainer);
        Assert.Contains("@sha256:", validate.Isolation!.Image, StringComparison.Ordinal);
        Assert.Contains("apk add --no-cache msitools=0.103-r0", Assert.Single(validate.Steps).Shell, StringComparison.Ordinal);
        // Never wixl and never WiX: the MSI is written by lyra-installer, only read back by msitools.
        var text = string.Join('\n', build.Steps.Concat(validate.Steps).Select(step => step.Shell)) + variables["APPLICATION_DESKTOP_CONTROL_COMMANDS"];
        Assert.DoesNotContain("wixl", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("WixToolset", text, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>On a Windows agent the control step fails and says it is the Linux pipeline's: the stage never skips, so a
    /// pipeline that declares a control project cannot go green without the check.</summary>
    [Fact]
    public async Task OnAWindowsAgent_TheControlStepFails_NeverSkips()
    {
        var (stages, variables) = await ResolveCiAsync(control: true);
        var build = Assert.Single(stages, stage => stage.Name == Build);
        var windows = new Dictionary<string, string>(variables) { ["AGENT_PLATFORM"] = "Windows" };
        var twin = Assert.Single(build.Steps, step => ShippedTemplateResolution.Met(step.Condition, windows));

        Assert.EndsWith(" (Windows)", twin.Name, StringComparison.Ordinal);
        Assert.Contains("belongs to the Linux pipeline of the application", twin.Shell, StringComparison.Ordinal);
        Assert.Contains("exit 1", twin.Shell, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutALinuxToolVersion_TheBuildFails_AndAsksForThePin()
    {
        using var repository = await Repository.CreateAsync();

        var run = await repository.BuildAsync(new Dictionary<string, string> { ["APP_VERSION"] = "1.2.3", ["APPLICATION_INSTALLER_LINUX_TOOL_VERSION"] = string.Empty });

        Assert.Equal(1, run.ExitCode);
        Assert.Contains("APPLICATION_INSTALLER_LINUX_TOOL_VERSION is empty", run.Errors, StringComparison.Ordinal);
        Assert.False(File.Exists(repository.InRoot($"{ControlDirectory}/Demo.Desktop-1.2.3.msi")));
    }

    [Theory]
    [InlineData("OmniEurope.Installer.Tool")]
    [InlineData("Another.Tool")]
    public async Task AnyOtherInstallerToolPackage_FailsBeforeAnythingIsInstalled(string package)
    {
        using var repository = await Repository.CreateAsync();

        var run = await repository.BuildAsync(new Dictionary<string, string>
        {
            ["APP_VERSION"] = "1.2.3",
            ["APPLICATION_INSTALLER_TOOL_PACKAGE"] = package
        });

        Assert.Equal(1, run.ExitCode);
        Assert.Contains($"APPLICATION_INSTALLER_TOOL_PACKAGE ({package}) is not served", run.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain(repository.Log(), call => call.StartsWith("dotnet tool install ", StringComparison.Ordinal));
    }

    /// <summary>No shipped delivery template may name a package, feed, image or repository of the former
    /// organization: it is being deleted.</summary>
    [Fact]
    public void NoShippedTemplate_NamesAnOmniEuropeSource()
    {
        var naming = DeliveryTemplateCatalog.Definitions.Values
            .SelectMany(definition => definition.Resources)
            .Where(resource => DeliveryTemplateCatalog.ReadResource(resource).Contains("OmniEurope", StringComparison.OrdinalIgnoreCase));

        Assert.Empty(naming);
    }

    [Fact]
    public async Task AReleaseVersion_PublishesTheControlProject_AndWritesTheMsiOutsideThePayload()
    {
        using var repository = await Repository.CreateAsync();

        var run = await repository.BuildAsync(new Dictionary<string, string> { ["APP_VERSION"] = "1.2.3" });

        Assert.True(run.ExitCode == 0, run.Errors);
        var log = repository.Log();
        Assert.Contains(log, call => call.StartsWith("dotnet publish src/Demo.Core.Host/Demo.Core.Host.csproj ", StringComparison.Ordinal)
            && call.Contains("--runtime win-x64 --self-contained false", StringComparison.Ordinal)
            && call.Contains("-p:Version=1.2.3", StringComparison.Ordinal));
        Assert.Contains(log, call => call.StartsWith("dotnet tool install LyraEuropa.Installer.Tool --version 1.1.0 ", StringComparison.Ordinal));
        var msi = Assert.Single(log, call => call.StartsWith("lyra-installer msi ", StringComparison.Ordinal));
        Assert.Contains("--definition src/Demo.Desktop/Installer/product.json", msi, StringComparison.Ordinal);
        Assert.Contains("--version 1.2.3", msi, StringComparison.Ordinal);
        Assert.Contains($"--output {ControlDirectory}/Demo.Desktop-1.2.3.msi", msi, StringComparison.Ordinal);
        Assert.True(File.Exists(repository.InRoot($"{ControlDirectory}/Demo.Desktop-1.2.3.msi")));
        Assert.Equal($"version=1.2.3\nmain=Demo.Desktop.exe\nupgradeCode={UpgradeCode}\n",
            (await File.ReadAllTextAsync(repository.InRoot($"{ControlDirectory}/expected.txt"), TestContext.Current.CancellationToken)).ReplaceLineEndings("\n"));
        Assert.False(Directory.Exists(repository.InRoot(".pipeline-artifacts")), "The control MSI is a check, never part of the payload.");
    }

    [Fact]
    public async Task WithoutAReleaseVersion_TheControlIsBuiltAsZeroZeroZero_AndWarns()
    {
        using var repository = await Repository.CreateAsync();

        var run = await repository.BuildAsync(new Dictionary<string, string>());

        Assert.True(run.ExitCode == 0, run.Errors);
        Assert.Contains("WARNING: no release version", run.Errors, StringComparison.Ordinal);
        Assert.Contains(repository.Log(), call => call.StartsWith("lyra-installer msi ", StringComparison.Ordinal) && call.Contains("--version 0.0.0", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("256.0.0")]
    [InlineData("1.256.0")]
    [InlineData("1.0.65536")]
    [InlineData("1.2.3-beta")]
    public async Task AVersionWindowsInstallerCannotCarry_IsRefusedBeforeAnythingIsBuilt(string version)
    {
        using var repository = await Repository.CreateAsync();

        var run = await repository.BuildAsync(new Dictionary<string, string> { ["APP_VERSION"] = version });

        Assert.Equal(1, run.ExitCode);
        Assert.Contains($"The release version {version}", run.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain(repository.Log(), call => call.StartsWith("dotnet publish", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AControlProjectThatDoesNotPublishTheMainExecutable_FailsAndNamesTheMismatch()
    {
        using var repository = await Repository.CreateAsync();

        var run = await repository.BuildAsync(new Dictionary<string, string> { ["APP_VERSION"] = "1.2.3", ["FAKE_PUBLISHED_EXE"] = "Other.exe" });

        Assert.Equal(1, run.ExitCode);
        Assert.Contains("The published project holds no Demo.Desktop.exe", run.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain(repository.Log(), call => call.StartsWith("lyra-installer", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AControlProjectThatIsNotAFile_Fails_NeverFallsBackToAnotherProject()
    {
        using var repository = await Repository.CreateAsync();

        var run = await repository.BuildAsync(new Dictionary<string, string> { ["APP_VERSION"] = "1.2.3", ["APPLICATION_DESKTOP_CONTROL_PROJECT"] = "src/Missing/Missing.csproj" });

        Assert.Equal(1, run.ExitCode);
        Assert.Contains("names no project file of the repository", run.Errors, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AWellFormedMsi_PassesTheValidation()
    {
        using var repository = await Repository.CreateAsync();
        await repository.WriteControlMsiAsync("1.2.3");

        var run = await repository.ValidateAsync(new Dictionary<string, string>());

        Assert.True(run.ExitCode == 0, run.Errors);
        Assert.Contains("is a readable Windows Installer package: ProductVersion 1.2.3, 2 file(s), Demo.Desktop.exe present", run.Output, StringComparison.Ordinal);
        Assert.Contains("apk add --no-cache msitools=0.103-r0", string.Join('\n', repository.Log()), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("FAKE_TABLES", "Component Directory Feature File Property", "has no Media table")]
    [InlineData("FAKE_PRODUCT_VERSION", "9.9.9", "ProductVersion is '9.9.9', the build asked for '1.2.3'")]
    [InlineData("FAKE_UPGRADE_CODE", "{00000000-0000-0000-0000-000000000000}", "UpgradeCode is '00000000-0000-0000-0000-000000000000'")]
    [InlineData("FAKE_FILES", "Other.exe", "the File table does not list Demo.Desktop.exe")]
    public async Task AnMsiThatDoesNotMatchWhatWasAsked_FailsTheValidation_AndSaysWhatWasFound(string name, string value, string message)
    {
        using var repository = await Repository.CreateAsync();
        await repository.WriteControlMsiAsync("1.2.3");

        var run = await repository.ValidateAsync(new Dictionary<string, string> { [name] = value });

        Assert.Equal(1, run.ExitCode);
        Assert.Contains(message, run.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain("is a readable Windows Installer package", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutAnyControlMsi_TheValidationFails_NeverPasses()
    {
        using var repository = await Repository.CreateAsync();
        Directory.CreateDirectory(repository.InRoot(ControlDirectory));

        var run = await repository.ValidateAsync(new Dictionary<string, string>());

        Assert.Equal(1, run.ExitCode);
        Assert.Contains("Expected exactly one control MSI", run.Errors, StringComparison.Ordinal);
    }

    private static async Task<(List<PipelineStageDefinition> Stages, Dictionary<string, string> Variables)> ResolveCiAsync(bool control)
    {
        var pipeline = $"""
            name: demo-ci
            extends: application-ci@1
            trigger: manual
            variables:
              APPLICATION_PREFIX: "demo"
            {(control ? """
              APPLICATION_SOLUTION_FILE: "Demo.Linux.slnf"
              APPLICATION_DESKTOP_CONTROL_PROJECT: "src/Demo.Core.Host/Demo.Core.Host.csproj"
              APPLICATION_INSTALLER_DEFINITION: "src/Demo.Desktop/Installer/product.json"
            """ : string.Empty)}
            stages: []
            """;
        var definition = await ShippedTemplateResolution.ResolveAsync(
            "application-ci", "generic/application-ci.yaml", pipeline, new Dictionary<string, string> { ["agentOs"] = "linux" });
        return (YamlParsingHelper.FlattenJobs(definition), definition.Variables);
    }

    private static string ToShellPath(string path) =>
        OperatingSystem.IsWindows()
            ? "/" + char.ToLowerInvariant(path[0]) + path[2..].Replace('\\', '/')
            : path;

    /// <summary>A workspace laid out like a desktop repository with a Linux-buildable host project, the stand-ins outside it.</summary>
    private sealed class Repository : IDisposable
    {
        private const string FakeDotnet = """
            #!/bin/sh
            echo "dotnet $*" >> "$FAKE_LOG"
            case "$1" in
              publish)
                while test "$#" -gt 0; do
                  if test "$1" = "--output"; then OUT="$2"; fi
                  shift
                done
                mkdir -p "$OUT"
                printf 'MZ' > "$OUT/${FAKE_PUBLISHED_EXE:-Demo.Desktop.exe}" ;;
              tool)
                while test "$#" -gt 0; do
                  if test "$1" = "--tool-path"; then TOOL_PATH="$2"; fi
                  shift
                done
                mkdir -p "$TOOL_PATH"
                cp "$FAKE_INSTALLER" "$TOOL_PATH/lyra-installer"
                chmod +x "$TOOL_PATH/lyra-installer" ;;
              *) exit 0 ;;
            esac
            """;

        private const string FakeInstaller = """
            #!/bin/sh
            echo "$(basename "$0") $*" >> "$FAKE_LOG"
            while test "$#" -gt 0; do
              if test "$1" = "--output"; then OUT="$2"; fi
              shift
            done
            printf 'built' > "$OUT"
            """;

        private const string FakeApk = """
            #!/bin/sh
            echo "apk $*" >> "$FAKE_LOG"
            """;

        // What msitools 0.103 prints: msiinfo tables = one table name per line; msiinfo export <msi> <table> = the column
        // names, the column types, the table and its keys, then one tab-separated line per row (CRLF).
        private const string FakeMsiinfo = """
            #!/bin/sh
            case "$1" in
              tables) for table in ${FAKE_TABLES:-Component Directory Feature File Media Property}; do printf '%s\r\n' "$table"; done ;;
              suminfo) printf 'Title: Installation Database\r\n' ;;
              export)
                case "$3" in
                  Property)
                    printf 'Property\tValue\r\ns72\tl0\r\nProperty\tProperty\r\n'
                    printf 'ProductName\tDemo Desktop\r\nProductVersion\t%s\r\nUpgradeCode\t%s\r\n' "${FAKE_PRODUCT_VERSION:-1.2.3}" "${FAKE_UPGRADE_CODE:-{6d3b8a52-5c2e-4f5b-9c8e-2b1a7e0f4d11}}" ;;
                  File)
                    printf 'File\tComponent_\tFileName\tFileSize\r\ns72\ts72\tl255\ti4\r\nFile\tFile\r\n'
                    for file in ${FAKE_FILES:-Demo.Desktop.exe Demo.Desktop.dll}; do printf 'f_%s\tc_%s\tDEMODE~1.EXE|%s\t2\r\n' "$file" "$file" "$file"; done ;;
                esac ;;
            esac
            """;

        private readonly string _root;
        private readonly string _tools;
        private readonly string _buildCommands;
        private readonly string _validateCommands;
        private readonly IReadOnlyDictionary<string, string> _defaults;

        private Repository(string root, string tools, string buildCommands, string validateCommands, IReadOnlyDictionary<string, string> defaults)
        {
            _root = root;
            _tools = tools;
            _buildCommands = buildCommands;
            _validateCommands = validateCommands;
            _defaults = defaults;
        }

        public static async Task<Repository> CreateAsync()
        {
            var ct = TestContext.Current.CancellationToken;
            var (stages, variables) = await ResolveCiAsync(control: true);
            var validateScript = Assert.Single(Assert.Single(stages, stage => stage.Name == Validate).Steps).Shell!;
            var root = Directory.CreateTempSubdirectory("desktop-control-msi-").FullName;
            var tools = Directory.CreateTempSubdirectory("desktop-control-msi-tools-").FullName;
            Directory.CreateDirectory(Path.Combine(root, "src", "Demo.Core.Host"));
            Directory.CreateDirectory(Path.Combine(root, "src", "Demo.Desktop", "Installer"));
            await File.WriteAllTextAsync(Path.Combine(root, "src", "Demo.Core.Host", "Demo.Core.Host.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />", ct);
            await File.WriteAllTextAsync(Path.Combine(root, "src", "Demo.Desktop", "Installer", "product.json"), $$"""
                {
                  // Comments are allowed by lyra-installer.
                  "name": "Demo Desktop",
                  "manufacturer": "LyraEuropa",
                  "upgradeCode": "{{UpgradeCode}}",
                  "mainExecutable": "Demo.Desktop.exe",
                  "installDirectory": ["LyraEuropa", "Demo Desktop"]
                }
                """, ct);
            foreach (var (file, text) in new[] { ("fake-dotnet", FakeDotnet), ("fake-installer", FakeInstaller), ("apk", FakeApk), ("msiinfo", FakeMsiinfo) })
                await WriteScriptAsync(Path.Combine(tools, file), text, ct);
            var defaults = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["APPLICATION_DESKTOP_CONTROL_PROJECT"] = "src/Demo.Core.Host/Demo.Core.Host.csproj",
                ["APPLICATION_DESKTOP_RUNTIME"] = variables["APPLICATION_DESKTOP_RUNTIME"],
                ["APPLICATION_INSTALLER_DEFINITION"] = "src/Demo.Desktop/Installer/product.json",
                ["APPLICATION_INSTALLER_NAME"] = "Demo.Desktop",
                ["APPLICATION_INSTALLER_TOOL_PACKAGE"] = variables["APPLICATION_INSTALLER_TOOL_PACKAGE"],
                ["APPLICATION_INSTALLER_LINUX_TOOL_VERSION"] = "1.1.0",
                ["BUILD_SOURCEVERSION"] = Sha,
                ["DOTNET"] = ToShellPath(Path.Combine(tools, "fake-dotnet")),
                ["FAKE_INSTALLER"] = ToShellPath(Path.Combine(tools, "fake-installer")),
                ["FAKE_LOG"] = ToShellPath(Path.Combine(tools, "calls.log")),
                ["PATH"] = ToShellPath(tools) + ":" + Environment.GetEnvironmentVariable("PATH")
            };
            return new Repository(root, tools, variables["APPLICATION_DESKTOP_CONTROL_COMMANDS"], validateScript, defaults);
        }

        private static async Task WriteScriptAsync(string path, string text, CancellationToken ct)
        {
            await File.WriteAllTextAsync(path, text.ReplaceLineEndings("\n") + "\n", new UTF8Encoding(false), ct);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        public string InRoot(string relative) => Path.Combine(_root, relative);

        public string[] Log()
        {
            var log = Path.Combine(_tools, "calls.log");
            return File.Exists(log) ? File.ReadAllLines(log) : [];
        }

        public Task WriteControlMsiAsync(string version)
        {
            Directory.CreateDirectory(InRoot(ControlDirectory));
            File.WriteAllText(InRoot($"{ControlDirectory}/Demo.Desktop-{version}.msi"), "msi");
            return File.WriteAllTextAsync(InRoot($"{ControlDirectory}/expected.txt"),
                $"version={version}\nmain=Demo.Desktop.exe\nupgradeCode={UpgradeCode}\n", TestContext.Current.CancellationToken);
        }

        public Task<(int ExitCode, string Output, string Errors)> BuildAsync(IReadOnlyDictionary<string, string> overrides) =>
            RunAsync("set -eu\nsh -eu -c \"$APPLICATION_DESKTOP_CONTROL_COMMANDS\"", overrides, build: true);

        public Task<(int ExitCode, string Output, string Errors)> ValidateAsync(IReadOnlyDictionary<string, string> overrides) =>
            RunAsync(_validateCommands, overrides, build: false);

        private async Task<(int ExitCode, string Output, string Errors)> RunAsync(string commands, IReadOnlyDictionary<string, string> overrides, bool build)
        {
            var ct = TestContext.Current.CancellationToken;
            var bash = ExecutableLocator.Require(
                "bash", OperatingSystem.IsWindows() ? @"C:\Program Files\Git\bin\bash.exe" : "/bin/bash");
            var startInfo = new ProcessStartInfo(bash)
            {
                WorkingDirectory = _root,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("-eu");
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(commands.ReplaceLineEndings("\n"));
            var environment = new Dictionary<string, string>(_defaults, StringComparer.Ordinal);
            foreach (var (name, value) in overrides)
                environment[name] = value;
            // The template's variables reach the step as environment variables, as on an agent.
            if (build)
                environment["APPLICATION_DESKTOP_CONTROL_COMMANDS"] = _buildCommands;
            foreach (var (name, value) in environment)
                startInfo.Environment[name] = value;
            using var process = Process.Start(startInfo)!;
            var standardOutput = process.StandardOutput.ReadToEndAsync(ct);
            var standardError = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            return (process.ExitCode, await standardOutput, await standardError);
        }

        public void Dispose()
        {
            Directory.Delete(_root, recursive: true);
            Directory.Delete(_tools, recursive: true);
        }
    }
}
