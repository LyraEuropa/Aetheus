// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Aetheus.Agent.Core.Services;
using Aetheus.Back.Tests.Architecture;
using Aetheus.Tests.Shared;

namespace Aetheus.Back.Tests.AgentInstaller;

/// <summary>INST-27: install-agent-windows.ps1 asks the server about its token before it touches the agent already there.
/// The real script against a real HTTP listener, through its test hook, which stops before the elevation. It lives here
/// because the agent suite opens no listener (NetworkListenerAuditTests) and the launcher runs that suite on Linux only.</summary>
public sealed class WindowsInstallerTokenCheckTests
{
    private const string Token = "zz-s3cret+/tok==";

    [PlatformTheory("windows")]
    [InlineData(204, null, "TOKEN_ACCEPTED", null)]
    [InlineData(404, null, "TOKEN_OLDER_SERVER", null)]
    [InlineData(400, "RegistrationTokenUsed", "TOKEN_RegistrationTokenUsed", "already used")]
    [InlineData(400, "RegistrationTokenExpired", "TOKEN_RegistrationTokenExpired", "has expired")]
    [InlineData(400, "RegistrationTokenUnknown", "TOKEN_RegistrationTokenUnknown", "does not know")]
    [InlineData(400, "ServerActiveInAnotherOrganization", "TOKEN_ServerActiveInAnotherOrganization", "active server of another organization")]
    [InlineData(429, null, "TOKEN_HTTP_429", "wait one minute")]
    [InlineData(503, null, "TOKEN_HTTP_503", "did not confirm")]
    public async Task TheVerdictOfTheServer_IsSaidWithItsReason_AndTheTokenStaysInTheRequestBody(
        int status, string? code, string verdict, string? reason)
    {
        using var listener = new HttpListener();
        var url = Listen(listener);
        var received = AnswerOnceAsync(listener, status, code);

        var output = await RunCheckAsync(url);

        var lines = output.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(verdict, lines[0]);
        if (reason is null) Assert.Single(lines);
        else Assert.Contains(reason, lines[1], StringComparison.Ordinal);
        Assert.DoesNotContain("s3cret", output, StringComparison.Ordinal);
        var (path, body) = await received;
        Assert.Equal("/api/auth/registration-token-check", path);
        using var sent = JsonDocument.Parse(body);
        Assert.Equal(Token, sent.RootElement.GetProperty("registrationToken").GetString());
        Assert.Equal("zz-pc", sent.RootElement.GetProperty("hostname").GetString());
        Assert.Equal(MachineIdentity.ReadHash(), sent.RootElement.GetProperty("machineIdHash").GetString());
    }

    [Fact]
    public void TheToken_IsCheckedBeforeTheServiceIsStoppedOrAnythingRemoved()
    {
        var script = File.ReadAllText(Script);
        var check = script.IndexOf("$tokenVerdict = Get-RegistrationTokenVerdict", StringComparison.Ordinal);

        Assert.True(check > 0);
        foreach (var step in new[] { "Stop-Service -Name $ServiceName -Force", "sc.exe delete", "Remove-Item -LiteralPath $stalePath", "Copy-Item" })
            Assert.True(script.IndexOf(step, StringComparison.Ordinal) > check, step);
    }

    private static string Script => Path.Combine(RepositoryScan.Root, "deploy", "agent-installer", "install-agent-windows.ps1");

    private static string Listen(HttpListener listener)
    {
        using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}";
        probe.Stop();
        listener.Prefixes.Add(url + "/");
        listener.Start();
        return url;
    }

    private static async Task<(string Path, string Body)> AnswerOnceAsync(HttpListener listener, int status, string? code)
    {
        var context = await listener.GetContextAsync();
        using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
        var body = await reader.ReadToEndAsync();
        context.Response.StatusCode = status;
        if (code is not null)
        {
            context.Response.ContentType = "application/json";
            await context.Response.OutputStream.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(new { message = "x", code }));
        }
        context.Response.Close();
        return (context.Request.Url!.AbsolutePath, body);
    }

    private static async Task<string> RunCheckAsync(string url)
    {
        var file = Path.Combine(Path.GetTempPath(), $"zz-aetheus-token-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(file, Token, TestContext.Current.CancellationToken);
        try
        {
            var startInfo = new ProcessStartInfo("powershell.exe")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", Script,
                         "-CheckTokenOnly", "-ServerUrl", url, "-TokenFile", file, "-Name", "zz-pc" })
                startInfo.ArgumentList.Add(argument);
            using var process = Process.Start(startInfo)!;
            process.StandardInput.Close();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(1));
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                throw;
            }
            Assert.Equal(0, process.ExitCode);
            return await output + await error;
        }
        finally
        {
            File.Delete(file);
        }
    }
}
