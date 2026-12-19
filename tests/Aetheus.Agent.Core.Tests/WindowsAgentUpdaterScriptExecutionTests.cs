// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Text.RegularExpressions;
using Aetheus.Agent.Core.Operations;
using Aetheus.Tests.Shared;

namespace Aetheus.Agent.Core.Tests;

/// <summary>
/// Runs the generated Windows self-update helper for real (Windows PowerShell, temp directories) against a
/// fake service controller: the driver defines global Get-CimInstance and Get-Service functions, which
/// PowerShell resolves before the cmdlets of the same name, and passes a fake sc.exe through the helper's
/// -ServiceControl parameter. No real service is touched and the real sc.exe is never run. Each fake call is written to a journal with the installation's content at that
/// moment, so the tests see when the service was stopped and started relative to the file copy.
/// </summary>
public sealed partial class WindowsAgentUpdaterScriptExecutionTests : IDisposable
{
    private readonly string _root =
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"aetheus-wup-{Guid.NewGuid():N}")).FullName;

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [PlatformFact("windows")]
    public void ConfirmedUpdate_StopsTheServiceBeforeTheCopyAndStartsItOnCompleteNewBinaries()
    {
        var run = Run("confirm");

        AssertExitCode(0, run);
        Assert.Equal(
            ["stop exe=old files=Aetheus.Agent.Windows.exe,appsettings.json,old-lib.dll",
             "start exe=new files=Aetheus.Agent.Windows.exe,appsettings.json,new-lib.dll",
             "final=Running"],
            run.Journal);
        Assert.Equal("new", ReadInstalled("Aetheus.Agent.Windows.exe"));
        Assert.Equal("operator", ReadInstalled("appsettings.json"));
        AssertTimestamped(run.Log);
        AssertInOrder(run.Log,
            "Update helper started",
            "Stopping service zzAetheusAgentTest",
            "Service zzAetheusAgentTest is Stopped",
            "Agent process",
            "Rollback snapshot",
            "Copying the new binaries",
            "New binaries copied",
            "Starting service zzAetheusAgentTest on the new binaries",
            "Service zzAetheusAgentTest is Running on the new binaries",
            "Waiting up to 2 seconds for the confirming heartbeat",
            "Confirming heartbeat received");
    }

    [PlatformFact("windows")]
    public void MissingHeartbeat_RestoresThePreviousBinariesAndStartsTheServiceAgain()
    {
        var run = Run("silent");

        AssertExitCode(4, run);
        Assert.Equal(
            ["stop exe=old files=Aetheus.Agent.Windows.exe,appsettings.json,old-lib.dll",
             "start exe=new files=Aetheus.Agent.Windows.exe,appsettings.json,new-lib.dll",
             "stop exe=new files=Aetheus.Agent.Windows.exe,appsettings.json,new-lib.dll",
             "start exe=old files=Aetheus.Agent.Windows.exe,appsettings.json,old-lib.dll",
             "final=Running"],
            run.Journal);
        Assert.Equal("old", ReadInstalled("Aetheus.Agent.Windows.exe"));
        Assert.False(File.Exists(Path.Combine(_root, "work", ".agent-update-pending")));
        AssertTimestamped(run.Log);
        AssertInOrder(run.Log,
            "Waiting up to 2 seconds for the confirming heartbeat",
            "No confirming heartbeat within 2 seconds; rolling back",
            "No confirming heartbeat arrived; previous binaries restored automatically.",
            "Starting service zzAetheusAgentTest on the previous binaries",
            "Service zzAetheusAgentTest is Running on the previous binaries");
    }

    [PlatformFact("windows")]
    public void NewBinariesThatDoNotStart_AreRolledBackAtOnceAndTheServiceRunsThePreviousOnes()
    {
        var run = Run("broken");

        AssertExitCode(4, run);
        Assert.Equal(
            ["stop exe=old files=Aetheus.Agent.Windows.exe,appsettings.json,old-lib.dll",
             "start exe=new files=Aetheus.Agent.Windows.exe,appsettings.json,new-lib.dll",
             "stop exe=new files=Aetheus.Agent.Windows.exe,appsettings.json,new-lib.dll",
             "start exe=old files=Aetheus.Agent.Windows.exe,appsettings.json,old-lib.dll",
             "final=Running"],
            run.Journal);
        Assert.Equal("old", ReadInstalled("Aetheus.Agent.Windows.exe"));
        Assert.DoesNotContain(run.Log, line => line.Contains("Waiting up to", StringComparison.Ordinal));
        AssertInOrder(run.Log,
            "could not be started on the new binaries",
            "The new agent did not start; rolling back without waiting for a heartbeat",
            "previous binaries restored automatically",
            "Service zzAetheusAgentTest is Running on the previous binaries");
    }

    // The failed start of the new binaries schedules a recovery restart (restart/10000, last action repeated) that
    // the helper may not cancel (no SERVICE_CHANGE_CONFIG): it fires during the rollback and locks a new file. The
    // restore attempt fails, the helper stops the service again, starts the restore over and checks the result.
    [PlatformFact("windows")]
    public void RecoveryRestartDuringTheRollback_IsStoppedAgainAndTheRestoreIsRetriedToCompletion()
    {
        var run = Run("recovery");

        AssertExitCode(4, run);
        Assert.Equal(
            ["stop exe=old files=Aetheus.Agent.Windows.exe,appsettings.json,old-lib.dll",
             "start exe=new files=Aetheus.Agent.Windows.exe,appsettings.json,new-lib.dll",
             "stop exe=new files=Aetheus.Agent.Windows.exe,appsettings.json,new-lib.dll",
             "recovery-restart",
             "stop exe=none files=appsettings.json,new-lib.dll",
             "start exe=old files=Aetheus.Agent.Windows.exe,appsettings.json,old-lib.dll",
             "final=Running"],
            run.Journal);
        Assert.Equal("old", ReadInstalled("Aetheus.Agent.Windows.exe"));
        Assert.False(File.Exists(Path.Combine(_root, "install", "new-lib.dll")));
        AssertInOrder(run.Log,
            "The new agent did not start; rolling back",
            "Restoring the previous binaries failed (attempt 1 of 5)",
            "previous binaries restored automatically",
            "Service zzAetheusAgentTest is Running on the previous binaries");
    }

    // Stop-Service and ServiceController.Stop() of Windows PowerShell (.NET Framework) enumerate the dependent
    // services first (SERVICE_ENUMERATE_DEPENDENTS, SDDL "SW"), a right the installer does not grant: the helper
    // controls the service through sc.exe, by its full path, which opens it with SERVICE_STOP or SERVICE_START only.
    [Fact]
    public void Helper_ControlsTheServiceThroughScExeOnly_NeverThroughDependentServiceEnumeration()
    {
        var script = File.ReadAllText(WindowsAgentUpdaterScript.Write(_root));

        Assert.Contains("[string]$ServiceControl = (Join-Path $env:SystemRoot 'System32\\sc.exe')", script, StringComparison.Ordinal);
        Assert.Contains("Invoke-ServiceControl 'stop' $Name", script, StringComparison.Ordinal);
        Assert.Contains("Invoke-ServiceControl 'start' $Name", script, StringComparison.Ordinal);
        foreach (var forbidden in new[] { "Stop-Service", "Start-Service", "Restart-Service", "ServiceController", "DependentServices" })
            Assert.DoesNotContain(forbidden, script, StringComparison.OrdinalIgnoreCase);
    }

    [PlatformFact("windows")]
    public void ServiceControlDenied_FallsBackToTheServiceManagerAndSaysWhyTheRestartIsNotOwned()
    {
        var run = Run("denied");

        AssertExitCode(5, run);
        Assert.Equal(
            ["stop exe=old files=Aetheus.Agent.Windows.exe,appsettings.json,old-lib.dll",
             "start exe=old files=Aetheus.Agent.Windows.exe,appsettings.json,old-lib.dll",
             "final=Running"],
            run.Journal);
        Assert.Equal("old", ReadInstalled("Aetheus.Agent.Windows.exe"));
        AssertInOrder(run.Log,
            "could not be stopped by the update helper",
            "Waiting for the service manager to start the agent on the new binaries",
            "previous binaries restored automatically",
            "could not be started on the previous binaries");
    }

    private (int ExitCode, IReadOnlyList<string> Journal, IReadOnlyList<string> Log) Run(string scenario)
    {
        var src = Directory.CreateDirectory(Path.Combine(_root, "work", ".agent-update", "extract")).FullName;
        var dest = Directory.CreateDirectory(Path.Combine(_root, "install")).FullName;
        File.WriteAllText(Path.Combine(src, "Aetheus.Agent.Windows.exe"), "new");
        File.WriteAllText(Path.Combine(src, "new-lib.dll"), "new");
        File.WriteAllText(Path.Combine(src, "appsettings.json"), "packaged");
        File.WriteAllText(Path.Combine(dest, "Aetheus.Agent.Windows.exe"), "old");
        File.WriteAllText(Path.Combine(dest, "old-lib.dll"), "old");
        File.WriteAllText(Path.Combine(dest, "appsettings.json"), "operator");
        var script = WindowsAgentUpdaterScript.Write(Path.GetDirectoryName(src)!);
        var journal = Path.Combine(_root, "journal.txt");
        var driver = Path.Combine(_root, "driver.ps1");
        File.WriteAllText(driver, Driver);

        var start = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in new[]
                 {
                     "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", driver,
                     "-Script", script, "-Journal", journal, "-Scenario", scenario, "-Src", src, "-Dest", dest
                 })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(TimeSpan.FromSeconds(90)), "the updater did not finish");
        var log = Path.Combine(Path.GetDirectoryName(src)!, "update.log");
        Assert.True(File.Exists(journal), $"no journal; stdout: {stdout.Result} stderr: {stderr.Result}");
        return (process.ExitCode,
            File.ReadAllLines(journal),
            File.Exists(log) ? File.ReadAllLines(log) : []);
    }

    private static void AssertExitCode(int expected, (int ExitCode, IReadOnlyList<string> Journal, IReadOnlyList<string> Log) run) =>
        Assert.True(expected == run.ExitCode,
            $"exit code {run.ExitCode}, expected {expected}; update.log:\n{string.Join('\n', run.Log)}\njournal:\n{string.Join('\n', run.Journal)}");

    private string ReadInstalled(string name) => File.ReadAllText(Path.Combine(_root, "install", name)).Trim();

    private static void AssertTimestamped(IReadOnlyList<string> log)
    {
        Assert.NotEmpty(log);
        Assert.All(log, line => Assert.Matches(TimestampPrefix(), line));
    }

    private static void AssertInOrder(IReadOnlyList<string> log, params string[] fragments)
    {
        var from = 0;
        foreach (var fragment in fragments)
        {
            var index = -1;
            for (var i = from; i < log.Count; i++)
            {
                if (!log[i].Contains(fragment, StringComparison.Ordinal)) continue;
                index = i;
                break;
            }
            Assert.True(index >= 0, $"'{fragment}' missing after line {from} in:\n{string.Join('\n', log)}");
            from = index + 1;
        }
    }

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}[+-]\d{2}:\d{2} ")]
    private static partial Regex TimestampPrefix();

    // Scenarios: confirm (the new agent removes the marker once started), silent (it starts but never
    // confirms), broken (the new binaries fail to start), recovery (the new binaries fail to start and the
    // service manager's recovery restart runs them again during the rollback, locking one of their files),
    // denied (the helper may not control the service; the service manager's own restart already runs the
    // agent). The fake sc.exe answers with the Win32 codes the real one exits with. Stop-Service and
    // Start-Service are journaled as forbidden: the helper must never call them (see the script comment).
    private const string Driver = """
        param([string]$Script, [string]$Journal, [string]$Scenario, [string]$Src, [string]$Dest)
        $global:FakeJournal = $Journal
        $global:FakeScenario = $Scenario
        $global:FakeDest = $Dest
        $global:FakeMarker = Join-Path (Split-Path (Split-Path $Src -Parent) -Parent) '.agent-update-pending'
        $global:FakeStatus = 'Running'
        $global:FakeRecovery = 'none'
        $global:FakeLock = $null
        function global:Write-FakeCall([string]$Verb) {
            $exePath = Join-Path $global:FakeDest 'Aetheus.Agent.Windows.exe'
            $exe = if (Test-Path -LiteralPath $exePath) { (Get-Content -LiteralPath $exePath -Raw).Trim() } else { 'none' }
            $files = (Get-ChildItem -LiteralPath $global:FakeDest -Force | Sort-Object Name | ForEach-Object Name) -join ','
            Add-Content -LiteralPath $global:FakeJournal -Value "$Verb exe=$exe files=$files"
        }
        function global:Get-CimInstance {
            [CmdletBinding()] param([string]$ClassName, [string]$Filter)
            [pscustomobject]@{ Name = 'zzOtherService'; PathName = 'C:\Windows\system32\svchost.exe -k netsvcs' }
            [pscustomobject]@{
                Name = 'zzAetheusAgentTest'
                PathName = '"' + (Join-Path $global:FakeDest 'Aetheus.Agent.Windows.exe') + '"'
            }
        }
        function global:Get-Service {
            [CmdletBinding()] param([string]$Name)
            $status = $global:FakeStatus
            # The recovery restart scheduled by the failed start fires once the helper has seen Stopped: the
            # service runs the new binaries again and holds new-lib.dll open.
            if ($global:FakeRecovery -eq 'scheduled' -and $status -eq 'Stopped') {
                $global:FakeRecovery = 'fired'
                $global:FakeStatus = 'Running'
                $global:FakeLock = [IO.File]::Open(
                    (Join-Path $global:FakeDest 'new-lib.dll'), 'Open', 'Read', 'None')
                Add-Content -LiteralPath $global:FakeJournal -Value 'recovery-restart'
            }
            [pscustomobject]@{ Name = $Name; Status = $status }
        }
        function global:Stop-Service { Write-FakeCall 'forbidden Stop-Service' }
        function global:Start-Service { Write-FakeCall 'forbidden Start-Service' }
        function global:Invoke-FakeServiceControl([string]$Verb, [string]$Name) {
            Write-FakeCall $Verb
            if ($global:FakeScenario -eq 'denied') {
                '[SC] OpenService FAILED 5:'
                'Access is denied.'
                $global:LASTEXITCODE = 5
                return
            }
            if ($Verb -eq 'stop') {
                if ($global:FakeLock) { $global:FakeLock.Dispose(); $global:FakeLock = $null }
                $global:LASTEXITCODE = if ($global:FakeStatus -eq 'Stopped') { 1062 } else { 0 }
                $global:FakeStatus = 'Stopped'
                return
            }
            $exePath = Join-Path $global:FakeDest 'Aetheus.Agent.Windows.exe'
            $exe = (Get-Content -LiteralPath $exePath -Raw).Trim()
            if ($global:FakeScenario -in 'broken', 'recovery' -and $exe -eq 'new') {
                $global:FakeStatus = 'Stopped'
                if ($global:FakeScenario -eq 'recovery') { $global:FakeRecovery = 'scheduled' }
                '[SC] StartService FAILED 1067:'
                $global:LASTEXITCODE = 1067
                return
            }
            $global:FakeStatus = 'Running'
            $global:LASTEXITCODE = 0
            if ($global:FakeScenario -eq 'confirm' -and $exe -eq 'new') {
                Remove-Item -LiteralPath $global:FakeMarker -Force
            }
        }
        & $Script -AgentPid 2147483000 -Src $Src -Dest $Dest -ConfirmationTimeoutSeconds 2 -ServiceTimeoutSeconds 3 -AgentExitTimeoutSeconds 3 -ReplaceRetryDelaySeconds 1 -ServiceControl Invoke-FakeServiceControl
        $code = $LASTEXITCODE
        if ($global:FakeLock) { $global:FakeLock.Dispose() }
        Add-Content -LiteralPath $global:FakeJournal -Value "final=$global:FakeStatus"
        exit $code
        """;
}
