// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Runtime.Versioning;
using Aetheus.Tests.Shared;

namespace Aetheus.Back.Tests.Architecture;

/// <summary>
/// Runs the onboarding functions of <c>scripts/aetheus-prod.ps1</c> in PowerShell through
/// <c>tests/fixtures/aetheus-prod-onboarding-harness.ps1</c>: the production API, the PAT and <c>git</c> are test
/// doubles there, so nothing reaches a server or a real repository. Covers the lowercase <c>zz-</c> guard of
/// project-delete, the push without any credential helper or prompt, the removal of the PAT from the process
/// environment on every path, and a cleanup failure that never replaces the error that stopped the push.
/// </summary>
public sealed class AetheusProdOnboardingScriptTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "aetheus-onboarding-" + Guid.NewGuid().ToString("N"));

    public AetheusProdOnboardingScriptTests() => Directory.CreateDirectory(_temp);

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task DummyGuard_AcceptsOnlyTheLowercasePrefix()
    {
        var output = await RunAsync("dummy-names");

        Assert.Contains("DUMMY: zz-a=True", output, StringComparison.Ordinal);
        Assert.Contains("DUMMY: ZZ-a=False", output, StringComparison.Ordinal);
        Assert.Contains("DUMMY: Zz-a=False", output, StringComparison.Ordinal);
        Assert.Contains("DUMMY: zZ-a=False", output, StringComparison.Ordinal);
        Assert.Contains("DUMMY: Wordmorrow=False", output, StringComparison.Ordinal);
        Assert.Contains("DUMMY: a-zz-b=False", output, StringComparison.Ordinal);
    }

    [PlatformTheory("windows")]
    [InlineData("ZZ-a")]
    [InlineData("Zz-a")]
    [InlineData("Wordmorrow")]
    [SupportedOSPlatform("windows")]
    public async Task ProjectDelete_RefusesANonDummyNameBeforeAnyApiCall(string name)
    {
        var output = await RunAsync("delete-" + name);

        Assert.Contains("OUTCOME: ArgumentException", output, StringComparison.Ordinal);
        Assert.Contains("APICALLS: 0", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task ProjectDelete_LetsALowercaseDummyPastTheGuard()
    {
        var output = await RunAsync("delete-zz-a");

        // The guard let it through: the next call is the deletion preview, answered by the API double.
        Assert.Contains("APICALLS: 1 GET /api/Projects/42/deletion-preview", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task RepoCreate_WhatIf_CallsNothing()
    {
        var output = await RunAsync("create-whatif");

        Assert.Contains("OUT: WhatIf: POST /api/git/repos not sent: repository 'harness-new' in project 42", output, StringComparison.Ordinal);
        Assert.Contains("APICALLS: 0 \n", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task RepoPush_WhatIf_ListsTheRefsOfTheSource_WithoutCloneOrPat()
    {
        var output = await RunAsync("push-whatif");

        Assert.Contains("GITCALL: ls-remote C:\\harness\\source-repository refs/heads/* refs/tags/* patInEnv=False", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   refs/heads/main 0123456789abcdef0123456789abcdef01234567", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   refs/tags/v1 0123456789abcdef0123456789abcdef01234567", output, StringComparison.Ordinal);
        Assert.Contains("OUT: WhatIf: nothing pushed to https://aetheus.invalid/git/harness.git: 2 branch(es) and 1 tag(s)", output, StringComparison.Ordinal);
        Assert.Contains("APICALLS: 1 GET /api/git/repos/7\n", output, StringComparison.Ordinal);
        Assert.Contains("CLONED: False", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task RepoPush_ClearsTheCredentialHelperAndRemovesThePatAfterSuccess()
    {
        var output = await RunAsync("push-ok");

        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
        AssertEveryAetheusGitCallIsNonInteractive(output, expectedCalls: 4);
        AssertPatRemoved(output);
        Assert.Contains("MIRRORLEFT: False", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task RepoPush_RemovesThePatWhenThePushIsRejected()
    {
        var output = await RunAsync("push-rejected");

        Assert.Contains("OUTCOME: AetheusApiException: git -C failed with exit code 128.", output, StringComparison.Ordinal);
        AssertEveryAetheusGitCallIsNonInteractive(output, expectedCalls: 1);
        AssertPatRemoved(output);
        Assert.Contains("MIRRORLEFT: False", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task RepoPush_ACleanupFailureNeverReplacesThePushError()
    {
        var output = await RunAsync("push-rejected-cleanup-fails");

        Assert.Contains("OUTCOME: AetheusApiException: git -C failed with exit code 128.", output, StringComparison.Ordinal);
        Assert.Contains("repo-push cleanup also failed after the error 'git -C failed with exit code 128.'", output, StringComparison.Ordinal);
        Assert.Contains("simulated: the mirror is locked", output, StringComparison.Ordinal);
        AssertPatRemoved(output);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task RepoPush_ACleanupFailureAfterASuccessfulPushIsAnError()
    {
        var output = await RunAsync("push-ok-cleanup-fails");

        Assert.Contains("OUTCOME: AetheusApiException: repo-push cleanup failed:", output, StringComparison.Ordinal);
        Assert.Contains("simulated: the mirror is locked", output, StringComparison.Ordinal);
        AssertPatRemoved(output);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task RepoSync_FetchesTheMirrorThroughTheSyncEndpoint_ThenReadsTheServedHead()
    {
        var output = await RunAsync("sync-ok");

        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
        Assert.Contains("Mirror harness-mirror of repository 7: Ready, fetched 2026-12-17 18:40:00 UTC", output, StringComparison.Ordinal);
        // The fetch is proved by the head the mirror serves afterwards, read through the API (no git, no credential).
        Assert.Contains(
            "APICALLS: 4 GET /api/git/repos/7, GET /api/external-repos/project/42, POST /api/external-repos/project/42/sync, "
            + "GET /api/git/repos/7/commits?ref=develop&page=1&pageSize=1", output, StringComparison.Ordinal);
        Assert.Contains("Head of develop served by the mirror: 0123456789abcdef0123456789abcdef01234567 feat: harness head", output, StringComparison.Ordinal);
        Assert.DoesNotContain("GITCALL", output, StringComparison.Ordinal);
    }

    [PlatformTheory("windows")]
    [InlineData("sync-not-a-mirror", "is not the mirror of an external repository")]
    [InlineData("sync-other-mirror", "it fetches 'another-mirror'")]
    [InlineData("sync-no-external-source", "the project has no external source")]
    [SupportedOSPlatform("windows")]
    public async Task RepoSync_RefusesBeforeAnyFetch_WhenTheEndpointWouldNotFetchThatRepository(string scenario, string reason)
    {
        var output = await RunAsync(scenario);

        Assert.Contains("OUTCOME: ArgumentException", output, StringComparison.Ordinal);
        Assert.Contains(reason, output, StringComparison.Ordinal);
        Assert.DoesNotContain("POST ", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task RepoSync_AFetchThatFailsIsAnError_NeverAServedHead()
    {
        var output = await RunAsync("sync-fetch-fails");

        Assert.Contains("OUTCOME: AetheusApiException: repository 7 could not be fetched: could not resolve host github.com", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Head of", output, StringComparison.Ordinal);
        Assert.DoesNotContain("/commits", output, StringComparison.Ordinal);
    }

    /// <summary>ORG25-2: the server refuses a project that names no organization when there are several.</summary>
    [PlatformTheory("windows")]
    [InlineData("project-several", "project-create needs -Organization <id>: the platform has 2 organizations (3 Aetheus, 8 Dacer).")]
    [InlineData("project-unknown", "No organization 99. Organizations: 3 Aetheus, 8 Dacer.")]
    [SupportedOSPlatform("windows")]
    public async Task ProjectCreate_WithoutAValidOrganization_IsRefusedBeforeTheProjectIsSent(string scenario, string reason)
    {
        var output = await RunAsync(scenario);

        Assert.Contains("OUTCOME: ArgumentException: " + reason, output, StringComparison.Ordinal);
        Assert.DoesNotContain("POST ", output, StringComparison.Ordinal);
    }

    [PlatformTheory("windows")]
    [InlineData("project-named", 8)]
    [InlineData("project-single", 3)]
    [SupportedOSPlatform("windows")]
    public async Task ProjectCreate_SendsTheOrganizationNamed_OrTheOnlyOne(string scenario, int organizationId)
    {
        var output = await RunAsync(scenario);

        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
        Assert.Contains($"(organization {organizationId}, default branch develop)", output, StringComparison.Ordinal);
    }

    /// <summary>DET-30: the list of a project also holds the pipelines of its environments, which may carry the same name.</summary>
    [PlatformTheory("windows")]
    [InlineData("register-both", "up to date  .pipeline/atlas-ci.yaml -> atlas-ci (pipeline 10)")]
    [InlineData("register-environment-only", "created     .pipeline/atlas-ci.yaml -> atlas-ci (pipeline 12)")]
    [InlineData("copy-both", "COPIED-IDS: 10\n")]
    [SupportedOSPlatform("windows")]
    public async Task APipelineOfAnEnvironmentWithTheSameName_IsNeverTakenForTheProjects(string scenario, string expected)
    {
        var output = await RunAsync(scenario);

        Assert.Contains(expected, output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
        Assert.DoesNotContain("/api/Pipelines/11", output, StringComparison.Ordinal);
    }

    private static void AssertEveryAetheusGitCallIsNonInteractive(string output, int expectedCalls)
    {
        var calls = output.Split('\n').Where(line => line.StartsWith("GITCALL: ", StringComparison.Ordinal)).ToList();
        Assert.Equal(expectedCalls, calls.Count);
        Assert.All(calls, call =>
        {
            Assert.Contains("helperCleared=True", call, StringComparison.Ordinal);
            Assert.Contains("prompt=0", call, StringComparison.Ordinal);
            Assert.Contains("gcmInteractive=never", call, StringComparison.Ordinal);
            Assert.Contains("headerInEnv=True", call, StringComparison.Ordinal);
            Assert.Contains("tokenInFiles=False", call, StringComparison.Ordinal);
        });
    }

    private static void AssertPatRemoved(string output)
    {
        Assert.Contains("ENVAFTER: GIT_CONFIG_COUNT=False", output, StringComparison.Ordinal);
        Assert.Contains("ENVAFTER: GIT_CONFIG_KEY_0=False", output, StringComparison.Ordinal);
        Assert.Contains("ENVAFTER: GIT_CONFIG_VALUE_0=False", output, StringComparison.Ordinal);
        Assert.Contains("ENVAFTER: GCM_INTERACTIVE=False", output, StringComparison.Ordinal);
        Assert.Contains("PROMPTAFTER: caller-value", output, StringComparison.Ordinal);
        Assert.Contains("PATINENV: 0", output, StringComparison.Ordinal);
    }

    private async Task<string> RunAsync(string scenario)
    {
        var root = FindRepositoryRoot();
        var startInfo = new ProcessStartInfo("pwsh")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in new[]
                 {
                     "-NoLogo", "-NoProfile", "-NonInteractive", "-File",
                     Path.Combine(root, "tests", "fixtures", "aetheus-prod-onboarding-harness.ps1"),
                     "-Scenario", scenario,
                     "-OnboardingScript", Path.Combine(root, "scripts", "aetheus-prod-onboarding.ps1")
                 })
            startInfo.ArgumentList.Add(argument);
        // The temporary mirror of repo-push goes under this test's own directory.
        startInfo.Environment["TEMP"] = _temp;
        startInfo.Environment["TMP"] = _temp;

        using var process = Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        var output = (await stdout + await stderr).Replace("\r", string.Empty, StringComparison.Ordinal);
        Assert.True(process.ExitCode == 0, $"harness exit code {process.ExitCode}:\n{output}");
        return output;
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "global.json")))
            directory = directory.Parent;
        Assert.True(directory is not null, "No global.json found above the test binaries.");
        return directory!.FullName;
    }

    public void Dispose()
    {
        if (Directory.Exists(_temp)) Directory.Delete(_temp, recursive: true);
    }
}
