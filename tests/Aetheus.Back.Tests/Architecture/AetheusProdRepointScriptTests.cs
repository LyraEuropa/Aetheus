// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;
using Aetheus.Tests.Shared;

namespace Aetheus.Back.Tests.Architecture;

/// <summary>
/// Runs the <c>repo-repoint</c> command of <c>scripts/aetheus-prod.ps1</c> (<c>scripts/aetheus-prod-repoint.ps1</c>) in
/// PowerShell through <c>tests/fixtures/aetheus-prod-repoint-harness.ps1</c>: the API and the remote read are doubles, so
/// this covers the plan, the refusals and the pipelines moved, not the server's switch
/// (<c>ExternalRepoRepointHttpIntegrationTests</c>). The switch that gets no answer is run through the script's real HTTP call
/// against a fake server of this machine; the remote read stays a double.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class AetheusProdRepointScriptTests
{
    [PlatformFact("windows")]
    public async Task WhatIf_PrintsThePlanAndSendsNothing()
    {
        var output = await RunAsync("whatif");

        Assert.Contains("OUT:   branch pipeline 1 'ci': develop -> main", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   keep   pipeline 2 'default' on the default branch, now main", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   keep   pipeline 3 'other' (reads repository 45)", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   keep   pipeline 4 'on-main' on main", output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
        Assert.Contains("WRITES: 0", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    public async Task Repoint_SwitchesTheAddressThenMovesOnlyThePipelinesWithoutABranch()
    {
        var output = await RunAsync("apply");

        Assert.Contains("WRITES: 2 PUT /api/external-repos/project/51/address, PUT /api/Pipelines/1\n", output, StringComparison.Ordinal);
        Assert.Contains("PIPELINE 1: main name: ci|source_branch: \"main\"|stages:|  - source_branch: develop|", output, StringComparison.Ordinal);
        Assert.Contains("PIPELINE 3: develop name: other|source_branch: develop|", output, StringComparison.Ordinal);
        Assert.Contains(
            "OUT: Way back: repo-repoint -Project 51 -Repository https://github.com/OmniEurope/OmniEurope.Widget.git -Branch develop -Only 1",
            output, StringComparison.Ordinal);
        // The switch may wait for the mirror's lock, then clone: more than the 100 seconds of the other calls.
        Assert.Contains("SWITCH TIMEOUT: 1500\n", output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    public async Task Repoint_RunAgainAfterTheSwitch_MovesThePipelinesAndGivesNoWrongWayBack()
    {
        var output = await RunAsync("already");

        Assert.Contains("OUT: The project already read this address", output, StringComparison.Ordinal);
        Assert.Contains("OUT: Way back: repo-repoint -Project 51 -Repository <former address> -Branch develop -Only 1", output, StringComparison.Ordinal);
        Assert.Contains("PIPELINE 1: main ", output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    public async Task Repoint_NoAnswerButTheSwitchIsStored_IsReadAgain_AndThePipelinesAreMoved()
    {
        await using var server = new SilentSwitchServer(stores: true, readFails: false);

        var output = await RunAsync("apply", "-ApiBase", server.Url);

        Assert.Contains("reads the new address, so the switch is stored", output, StringComparison.Ordinal);
        Assert.Contains("OUT: Way back: repo-repoint -Project 51 -Repository https://github.com/OmniEurope/OmniEurope.Widget.git -Branch develop -Only 1", output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
        Assert.Equal(["PUT /api/external-repos/project/51/address", "PUT /api/Pipelines/1"], server.Writes);
        Assert.Equal("main", server.PipelineBranch);
    }

    [PlatformTheory("windows")]
    [InlineData(false, "still reads https://github.com/OmniEurope/OmniEurope.Widget.git, so the switch is not stored")]
    [InlineData(true, "whether the switch is stored is unknown")]
    public async Task Repoint_NoAnswerAndNoProofOfTheSwitch_SaysWhatIsLeft_AndMovesNoPipeline(bool readFails, string truth)
    {
        await using var server = new SilentSwitchServer(stores: false, readFails);

        var output = await RunAsync("apply", "-ApiBase", server.Url);

        Assert.Contains("OUTCOME: AetheusApiException: PUT /api/external-repos/project/51/address got no answer", output, StringComparison.Ordinal);
        Assert.Contains(truth, output, StringComparison.Ordinal);
        Assert.Contains("Pipeline(s) 1 were not moved", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Way back", output, StringComparison.Ordinal);
        Assert.Equal(["PUT /api/external-repos/project/51/address"], server.Writes);
        Assert.Equal("develop", server.PipelineBranch);
    }

    [PlatformTheory("windows")]
    [InlineData("no-branch", "1 pipeline(s) above read a branch the new repository does not have")]
    [InlineData("unknown-branch", "has no branch 'release' (it has: main)")]
    [InlineData("none", "has no external repository")]
    public async Task Repoint_RefusesWithoutAnyWrite(string scenario, string reason)
    {
        var output = await RunAsync(scenario);

        Assert.Contains(reason, output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: ArgumentException", output, StringComparison.Ordinal);
        Assert.Contains("WRITES: 0", output, StringComparison.Ordinal);
    }

    /// <summary>A pipeline whose <c>source:</c> block names the mirror breaks with the slug, or with a branch the new
    /// repository lacks, whatever repository its definition is read from.</summary>
    [PlatformTheory("windows")]
    [InlineData("source-slug", "OUT:   source pipeline 3 'deploy': repository: omnieurope-widget -> lyraeuropa-widget, branch: main")]
    [InlineData("source-branch", "OUT:   source pipeline 3 'deploy': repository: omnieurope-widget, branch: develop -> not in the new repository")]
    public async Task Repoint_APipelineThatNamesTheMirrorBySlug_IsShownAndStopsTheSwitch(string scenario, string line)
    {
        var output = await RunAsync(scenario);

        Assert.Contains(line, output, StringComparison.Ordinal);
        Assert.DoesNotContain("keep   pipeline 3", output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: ArgumentException: 1 pipeline(s) above take their workspace from this mirror", output, StringComparison.Ordinal);
        Assert.Contains("WRITES: 0", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    public async Task Repoint_APipelineThatAlreadyNamesTheNewSlug_IsKept_AndTheServersWarningIsShown()
    {
        var output = await RunAsync("source-moved");

        Assert.Contains("OUT:   keep   pipeline 3 'deploy' takes its workspace from lyraeuropa-widget, branch: main", output, StringComparison.Ordinal);
        Assert.Contains("OUT: Warning: The former mirror (51/omnieurope-widget.git) could not be deleted.", output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    public async Task Repoint_AProjectFieldLostWithTheSwitchIsAFailure()
    {
        var output = await RunAsync("loses-field");

        Assert.Contains("OUT:   differs: artifactRetentionDays: 14 -> null", output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: AetheusApiException", output, StringComparison.Ordinal);
    }

    [Fact]
    public void MainScript_DocumentsAndDispatchesTheRepoint()
    {
        var main = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "scripts", "aetheus-prod.ps1"));

        Assert.Contains("repo-repoint -Project <id> -Repository <https url> [-Branch main] [-Only id,id] [-WhatIf]", main, StringComparison.Ordinal);
        Assert.Contains("'repo-repoint' { Invoke-RepositoryRepoint }", main, StringComparison.Ordinal);
    }

    private static async Task<string> RunAsync(string scenario, params string[] more)
    {
        var root = FindRepositoryRoot();
        var startInfo = new ProcessStartInfo("pwsh")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        string[] arguments =
        [
            "-NoLogo", "-NoProfile", "-NonInteractive", "-File",
            Path.Combine(root, "tests", "fixtures", "aetheus-prod-repoint-harness.ps1"),
            "-Scenario", scenario,
            "-ScriptsDirectory", Path.Combine(root, "scripts"),
            .. more
        ];
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        var output = (await stdout + await stderr).Replace("\r", string.Empty, StringComparison.Ordinal);
        Assert.True(process.ExitCode == 0, $"harness exit code {process.ExitCode}:\n{output}");
        return output;
    }

    /// <summary>Answers what the command reads and never answers the switch: it either stores it first or not at all.</summary>
    private sealed class SilentSwitchServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _stopping = new();
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentQueue<string> _writes = new();
        private readonly ConcurrentQueue<Task> _answers = new();
        private readonly Task _serving;
        private readonly bool _stores;
        private readonly bool _readFails;
        private volatile bool _switchReceived;
        private volatile bool _stored;
        private string _yaml = "name: ci\nsource_branch: develop\n";

        public SilentSwitchServer(bool stores, bool readFails)
        {
            (_stores, _readFails) = (stores, readFails);
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            Url = $"http://localhost:{((IPEndPoint)probe.LocalEndpoint).Port}";
            probe.Stop();
            _listener.Prefixes.Add($"{Url}/");
            _listener.Start();
            _serving = ServeAsync();
        }

        public string Url { get; }
        public string[] Writes => [.. _writes];
        public string PipelineBranch { get; private set; } = "develop";

        public async ValueTask DisposeAsync()
        {
            // An answer still running uses the listener's queue: it ends before the listener stops, or its Abort finds it closed.
            _release.SetResult();
            try
            {
                await Task.WhenAll(_answers);
            }
            finally
            {
                await _stopping.CancelAsync();
                _listener.Stop();
                await _serving;
                _listener.Close();
                _stopping.Dispose();
            }
        }

        private async Task ServeAsync()
        {
            try
            {
                while (!_stopping.IsCancellationRequested)
                    _answers.Enqueue(AnswerAsync(await _listener.GetContextAsync()));
            }
            catch (Exception exception) when (_stopping.IsCancellationRequested
                && exception is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                // The test stopped the listener: the pending GetContextAsync ends with this exception.
                TestContext.Current.SendDiagnosticMessage($"Fake server stopped: {exception.GetType().Name}");
            }
        }

        private async Task AnswerAsync(HttpListenerContext context)
        {
            var method = context.Request.HttpMethod;
            var path = context.Request.Url!.AbsolutePath;
            if (method != "GET") _writes.Enqueue($"{method} {path}");
            switch (method, path)
            {
                case ("PUT", "/api/external-repos/project/51/address"):
                    await LeaveSwitchUnansweredAsync(context.Response);
                    return;
                case ("PUT", "/api/Pipelines/1"):
                    await StorePipelineAsync(context.Request);
                    break;
            }

            await ReplyAsync(context.Response, Read(path));
        }

        private async Task LeaveSwitchUnansweredAsync(HttpListenerResponse response)
        {
            _switchReceived = true;
            _stored = _stores;
            await _release.Task;
            response.Abort();
        }

        private async Task StorePipelineAsync(HttpListenerRequest request)
        {
            using var body = await JsonDocument.ParseAsync(request.InputStream);
            PipelineBranch = body.RootElement.GetProperty("sourceBranch").GetString()!;
            _yaml = body.RootElement.GetProperty("yamlDefinition").GetString()!;
        }

        private object? Read(string path) => path switch
        {
            "/api/Projects/51" => Project(),
            "/api/external-repos/project/51" when !(_switchReceived && _readFails) => ExternalRepository(),
            "/api/git/repos" => new { items = new[] { new { id = 60, slug = "omnieurope-widget" } }, hasNext = false },
            "/api/Pipelines" => new { items = new[] { new { id = 1 } }, hasNext = false },
            "/api/Pipelines/1" => Pipeline(),
            _ => null
        };

        private object Project() => new
        {
            id = 51,
            name = "OE-Widget",
            description = "d",
            repositoryUrl = _stored ? "new" : "old",
            defaultBranch = _stored ? "main" : "develop",
            status = "Active",
            tags = Array.Empty<string>(),
            artifactRetentionDays = 14,
            artifactLatestRetentionDays = (int?)null,
            releaseNumberingPattern = (string?)null,
            updatedAt = "T0"
        };

        private object ExternalRepository() => new
        {
            ownerOrGroup = _stored ? "LyraEuropa" : "OmniEurope",
            repositoryName = _stored ? "LyraEuropa.Widget" : "OmniEurope.Widget",
            providerType = "GitHub",
            baseUrl = (string?)null,
            slug = _stored ? "lyraeuropa-widget" : "omnieurope-widget",
            defaultBranch = _stored ? "main" : "develop",
            isProjectSource = true,
            mirrorStatus = "Ready",
            cloneUrl = "url"
        };

        private object Pipeline() => new
        {
            id = 1,
            name = "ci",
            description = "d",
            yamlDefinition = _yaml,
            projectId = 51,
            projectName = "OE-Widget",
            sourceRepositoryId = (int?)null,
            sourceBranch = PipelineBranch,
            environmentId = (int?)null,
            projectServerId = (int?)null,
            aiRunnerProfileId = (int?)null,
            updatedAt = "T0"
        };

        private static async Task ReplyAsync(HttpListenerResponse response, object? answer)
        {
            // The only read with no answer here is the one a test makes fail.
            response.StatusCode = answer is null ? (int)HttpStatusCode.ServiceUnavailable : (int)HttpStatusCode.OK;
            response.ContentType = "application/json";
            await response.OutputStream.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(answer));
            response.Close();
        }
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
