// SPDX-License-Identifier: EUPL-1.2
using System.Text.RegularExpressions;
using Aetheus.Tests.Shared;

namespace Aetheus.Agent.Core.Tests;

public sealed class AgentServiceRecoveryPolicyAuditTests
{
    [Fact]
    public void LinuxInstaller_RestartsAgentAfterWatchdogExit()
    {
        var script = ReadScript("install-agent-linux.sh");

        // The unit is the agent/aetheus-agent.service template the installer renders.
        Assert.Contains(
            "render_host_config agent/aetheus-agent.service \"$SYSTEMD_UNIT_PATH\"",
            script,
            StringComparison.Ordinal);
        Assert.Contains(
            "ExecStart=#{EXEC_START}#\nRestart=always\nRestartSec=10",
            LinuxHostConfigTemplates.Read("agent/aetheus-agent.service"),
            StringComparison.Ordinal);
    }

    [Fact]
    public void WindowsInstaller_RestartsAgentAfterWatchdogExit()
    {
        var script = ReadScript("install-agent-windows.ps1");

        Assert.Contains(
            "sc.exe failure $ServiceName reset= 60 actions= restart/10000/restart/10000/restart/10000",
            script,
            StringComparison.Ordinal);
        // The watchdog (and a self-update whose helper may not stop the service) exits with code 1: without this flag the
        // SCM keeps the restart actions for crashes and leaves the agent stopped (ADR-064, parity with Restart=always).
        Assert.Contains("& sc.exe failureflag $ServiceName 1", script, StringComparison.Ordinal);
    }

    // 2026-12-15: the self-update helper runs as the agent's own account and must stop and start the service itself,
    // so the service manager's recovery restart never starts it on half-copied binaries. The grant is query config,
    // query status, start and stop only, never change-config (an account able to rewrite its own binary path could
    // raise itself). The helper stops through sc.exe (SERVICE_STOP only), see WindowsAgentUpdaterScript.
    [Fact]
    public void WindowsInstaller_GrantsTheAgentAccountStartAndStopOnItsOwnServiceOnly()
    {
        var script = ReadScript("install-agent-windows.ps1");

        Assert.Contains("$ace = \"(A;;CCLCRPWP;;;$Sid)\"", script, StringComparison.Ordinal);
        Assert.Contains(
            "& sc.exe sdset $ServiceName (Get-ServiceControlSddl -Sddl $currentSddl.Trim() -Sid $serviceSid)",
            script,
            StringComparison.Ordinal);
        Assert.True(
            script.IndexOf("& sc.exe config $ServiceName obj= $serviceIdentity", StringComparison.Ordinal)
            < script.IndexOf("& sc.exe sdset $ServiceName", StringComparison.Ordinal));
    }

    [PlatformFact("windows")]
    public void WindowsInstaller_ServiceControlEntry_IsAppendedToTheDaclOnceAndBeforeTheSacl()
    {
        var script = ReadScript("install-agent-windows.ps1");
        var start = script.IndexOf("function Get-ServiceControlSddl", StringComparison.Ordinal);
        var end = script.IndexOf("\n}", start, StringComparison.Ordinal) + 2;
        const string Sid = "S-1-5-80-1-2-3-4-5";
        const string Dacl = "D:(D;;WD;;;WD)(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCLCSWLOCRRC;;;SU)";
        var probe = script[start..end]
            + "\nGet-ServiceControlSddl -Sddl '" + Dacl + "S:(AU;FA;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;WD)' -Sid '" + Sid + "'"
            + "\nGet-ServiceControlSddl -Sddl '" + Dacl + "' -Sid '" + Sid + "'"
            + "\nGet-ServiceControlSddl -Sddl '" + Dacl + "(A;;CCLCRPWP;;;" + Sid + ")' -Sid '" + Sid + "'";
        var probePath = Path.Combine(Path.GetTempPath(), $"aetheus-sddl-{Guid.NewGuid():N}.ps1");
        File.WriteAllText(probePath, probe);
        var startInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", probePath })
            startInfo.ArgumentList.Add(argument);
        string output, error;
        int exitCode;
        try
        {
            using var process = System.Diagnostics.Process.Start(startInfo)!;
            output = process.StandardOutput.ReadToEnd();
            error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            exitCode = process.ExitCode;
        }
        finally
        {
            File.Delete(probePath);
        }

        Assert.True(exitCode == 0, error);
        Assert.Equal(
            [Dacl + "(A;;CCLCRPWP;;;" + Sid + ")S:(AU;FA;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;WD)",
             Dacl + "(A;;CCLCRPWP;;;" + Sid + ")",
             Dacl + "(A;;CCLCRPWP;;;" + Sid + ")"],
            output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    // The SDDL letters of a service entry are the generic directory-object letters, which are easy to misread: the
    // descriptor is parsed by Windows itself (ConvertStringSecurityDescriptorToSecurityDescriptor) and the granted mask
    // is compared with the winsvc.h service rights. SERVICE_ENUMERATE_DEPENDENTS is 0x8 ("SW"), SERVICE_PAUSE_CONTINUE
    // 0x40 ("DT"): neither is needed, since the helper never enumerates dependents (no Stop-Service) nor pauses.
    [PlatformFact("windows")]
    public void WindowsInstaller_ServiceControlEntry_GrantsExactlyQueryConfigQueryStatusStartAndStop()
    {
        const int ServiceQueryConfig = 0x1, ServiceChangeConfig = 0x2, ServiceQueryStatus = 0x4,
            ServiceEnumerateDependents = 0x8, ServiceStart = 0x10, ServiceStop = 0x20, ServicePauseContinue = 0x40,
            Delete = 0x10000, WriteDac = 0x40000, WriteOwner = 0x80000;
        var script = ReadScript("install-agent-windows.ps1");
        var ace = Regex.Match(script, @"\$ace = ""\(A;;(?<rights>[A-Z]+);;;\$Sid\)""").Groups["rights"].Value;
        const string Sid = "S-1-5-80-1-2-3-4-5";
        Assert.False(string.IsNullOrEmpty(ace), "the installer's service-control entry was not found");
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows parses the SDDL");

        var descriptor = new System.Security.AccessControl.RawSecurityDescriptor($"D:(A;;{ace};;;{Sid})");
        var entry = Assert.IsType<System.Security.AccessControl.CommonAce>(Assert.Single(descriptor.DiscretionaryAcl!));

        Assert.Equal(System.Security.AccessControl.AceQualifier.AccessAllowed, entry.AceQualifier);
        Assert.Equal(Sid, entry.SecurityIdentifier.Value);
        Assert.Equal(ServiceQueryConfig | ServiceQueryStatus | ServiceStart | ServiceStop, entry.AccessMask);
        foreach (var refused in new[] { ServiceChangeConfig, ServiceEnumerateDependents, ServicePauseContinue, Delete, WriteDac, WriteOwner })
            Assert.Equal(0, entry.AccessMask & refused);
    }

    // ADR-064: the Windows installer proves enrollment from the agent's Event Log lines. The source it reads must be
    // the one the agent writes, and the lines it waits for must be ones the agent logs, or every install fails closed.
    [Fact]
    public void WindowsInstaller_ReadsTheEventLogSourceAndLinesTheAgentWrites()
    {
        var script = ReadScript("install-agent-windows.ps1");
        var program = File.ReadAllText(Path.Combine(FindRepoRoot(), "src", "Aetheus.Agent.Windows", "Program.cs"));
        var core = string.Join('\n', Directory.EnumerateFiles(
                Path.Combine(FindRepoRoot(), "src", "Aetheus.Agent.Core"), "*.cs", SearchOption.AllDirectories)
            .Select(File.ReadAllText));

        Assert.Contains("$EventLogSource = \"Aetheus Agent\"", script, StringComparison.Ordinal);
        Assert.Contains("settings.SourceName = \"Aetheus Agent\"", program, StringComparison.Ordinal);
        Assert.Contains("[System.Diagnostics.EventLog]::CreateEventSource($EventLogSource, \"Application\")", script, StringComparison.Ordinal);
        Assert.Contains("EventLog = [ordered]@{ LogLevel = [ordered]@{\n        Default = \"Information\"", script.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Contains("\"Enrolled successfully. Server ID: {ServerId}\"", core, StringComparison.Ordinal);
        Assert.Contains("\"Initial heartbeat sent; agent contract is ready\"", core, StringComparison.Ordinal);
        Assert.Contains("'Initial heartbeat sent; agent contract is ready'", script, StringComparison.Ordinal);
    }

    // The backend places Windows run workspaces under C:\w; the restricted service account cannot create a folder at the
    // root of the system drive, so the installer must create it and grant the agent account access.
    [Fact]
    public void WindowsInstaller_GrantsTheAgentThePipelineWorkspaceRoot()
    {
        var script = ReadScript("install-agent-windows.ps1");

        Assert.Contains("$WorkspaceRoot = Resolve-AgentDirectory -Path \"C:\\w\"", script, StringComparison.Ordinal);
        Assert.Contains("\"${serviceIdentity}:(OI)(CI)M\" | Out-Null", script, StringComparison.Ordinal);
        Assert.Contains("/inheritance:r", script, StringComparison.Ordinal);
    }

    [Fact]
    public void WindowsInstaller_PreservesIsolationParametersWhenSelfElevating()
    {
        var script = ReadScript("install-agent-windows.ps1");

        Assert.Contains("-InstallDir `\"$InstallDir`\"", script, StringComparison.Ordinal);
        Assert.Contains("-WorkDir `\"$WorkDir`\"", script, StringComparison.Ordinal);
        Assert.Contains("-ServiceName `\"$ServiceName`\"", script, StringComparison.Ordinal);
        Assert.Contains("if ($NonInteractive)     { $argList += \" -NonInteractive\" }", script, StringComparison.Ordinal);
        Assert.Contains("if ($EnableDocker)       { $argList += \" -EnableDocker\" }", script, StringComparison.Ordinal);
        Assert.Contains("if ($NoDocker)           { $argList += \" -NoDocker\" }", script, StringComparison.Ordinal);
    }

    // The review of PLAN-002 (ADR-065): adding the service account to docker-users is administrator-equivalent, so the
    // install states it as a warning before adding, asks an interactive operator first, and never reports it as a
    // plain information line.
    [Fact]
    public void WindowsInstaller_WarnsAndAsksBeforeGrantingDockerAccess()
    {
        var script = ReadScript("install-agent-windows.ps1");

        Assert.Contains("Write-Warn $DockerAccessWarning", script, StringComparison.Ordinal);
        Assert.Contains("-Interactive (-not $NonInteractive)", script, StringComparison.Ordinal);
        Assert.Contains("Read-Host \"Add $serviceIdentity to docker-users (administrator-equivalent)? [y/N]\"", script, StringComparison.Ordinal);
        Assert.DoesNotContain("Write-Info \"Added $serviceIdentity to docker-users", script, StringComparison.Ordinal);
    }

    // O-16, first real install on a PC: sc.exe reads "obj=" and the account as two arguments, so the old
    // "obj= NT SERVICE\..." single argument failed every service creation, and the elevated window closed with
    // the only error line. The service is created through New-Service, the account set with separate arguments,
    // and the elevated output is replayed to the caller.
    [Fact]
    public void WindowsInstaller_CreatesTheServiceWithSeparateScArgumentsAndReplaysTheElevatedOutput()
    {
        var script = ReadScript("install-agent-windows.ps1");
        var scLines = script.ReplaceLineEndings("\n").Split('\n').Where(line => line.Contains("sc.exe", StringComparison.Ordinal));

        Assert.Contains("New-Service -Name $ServiceName -BinaryPathName \"`\"$exePath`\"\"", script, StringComparison.Ordinal);
        Assert.Contains("& sc.exe config $ServiceName obj= $serviceIdentity", script, StringComparison.Ordinal);
        Assert.DoesNotContain(scLines, line => Regex.IsMatch(line, "\"[A-Za-z]+= ", RegexOptions.None, TimeSpan.FromSeconds(1)));
        Assert.Contains("$argList += \" -TranscriptFile `\"$transcriptPath`\"\"", script, StringComparison.Ordinal);
        Assert.Contains("if ($TranscriptFile) { Start-Transcript -LiteralPath $TranscriptFile -Force | Out-Null }", script, StringComparison.Ordinal);
    }

    // The Application event log is shared with the whole machine: the HTTP client and retry lines (about 30,000 a
    // day at Information, seen on the first real install) stay at Warning there.
    [Fact]
    public void WindowsInstaller_KeepsHttpClientChatterOutOfTheApplicationEventLog()
    {
        var script = ReadScript("install-agent-windows.ps1");

        Assert.Contains("\"System.Net.Http.HttpClient\" = \"Warning\"", script, StringComparison.Ordinal);
        Assert.Contains("Polly = \"Warning\"", script, StringComparison.Ordinal);
    }

    private static string ReadScript(string name) =>
        File.ReadAllText(Path.Combine(FindRepoRoot(), "deploy", "agent-installer", name));

    private static string FindRepoRoot() => Aetheus.Agent.Core.Tests.RepositoryScan.Root;
}
