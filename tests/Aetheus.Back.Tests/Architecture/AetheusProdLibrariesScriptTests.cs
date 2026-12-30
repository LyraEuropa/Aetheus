// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Runtime.Versioning;
using Aetheus.Tests.Shared;

namespace Aetheus.Back.Tests.Architecture;

/// <summary>
/// Runs the <c>library-get</c> and <c>library-set</c> commands of <c>scripts/aetheus-prod.ps1</c>
/// (<c>scripts/aetheus-prod-libraries.ps1</c>) in PowerShell through <c>tests/fixtures/aetheus-prod-libraries-harness.ps1</c>:
/// the production API is an in-memory double there (variable libraries, entries, vault names) that records every
/// call, so nothing reaches a server and no PAT is involved. The real <c>Get-AllPage</c> is used; the double
/// answers the routes of <c>VariableLibrariesController</c>. Covers create, update, unchanged, an empty value,
/// <c>-WhatIf</c>, the re-read check, the refusal of a vault-only name, of a secret-looking key and of an
/// ambiguous name, and a get that never prints a secret-looking value.
/// </summary>
public sealed class AetheusProdLibrariesScriptTests
{
    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Set_UpdatesAnExistingEntryWithPut_AndRereadsIt()
    {
        var output = await RunAsync("library-set|Library=harness.qa|Key=QA_URL|Value=https://new.example.invalid");

        Assert.Contains("OUT: Plan: update library 7 'harness.qa' key QA_URL = https://new.example.invalid", output, StringComparison.Ordinal);
        Assert.Contains("OUT: Done: updated entry 70 of library 7 'harness.qa' key QA_URL, re-read matches.", output, StringComparison.Ordinal);
        Assert.Contains("WRITES: 1 PUT /api/variable-libraries/7/entries/70 body={\"key\":\"QA_URL\",\"value\":\"https://new.example.invalid\"}", output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Set_CreatesAMissingEntryWithPost()
    {
        var output = await RunAsync("library-set|Library=7|Key=QA_PORT|Value=8443");

        Assert.Contains("OUT: Done: created entry", output, StringComparison.Ordinal);
        Assert.Contains("WRITES: 1 POST /api/variable-libraries/7/entries body=", output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Set_AnEmptyValueIsAValue_AndAnUnchangedValueSendsNothing()
    {
        var empty = await RunAsync("library-set|Library=harness.qa|Key=QA_URL|Value=");
        Assert.Contains("OUT: Done: updated entry 70", empty, StringComparison.Ordinal);
        Assert.Contains("\"value\":\"\"", empty, StringComparison.Ordinal);

        var unchanged = await RunAsync("library-set|Library=harness.qa|Key=HOST_PREFIX|Value=");
        Assert.Contains("OUT: Unchanged: library 7 'harness.qa' key HOST_PREFIX already holds that value.", unchanged, StringComparison.Ordinal);
        Assert.Contains("WRITES: 0", unchanged, StringComparison.Ordinal);

        var missing = await RunAsync("library-set|Library=harness.qa|Key=QA_PORT");
        Assert.Contains("OUTCOME: ArgumentException: library-set needs -Value <value> (an empty string is a value).", missing, StringComparison.Ordinal);
        Assert.Contains("APICALLS: \n", missing + "\n", StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Set_WhatIfPrintsThePlanAndSendsNothing()
    {
        var output = await RunAsync("library-set|Library=harness.qa|Key=QA_URL|Value=https://new.example.invalid|WhatIf=1");

        Assert.Contains("OUT: Plan: update library 7 'harness.qa' key QA_URL", output, StringComparison.Ordinal);
        Assert.Contains("OUT: WhatIf: nothing sent.", output, StringComparison.Ordinal);
        Assert.Contains("WRITES: 0", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Set_RefusesASecretLookingKey_BeforeAnyApiCall()
    {
        foreach (var key in new[] { "ADMIN_PASSWORD", "api_token", "Client-Secret", "STRIPE_API_KEY", "DB_PWD" })
        {
            var output = await RunAsync($"library-set|Library=harness.qa|Key={key}|Value=x");

            Assert.Contains($"OUTCOME: ArgumentException: library-set refuses key '{key}'", output, StringComparison.Ordinal);
            Assert.Contains("WRITES: 0", output, StringComparison.Ordinal);
            Assert.Contains("APICALLS: \n", output + "\n", StringComparison.Ordinal);
        }

        var path = await RunAsync("library-set|Library=harness.qa|Key=BACKUP_PATH|Value=/srv");
        Assert.Contains("OUTCOME: completed", path, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Set_RefusesANameThatIsOnlyAVault_AnUnknownName_AndAnAmbiguousOne()
    {
        var vault = await RunAsync("library-set|Library=vault.only|Key=QA_URL|Value=x");
        Assert.Contains("OUTCOME: ArgumentException: 'vault.only' is a vault, not a variable library", vault, StringComparison.Ordinal);
        Assert.Contains("WRITES: 0", vault, StringComparison.Ordinal);

        var unknown = await RunAsync("library-set|Library=nope|Key=QA_URL|Value=x");
        Assert.Contains("OUTCOME: ArgumentException: No readable variable library is named 'nope'.", unknown, StringComparison.Ordinal);

        var ambiguous = await RunAsync("library-set|Library=shared.name|Key=QA_URL|Value=x");
        Assert.Contains("OUTCOME: ArgumentException: Several variable libraries are named 'shared.name': 8 (project Harness), 9 (project Other).", ambiguous, StringComparison.Ordinal);
        Assert.Contains("WRITES: 0", ambiguous, StringComparison.Ordinal);

        var narrowed = await RunAsync("library-set|Library=shared.name|Project=Other|Key=QA_URL|Value=x");
        Assert.Contains("OUT: Done: created entry", narrowed, StringComparison.Ordinal);
        Assert.Contains("WRITES: 1 POST /api/variable-libraries/9/entries", narrowed, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Set_FailsHonestlyWhenTheReReadDoesNotHoldTheValue()
    {
        var output = await RunAsync("library-set|Library=harness.qa|Key=QA_URL|Value=https://new.example.invalid|dropwrites");

        Assert.Contains("OUTCOME: AetheusApiException: library-set: library 7 'harness.qa' key QA_URL was sent but the re-read does not hold the value.", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Done:", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Get_ListsTheEntries_MasksASecretLookingKey_AndWritesNothing()
    {
        var output = await RunAsync("library-get|Library=harness.qa");

        Assert.Contains("OUT: Library 7 'harness.qa' (project Harness): 3 entries", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   QA_URL = https://old.example.invalid", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   ADMIN_PASSWORD = ******** (masked", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   HOST_PREFIX = ", output, StringComparison.Ordinal);
        Assert.DoesNotContain("DECOY-SECRET-VALUE", output, StringComparison.Ordinal);
        Assert.Contains("WRITES: 0", output, StringComparison.Ordinal);

        var one = await RunAsync("library-get|Library=7|Key=qa_url");
        Assert.Contains("OUT: Library 7 'harness.qa' (project Harness): 1 entry", one, StringComparison.Ordinal);

        var none = await RunAsync("library-get|Library=7|Key=ABSENT");
        Assert.Contains("OUTCOME: ArgumentException: Library 7 'harness.qa' has no entry 'ABSENT'.", none, StringComparison.Ordinal);
    }

    [Fact]
    public void MainScript_DocumentsAndDispatchesTheLibraryCommands()
    {
        var root = FindRepositoryRoot();
        var main = File.ReadAllText(Path.Combine(root, "scripts", "aetheus-prod.ps1"));

        Assert.Contains("library-get -Library <id|name> [-Project <id|name>] [-Key k]", main, StringComparison.Ordinal);
        Assert.Contains("library-set -Library <id|name> [-Project <id|name>] -Key k -Value v [-WhatIf]", main, StringComparison.Ordinal);
        Assert.Contains("'library-get', 'library-set'", main, StringComparison.Ordinal);
        Assert.Contains("'library-get' { Show-LibraryEntry }", main, StringComparison.Ordinal);
        Assert.Contains("'library-set' { Set-LibraryEntry }", main, StringComparison.Ordinal);
        Assert.Contains("$ValueGiven = $PSBoundParameters.ContainsKey('Value')", main, StringComparison.Ordinal);
        Assert.Contains("aetheus-prod-libraries.ps1", main, StringComparison.Ordinal);
    }

    private static async Task<string> RunAsync(string scenario)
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
                     Path.Combine(root, "tests", "fixtures", "aetheus-prod-libraries-harness.ps1"),
                     "-Scenario", scenario,
                     "-LibrariesScript", Path.Combine(root, "scripts", "aetheus-prod-libraries.ps1"),
                     "-OnboardingScript", Path.Combine(root, "scripts", "aetheus-prod-onboarding.ps1")
                 })
            startInfo.ArgumentList.Add(argument);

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
}
