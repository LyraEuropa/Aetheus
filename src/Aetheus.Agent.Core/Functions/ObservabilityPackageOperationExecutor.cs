// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Aetheus.Agent.Core.Operations;

namespace Aetheus.Agent.Core.Functions;

/// <summary>
/// Executes the installed, assembly-embedded observability promotion harness. Candidate files are
/// read from the checkout, but neither the signing/publishing code nor its path comes from it.
/// Each observability package publishes from its own pipeline: a run promotes the one package named by
/// <c>AETHEUS_PACKAGE_KIND</c> (<see cref="PackageKinds"/>), under the version its own candidate attests
/// (PLAN-002 C8), so there is no set-wide version and no set-wide run.
/// R-20: the harness runs with the .NET SDK the workspace <c>global.json</c> pins (<see cref="PinnedDotnetSdk"/>,
/// installed in the agent cache when the host lacks it), never with whatever <c>dotnet</c> the host has: the
/// post-publication consumer restore targets the framework the packages ship (net11.0), and a host
/// SDK 10 cannot target net11.0. The manifest only selects a version string; the installer stays the pinned one.
/// </summary>
public sealed class ObservabilityPackageOperationExecutor(
    ILogger<ObservabilityPackageOperationExecutor> logger,
    IOptions<AetheusAgentOptions> options) : EnvironmentOperationExecutor
{
    private const string PromotionResource =
        "Aetheus.Agent.Core.PublicationHarnesses.promote-observability-package.sh";
    private const string PublishResource =
        "Aetheus.Agent.Core.PublicationHarnesses.publish-observability-package.sh";
    private static readonly string[] RequiredEnvironment =
    [
        "AETHEUS_WORKING_DIR",
        "AETHEUS_NUGET_SIGNING_PFX_BASE64",
        "AETHEUS_NUGET_SIGNING_PFX_PASSWORD",
        "AETHEUS_NUGET_SIGNING_CERTIFICATE_FINGERPRINT",
        "AETHEUS_PACKAGE_TOKEN",
        PackageKindVariable
    ];

    /// <summary>The run variable (set by the package pipeline) that names the one package a run publishes.</summary>
    internal const string PackageKindVariable = "AETHEUS_PACKAGE_KIND";

    /// <summary>The packages a run may publish, one per pipeline.</summary>
    internal static readonly string[] PackageKinds = ["telemetry", "web-analytics-dotnet", "web-analytics-browser"];

    // The pre-PLAN-002 set-wide PACKAGE_VERSION no longer exists: an ambient value is removed, never forwarded.
    private const string LegacySetVersion = "PACKAGE_VERSION";

    // The harness runner, replaceable so the extracted scripts and the start info are asserted without a shell.
    internal Func<ProcessStartInfo, int, Func<string, TaskLogLevel, Task>, CancellationToken, Task<ExecutorResult>>
        RunProcessAsync
    { get; init; } = (startInfo, timeoutSeconds, onOutput, ct) => RunAsync(startInfo, timeoutSeconds, onOutput, logger, ct);

    // The SDK resolver (workspace, log, token), replaceable so the run is asserted without installing an SDK.
    internal Func<string, Func<string, TaskLogLevel, Task>, CancellationToken, Task<ToolchainResolution>>
        ResolveDotnetSdkAsync
    { get; init; } = ResolvePinnedDotnetSdkAsync;

    public override bool CanHandle(OperationKind kind) =>
        kind == OperationKind.PipelinePublishObservabilityBundle;

    public override async Task<ExecutorResult> ExecuteAsync(
        OperationKind kind,
        string target,
        IReadOnlyDictionary<string, string> envVars,
        int timeoutSeconds,
        Func<string, TaskLogLevel, Task> onOutput,
        CancellationToken cancellationToken)
    {
        if (kind != OperationKind.PipelinePublishObservabilityBundle || target != "optional-observability")
            return new ExecutorResult(1, false);
        if (!HasRequiredEnvironment(envVars) || !HasKnownPackageKind(envVars))
        {
            await onOutput(
                    "The observability publication was refused: a required variable is missing or "
                    + $"{PackageKindVariable} is not one of {string.Join(", ", PackageKinds)}. Nothing was signed or published.",
                    TaskLogLevel.Error)
                .ConfigureAwait(false);
            return new ExecutorResult(1, false);
        }

        if (!SigningCertificateMatchesExpectedFingerprint(envVars))
        {
            await onOutput(
                    "The observability publication was refused: the signing certificate does not match the pinned "
                    + "fingerprint. Nothing was signed or published.",
                    TaskLogLevel.Error)
                .ConfigureAwait(false);
            return new ExecutorResult(1, false);
        }

        var sdk = await ResolveDotnetSdkAsync(envVars["AETHEUS_WORKING_DIR"], onOutput, cancellationToken)
            .ConfigureAwait(false);
        if (sdk.Executable is null)
        {
            await onOutput(
                    $"The .NET SDK pinned by global.json could not be provided ({sdk.Error}); the packages target "
                    + "net11.0 and their consumer verification needs an SDK that targets it. Nothing was signed or published.",
                    TaskLogLevel.Error)
                .ConfigureAwait(false);
            return new ExecutorResult(1, false);
        }

        var harnessDirectory = Path.Combine(Path.GetTempPath(), "aetheus-publication-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(harnessDirectory);
        try
        {
            var promotionPath = await ExtractResourceAsync(
                PromotionResource, Path.Combine(harnessDirectory, "promote.sh"), cancellationToken).ConfigureAwait(false);
            var publishPath = await ExtractResourceAsync(
                PublishResource, Path.Combine(harnessDirectory, "publish.sh"), cancellationToken).ConfigureAwait(false);
            var startInfo = BuildStartInfo(
                promotionPath,
                publishPath,
                options.Value.ServerUrl.TrimEnd('/'),
                sdk.Executable,
                envVars);
            return await RunProcessAsync(startInfo, timeoutSeconds, onOutput, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try { Directory.Delete(harnessDirectory, recursive: true); }
            catch (Exception exception) { logger.LogWarning(exception, "Failed to remove publication harness directory"); }
        }
    }

    internal static ProcessStartInfo BuildStartInfo(
        string promotionPath,
        string publishPath,
        string trustedPackageBaseUrl,
        string dotnet,
        IReadOnlyDictionary<string, string> envVars)
    {
        var startInfo = new ProcessStartInfo("sh")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add(promotionPath);
        foreach (var key in RequiredEnvironment)
            if (envVars.TryGetValue(key, out var value))
                startInfo.Environment[key] = value;
        startInfo.Environment.Remove(LegacySetVersion);
        // Never the caller's DOTNET: only the SDK the agent resolved itself reaches the harness.
        startInfo.Environment["DOTNET"] = dotnet;
        startInfo.Environment["AETHEUS_PACKAGE_BASE_URL"] = trustedPackageBaseUrl;
        startInfo.Environment["AETHEUS_TRUSTED_PUBLISH_SCRIPT"] = publishPath;
        return startInfo;
    }

    internal static bool HasRequiredEnvironment(IReadOnlyDictionary<string, string> envVars) =>
        RequiredEnvironment.All(
            key => envVars.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value));

    internal static bool HasKnownPackageKind(IReadOnlyDictionary<string, string> envVars) =>
        envVars.TryGetValue(PackageKindVariable, out var packageKind)
        && PackageKinds.Contains(packageKind, StringComparer.Ordinal);

    internal static bool SigningCertificateMatchesExpectedFingerprint(
        IReadOnlyDictionary<string, string> envVars)
    {
        try
        {
            var expected = Convert.FromHexString(
                envVars["AETHEUS_NUGET_SIGNING_CERTIFICATE_FINGERPRINT"]);
            if (expected.Length != 32)
                return false;

            var pfx = Convert.FromBase64String(envVars["AETHEUS_NUGET_SIGNING_PFX_BASE64"]);
            using var certificate = X509CertificateLoader.LoadPkcs12(
                pfx,
                envVars["AETHEUS_NUGET_SIGNING_PFX_PASSWORD"],
                X509KeyStorageFlags.EphemeralKeySet);
            return certificate.HasPrivateKey
                && CryptographicOperations.FixedTimeEquals(
                    expected,
                    certificate.GetCertHash(HashAlgorithmName.SHA256));
        }
        catch (FormatException)
        {
            return false;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>The <c>ensure-dotnet-sdk</c> resolution against the workspace <c>global.json</c>. The context
    /// carries no run variable: HOME, PATH and AETHEUS_DOTNET_ROOT come from the agent's own environment.</summary>
    private static Task<ToolchainResolution> ResolvePinnedDotnetSdkAsync(
        string workspace, Func<string, TaskLogLevel, Task> onOutput, CancellationToken cancellationToken)
    {
        var context = new PipelineFunctionContext(
            PipelineFunctionCatalog.EnsureDotnetSdk,
            workspace,
            new Dictionary<string, string>(StringComparer.Ordinal),
            new Dictionary<string, string>(StringComparer.Ordinal),
            onOutput);
        return new PinnedDotnetSdk(PipelineFunctionTools.Default, PinnedDotnetSdk.OfficialInstaller)
            .ResolveAsync(context, workspace, "global.json", cancellationToken);
    }

    private static async Task<string> ExtractResourceAsync(
        string resourceName,
        string destination,
        CancellationToken ct)
    {
        await using var resource = typeof(ObservabilityPackageOperationExecutor).Assembly
            .GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded publication harness '{resourceName}' is unavailable.");
        await using var output = new FileStream(
            destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await resource.CopyToAsync(output, ct).ConfigureAwait(false);
        return destination;
    }

    private static async Task<ExecutorResult> RunAsync(
        ProcessStartInfo startInfo,
        int timeoutSeconds,
        Func<string, TaskLogLevel, Task> onOutput,
        ILogger logger,
        CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 30, 7200)));
        using var process = new Process { StartInfo = startInfo };
        process.Start();
        var stdout = StreamAsync(process.StandardOutput, TaskLogLevel.Info, onOutput, timeout.Token);
        var stderr = StreamAsync(process.StandardError, TaskLogLevel.Error, onOutput, timeout.Token);
        try
        {
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
            return new ExecutorResult(process.ExitCode, false);
        }
        catch (OperationCanceledException)
        {
            // A tree it may not kill whole (AggregateException, Win32Exception) is logged and the root killed
            // alone, so the timeout result below still reaches the task.
            _ = ProcessTreeTerminator.Kill(process, logger);
            if (ct.IsCancellationRequested) throw;
            return new ExecutorResult(-1, true);
        }
    }

    private static async Task StreamAsync(
        StreamReader reader,
        TaskLogLevel level,
        Func<string, TaskLogLevel, Task> onOutput,
        CancellationToken ct)
    {
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            await onOutput(line, level).ConfigureAwait(false);
    }
}
