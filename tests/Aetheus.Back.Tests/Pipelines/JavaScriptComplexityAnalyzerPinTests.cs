// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Seeding;
using Aetheus.Shared.Components.Pipelines;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>Supply-chain guard of the eslint-complexity scanner, which runs the ESLint a pipeline stage installs before
/// it (application-quality and the toto-typescript conformance). The whole dependency tree of the analyzer is locked
/// (deploy/tools/javascript-complexity-analyzer): every package pinned to one version, fetched from the npm registry and
/// checked against its sha512 integrity by npm ci. The install stages embed that exact lockfile, install the version the
/// scanner manifest names where the scanner runs it, in the digest-pinned image the scanner runs in, or the measure
/// would come from another ESLint, another dependency or another Node than the ones the report names.</summary>
public sealed partial class JavaScriptComplexityAnalyzerPinTests
{
    private static readonly string AnalyzerDirectory =
        Path.Combine(AppContext.BaseDirectory, "fixtures", "javascript-complexity-analyzer");

    public static TheoryData<string> Installers() => new()
    {
        "application-quality",
        "toto-typescript"
    };

    [Fact]
    public void Lockfile_PinsTheManifestEslintAndEveryPackageByItsIntegrity()
    {
        var scanner = ScannerManifestCatalog.Find("eslint-complexity");
        Assert.NotNull(scanner);
        var manifest = ReadJson("package.json");
        var lockfile = ReadJson("package-lock.json");
        var packages = lockfile["packages"]!.AsObject();

        Assert.Equal(3, lockfile["lockfileVersion"]!.GetValue<int>());
        var declared = manifest["dependencies"]!.AsObject();
        Assert.True(JsonNode.DeepEquals(declared, packages[""]!["dependencies"]));
        Assert.All(declared, dependency => Assert.Matches(ExactVersion(), dependency.Value!.GetValue<string>()));
        Assert.Equal(scanner.Version, declared["eslint"]!.GetValue<string>());
        Assert.Equal(scanner.Version, packages["node_modules/eslint"]!["version"]!.GetValue<string>());

        var installed = packages.Where(entry => entry.Key.Length > 0).ToList();
        Assert.True(installed.Count > 3, "The lockfile holds only the top-level packages, not their dependencies.");
        Assert.All(installed, entry =>
        {
            Assert.StartsWith("node_modules/", entry.Key, StringComparison.Ordinal);
            Assert.StartsWith("https://registry.npmjs.org/", entry.Value!["resolved"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.StartsWith("sha512-", entry.Value!["integrity"]!.GetValue<string>(), StringComparison.Ordinal);
        });
    }

    [Theory]
    [MemberData(nameof(Installers))]
    public void InstallStage_InstallsTheLockedTreeWhereAndWithTheNodeTheScannerRunsIt(string pipeline)
    {
        var scanner = ScannerManifestCatalog.Find("eslint-complexity");
        Assert.NotNull(scanner);
        var yaml = pipeline == "application-quality"
            ? DeliveryTemplateCatalog.ReadResource("generic/application-quality.yaml")
            : TotoConformanceSeeder.LoadPipelineFiles()[".pipeline/toto-typescript.yaml"];

        Assert.True(JsonNode.DeepEquals(ReadJson("package.json"), JsonNode.Parse(Heredoc(yaml, "PACKAGE"))));
        Assert.True(JsonNode.DeepEquals(ReadJson("package-lock.json"), JsonNode.Parse(Heredoc(yaml, "LOCK"))));
        Assert.Contains("npm ci --prefix \"$TOOL\"", yaml, StringComparison.Ordinal);
        Assert.DoesNotContain("eslint@", yaml, StringComparison.Ordinal);
        Assert.Contains("TOOL=node_modules/.complexity-analyzer", yaml, StringComparison.Ordinal);
        Assert.Contains("cat > \"$TOOL/eslint.config.mjs\"", yaml, StringComparison.Ordinal);
        Assert.Contains("scanner: eslint-complexity", yaml, StringComparison.Ordinal);
        Assert.Equal("/src/node_modules/.complexity-analyzer/node_modules/eslint/bin/eslint.js", scanner.Arguments[0]);
        Assert.Equal(".complexity-analyzer/node_modules/eslint", scanner.VersionPackage);
        Assert.Contains("/src/node_modules/.complexity-analyzer/eslint.config.mjs", scanner.Arguments);
        Assert.Equal("none", scanner.Network);
        Assert.Contains("@sha256:", scanner.Image, StringComparison.Ordinal);
        Assert.Equal(scanner.Image, InstallStageImage(yaml));
    }

    private static JsonNode ReadJson(string fileName) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(AnalyzerDirectory, fileName)))!;

    /// <summary>The body of the quoted heredoc <c>&lt;&lt;'marker'</c> of the install step, its YAML indentation removed.</summary>
    private static string Heredoc(string yaml, string marker)
    {
        var lines = yaml.ReplaceLineEndings("\n").Split('\n');
        var start = Array.FindIndex(lines, line => line.TrimEnd().EndsWith($"<<'{marker}'", StringComparison.Ordinal));
        Assert.True(start >= 0, $"The install step writes no <<'{marker}' heredoc.");
        var end = Array.FindIndex(lines, start + 1, line => line.Trim() == marker);
        Assert.True(end > start, $"The <<'{marker}' heredoc is not closed.");
        return string.Join('\n', lines[(start + 1)..end].Select(line => line.Trim()));
    }

    /// <summary>The isolation image of the stage that installs the analyzer.</summary>
    private static string InstallStageImage(string yaml)
    {
        var stage = yaml.IndexOf("- name: Install JavaScript complexity analyzer", StringComparison.Ordinal);
        Assert.True(stage >= 0, "No stage installs the JavaScript complexity analyzer.");
        var image = StageImage().Match(yaml, stage);
        Assert.True(image.Success, "The analyzer install stage names no container image.");
        return image.Groups["image"].Value;
    }

    [GeneratedRegex("""^\d+\.\d+\.\d+$""")]
    private static partial Regex ExactVersion();

    [GeneratedRegex("image: \"(?<image>[^\"]+)\"")]
    private static partial Regex StageImage();
}
