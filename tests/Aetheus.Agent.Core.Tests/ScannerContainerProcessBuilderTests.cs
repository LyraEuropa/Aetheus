// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Executors;
using Aetheus.Agent.Core.Operations;

namespace Aetheus.Agent.Core.Tests;

public sealed class ScannerContainerProcessBuilderTests
{
    [Fact]
    public void AddRestrictedEgressEnvironment_BypassesOnlyTheScannerControlHost()
    {
        var arguments = new List<string>();

        ScannerContainerProcessBuilder.AddRestrictedEgressEnvironment(arguments, "http://proxy.test:56400");

        Assert.Contains("HTTP_PROXY=http://proxy.test:56400", arguments);
        Assert.Contains("HTTPS_PROXY=http://proxy.test:56400", arguments);
        Assert.Contains("http_proxy=http://proxy.test:56400", arguments);
        Assert.Contains("https_proxy=http://proxy.test:56400", arguments);
        Assert.Contains("NO_PROXY=localhost", arguments);
        Assert.Contains("no_proxy=localhost", arguments);
        Assert.DoesNotContain("NO_PROXY=127.0.0.1", arguments);
        Assert.DoesNotContain("no_proxy=127.0.0.1", arguments);
    }

    [Fact]
    public void Build_GitleaksRangeIsOneValidatedArgumentAfterTheImage()
    {
        var range = $"{new string('a', 40)}..{new string('b', 40)}";
        var scanner = new ScannerManifestEntry
        {
            Key = "gitleaks-history",
            Image = $"example.invalid/gitleaks@sha256:{new string('c', 64)}",
            EntryPoint = "gitleaks",
            Execution = "container",
            Arguments = ["git", "/src"],
            ReportPath = "report.sarif"
        };

        var process = ScannerContainerProcessBuilder.Build(
            scanner,
            Directory.GetCurrentDirectory(),
            Directory.GetCurrentDirectory(),
            null,
            null,
            new Dictionary<string, string> { ["AETHEUS_GITLEAKS_LOG_OPTIONS"] = range },
            null);

        var arguments = process.ArgumentList.ToList();
        var imageIndex = arguments.IndexOf(scanner.Image);
        var optionIndex = arguments.IndexOf("--log-opts");
        Assert.True(imageIndex >= 0);
        Assert.True(optionIndex > imageIndex);
        Assert.Equal(range, arguments[optionIndex + 1]);
        Assert.DoesNotContain("--all", arguments);
    }

    /// <summary>The control plane leaves a scanner sandbox out of the memory alerts by its name: the name the agent
    /// gives must be the one it recognises.</summary>
    [Fact]
    public void Build_NamesTheSandboxSoTheControlPlaneRecognisesIt()
    {
        var scanner = new ScannerManifestEntry
        {
            Key = "gitleaks",
            Image = $"example.invalid/gitleaks@sha256:{new string('c', 64)}",
            EntryPoint = "gitleaks",
            Execution = "container",
            Arguments = ["dir", "/src"],
            ReportPath = "report.sarif"
        };

        var arguments = ScannerContainerProcessBuilder.Build(
            scanner, Directory.GetCurrentDirectory(), Directory.GetCurrentDirectory(), null, null,
            new Dictionary<string, string>(), null).ArgumentList.ToList();

        var name = arguments[arguments.IndexOf("--name") + 1];
        Assert.True(AnalysisScannerContainerName.Matches(name), name);
    }

    [Fact]
    public void Build_GitleaksFullScanDoesNotAddLogOptions()
    {
        var scanner = new ScannerManifestEntry
        {
            Key = "gitleaks-history",
            Image = $"example.invalid/gitleaks@sha256:{new string('c', 64)}",
            EntryPoint = "gitleaks",
            Execution = "container",
            Arguments = ["git", "/src"],
            ReportPath = "report.sarif"
        };

        var process = ScannerContainerProcessBuilder.Build(
            scanner,
            Directory.GetCurrentDirectory(),
            Directory.GetCurrentDirectory(),
            null,
            null,
            new Dictionary<string, string>(),
            null);

        Assert.DoesNotContain("--log-opts", process.ArgumentList);
    }

    [Fact]
    public void Build_ZapApiAppliesBoundedHeapAndContainerResources()
    {
        var scanner = Assert.Single(
            ScannerManifestCatalog.Default.Scanners,
            entry => entry.Key == "zap-api");

        var process = ScannerContainerProcessBuilder.Build(
            scanner,
            Directory.GetCurrentDirectory(),
            Directory.GetCurrentDirectory(),
            null,
            null,
            new Dictionary<string, string>
            {
                ["AETHEUS_DAST_TARGET_URL"] = "http://127.0.0.1:8080",
                ["AETHEUS_DAST_API_SPECIFICATION_URL"] = "http://127.0.0.1:8080/openapi/v1.json",
                ["AETHEUS_DAST_API_SPECIFICATION_FORMAT"] = "openapi",
            },
            null);

        var arguments = process.ArgumentList.ToList();
        Assert.Equal("4g", OptionValue(arguments, "--memory"));
        Assert.Equal("2.0", OptionValue(arguments, "--cpus"));
        Assert.Contains(
            "_JAVA_OPTIONS=-Duser.home=/home/zap/runtime -Xmx2048m -XX:ActiveProcessorCount=2",
            arguments);

        static string OptionValue(List<string> arguments, string option)
        {
            var index = arguments.IndexOf(option);
            Assert.InRange(index, 0, arguments.Count - 2);
            return arguments[index + 1];
        }
    }

    [Theory]
    [InlineData(".jscpd.json", "{\"ignorePattern\":[\"x\"]}")]
    [InlineData("package.json", "{\"name\":\"app\",\"jscpd\":{\"minTokens\":70}}")]
    public void Build_JscpdWithRepositoryConfiguration_PassesNoIgnoreThatWouldReplaceIt(
        string fileName, string content)
    {
        // Preserve repository jscpd lists by omitting command-line list overrides.
        using var source = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(source.Path, fileName), content);

        var arguments = BuildJscpd(source.Path);

        Assert.DoesNotContain("--ignore", arguments);
        Assert.DoesNotContain("--ignore-pattern", arguments);
        // The configuration names no format: the source-language restriction has nothing to replace.
        Assert.Equal(SourceFormats, OptionValue(arguments, "--format"));
    }

    [Theory]
    [InlineData(".jscpd.json", "{\"format\":[\"csharp\"],\"minTokens\":70}")]
    [InlineData(".jscpd.json", "{\n  // the project's own list\n  \"format\": [\"python\",],\n}")]
    [InlineData("package.json", "{\"name\":\"app\",\"jscpd\":{\"format\":[\"java\"]}}")]
    [InlineData(".jscpd.json", "not json")]
    public void Build_JscpdWithAConfiguredFormat_KeepsTheRepositoryFormatList(string fileName, string content)
    {
        // jscpd 5 replaces the configured format list by --format: the project's explicit list must win.
        using var source = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(source.Path, fileName), content);

        var arguments = BuildJscpd(source.Path);

        Assert.DoesNotContain("--format", arguments);
        Assert.DoesNotContain("-f", arguments);
        Assert.DoesNotContain("--ignore", arguments);
    }

    [Fact]
    public void Build_JscpdOnlyMeasuresTheDocumentedSourceLanguages()
    {
        // A repository holds generated JSON, XML and lock files (packages.lock.json, Cobertura coverage): jscpd must
        // not measure them, or a 30 % "markup" duplication of generated files grades a clean project F.
        using var source = new TemporaryDirectory();

        var formats = OptionValue(BuildJscpd(source.Path), "--format").Split(',');

        Assert.Equal(["csharp", "javascript", "jsx", "typescript", "tsx", "python", "java", "gdscript"], formats);
        Assert.DoesNotContain(formats, format => format is "json" or "markup" or "xml" or "yaml" or "markdown");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{\"name\":\"app\",\"devDependencies\":{\"jscpd\":\"5.0.12\"}}")]
    [InlineData("not json")]
    public void Build_JscpdWithoutRepositoryConfiguration_IgnoresInstalledPackagesAndPipelineDefinitions(string? packageJson)
    {
        using var source = new TemporaryDirectory();
        if (packageJson is not null)
            File.WriteAllText(Path.Combine(source.Path, "package.json"), packageJson);

        var arguments = BuildJscpd(source.Path);

        var index = arguments.IndexOf("--ignore");
        Assert.InRange(index, arguments.IndexOf("/src/node_modules/jscpd/run-jscpd.js"), arguments.Count - 2);
        Assert.Equal("**/node_modules/**,**/.pipeline/**,**/.pipeline-quality/**", arguments[index + 1]);
        Assert.DoesNotContain("--ignore-pattern", arguments);
        Assert.Equal(SourceFormats, OptionValue(arguments, "--format"));
    }

    /// <summary>Recette R3-63, option 3: a repository without <c>.gitleaks.toml</c> is scanned with
    /// Gitleaks' built-in rules (no <c>--config</c>, which Gitleaks refuses for a missing path); a
    /// repository with one keeps it, path included.</summary>
    [Theory]
    [InlineData("gitleaks")]
    [InlineData("gitleaks-history")]
    public void Build_GitleaksReadsTheRepositoryConfigurationOnlyWhenItExists(string key)
    {
        using var withoutFile = new TemporaryDirectory();
        using var withFile = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(withFile.Path, ".gitleaks.toml"), "[extend]\nuseDefault = true\n");

        var defaults = BuildScanner(key, withoutFile.Path);
        var configured = BuildScanner(key, withFile.Path);

        Assert.DoesNotContain("--config", defaults);
        Assert.DoesNotContain("/src/.gitleaks.toml", defaults);
        Assert.Contains("--report-path", defaults);
        var index = configured.IndexOf("--config");
        Assert.True(index >= 0, "The repository's own Gitleaks configuration must be passed.");
        Assert.Equal("/src/.gitleaks.toml", configured[index + 1]);
    }

    /// <summary>ADR-050: a repository without <c>.trivyignore.yaml</c> is scanned by Trivy IaC with no exception
    /// (no <c>--ignorefile</c>, which Trivy refuses for a missing path: "ignore file not found"); a repository
    /// with one keeps it, path included.</summary>
    [Fact]
    public void Build_TrivyIacReadsTheRepositoryIgnoreFileOnlyWhenItExists()
    {
        using var withoutFile = new TemporaryDirectory();
        using var withFile = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(withFile.Path, ".trivyignore.yaml"), "misconfigurations: []\n");

        var defaults = BuildScanner("trivy-iac", withoutFile.Path);
        var configured = BuildScanner("trivy-iac", withFile.Path);

        Assert.DoesNotContain("--ignorefile", defaults);
        Assert.DoesNotContain("/src/.trivyignore.yaml", defaults);
        Assert.Contains("misconfig", defaults);
        var index = configured.IndexOf("--ignorefile");
        Assert.True(index >= 0, "The repository's own Trivy ignore file must be passed.");
        Assert.Equal("/src/.trivyignore.yaml", configured[index + 1]);
    }

    /// <summary>R-93 (ADR-065): a container scanner never runs as the image's default user (often root). The running
    /// host passes its <see cref="AgentUserIdentity.ContainerUser"/>: the agent uid:gid on Linux, the fixed non-root
    /// 65532:65532 on Windows (Docker Desktop's Linux engine), as the OpenGrep sandbox and the toolchain containers.</summary>
    [Fact]
    public void Build_OnTheRunningHost_RunsTheScannerAsTheHostsContainerUser()
    {
        using var source = new TemporaryDirectory();

        var arguments = BuildScanner("gitleaks", source.Path);

        var index = arguments.IndexOf("--user");
        Assert.True(index >= 0, "A container scanner must be given --user.");
        Assert.Equal(AgentUserIdentity.ContainerUser(OperatingSystem.IsWindows()), arguments[index + 1]);
        Assert.True(index < arguments.IndexOf("--entrypoint"), "--user is a docker run option, before the image.");
    }

    /// <summary>R-93: on a Windows host every manifest container scanner gets <c>--user 65532:65532</c> before its
    /// image, whatever host runs the test (libc is not called for the Windows identity).</summary>
    [Fact]
    public void Build_OnAWindowsHost_RunsEveryContainerScannerAs65532()
    {
        using var source = new TemporaryDirectory();
        var envVars = new Dictionary<string, string>
        {
            ["AETHEUS_DAST_TARGET_URL"] = "http://127.0.0.1:8080",
            ["AETHEUS_DAST_API_SPECIFICATION_URL"] = "http://127.0.0.1:8080/openapi/v1.json",
            ["AETHEUS_DAST_API_SPECIFICATION_FORMAT"] = "openapi",
        };
        var containerScanners = ScannerManifestCatalog.Default.Scanners.Where(entry => entry.Execution == "container").ToList();
        Assert.NotEmpty(containerScanners);

        foreach (var scanner in containerScanners)
        {
            var arguments = ScannerContainerProcessBuilder.Build(
                scanner, source.Path, source.Path, null, null, envVars, null, isWindowsHost: true).ArgumentList.ToList();

            var index = arguments.IndexOf("--user");
            Assert.True(index >= 0, $"{scanner.Key} must be given --user on Windows.");
            Assert.Equal("65532:65532", arguments[index + 1]);
            Assert.True(index < arguments.IndexOf(scanner.Image!), $"{scanner.Key}: --user must precede the image.");
        }
    }

    /// <summary>R-93, real Docker (explicit: it needs a running Linux engine, Docker Desktop on Windows, and the pinned
    /// Gitleaks image of the manifest in the local cache). The Gitleaks command built on this host runs the real scanner
    /// with its non-root <c>--user</c> and still writes its SARIF report into the bind-mounted output directory.</summary>
    [Fact(Explicit = true)]
    public async Task RealDocker_GitleaksRunsAsTheHostsContainerUserAndWritesItsReport()
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new TemporaryDirectory();
        using var output = new TemporaryDirectory();
        await File.WriteAllTextAsync(Path.Combine(source.Path, "hello.txt"), "hello", ct);
        var scanner = Assert.Single(ScannerManifestCatalog.Default.Scanners, entry => entry.Key == "gitleaks");

        var psi = ScannerContainerProcessBuilder.Build(
            scanner, source.Path, output.Path, null, null, new Dictionary<string, string>(), null);
        var arguments = psi.ArgumentList.ToList();
        Assert.Equal(AgentUserIdentity.ContainerUser(OperatingSystem.IsWindows()), arguments[arguments.IndexOf("--user") + 1]);
        using var process = System.Diagnostics.Process.Start(psi)!;
        var stderr = process.StandardError.ReadToEndAsync(ct);
        await process.StandardOutput.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);

        Assert.True(process.ExitCode == 0, $"docker run exited {process.ExitCode}: {await stderr}");
        var report = await File.ReadAllTextAsync(Path.Combine(output.Path, "report.sarif"), ct);
        Assert.Contains("\"runs\"", report, StringComparison.Ordinal);
        TestContext.Current.TestOutputHelper?.WriteLine($"--user {AgentUserIdentity.ContainerUser(OperatingSystem.IsWindows())}, report {report.Length} bytes");
    }

    [Fact]
    public void DropAbsent_LeavesAFileOutsideTheSourceUntouched()
    {
        using var source = new TemporaryDirectory();
        List<string> outside = ["dir", "/src", "--config", "/rules/gitleaks.toml"];
        List<string> dangling = ["dir", "/src", "--config"];

        Assert.False(ScannerOptionalRepositoryFile.DropAbsent(outside, "--config", source.Path));
        Assert.False(ScannerOptionalRepositoryFile.DropAbsent(dangling, "--config", source.Path));
        Assert.Equal(["dir", "/src", "--config", "/rules/gitleaks.toml"], outside);
        Assert.Equal(["dir", "/src", "--config"], dangling);
    }

    private static List<string> BuildScanner(string key, string sourceDirectory)
    {
        var scanner = Assert.Single(ScannerManifestCatalog.Default.Scanners, entry => entry.Key == key);
        return ScannerContainerProcessBuilder.Build(
            scanner,
            sourceDirectory,
            sourceDirectory,
            null,
            null,
            new Dictionary<string, string>(),
            null).ArgumentList.ToList();
    }

    private const string SourceFormats = "csharp,javascript,jsx,typescript,tsx,python,java,gdscript";

    private static string OptionValue(List<string> arguments, string option)
    {
        var index = arguments.IndexOf(option);
        Assert.InRange(index, arguments.IndexOf("/src/node_modules/jscpd/run-jscpd.js"), arguments.Count - 2);
        return arguments[index + 1];
    }

    private static List<string> BuildJscpd(string sourceDirectory)
    {
        var scanner = Assert.Single(ScannerManifestCatalog.Default.Scanners, entry => entry.Key == "jscpd");
        return ScannerContainerProcessBuilder.Build(
            scanner,
            sourceDirectory,
            sourceDirectory,
            null,
            null,
            new Dictionary<string, string>(),
            null).ArgumentList.ToList();
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateDirectory(
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "aetheus-jscpd-" + Guid.NewGuid().ToString("N"))).FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
