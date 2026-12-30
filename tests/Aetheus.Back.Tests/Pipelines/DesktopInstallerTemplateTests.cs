// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Text;
using System.Xml.Linq;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Services;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// User decision 2026-12-13: a .NET MAUI desktop application builds on the Windows agent and its release carries a setup
/// executable made by LyraEuropa.Installer. The generic CI builds that setup in its "Desktop installer" stage when the
/// project names its desktop application, and the generic security checks the .NET runtime the published application
/// ships. The template is resolved by the real <see cref="PipelineTemplateResolver"/>; the packaging commands are the
/// template's own text run by the real bash in a workspace laid out like a MAUI repository. What is a stand-in: dotnet
/// (its publish writes a published folder, its tool install drops a lyra-installer) and lyra-installer (writes the files it
/// is asked for). The real MAUI publish and the real lyra-installer are not exercised here: that is the run named in
/// docs/runbooks/application-de-bureau-maui-sur-agent-windows.md.
/// </summary>
public sealed class DesktopInstallerTemplateTests
{
    private const string Stage = "Desktop installer";
    private const string WindowsSuffix = " (Windows)";
    private const string Sha = "0123456789abcdef0123456789abcdef01234567";

    [Fact]
    public async Task WithoutADesktopProject_TheStageIsSkipped_SoEveryExistingPipelineRunsAsBefore()
    {
        var (stages, variables) = await ResolveCiAsync(desktop: false, new Dictionary<string, string>());

        var desktop = Assert.Single(stages, stage => stage.Name == Stage);
        Assert.Equal(string.Empty, variables["APPLICATION_DESKTOP_PROJECT"]);
        Assert.False(ShippedTemplateResolution.Met(desktop.Condition, variables));
        Assert.Contains(Stage, Assert.Single(stages, stage => stage.Name == "Seal inputs").DependsOn);
    }

    [Fact]
    public async Task WithADesktopProject_TheSetupIsBuiltBeforeThePayloadIsSealed_OnTheAgentSystemOfTheRun()
    {
        var (stages, variables) = await ResolveCiAsync(desktop: true, new Dictionary<string, string> { ["agentOs"] = "windows" });

        var desktop = Assert.Single(stages, stage => stage.Name == Stage);
        Assert.True(ShippedTemplateResolution.Met(desktop.Condition, variables));
        Assert.Equal("windows", desktop.Os);
        Assert.Equal(["Build"], desktop.DependsOn);
        Assert.Contains(Stage, Assert.Single(stages, stage => stage.Name == "Seal inputs").DependsOn);
        var windows = new Dictionary<string, string>(variables) { ["AGENT_PLATFORM"] = "Windows" };
        var twin = Assert.Single(desktop.Steps, step => ShippedTemplateResolution.Met(step.Condition, windows));
        Assert.EndsWith(WindowsSuffix, twin.Name, StringComparison.Ordinal);
        Assert.Contains("sh -eu -c \"$APPLICATION_INSTALLER_COMMANDS\"", twin.Shell, StringComparison.Ordinal);
    }

    /// <summary>A Windows setup cannot be built on Linux: the step that lands there fails and says why, so a release
    /// never goes out without the setup its pipeline declares.</summary>
    [Fact]
    public async Task WithADesktopProjectOnALinuxAgent_TheStageFails_NeverSkips()
    {
        // O-34: agentOs defaults to any, so a run that lands on Linux (or asks for it) must still fail, never skip.
        var (stages, variables) = await ResolveCiAsync(desktop: true, new Dictionary<string, string> { ["agentOs"] = "linux" });
        var desktop = Assert.Single(stages, stage => stage.Name == Stage);
        var linux = new Dictionary<string, string>(variables) { ["AGENT_PLATFORM"] = "Linux" };
        var step = Assert.Single(desktop.Steps, step => ShippedTemplateResolution.Met(step.Condition, linux));

        var run = await RunBashAsync(step.Shell!, Directory.CreateTempSubdirectory("desktop-linux-").FullName,
            new Dictionary<string, string> { ["APPLICATION_DESKTOP_PROJECT"] = "src/Demo.Desktop/Demo.Desktop.csproj" }, deleteRoot: true);

        Assert.Equal("linux", desktop.Os);
        Assert.Equal(1, run.ExitCode);
        Assert.Contains("is built on a Windows agent only", run.Errors, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AReleaseVersion_PublishesTheApplication_AndLeavesTheSetupAndItsRuntimeManifestsInThePayload()
    {
        using var repository = await DesktopRepository.CreateAsync();

        var run = await repository.RunAsync(new Dictionary<string, string> { ["APP_VERSION"] = "1.2.3" });

        Assert.True(run.ExitCode == 0, run.Errors);
        Assert.True(File.Exists(repository.Payload("installer/Demo.Desktop-1.2.3-setup.exe")));
        Assert.True(File.Exists(repository.Payload("installer/runtime/Demo.Desktop.deps.json")));
        Assert.Empty(Directory.GetFiles(repository.Payload(string.Empty), "*.msi", SearchOption.AllDirectories));
        var log = repository.Log();
        Assert.Contains(log, line => line.StartsWith("dotnet publish src/Demo.Desktop/Demo.Desktop.csproj --configuration Release --framework net11.0-windows10.0.19041.0 --runtime win-x64 --self-contained true --output ", StringComparison.Ordinal)
            && line.EndsWith("-p:Version=1.2.3 -p:ApplicationDisplayVersion=1.2.3", StringComparison.Ordinal));
        Assert.Contains(log, line => line.StartsWith("dotnet tool install LyraEuropa.Installer.Tool --version 1.1.1 --tool-path ", StringComparison.Ordinal)
            && line.EndsWith("/nuget.config", StringComparison.Ordinal) && line.Contains(" --configfile ", StringComparison.Ordinal));
        Assert.Contains(log, line => line.StartsWith("lyra-installer msi --definition src/Demo.Desktop/Installer/product.json --source ", StringComparison.Ordinal)
            && line.Contains(" --version 1.2.3 --output ", StringComparison.Ordinal) && line.EndsWith("Demo.Desktop-1.2.3.msi", StringComparison.Ordinal));
        Assert.Contains(log, line => line.StartsWith("lyra-installer setup --definition src/Demo.Desktop/Installer/product.json --msi ", StringComparison.Ordinal)
            && line.Contains("/publish/Demo.Desktop.exe --output .pipeline-artifacts/installer/Demo.Desktop-1.2.3-setup.exe --license src/Demo.Desktop/Installer/License.rtf", StringComparison.Ordinal));
        Assert.Contains(">>> Setup executable: .pipeline-artifacts/installer/Demo.Desktop-1.2.3-setup.exe (", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutAReleaseVersion_TheSetupStillProvesThePackaging_AsVersion000NamedAfterTheCommit_AndSaysItIsNoRelease()
    {
        using var repository = await DesktopRepository.CreateAsync();

        var run = await repository.RunAsync(new Dictionary<string, string>());

        Assert.True(run.ExitCode == 0, run.Errors);
        Assert.True(File.Exists(repository.Payload("installer/Demo.Desktop-c0123456789ab-setup.exe")));
        Assert.Contains("it is no release", run.Errors, StringComparison.Ordinal);
        Assert.Contains(repository.Log(), line => line.StartsWith("lyra-installer msi ", StringComparison.Ordinal) && line.Contains(" --version 0.0.0 ", StringComparison.Ordinal));
    }

    /// <summary>The installer tool is installed from a NuGet configuration written for the run, which clears every
    /// source the repository or the agent declares and keeps nuget.org alone: no other feed can serve the package.</summary>
    [Fact]
    public async Task TheInstallerTool_IsInstalledFromNugetOrgAlone_ThroughAConfigurationWrittenForTheRun()
    {
        using var repository = await DesktopRepository.CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(repository.Root, "nuget.config"), """
            <configuration><packageSources><add key="other" value="https://feed.example.invalid/v3/index.json" /></packageSources></configuration>
            """, TestContext.Current.CancellationToken);

        var run = await repository.RunAsync(new Dictionary<string, string> { ["APP_VERSION"] = "1.2.3" });

        Assert.True(run.ExitCode == 0, run.Errors);
        var install = Assert.Single(repository.Log(), line => line.StartsWith("dotnet tool install ", StringComparison.Ordinal));
        var arguments = install.Split(' ');
        var configFile = arguments[Array.IndexOf(arguments, "--configfile") + 1];
        Assert.Equal(arguments[Array.IndexOf(arguments, "--tool-path") + 1].Replace("/tools", "/nuget.config", StringComparison.Ordinal), configFile);
        Assert.Equal("1.1.1", arguments[Array.IndexOf(arguments, "--version") + 1]);
        var sources = XDocument.Parse(repository.InstallConfiguration()).Root!.Element("packageSources")!.Elements().ToList();
        Assert.Equal("clear", sources[0].Name.LocalName);
        var source = Assert.Single(sources.Skip(1));
        Assert.Equal("add", source.Name.LocalName);
        Assert.Equal("https://api.nuget.org/v3/index.json", source.Attribute("value")!.Value);
    }

    [Theory]
    [InlineData("1.2.3-rc.1", "is not major.minor.build")]
    [InlineData("1.2", "is not major.minor.build")]
    [InlineData("256.0.0", "has major 256, above the Windows Installer limit of 255")]
    [InlineData("1.256.0", "has minor 256, above the Windows Installer limit of 255")]
    [InlineData("1.0.65536", "has build 65536, above the Windows Installer limit of 65535")]
    [InlineData("1.0.99999999999999999999", "has build 99999999999999999999, above the Windows Installer limit of 65535")]
    public async Task AVersionWindowsInstallerCannotCarry_IsRefused_AndNoSetupIsLeft(string version, string reason)
    {
        using var repository = await DesktopRepository.CreateAsync();

        var run = await repository.RunAsync(new Dictionary<string, string> { ["APP_VERSION"] = version });

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains(reason, run.Errors, StringComparison.Ordinal);
        Assert.False(Directory.Exists(repository.Payload("installer")));
        Assert.DoesNotContain(repository.Log(), line => line.StartsWith("dotnet publish", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("1.0.0")]
    [InlineData("255.255.65535")]
    [InlineData("01.02.00003")]
    public async Task AVersionWithinTheWindowsInstallerLimits_IsAccepted(string version)
    {
        using var repository = await DesktopRepository.CreateAsync();

        var run = await repository.RunAsync(new Dictionary<string, string> { ["APP_VERSION"] = version });

        Assert.True(run.ExitCode == 0, run.Errors);
        Assert.True(File.Exists(repository.Payload($"installer/Demo.Desktop-{version}-setup.exe")));
    }

    [Theory]
    [InlineData("APPLICATION_INSTALLER_DEFINITION", "src/Demo.Desktop/Installer/missing.json", "names no product description")]
    [InlineData("APPLICATION_DESKTOP_PROJECT", "src/Missing/Missing.csproj", "names no project file")]
    [InlineData("APPLICATION_DESKTOP_FRAMEWORK", "", "APPLICATION_DESKTOP_FRAMEWORK is empty")]
    [InlineData("APPLICATION_INSTALLER_LICENSE", "src/Demo.Desktop/Installer/Missing.rtf", "names no file of the repository")]
    [InlineData("APPLICATION_INSTALLER_NAME", "Demo Desktop", "may hold only letters")]
    [InlineData("APPLICATION_DESKTOP_SELF_CONTAINED", "yes", "must be true or false")]
    [InlineData("APPLICATION_INSTALLER_TOOL_PACKAGE", "OmniEurope.Installer.Tool", "the only installer tool is LyraEuropa.Installer.Tool")]
    public async Task AMisdeclaredDesktopInput_IsRefusedBeforeAnythingIsPublished(string variable, string value, string reason)
    {
        using var repository = await DesktopRepository.CreateAsync();

        var run = await repository.RunAsync(new Dictionary<string, string> { ["APP_VERSION"] = "1.2.3", [variable] = value });

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains(reason, run.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain(repository.Log(), line => line.StartsWith("dotnet publish", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("FAKE_PUBLISHED_EXE", "Other.exe", "holds no Demo.Desktop.exe, the mainExecutable")]
    [InlineData("FAKE_PUBLISH_DEPS", "false", "holds no *.deps.json")]
    public async Task APublishedFolderTheSetupOrTheSecurityCheckCannotUse_FailsTheStage(string fake, string value, string reason)
    {
        using var repository = await DesktopRepository.CreateAsync();

        var run = await repository.RunAsync(new Dictionary<string, string> { ["APP_VERSION"] = "1.2.3", [fake] = value });

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains(reason, run.Errors, StringComparison.Ordinal);
        Assert.False(Directory.Exists(repository.Payload("installer")));
    }

    /// <summary>The security pipeline of a desktop project checks the runtime the setup ships: its stages run only when
    /// the pipeline says so, its function step is one the catalog accepts, and the grade waits for it.</summary>
    [Theory]
    [InlineData("false")]
    [InlineData("true")]
    public async Task TheSecurityRuntimeCheckOfTheDesktopApplication_RunsOnlyWhenDeclared_AndTheGradeWaitsForIt(string declared)
    {
        const string pipeline = """
            name: demo-security
            extends: application-security@1
            trigger: manual
            variables:
              APPLICATION_CI_PIPELINE: "demo-ci"
            stages: []
            """;
        var definition = await ShippedTemplateResolution.ResolveAsync(
            "application-security", "generic/application-security.yaml", pipeline, new Dictionary<string, string>());
        var stages = YamlParsingHelper.FlattenJobs(definition);
        var variables = new Dictionary<string, string>(definition.Variables) { ["APPLICATION_HAS_DESKTOP_INSTALLER"] = declared };
        // The condition reads APPLICATION_DESKTOP_RUNTIME_CHECK, composed from this variable as at launch (2026-12-21).
        PipelineVariableExpansion.ExpandResolved(variables, new HashSet<string>(), new HashSet<string>());

        var check = Assert.Single(stages, stage => stage.Name == "Check desktop .NET runtime");
        var step = Assert.Single(check.Steps);
        var errors = new List<string>();
        PipelineFunctionStepValidator.Validate(errors, step, "test");

        Assert.Empty(errors);
        Assert.Equal("scan-dotnet-runtime-cve", step.Function);
        Assert.Equal(".security-desktop-input/.pipeline-artifacts/installer/runtime", step.With["deps_directory"]);
        Assert.False(step.With.ContainsKey("images"));
        Assert.Equal(declared == "true", ShippedTemplateResolution.Met(check.Condition, variables));
        Assert.Equal("false", definition.Variables["APPLICATION_HAS_DESKTOP_INSTALLER"]);
        Assert.Contains("Remove desktop analysis material", Assert.Single(stages, stage => stage.Name == "Grade security").DependsOn);
        var publish = Assert.Single(Assert.Single(stages, stage => stage.Name == "Publish desktop .NET runtime findings").Steps);
        Assert.Equal(["analysis/dotnet-desktop-runtime-cve.sarif"], publish.TargetFiles);
        Assert.Equal(step.With["output"], publish.TargetFiles.Single());
    }

    private static string DesktopVariables => """
          APPLICATION_DESKTOP_PROJECT: "src/Demo.Desktop/Demo.Desktop.csproj"
          APPLICATION_DESKTOP_FRAMEWORK: "net11.0-windows10.0.19041.0"
          APPLICATION_INSTALLER_DEFINITION: "src/Demo.Desktop/Installer/product.json"
        """;

    private static async Task<(List<PipelineStageDefinition> Stages, Dictionary<string, string> Variables)> ResolveCiAsync(
        bool desktop, Dictionary<string, string> parameters)
    {
        var pipeline = $"""
            name: demo-ci
            extends: application-ci@1
            trigger: manual
            variables:
              APPLICATION_PREFIX: "demo"
            {(desktop ? DesktopVariables : string.Empty)}
            stages: []
            """;
        var definition = await ShippedTemplateResolution.ResolveAsync(
            "application-ci", "generic/application-ci.yaml", pipeline, parameters);
        return (YamlParsingHelper.FlattenJobs(definition), definition.Variables);
    }

    private static string ToShellPath(string path) =>
        OperatingSystem.IsWindows()
            ? "/" + char.ToLowerInvariant(path[0]) + path[2..].Replace('\\', '/')
            : path;

    private static async Task<(int ExitCode, string Output, string Errors)> RunBashAsync(
        string commands, string root, IReadOnlyDictionary<string, string> environment, bool deleteRoot = false)
    {
        var ct = TestContext.Current.CancellationToken;
        try
        {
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
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(commands.ReplaceLineEndings("\n"));
            foreach (var (name, value) in environment)
                startInfo.Environment[name] = value;
            using var process = Process.Start(startInfo)!;
            var standardOutput = process.StandardOutput.ReadToEndAsync(ct);
            var standardError = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            return (process.ExitCode, await standardOutput, await standardError);
        }
        finally
        {
            if (deleteRoot)
                Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>A workspace laid out like a MAUI repository (project, product description, license), the stand-ins
    /// outside it, and the template's packaging commands with the template's own defaults.</summary>
    private sealed class DesktopRepository : IDisposable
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
                printf 'MZ' > "$OUT/${FAKE_PUBLISHED_EXE:-Demo.Desktop.exe}"
                if test "${FAKE_PUBLISH_DEPS:-true}" = true; then
                  printf '{"libraries":{"runtimepack.Microsoft.NETCore.App.Runtime.win-x64/11.0.1":{"type":"runtimepack"}}}' > "$OUT/Demo.Desktop.deps.json"
                fi ;;
              tool)
                while test "$#" -gt 0; do
                  if test "$1" = "--tool-path"; then TOOL_PATH="$2"; fi
                  if test "$1" = "--configfile"; then cp "$2" "$(dirname "$FAKE_LOG")/tool-nuget.config"; fi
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
            echo "lyra-installer $*" >> "$FAKE_LOG"
            while test "$#" -gt 0; do
              if test "$1" = "--output"; then OUT="$2"; fi
              shift
            done
            printf 'built' > "$OUT"
            """;

        private readonly string _root;
        private readonly string _tools;
        private readonly string _commands;
        private readonly IReadOnlyDictionary<string, string> _defaults;

        private DesktopRepository(string root, string tools, string commands, IReadOnlyDictionary<string, string> defaults)
        {
            _root = root;
            _tools = tools;
            _commands = commands;
            _defaults = defaults;
        }

        public static async Task<DesktopRepository> CreateAsync()
        {
            var ct = TestContext.Current.CancellationToken;
            var variables = YamlParsingHelper.Deserializer
                .Deserialize<PipelineYamlDefinition>(DeliveryTemplateCatalog.ReadResource("generic/application-ci.yaml"))!
                .Variables;
            var root = Directory.CreateTempSubdirectory("desktop-installer-").FullName;
            var tools = Directory.CreateTempSubdirectory("desktop-installer-tools-").FullName;
            var installer = Path.Combine(root, "src", "Demo.Desktop", "Installer");
            Directory.CreateDirectory(installer);
            await File.WriteAllTextAsync(Path.Combine(root, "src", "Demo.Desktop", "Demo.Desktop.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><UseMaui>true</UseMaui></PropertyGroup></Project>", ct);
            await File.WriteAllTextAsync(Path.Combine(installer, "product.json"), """
                {
                  // Comments are allowed by lyra-installer.
                  "name": "Demo Desktop",
                  "manufacturer": "LyraEuropa",
                  "mainExecutable": "Demo.Desktop.exe",
                  "installDirectory": ["LyraEuropa", "Demo Desktop"]
                }
                """, ct);
            await File.WriteAllTextAsync(Path.Combine(installer, "License.rtf"), "{\\rtf1 License}", ct);
            await WriteScriptAsync(Path.Combine(tools, "fake-dotnet"), FakeDotnet, ct);
            await WriteScriptAsync(Path.Combine(tools, "fake-installer"), FakeInstaller, ct);
            var defaults = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["APPLICATION_DESKTOP_PROJECT"] = "src/Demo.Desktop/Demo.Desktop.csproj",
                ["APPLICATION_DESKTOP_FRAMEWORK"] = "net11.0-windows10.0.19041.0",
                ["APPLICATION_DESKTOP_RUNTIME"] = variables["APPLICATION_DESKTOP_RUNTIME"],
                ["APPLICATION_DESKTOP_SELF_CONTAINED"] = variables["APPLICATION_DESKTOP_SELF_CONTAINED"],
                ["APPLICATION_INSTALLER_DEFINITION"] = "src/Demo.Desktop/Installer/product.json",
                ["APPLICATION_INSTALLER_LICENSE"] = "src/Demo.Desktop/Installer/License.rtf",
                ["APPLICATION_INSTALLER_NAME"] = variables["APPLICATION_INSTALLER_NAME"],
                ["APPLICATION_INSTALLER_TOOL_PACKAGE"] = variables["APPLICATION_INSTALLER_TOOL_PACKAGE"],
                ["APPLICATION_INSTALLER_TOOL_VERSION"] = variables["APPLICATION_INSTALLER_TOOL_VERSION"],
                ["BUILD_SOURCEVERSION"] = Sha,
                ["DOTNET"] = ToShellPath(Path.Combine(tools, "fake-dotnet")),
                ["FAKE_INSTALLER"] = ToShellPath(Path.Combine(tools, "fake-installer")),
                ["FAKE_LOG"] = ToShellPath(Path.Combine(tools, "calls.log"))
            };
            return new DesktopRepository(root, tools, variables["APPLICATION_INSTALLER_COMMANDS"], defaults);
        }

        private static async Task WriteScriptAsync(string path, string text, CancellationToken ct)
        {
            await File.WriteAllTextAsync(path, text.ReplaceLineEndings("\n") + "\n", new UTF8Encoding(false), ct);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        public Task<(int ExitCode, string Output, string Errors)> RunAsync(IReadOnlyDictionary<string, string> overrides)
        {
            var environment = new Dictionary<string, string>(_defaults, StringComparer.Ordinal);
            foreach (var (name, value) in overrides)
                environment[name] = value;
            return RunBashAsync(_commands, _root, environment);
        }

        public string Root => _root;

        public string InstallConfiguration() => File.ReadAllText(Path.Combine(_tools, "tool-nuget.config"));

        public string Payload(string relative) => Path.Combine(_root, ".pipeline-artifacts", relative);

        public string[] Log()
        {
            var log = Path.Combine(_tools, "calls.log");
            return File.Exists(log) ? File.ReadAllLines(log) : [];
        }

        public void Dispose()
        {
            Directory.Delete(_root, recursive: true);
            Directory.Delete(_tools, recursive: true);
        }
    }
}
