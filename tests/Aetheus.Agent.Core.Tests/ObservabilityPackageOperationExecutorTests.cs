// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Aetheus.Agent.Core.Functions;
using Aetheus.Agent.Core.Operations;

namespace Aetheus.Agent.Core.Tests;

[Collection(ProcessSpawningTestCollection.Name)]
public sealed class ObservabilityPackageOperationExecutorTests
{
    [Fact]
    public void BuildStartInfo_KeepsSecretsOutOfArgv_AndUsesAgentHarness()
    {
        const string token = "super-secret-token";
        const string password = "super-secret-password";
        var environment = new Dictionary<string, string>
        {
            ["AETHEUS_WORKING_DIR"] = "/work/candidate",
            ["PACKAGE_VERSION"] = "1.2.3",
            ["AETHEUS_NUGET_SIGNING_PFX_BASE64"] = "cGZ4",
            ["AETHEUS_NUGET_SIGNING_PFX_PASSWORD"] = password,
            ["AETHEUS_NUGET_SIGNING_CERTIFICATE_FINGERPRINT"] = new('A', 64),
            ["AETHEUS_PACKAGE_BASE_URL"] = "https://attacker.example",
            ["AETHEUS_PACKAGE_TOKEN"] = token,
            ["AETHEUS_PACKAGE_KIND"] = "web-analytics-dotnet",
            ["DOTNET"] = "/tmp/hostile-dotnet",
            ["UNRELATED_SECRET"] = "must-not-cross"
        };

        var startInfo = ObservabilityPackageOperationExecutor.BuildStartInfo(
            "/agent-owned/promote.sh",
            "/agent-owned/publish.sh",
            "https://packages.example",
            "/home/agent/.aetheus/dotnet/11.0.100/dotnet",
            environment);

        Assert.Equal("sh", startInfo.FileName);
        Assert.Equal(["/agent-owned/promote.sh"], startInfo.ArgumentList);
        Assert.DoesNotContain(startInfo.ArgumentList, argument =>
            argument.Contains(token, StringComparison.Ordinal)
            || argument.Contains(password, StringComparison.Ordinal));
        Assert.Equal("/agent-owned/publish.sh", startInfo.Environment["AETHEUS_TRUSTED_PUBLISH_SCRIPT"]);
        Assert.Equal("https://packages.example", startInfo.Environment["AETHEUS_PACKAGE_BASE_URL"]);
        // R-20: the caller's DOTNET never crosses; the harness gets the SDK the agent resolved itself.
        Assert.Equal("/home/agent/.aetheus/dotnet/11.0.100/dotnet", startInfo.Environment["DOTNET"]);
        Assert.False(startInfo.Environment.ContainsKey("UNRELATED_SECRET"));
        // The package kind is the one variable that selects what the harness publishes.
        Assert.Equal("web-analytics-dotnet", startInfo.Environment["AETHEUS_PACKAGE_KIND"]);
        // The set-wide version is gone: a value in the run's variables is never forwarded to the harness.
        Assert.False(startInfo.Environment.ContainsKey("PACKAGE_VERSION"));
    }

    private static Dictionary<string, string> PerPackageEnvironment() => new()
    {
        ["AETHEUS_WORKING_DIR"] = "/work/candidate",
        ["AETHEUS_NUGET_SIGNING_PFX_BASE64"] = "cGZ4",
        ["AETHEUS_NUGET_SIGNING_PFX_PASSWORD"] = "password",
        ["AETHEUS_NUGET_SIGNING_CERTIFICATE_FINGERPRINT"] = new('A', 64),
        ["AETHEUS_PACKAGE_TOKEN"] = "token",
        ["AETHEUS_PACKAGE_KIND"] = "telemetry"
    };

    [Fact]
    public void HasRequiredEnvironment_RequiresThePackageKindAndNoSetWideVersion()
    {
        var environment = PerPackageEnvironment();

        Assert.True(ObservabilityPackageOperationExecutor.HasRequiredEnvironment(environment));
        environment.Remove("AETHEUS_PACKAGE_TOKEN");
        Assert.False(ObservabilityPackageOperationExecutor.HasRequiredEnvironment(environment));
        environment = PerPackageEnvironment();
        environment.Remove("AETHEUS_PACKAGE_KIND");
        Assert.False(ObservabilityPackageOperationExecutor.HasRequiredEnvironment(environment));
    }

    [Theory]
    [InlineData("telemetry", true)]
    [InlineData("web-analytics-dotnet", true)]
    [InlineData("web-analytics-browser", true)]
    [InlineData("Telemetry", false)]
    [InlineData("web-analytics", false)]
    [InlineData("telemetry web-analytics-dotnet", false)]
    [InlineData("optional-observability", false)]
    public void HasKnownPackageKind_AcceptsOnlyTheThreeKindsExactly(string kind, bool expected)
    {
        var environment = PerPackageEnvironment();
        environment["AETHEUS_PACKAGE_KIND"] = kind;

        Assert.Equal(expected, ObservabilityPackageOperationExecutor.HasKnownPackageKind(environment));
    }

    [Fact]
    public void SigningCertificateMatchesExpectedFingerprint_RequiresExactPinnedPrivateKey()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=Aetheus Package Signing Test",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddDays(1));
        const string password = "test-only-password";
        var environment = new Dictionary<string, string>
        {
            ["AETHEUS_NUGET_SIGNING_PFX_BASE64"] = Convert.ToBase64String(
                certificate.Export(X509ContentType.Pfx, password)),
            ["AETHEUS_NUGET_SIGNING_PFX_PASSWORD"] = password,
            ["AETHEUS_NUGET_SIGNING_CERTIFICATE_FINGERPRINT"] =
                certificate.GetCertHashString(HashAlgorithmName.SHA256)
        };

        Assert.True(ObservabilityPackageOperationExecutor
            .SigningCertificateMatchesExpectedFingerprint(environment));

        environment["AETHEUS_NUGET_SIGNING_CERTIFICATE_FINGERPRINT"] = new('0', 64);
        Assert.False(ObservabilityPackageOperationExecutor
            .SigningCertificateMatchesExpectedFingerprint(environment));
    }

    [Fact]
    public async Task TrustedPublishHarness_RetryAcceptsIdenticalBytesWithoutSecondWrite()
    {
        var root = Path.Combine(Path.GetTempPath(), "aetheus-publish-test-" + Guid.NewGuid().ToString("N"));
        var output = Path.Combine(root, ".package-candidate", "telemetry");
        var fakeBin = Path.Combine(root, "fake-bin");
        Directory.CreateDirectory(output);
        Directory.CreateDirectory(fakeBin);
        try
        {
            const string version = "1.2.3";
            var package = Path.Combine(output, $"Aetheus.Telemetry.{version}.nupkg");
            await File.WriteAllTextAsync(package, "immutable-package-bytes", TestContext.Current.CancellationToken);
            var digest = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(
                package, TestContext.Current.CancellationToken)));
            await File.WriteAllTextAsync(
                Path.Combine(output, "SHA256SUMS"),
                $"{digest}  Aetheus.Telemetry.{version}.nupkg\n",
                TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(
                Path.Combine(output, "provenance.json"),
                $"{{\n  \"packageKind\": \"telemetry\",\n  \"packageVersion\": \"{version}\"\n}}\n",
                TestContext.Current.CancellationToken);

            var fakeCurl = Path.Combine(fakeBin, "curl");
            await File.WriteAllTextAsync(fakeCurl, """
                #!/bin/sh
                destination=""
                form=""
                method="GET"
                while [ "$#" -gt 0 ]; do
                  case "$1" in
                    --output) destination="$2"; shift 2 ;;
                    --form) form="$2"; shift 2 ;;
                    --request) method="$2"; shift 2 ;;
                    --config|--write-out) shift 2 ;;
                    --silent|--show-error|--location|--fail) shift ;;
                    *) shift ;;
                  esac
                done
                if [ "$method" = PUT ]; then
                  package="${form#package=@}"
                  package="${package%%;*}"
                  cp "$package" "$FAKE_REGISTRY"
                  printf 'write\n' >> "$FAKE_WRITE_COUNT"
                elif [ -f "$FAKE_REGISTRY" ]; then
                  cp "$FAKE_REGISTRY" "$destination"
                  printf 200
                else
                  printf 404
                fi
                """.ReplaceLineEndings("\n"), TestContext.Current.CancellationToken);
            var fakeDotnet = Path.Combine(fakeBin, "dotnet");
            await File.WriteAllTextAsync(fakeDotnet, """
                #!/bin/sh
                if [ "$1" = --version ]; then echo 11.0.100; exit 0; fi
                if [ "$1" = nuget ] && [ "$2" = push ]; then
                  cp "$3" "$FAKE_REGISTRY"
                  printf 'write\n' >> "$FAKE_WRITE_COUNT"
                fi
                exit 0
                """.ReplaceLineEndings("\n"), TestContext.Current.CancellationToken);
            if (!OperatingSystem.IsWindows())
            {
                var executableMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                File.SetUnixFileMode(fakeCurl, executableMode);
                File.SetUnixFileMode(fakeDotnet, executableMode);
            }

            var repository = new DirectoryInfo(AppContext.BaseDirectory);
            while (repository is not null && !File.Exists(Path.Combine(repository.FullName, "Aetheus.slnx")))
                repository = repository.Parent;
            Assert.NotNull(repository);
            var script = Path.Combine(
                repository.FullName, "src", "Aetheus.Agent.Core", "Harnesses", "publish-observability-package.sh");
            var registry = Path.Combine(root, "registry.nupkg");
            var writes = Path.Combine(root, "writes");
            await RunHarnessAsync(script, root, fakeBin, registry, writes, version);
            await RunHarnessAsync(script, root, fakeBin, registry, writes, version);

            Assert.Equal(["write"], await File.ReadAllLinesAsync(writes, TestContext.Current.CancellationToken));
            Assert.Equal(
                await File.ReadAllBytesAsync(package, TestContext.Current.CancellationToken),
                await File.ReadAllBytesAsync(registry, TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // R-22: npm 7+ authenticates with the `//host/path/:_authToken=` line and warns "Unknown user config
    // always-auth" on any other; the generated .npmrc keeps the token line and no longer writes always-auth.
    [Fact]
    public async Task TrustedPublishHarness_NpmrcAuthenticatesWithTheTokenLineAlone_WithoutAlwaysAuth()
    {
        var root = Path.Combine(Path.GetTempPath(), "aetheus-npmrc-test-" + Guid.NewGuid().ToString("N"));
        var output = Path.Combine(root, ".package-candidate", "web-analytics-browser");
        var fakeBin = Path.Combine(root, "fake-bin");
        Directory.CreateDirectory(output);
        Directory.CreateDirectory(fakeBin);
        try
        {
            const string version = "0.1.0";
            var archive = $"aetheus-web-analytics-{version}.tgz";
            var tarball = Path.Combine(output, archive);
            await File.WriteAllTextAsync(tarball, "immutable-tarball-bytes", TestContext.Current.CancellationToken);
            var digest = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(
                tarball, TestContext.Current.CancellationToken)));
            await File.WriteAllTextAsync(
                Path.Combine(output, "SHA256SUMS"), $"{digest}  {archive}\n", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(
                Path.Combine(output, "provenance.json"),
                $"{{\n  \"packageKind\": \"web-analytics-browser\",\n  \"packageVersion\": \"{version}\"\n}}\n",
                TestContext.Current.CancellationToken);

            var executableMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            foreach (var (name, content) in new[]
                     {
                         ("curl", """
                             #!/bin/sh
                             destination=""
                             while [ "$#" -gt 0 ]; do
                               case "$1" in
                                 --output) destination="$2"; shift 2 ;;
                                 --config|--write-out) shift 2 ;;
                                 *) shift ;;
                               esac
                             done
                             if [ -f "$FAKE_REGISTRY" ]; then cp "$FAKE_REGISTRY" "$destination"; printf 200; else printf 404; fi
                             """),
                         ("npm", """
                             #!/bin/sh
                             if [ "$1" = publish ]; then
                               cp "$NPM_CONFIG_USERCONFIG" "$FAKE_NPMRC_COPY"
                               cp "$2" "$FAKE_REGISTRY"
                               printf 'write\n' >> "$FAKE_WRITE_COUNT"
                             fi
                             exit 0
                             """),
                         ("node", "#!/bin/sh\nexit 0\n")
                     })
            {
                var path = Path.Combine(fakeBin, name);
                await File.WriteAllTextAsync(
                    path, content.ReplaceLineEndings("\n"), TestContext.Current.CancellationToken);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, executableMode);
            }

            var repository = new DirectoryInfo(AppContext.BaseDirectory);
            while (repository is not null && !File.Exists(Path.Combine(repository.FullName, "Aetheus.slnx")))
                repository = repository.Parent;
            Assert.NotNull(repository);
            var script = Path.Combine(
                repository.FullName, "src", "Aetheus.Agent.Core", "Harnesses", "publish-observability-package.sh");
            var registry = Path.Combine(root, "registry.tgz");
            var writes = Path.Combine(root, "writes");
            var npmrcCopy = Path.Combine(root, "npmrc-copy");
            await RunHarnessAsync(script, root, fakeBin, registry, writes, version, "web-analytics-browser", npmrcCopy);

            Assert.Equal(["write"], await File.ReadAllLinesAsync(writes, TestContext.Current.CancellationToken));
            var npmrc = await File.ReadAllTextAsync(npmrcCopy, TestContext.Current.CancellationToken);
            Assert.DoesNotContain("always-auth", npmrc, StringComparison.Ordinal);
            Assert.Contains("registry=https://packages.example/api/packages/npm/", npmrc, StringComparison.Ordinal);
            Assert.Contains(
                "//packages.example/api/packages/npm/:_authToken=aeth_pat_test+/=", npmrc, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task RunHarnessAsync(
        string script,
        string root,
        string fakeBin,
        string registry,
        string writes,
        string version,
        string kind = "telemetry",
        string? npmrcCopy = null)
    {
        var shell = OperatingSystem.IsWindows()
            ? @"C:\Program Files\Git\bin\bash.exe"
            : "/bin/sh";
        var startInfo = new ProcessStartInfo(shell)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        startInfo.ArgumentList.Add(script.Replace('\\', '/'));
        startInfo.ArgumentList.Add(kind);
        if (npmrcCopy is not null)
            startInfo.Environment["FAKE_NPMRC_COPY"] = npmrcCopy.Replace('\\', '/');
        startInfo.Environment["WORKSPACE"] = root.Replace('\\', '/');
        startInfo.Environment["PACKAGE_VERSION"] = version;
        startInfo.Environment["AETHEUS_PACKAGE_BASE_URL"] = "https://packages.example";
        startInfo.Environment["AETHEUS_PACKAGE_TOKEN"] = "aeth_pat_test+/=";
        startInfo.Environment["AETHEUS_NUGET_SIGNING_CERTIFICATE_FINGERPRINT"] = new('A', 64);
        startInfo.Environment["DOTNET"] = Path.Combine(fakeBin, "dotnet").Replace('\\', '/');
        startInfo.Environment["CURL"] = Path.Combine(fakeBin, "curl").Replace('\\', '/');
        startInfo.Environment["FAKE_REGISTRY"] = registry.Replace('\\', '/');
        startInfo.Environment["FAKE_WRITE_COUNT"] = writes.Replace('\\', '/');
        var pathSeparator = OperatingSystem.IsWindows() ? ":" : Path.PathSeparator.ToString();
        var shellFakeBin = OperatingSystem.IsWindows()
            ? "/" + char.ToLowerInvariant(fakeBin[0]) + fakeBin[2..].Replace('\\', '/')
            : fakeBin;
        startInfo.Environment["PATH"] = shellFakeBin + pathSeparator
            + startInfo.Environment["PATH"];
        using var process = Process.Start(startInfo)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.True(process.ExitCode == 0,
            $"Harness failed ({process.ExitCode}). stdout={await output} stderr={await error}");
    }
}
