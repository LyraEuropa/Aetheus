// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Runtime.Versioning;
using Aetheus.Tests.Shared;

namespace Aetheus.Back.Tests.Architecture;

/// <summary>
/// Runs the route functions of <c>scripts/aetheus-prod.ps1</c> (<c>scripts/aetheus-prod-routes.ps1</c>) in PowerShell
/// through <c>tests/fixtures/aetheus-prod-routes-harness.ps1</c>: the production API is an in-memory double there
/// (virtual hosts, certificates, agent tasks, every host an <c>*.example.invalid</c> name) that applies the actions it
/// receives and records every call, so nothing reaches a server and no PAT is involved. Covers the host parsing and the
/// control-plane guard, the refusals decided on the plan (no matching virtual host, a shared site file, a shared
/// certificate, a file the agent cannot delete, an offline server) before any POST, -WhatIf sending nothing, the order
/// of the real sequence (sites before certificates), the follow of each agent task (a failed, a hanging and an older
/// task of the same name) and the final state check.
/// </summary>
public sealed class AetheusProdRoutesScriptTests
{
    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Hosts_AreSplitLowercasedAndDeduplicated()
    {
        var output = await RunAsync("hosts:App.Example.Invalid, api.example.invalid;app.example.invalid");

        Assert.Contains("HOSTS: app.example.invalid,api.example.invalid", output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
    }

    [PlatformTheory("windows")]
    [InlineData("aetheus.sonytumen.com")]
    [InlineData("api.aetheus.sonytumen.com")]
    [InlineData("app.aetheus.example.invalid")]
    [InlineData("aetheus.example.invalid")]
    [InlineData("zz-ok.example.invalid,API.Aetheus.Example.Invalid")]
    [SupportedOSPlatform("windows")]
    public async Task Hosts_RefuseTheControlPlane_EvenBesideAnAllowedHost(string hosts)
    {
        var output = await RunAsync($"hosts:{hosts}");

        Assert.Contains("OUTCOME: ArgumentException: Refusing '", output, StringComparison.Ordinal);
        Assert.Contains("it belongs to the Aetheus control plane", output, StringComparison.Ordinal);
        Assert.Contains("POSTS: 0", output, StringComparison.Ordinal);
    }

    [PlatformTheory("windows")]
    [InlineData("*.example.invalid")]
    [InlineData("localhost")]
    [InlineData("10.0.0.1")]
    [SupportedOSPlatform("windows")]
    public async Task Hosts_RefuseAWildcardABareLabelAndAnAddress(string host)
    {
        var output = await RunAsync($"hosts:{host}");

        Assert.Contains($"OUTCOME: ArgumentException: '{host}' is not a plain host name", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Retire_RefusesWhenNoVirtualHostMatches_BeforeAnyPost()
    {
        var output = await RunAsync("retire:vps-alpha:zz-nope.example.invalid:whatif");

        Assert.Contains("OUTCOME: ArgumentException: No virtual host of this server has the ServerName zz-nope.example.invalid; nothing to retire.", output, StringComparison.Ordinal);
        Assert.Contains("POSTS: 0", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Retire_RefusesAControlPlaneHostBeforeLookingAtTheServer()
    {
        var output = await RunAsync("retire:vps-alpha:aetheus.example.invalid:deletesite,deletecert");

        Assert.Contains("OUTCOME: ArgumentException: Refusing 'aetheus.example.invalid'", output, StringComparison.Ordinal);
        Assert.Contains("POSTS: 0", output, StringComparison.Ordinal);
        Assert.Contains("aetheus.example.invalid:443=on", output, StringComparison.Ordinal);
    }

    [PlatformTheory("windows")]
    [InlineData("shared-a.example.invalid", "whatif", "Refusing site file 'shared.conf': it also serves shared-b.example.invalid")]
    [InlineData("www.example.invalid", "whatif", "Refusing site file 'www.conf': it also serves the control plane (aetheus.example.invalid)")]
    [InlineData("cert.example.invalid", "whatif,deletecert", "Refusing certificate 'cert.example.invalid': it also covers the control plane (aetheus.example.invalid)")]
    [InlineData("solo.example.invalid", "whatif,deletecert", "Refusing certificate 'solo.example.invalid': it also covers other.example.invalid")]
    [InlineData("owned.example.invalid", "whatif,deletesite", "Refusing -DeleteSite: the file 'owned-ssl.conf' is owned by 'root'")]
    [SupportedOSPlatform("windows")]
    public async Task Retire_RefusesASharedFileASharedCertificateOrAFileTheAgentCannotDelete_BeforeAnyPost(string hosts, string flags, string expected)
    {
        var output = await RunAsync($"retire:vps-alpha:{hosts}:{flags}");

        Assert.Contains($"OUTCOME: ArgumentException: {expected}", output, StringComparison.Ordinal);
        Assert.Contains("POSTS: 0", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Retire_WhatIfPrintsThePlanAndSendsNothing()
    {
        var output = await RunAsync("retire:vps-alpha:app.example.invalid,api.example.invalid:whatif,deletesite,deletecert");

        Assert.Contains("OUT: Route retirement plan on server 5 (vps-alpha) for: app.example.invalid, api.example.invalid", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   site file app-ssl.conf: DisableSite then DeleteSite  serves app.example.invalid:443", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   certificate app.example.invalid: certbot Delete  covers app.example.invalid, api.example.invalid", output, StringComparison.Ordinal);
        Assert.Contains("OUT: WhatIf: server 5 (vps-alpha) is Online; nothing sent.", output, StringComparison.Ordinal);
        Assert.Contains("POSTS: 0", output, StringComparison.Ordinal);
        Assert.Contains("app.example.invalid:80=on app.example.invalid:443=on api.example.invalid:443=on", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Retire_DisablesEveryMatchingFileOnly_WithoutTheOptionalSteps()
    {
        var output = await RunAsync("retire:vps-alpha:app.example.invalid");

        var posts = PostsOf(output);
        Assert.Equal(2, posts.Count);
        Assert.All(posts, post => Assert.Equal("POST /api/servers/5/apache/action", post));
        Assert.Contains("OUT:   DisableSite app-ssl.conf -> task 101 Success", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   DisableSite app.conf -> task 102 Success", output, StringComparison.Ordinal);
        Assert.DoesNotContain("DeleteSite", output, StringComparison.Ordinal);
        // The :80 and the -ssl files are disabled, the file stays, the certificate stays.
        Assert.Contains("app.example.invalid:80=off app.example.invalid:443=off", output, StringComparison.Ordinal);
        Assert.Contains("CERTS: app.example.invalid ", output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Retire_DeletesTheCertificatesOnlyAfterEverySiteWasDisabledAndDeleted()
    {
        var output = await RunAsync("retire:vps-alpha:app.example.invalid,api.example.invalid:deletesite,deletecert");

        var posts = PostsOf(output);
        Assert.Equal(7, posts.Count);
        Assert.All(posts.Take(6), post => Assert.Equal("POST /api/servers/5/apache/action", post));
        Assert.Equal("POST /api/servers/5/certbot/action", posts[6]);
        var lines = output.Split('\n');
        var lastSite = Array.FindLastIndex(lines, line => line.Contains("DeleteSite", StringComparison.Ordinal) && line.Contains("-> task", StringComparison.Ordinal));
        var firstDelete = Array.FindIndex(lines, line => line.Contains("DeleteSite", StringComparison.Ordinal) && line.Contains("-> task", StringComparison.Ordinal));
        var lastDisable = Array.FindLastIndex(lines, line => line.Contains("DisableSite", StringComparison.Ordinal) && line.Contains("-> task", StringComparison.Ordinal));
        var certificate = Array.FindIndex(lines, line => line.Contains("certbot Delete app.example.invalid -> task", StringComparison.Ordinal));
        Assert.True(lastDisable < firstDelete && lastSite < certificate, "disable, then delete the sites, then delete the certificate");
        Assert.Contains("OUT:   virtual hosts of these hosts: none", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   certificates of these hosts: none", output, StringComparison.Ordinal);
        Assert.Contains("OUT: Route retired as planned.", output, StringComparison.Ordinal);
        // The neighbours are untouched.
        Assert.Contains("shared-a.example.invalid:443=on", output, StringComparison.Ordinal);
        Assert.Contains("aetheus.example.invalid:443=on", output, StringComparison.Ordinal);
        Assert.Contains("CERTS: shared-a.example.invalid cert.example.invalid solo.example.invalid old.example.invalid aetheus.example.invalid", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Retire_DeletesAnAlreadyDisabledFileWithoutDisablingItAgain()
    {
        var output = await RunAsync("retire:vps-alpha:old.example.invalid:deletesite,deletecert");

        Assert.Contains("OUT:   site file old.conf: (already disabled) then DeleteSite", output, StringComparison.Ordinal);
        Assert.Equal(["POST /api/servers/5/apache/action", "POST /api/servers/5/certbot/action"], PostsOf(output));
        Assert.DoesNotContain("DisableSite old.conf", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Retire_StopsAtAFailedTask_AndIgnoresAnOlderTaskOfTheSameName()
    {
        // The double holds an older, successful "DisableSite - app-ssl.conf" task (id 100): taking it for the new one
        // would hide this failure.
        var output = await RunAsync("retire:vps-alpha:app.example.invalid:failtask,deletesite");

        Assert.Contains("OUTCOME: AetheusApiException: DisableSite app-ssl.conf failed: task 101 ended Failed: simulated: configtest refused.", output, StringComparison.Ordinal);
        Assert.Single(PostsOf(output));
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Retire_FailsWhenATaskNeverEnds()
    {
        var output = await RunAsync("retire:vps-alpha:app.example.invalid:hang");

        Assert.Contains("OUTCOME: AetheusApiException: DisableSite app-ssl.conf did not end within 1 s: task 101 is still Running.", output, StringComparison.Ordinal);
        Assert.Single(PostsOf(output));
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Retire_ReportsAnInventoryThatStillShowsTheRouteAfterSuccessfulTasks()
    {
        var output = await RunAsync("retire:vps-alpha:app.example.invalid:stale");

        Assert.Contains("OUTCOME: AetheusApiException: route-retire: every task succeeded but the inventory still shows: site file app-ssl.conf is still enabled; site file app.conf is still enabled.", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   virtual host app.example.invalid:80 enabled", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Retire_RefusesAnOfflineServerWhenExecuting_ButPlansItWithWhatIf()
    {
        var executed = await RunAsync("retire:sleepy:app.example.invalid");
        var planned = await RunAsync("retire:sleepy:app.example.invalid:whatif");

        Assert.Contains("OUTCOME: AetheusApiException: server 6 (sleepy) is Offline: its agent would never run the tasks; nothing sent.", executed, StringComparison.Ordinal);
        Assert.Contains("POSTS: 0", executed, StringComparison.Ordinal);
        Assert.Contains("OUT: WhatIf: server 6 (sleepy) is Offline; nothing sent.", planned, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: completed", planned, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task RouteList_PrintsVirtualHostsAndCertificates_AndAppliesTheHostFilter()
    {
        var all = await RunAsync("list:vps-alpha");
        var filtered = await RunAsync("list:vps-alpha:app.example.invalid");

        Assert.Contains("OUT:   old.example.invalid                         80 disabled  /etc/apache2/sites-available/old.conf", all, StringComparison.Ordinal);
        Assert.Contains("(owned by root)", all, StringComparison.Ordinal);
        Assert.Contains("OUT: 2 virtual host(s), 1 certificate(s)", filtered, StringComparison.Ordinal);
        Assert.DoesNotContain("shared-a.example.invalid", filtered.Split("VHOSTS:", StringSplitOptions.None)[0], StringComparison.Ordinal);
        Assert.Contains("POSTS: 0", filtered, StringComparison.Ordinal);
    }

    [PlatformFact("windows", Skip = "Intermittent (failed once in the 2026-12-19 pre-push suite, passed its rerun): see docs/tests/disabled-tests.md")]
    [SupportedOSPlatform("windows")]
    public async Task ProjectDiscovery_QueuesTheReadOnlyDiscoveryAndPrintsWhatWasFound()
    {
        var output = await RunAsync("discovery:zz-sample");

        Assert.Equal(["POST /api/projects/42/deletion/discovery"], PostsOf(output));
        Assert.Contains("OUT:   Container zz-web-1  scope docker [prod]  Found", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   Volume zz-data  scope docker  Found", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   Network zz-net  scope docker  Found", output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task ProjectDiscovery_RefusesAnUnknownProjectBeforeAnyPost()
    {
        var output = await RunAsync("discovery:nope");

        Assert.Contains("OUTCOME: ArgumentException: No readable project is named 'nope'.", output, StringComparison.Ordinal);
        Assert.Contains("POSTS: 0", output, StringComparison.Ordinal);
    }

    [Fact]
    public void RouteScript_NeverCallsTheProjectCleanup_AndTheMainScriptDocumentsTheCommands()
    {
        var root = FindRepositoryRoot();
        var routes = File.ReadAllText(Path.Combine(root, "scripts", "aetheus-prod-routes.ps1"));
        var main = File.ReadAllText(Path.Combine(root, "scripts", "aetheus-prod.ps1"));

        // The discovery is read-only; the removal endpoint is never part of this script.
        Assert.DoesNotContain("/deletion/cleanup", routes, StringComparison.Ordinal);
        Assert.DoesNotContain("-Method DELETE", routes, StringComparison.Ordinal);
        Assert.Contains("'route-list', 'route-retire', 'project-discovery'", main, StringComparison.Ordinal);
        Assert.Contains("route-retire -Server <id|name> -RouteHost h1,h2 [-DeleteSite] [-DeleteCertificate] [-WhatIf]", main, StringComparison.Ordinal);
        Assert.Contains("aetheus-prod-routes.ps1", main, StringComparison.Ordinal);
    }

    private static List<string> PostsOf(string output)
    {
        var line = output.Split('\n').Single(item => item.StartsWith("POSTS: ", StringComparison.Ordinal));
        var list = line[(line.IndexOf(' ', "POSTS: ".Length, StringComparison.Ordinal) + 1)..];
        return list.Length == 0 ? [] : [.. list.Split(", ", StringSplitOptions.RemoveEmptyEntries)];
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
                     Path.Combine(root, "tests", "fixtures", "aetheus-prod-routes-harness.ps1"),
                     "-Scenario", scenario,
                     "-ServersScript", Path.Combine(root, "scripts", "aetheus-prod-servers.ps1"),
                     "-RoutesScript", Path.Combine(root, "scripts", "aetheus-prod-routes.ps1")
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
