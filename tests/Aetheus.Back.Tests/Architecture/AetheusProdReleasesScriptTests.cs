// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.Versioning;
using Aetheus.Shared.Components.Analysis;
using Aetheus.Shared.Components.Git;
using Aetheus.Shared.Components.Releases;
using Aetheus.Tests.Shared;

namespace Aetheus.Back.Tests.Architecture;

/// <summary>
/// Runs the <c>releases</c> and <c>release-status</c> commands of <c>scripts/aetheus-prod.ps1</c>
/// (<c>scripts/aetheus-prod-releases.ps1</c>) in PowerShell through <c>tests/fixtures/aetheus-prod-releases-harness.ps1</c>:
/// the production API is an in-memory double there that records every call, so nothing reaches a server and no PAT is
/// involved. Covers the listing and its filters, the plan of -WhatIf, the single POST and the re-read, a status that did
/// not stick, and every refusal. The refusals that must happen before any call are also run on the real script, with a
/// PAT file that does not exist: exit code 2 proves the arguments were refused, 4 that the script went on to the API.
/// The same harness covers <c>finding-accept</c> (<c>scripts/aetheus-prod-onboarding.ps1</c>): the decisions sent, the
/// ids that refuse the whole call without any write, -WhatIf and a partial failure.
/// </summary>
public sealed class AetheusProdReleasesScriptTests
{
    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Releases_ListsIdVersionStatusCommitDateAndEnvironment()
    {
        var output = await RunAsync("list");

        Assert.Matches(@"OUT: +90 +v0\.1\.6 +Deployed +9090909090 +2026-11-22 +production", output);
        Assert.Matches(@"OUT: +80 +v0\.1\.5 +Superseded +8080808080 +2026-11-21 +-", output);
        // No publication: the detection date is shown.
        Assert.Matches(@"OUT: +70 +v0\.1\.4 +Archived +7070707070 +2026-09-01 +-", output);
        Assert.Contains("OUT: 3 release(s) of project 'Lexaidos'", output, StringComparison.Ordinal);
        Assert.Contains("GET /api/releases?projectId=7", output, StringComparison.Ordinal);
        Assert.Contains("WRITES: 0", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Releases_KeepsTheAskedStatusOnly()
    {
        var output = await RunAsync("list-status");

        Assert.Contains("OUT: 1 release(s) of project 'Lexaidos' with status Deployed", output, StringComparison.Ordinal);
        Assert.DoesNotContain("v0.1.5", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Releases_LimitsTheRowsAndSaysSo()
    {
        var output = await RunAsync("list-limit");

        Assert.Contains("OUT: 3 release(s) of project 'Lexaidos', first 1 shown", output, StringComparison.Ordinal);
        Assert.DoesNotContain("v0.1.5", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Releases_SaysNoneForAStatusNoReleaseHas()
    {
        var output = await RunAsync("list-empty");

        Assert.Contains("OUT: none: no release of project 'Lexaidos' with status Building", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Releases_RefusesAFindingStatusBeforeAnyCall()
    {
        var output = await RunAsync("list-finding-status");

        Assert.Contains("releases: -Status must be one of", output, StringComparison.Ordinal);
        Assert.Contains("APICALLS: 0", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task ReleaseStatus_WhatIfShowsTheReleaseAndSendsNothing()
    {
        var output = await RunAsync("restore-whatif");

        Assert.Contains("OUT: Release 90 of project 7 'Lexaidos': version v0.1.6, commit 9090909090", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   current status: Deployed", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   asked status:   Superseded", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   reason:         nothing serves it any more", output, StringComparison.Ordinal);
        Assert.Contains("OUT: WhatIf: POST /api/releases/90/status not sent.", output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
        Assert.Contains("WRITES: 0", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task ReleaseStatus_SendsOnceAndReadsTheReleaseAgain()
    {
        var output = await RunAsync("restore-apply");

        Assert.Contains("WRITES: 1 POST /api/releases/90/status", output, StringComparison.Ordinal);
        Assert.Contains("SENT: status=Superseded reason=[nothing serves it any more]", output, StringComparison.Ordinal);
        Assert.Contains("OUT: Recorded: release 90, version v0.1.6, is now Superseded (read again).", output, StringComparison.Ordinal);
        Assert.Contains("POST /api/releases/90/status | GET /api/releases/90", output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task ReleaseStatus_FailsWhenTheReReadHoldsAnotherStatus()
    {
        var output = await RunAsync("restore-not-recorded");

        Assert.Contains("is now Deployed (read again).", output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: AetheusApiException: release-status: Superseded was sent for release 90 but the re-read holds Deployed.",
            output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task ReleaseStatus_ShowsTheReleaseARestoreToDeployedWouldSupersede()
    {
        var output = await RunAsync("restore-deployed-whatif");

        Assert.Contains("OUT:   also moved to Superseded: release 90, version v0.1.6", output, StringComparison.Ordinal);
        Assert.Contains("WRITES: 0", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task ReleaseStatus_AlreadyRecordedSendsNothing()
    {
        var output = await RunAsync("restore-unchanged");

        Assert.Contains("OUT: Unchanged: release 90 is already Deployed.", output, StringComparison.Ordinal);
        Assert.Contains("WRITES: 0", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task ReleaseStatus_RefusesAnArchivedReleaseWithoutAnyWrite()
    {
        var output = await RunAsync("restore-archived");

        Assert.Contains("release 70 is Archived", output, StringComparison.Ordinal);
        Assert.DoesNotContain("OUTCOME: completed", output, StringComparison.Ordinal);
        Assert.Contains("WRITES: 0", output, StringComparison.Ordinal);
    }

    [PlatformTheory("windows")]
    [InlineData("restore-no-id", "needs -Release <id>")]
    [InlineData("restore-no-status", "needs -Status")]
    [InlineData("restore-finding-status", "-Status must be one of")]
    [InlineData("restore-untargetable", "-Status must be one of")]
    [InlineData("restore-no-reason", "needs -Reason")]
    [InlineData("restore-blank-reason", "needs -Reason")]
    [InlineData("restore-long-reason", "longer than 500 characters")]
    [SupportedOSPlatform("windows")]
    public async Task ReleaseStatus_RefusesBadArgumentsBeforeAnyCall(string scenario, string reason)
    {
        var output = await RunAsync(scenario);

        Assert.Contains("OUTCOME: ArgumentException:", output, StringComparison.Ordinal);
        Assert.Contains(reason, output, StringComparison.Ordinal);
        Assert.Contains("APICALLS: 0", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task FindingAccept_PrintsEachFindingAndSendsOneDecisionPerId()
    {
        var output = await RunAsync("accept");

        Assert.Matches(@"OUT: +7001 +Low +jscpd-rule +src/A\.cs:10", output);
        // 7002 is on the second page of the open findings, and has no file: its symbol locates it.
        Assert.Matches(@"OUT: +7002 +Medium +jscpd-rule +OmniMediaTile", output);
        Assert.Contains("OUT:   7001: accepted", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   7002: accepted", output, StringComparison.Ordinal);
        Assert.Contains("OUT: Accepted: 7001, 7002", output, StringComparison.Ordinal);
        Assert.Contains("DECIDED: 7001 status=Accepted reason=[Decided by the user on 2026-12-11: sibling components.]\n",
            output, StringComparison.Ordinal);
        Assert.Contains("WRITES: 2 POST /api/Analysis/findings/7001/decisions, POST /api/Analysis/findings/7002/decisions\n",
            output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task FindingAccept_WhatIfPrintsAndWritesNothing()
    {
        var output = await RunAsync("accept-whatif");

        Assert.Matches(@"OUT: +7001 +Low", output);
        Assert.Contains("OUT: WhatIf: 2 decision(s) not sent.", output, StringComparison.Ordinal);
        Assert.Contains("WRITES: 0", output, StringComparison.Ordinal);
    }

    [PlatformTheory("windows")]
    [InlineData("accept-foreign", "9999 is not an open finding of project 'Lexaidos'")]
    [InlineData("accept-high", "7003 is High")]
    [InlineData("accept-critical", "7004 is Critical")]
    [InlineData("accept-cve-watch", "7005 belongs to the CVE watch")]
    [SupportedOSPlatform("windows")]
    public async Task FindingAccept_OneRefusedIdWritesNothing(string scenario, string reason)
    {
        var output = await RunAsync(scenario);

        Assert.Contains("OUTCOME: ArgumentException: finding-accept: nothing written: " + reason, output, StringComparison.Ordinal);
        Assert.Contains("WRITES: 0", output, StringComparison.Ordinal);
    }

    [PlatformTheory("windows")]
    [InlineData("accept-no-id", "needs -Finding")]
    [InlineData("accept-bad-id", "takes finding ids, not ''")]
    [InlineData("accept-short-reason", "needs 10 to 2000 characters (got 9)")]
    [InlineData("accept-long-reason", "needs 10 to 2000 characters (got 2001)")]
    [SupportedOSPlatform("windows")]
    public async Task FindingAccept_RefusesBadArgumentsBeforeAnyCall(string scenario, string reason)
    {
        var output = await RunAsync(scenario);

        Assert.Contains("OUTCOME: ArgumentException:", output, StringComparison.Ordinal);
        Assert.Contains(reason, output, StringComparison.Ordinal);
        Assert.Contains("APICALLS: 0", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task FindingAccept_APartialFailureSaysWhichIdsWereAcceptedAndWhichWereNot()
    {
        var output = await RunAsync("accept-partial");

        Assert.Contains("OUT:   7001: NOT confirmed: POST /api/Analysis/findings/7001/decisions answered HTTP 403", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   7002: accepted", output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: AetheusApiException: finding-accept: accepted: 7002; not accepted or not confirmed: 7001",
            output, StringComparison.Ordinal);
        Assert.DoesNotContain("DECIDED: 7001", output, StringComparison.Ordinal);
    }

    [PlatformTheory("windows")]
    [InlineData(2, "release-status needs -Release <id>", "release-status", "-Status", "Superseded", "-Reason", "r")]
    [InlineData(2, "release-status needs -Status", "release-status", "-Release", "1", "-Reason", "r")]
    [InlineData(2, "release-status: -Status must be one of", "release-status", "-Release", "1", "-Status", "Open", "-Reason", "r")]
    [InlineData(2, "release-status needs -Reason", "release-status", "-Release", "1", "-Status", "Superseded")]
    [InlineData(1, "ValidateSet", "release-status", "-Release", "1", "-Status", "Gone", "-Reason", "r")]
    [InlineData(4, "PAT file not found", "release-status", "-Release", "1", "-Status", "Superseded", "-Reason", "r")]
    [InlineData(4, "PAT file not found", "releases", "-Project", "1")]
    [InlineData(2, "findings: -Status must be one of Open, Fixed, Accepted, FalsePositive, Mitigated", "findings", "-Project", "1", "-Status", "Deployed")]
    [InlineData(4, "PAT file not found", "findings", "-Project", "1")]
    [InlineData(4, "PAT file not found", "findings", "-Project", "1", "-Status", "Fixed")]
    [InlineData(2, "finding-accept needs -Finding", "finding-accept", "-Project", "1", "-Text", "Decided on 2026-12-11.")]
    [InlineData(2, "finding-accept: -Finding takes finding ids", "finding-accept", "-Project", "1", "-Finding", "12a", "-Text", "Decided on 2026-12-11.")]
    [InlineData(2, "needs 10 to 2000 characters", "finding-accept", "-Project", "1", "-Finding", "1,2", "-Text", "short")]
    [InlineData(4, "PAT file not found", "finding-accept", "-Project", "1", "-Finding", "1,2", "-Text", "Decided on 2026-12-11.")]
    [SupportedOSPlatform("windows")]
    public async Task MainScript_ChecksTheArgumentsBeforeReadingThePat(int exitCode, string message, params string[] arguments)
    {
        var root = FindRepositoryRoot();
        var absent = Path.Combine(Path.GetTempPath(), $"zz-no-pat-{Guid.NewGuid():N}.txt");

        var (code, output) = await StartAsync(
            [
                "-File", Path.Combine(root, "scripts", "aetheus-prod.ps1"), .. arguments,
                "-PatFile", absent, "-BaseUrl", "http://127.0.0.1:9"
            ]);

        Assert.True(code == exitCode, $"exit code {code}, expected {exitCode}:\n{output}");
        Assert.Contains(message, output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task TheScriptDeclaresTheStatusesOfTheCode()
    {
        var output = await RunAsync("constants");

        var findings = string.Join(',', Enum.GetNames<AnalysisFindingStatus>());
        var releases = string.Join(',', Enum.GetNames<ReleaseStatus>());
        Assert.Contains($"STATUS-SET: {findings},{releases}\n", output, StringComparison.Ordinal);
        Assert.Contains($"RELEASE-STATUSES: {releases}\n", output, StringComparison.Ordinal);
        Assert.Contains($"TARGETS: {string.Join(',', ReleaseStatusRestore.Targets)}\n", output, StringComparison.Ordinal);
        Assert.Contains($"REASON-MAX: {ReleaseStatusRestore.MaxReasonLength}\n", output, StringComparison.Ordinal);
        var reason = typeof(CreateAnalysisFindingDecisionRequest).GetProperty(nameof(CreateAnalysisFindingDecisionRequest.Reason))!
            .GetCustomAttribute<StringLengthAttribute>()!;
        Assert.Contains($"ACCEPT-REASON: {reason.MinimumLength}-{reason.MaximumLength}\n", output, StringComparison.Ordinal);
        Assert.Contains($"CVE-WATCH-KEY: {AcceptedRiskDuration.CveWatchScannerKey}\n", output, StringComparison.Ordinal);
    }

    [Fact]
    public void MainScript_DocumentsAndDispatchesTheReleaseCommands()
    {
        var root = FindRepositoryRoot();
        var main = File.ReadAllText(Path.Combine(root, "scripts", "aetheus-prod.ps1"));

        Assert.Contains("releases -Project <id|name> [-Status <status>] [-Limit n]", main, StringComparison.Ordinal);
        Assert.Contains("release-status -Release <id> -Status <status> -Reason \"<text>\" [-WhatIf]", main, StringComparison.Ordinal);
        Assert.Contains("'releases', 'release-status', 'finding-accept',", main, StringComparison.Ordinal);
        Assert.Contains("finding-accept -Project <id|name> -Finding <id[,id...]> -Text \"<reason>\" [-WhatIf]", main, StringComparison.Ordinal);
        Assert.Contains("'finding-accept' { Invoke-FindingAccept }", main, StringComparison.Ordinal);
        Assert.Contains("'releases' { Show-ReleaseList }", main, StringComparison.Ordinal);
        Assert.Contains("'release-status' { Invoke-ReleaseStatusRestore }", main, StringComparison.Ordinal);
        Assert.Contains("aetheus-prod-releases.ps1", main, StringComparison.Ordinal);
    }

    private static async Task<string> RunAsync(string scenario)
    {
        var root = FindRepositoryRoot();
        var (code, output) = await StartAsync(
            [
                "-File", Path.Combine(root, "tests", "fixtures", "aetheus-prod-releases-harness.ps1"),
                "-Scenario", scenario,
                "-ReleasesScript", Path.Combine(root, "scripts", "aetheus-prod-releases.ps1"),
                "-OnboardingScript", Path.Combine(root, "scripts", "aetheus-prod-onboarding.ps1"),
                "-MainScript", Path.Combine(root, "scripts", "aetheus-prod.ps1")
            ]);
        Assert.True(code == 0, $"harness exit code {code}:\n{output}");
        return output;
    }

    private static async Task<(int ExitCode, string Output)> StartAsync(string[] arguments)
    {
        var startInfo = new ProcessStartInfo("pwsh")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        // Plain text errors: the colour codes of pwsh would cut the messages asserted here.
        startInfo.Environment["NO_COLOR"] = "1";
        foreach (var argument in (string[])["-NoLogo", "-NoProfile", "-NonInteractive", .. arguments])
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        var output = (await stdout + await stderr).Replace("\r", string.Empty, StringComparison.Ordinal);
        return (process.ExitCode, output);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "global.json")))
            directory = directory.Parent;
        Assert.True(directory is not null, "No global.json found above the test binaries.");
        return directory!.FullName;
    }
}
