// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Agent.Core.Operations;

internal static class WindowsAgentUpdaterScript
{
    internal static string Write(string stagingRoot)
    {
        var scriptPath = Path.Combine(stagingRoot, "apply-update.ps1");
        // The script is constant: pid/src/dest arrive as bound -File parameters, never
        // interpolated into a Bypass-policy script body.
        //
        // The helper owns the stop, replace and start sequence. A stop asked through the service
        // manager is a clean stop: no recovery restart is scheduled. An agent process that ends on its
        // own is a failure for the service manager, which starts it again 10 seconds later, while the
        // files are still being replaced (2026-12-15: "Failed to load System.Private.CoreLib.dll", the
        // start timed out, the service manager gave up and the host stayed offline). The helper starts
        // the service again itself, on the new binaries and, after a rollback, on the previous ones.
        //
        // Service control goes through sc.exe, never Stop-Service, Start-Service or ServiceController:
        // the .NET Framework ServiceController.Stop() that Windows PowerShell's Stop-Service calls reads
        // DependentServices first, which opens the service with SERVICE_ENUMERATE_DEPENDENTS (SDDL "SW"),
        // a right the installer does not grant. sc.exe stop opens it with SERVICE_STOP ("WP") only and
        // sc.exe start with SERVICE_START ("RP"); the status polls (Get-Service .Status) need
        // SERVICE_QUERY_STATUS ("LC") and finding the service (Win32_Service.PathName) needs
        // SERVICE_QUERY_CONFIG ("CC"): the installer's entry (A;;CCLCRPWP;;;<service SID>) is exactly that.
        //
        // The helper may not suspend the recovery actions (that needs SERVICE_CHANGE_CONFIG, which the
        // agent's account must never hold): a failure of the new binaries schedules a restart that can
        // land during the rollback. Every file replacement is therefore retried with the agent stopped
        // again, and ends with a check that the installation holds exactly the expected files.
        const string script = """
            # Aetheus agent self-update applier (generated, ephemeral).
            param(
                [int]$AgentPid,
                [string]$Src,
                [string]$Dest,
                [int]$ConfirmationTimeoutSeconds = 330,
                [int]$ServiceTimeoutSeconds = 120,
                [int]$AgentExitTimeoutSeconds = 180,
                [int]$ReplaceAttempts = 5,
                [int]$ReplaceRetryDelaySeconds = 3,
                [string]$ServiceControl = (Join-Path $env:SystemRoot 'System32\sc.exe')
            )
            $ErrorActionPreference = 'Stop'

            $StagingRoot = Split-Path $Src -Parent
            $WorkRoot = Split-Path $StagingRoot -Parent
            $UpdateLog = Join-Path $StagingRoot 'update.log'
            $Rollback = Join-Path $WorkRoot '.agent-rollback'
            $Marker = Join-Path $WorkRoot '.agent-update-pending'
            $AgentExe = Join-Path $Dest 'Aetheus.Agent.Windows.exe'

            function Write-UpdateLog([string]$Message) {
                $Stamp = [DateTimeOffset]::Now.ToString(
                    'yyyy-MM-ddTHH:mm:ss.fffzzz', [Globalization.CultureInfo]::InvariantCulture)
                Add-Content -LiteralPath $UpdateLog -Value "$Stamp $Message"
            }

            # The service whose binary is this installation's agent, found through the service manager so a
            # service installed under another name is found too. None: the agent runs outside it (console).
            function Find-AgentService {
                $Expected = [IO.Path]::GetFullPath($AgentExe)
                foreach ($Service in @(Get-CimInstance -ClassName Win32_Service)) {
                    $Path = "$($Service.PathName)".Trim()
                    if ($Path.StartsWith('"')) {
                        $End = $Path.IndexOf('"', 1)
                        if ($End -gt 1) { $Path = $Path.Substring(1, $End - 1) }
                    }
                    if ([string]::Equals($Path, $Expected, [StringComparison]::OrdinalIgnoreCase)) {
                        return [string]$Service.Name
                    }
                }
                return $null
            }

            # sc.exe opens the service with the one right its verb needs (stop: SERVICE_STOP, start:
            # SERVICE_START); its exit code is the Win32 error of the call.
            function Invoke-ServiceControl([string]$Verb, [string]$Name) {
                $Output = @(& $ServiceControl $Verb $Name)
                $Code = [int]$LASTEXITCODE
                $Text = (@($Output | ForEach-Object { "$_".Trim() } | Where-Object { $_ }) -join ' ')
                return [pscustomobject]@{ Code = $Code; Output = $Text }
            }

            function Wait-AgentServiceStatus([string]$Name, [string]$Status) {
                for ($i = 0; $i -lt $ServiceTimeoutSeconds * 2; $i++) {
                    if ("$((Get-Service -Name $Name).Status)" -eq $Status) { return $true }
                    Start-Sleep -Milliseconds 500
                }
                return "$((Get-Service -Name $Name).Status)" -eq $Status
            }

            function Wait-ProcessExit([int]$ProcessId, [int]$TimeoutSeconds) {
                for ($i = 0; $i -lt $TimeoutSeconds * 2; $i++) {
                    if (-not (Get-Process -Id $ProcessId -ErrorAction SilentlyContinue)) { return $true }
                    Start-Sleep -Milliseconds 500
                }
                return -not (Get-Process -Id $ProcessId -ErrorAction SilentlyContinue)
            }

            # Returns $true once the service is Stopped; throws when the helper may not control it.
            function Stop-AgentService([string]$Name) {
                Write-UpdateLog "Stopping service $Name through the service manager."
                for ($i = 0; ; $i++) {
                    $Result = Invoke-ServiceControl 'stop' $Name
                    # 0: stop accepted; 1062: the service is not started.
                    if ($Result.Code -eq 0 -or $Result.Code -eq 1062) { break }
                    if ($Result.Code -eq 5) {
                        throw ("sc.exe stop was refused (5, access denied): this account lacks SERVICE_STOP on " +
                            "$Name; rerun the installer as an administrator to grant it")
                    }
                    # 1061: a start or stop is pending; the stop is asked again until the service accepts it.
                    if ($Result.Code -eq 1061 -and $i -lt $ServiceTimeoutSeconds * 2) {
                        Start-Sleep -Milliseconds 500
                        continue
                    }
                    throw "sc.exe stop $Name failed with code $($Result.Code): $($Result.Output)"
                }
                if (Wait-AgentServiceStatus $Name 'Stopped') {
                    Write-UpdateLog "Service $Name is Stopped."
                    return $true
                }
                Write-UpdateLog "Service $Name did not reach Stopped within $ServiceTimeoutSeconds seconds."
                return $false
            }

            function Start-AgentService([string]$Name, [string]$Binaries) {
                Write-UpdateLog "Starting service $Name on the $Binaries binaries."
                $Result = Invoke-ServiceControl 'start' $Name
                # 1056: already running, started by the service manager's recovery action on these binaries.
                if ($Result.Code -ne 0 -and $Result.Code -ne 1056) {
                    Write-UpdateLog ("Service $Name could not be started on the $Binaries binaries: " +
                        "sc.exe start code $($Result.Code): $($Result.Output)")
                    return $false
                }
                if (Wait-AgentServiceStatus $Name 'Running') {
                    Write-UpdateLog "Service $Name is Running on the $Binaries binaries."
                    return $true
                }
                Write-UpdateLog "Service $Name did not reach Running within $ServiceTimeoutSeconds seconds on the $Binaries binaries."
                return $false
            }

            # Stops whatever runs the installation's binaries before they are replaced: through the service
            # manager when the helper owns the service, else by the pid the new agent wrote in the marker and
            # by the agent executable's path (processes of this account only).
            function Stop-InstalledAgent {
                if ($OwnsService) {
                    try { [void](Stop-AgentService $ServiceName) }
                    catch { Write-UpdateLog "Service $ServiceName could not be stopped: $($_.Exception.Message)" }
                }
                $Pids = @()
                if (Test-Path -LiteralPath $Marker) {
                    $NewPid = 0
                    if ([int]::TryParse((Get-Content -LiteralPath $Marker -Raw).Trim(), [ref]$NewPid) -and $NewPid -gt 0) {
                        $Pids += $NewPid
                    }
                }
                $Pids += @(Get-Process -Name 'Aetheus.Agent.Windows' -ErrorAction SilentlyContinue | Where-Object {
                    $_.Path -and [string]::Equals($_.Path, $AgentExe, [StringComparison]::OrdinalIgnoreCase)
                } | ForEach-Object Id)
                foreach ($ProcessId in @($Pids | Select-Object -Unique)) {
                    if (Get-Process -Id $ProcessId -ErrorAction SilentlyContinue) {
                        Write-UpdateLog "Stopping agent process $ProcessId."
                        Stop-Process -Id $ProcessId -Force -ErrorAction SilentlyContinue
                        [void](Wait-ProcessExit $ProcessId 30)
                    }
                }
            }

            # SHA-256 through .NET: Get-FileHash lives in a module whose loading depends on the inherited
            # PSModulePath, which a parent PowerShell 7 process can point at modules Windows PowerShell rejects.
            function Get-FileSha256([string]$Path) {
                $Stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
                $Sha = [Security.Cryptography.SHA256]::Create()
                try { return [BitConverter]::ToString($Sha.ComputeHash($Stream)) }
                finally { $Sha.Dispose(); $Stream.Dispose() }
            }

            # Throws unless $Dest holds exactly the files of $From (appsettings.json and rollback-version.txt
            # aside), byte for byte.
            function Assert-InstalledFiles([string]$From, [string]$Label) {
                $FromRoot = [IO.Path]::GetFullPath($From).TrimEnd('\') + '\'
                $DestRoot = [IO.Path]::GetFullPath($Dest).TrimEnd('\') + '\'
                $Expected = @{}
                foreach ($File in @(Get-ChildItem -LiteralPath $From -Recurse -Force -File)) {
                    $Relative = $File.FullName.Substring($FromRoot.Length)
                    if ($Relative -eq 'appsettings.json' -or $Relative -eq 'rollback-version.txt') { continue }
                    $Expected[$Relative] = (Get-FileSha256 $File.FullName)
                }
                foreach ($File in @(Get-ChildItem -LiteralPath $Dest -Recurse -Force -File)) {
                    $Relative = $File.FullName.Substring($DestRoot.Length)
                    if ($Relative -eq 'appsettings.json') { continue }
                    if (-not $Expected.ContainsKey($Relative)) { throw "$Label check: unexpected file $Relative in $Dest" }
                    if ((Get-FileSha256 $File.FullName) -ne $Expected[$Relative]) {
                        throw "$Label check: $Relative in $Dest differs from $From"
                    }
                    $Expected.Remove($Relative)
                }
                if ($Expected.Count -gt 0) {
                    throw "$Label check: missing in ${Dest}: $(@($Expected.Keys | Sort-Object) -join ', ')"
                }
            }

            # A recovery restart of the service manager can start the agent while files are replaced: the
            # files it holds are locked and the attempt fails. The agent is stopped again and the whole
            # replacement starts over, up to $ReplaceAttempts times.
            function Invoke-Replacement([string]$What, [scriptblock]$Replace) {
                for ($Attempt = 1; ; $Attempt++) {
                    try {
                        & $Replace
                        return
                    }
                    catch {
                        if ($Attempt -ge $ReplaceAttempts) { throw }
                        Write-UpdateLog ("$What failed (attempt $Attempt of $ReplaceAttempts): " +
                            "$($_.Exception.Message); stopping the agent again and retrying.")
                        Stop-InstalledAgent
                        Start-Sleep -Seconds $ReplaceRetryDelaySeconds
                    }
                }
            }

            function Clear-Installation {
                Get-ChildItem -LiteralPath $Dest -Force | Where-Object {
                    $_.Name -ne 'appsettings.json'
                } | Remove-Item -Recurse -Force
            }

            function Restore-PreviousBinaries {
                Invoke-Replacement 'Restoring the previous binaries' {
                    Clear-Installation
                    Get-ChildItem -LiteralPath $Rollback -Force | Where-Object {
                        $_.Name -ne 'rollback-version.txt'
                    } | Copy-Item -Destination $Dest -Recurse -Force
                    Assert-InstalledFiles $Rollback 'Previous binaries'
                }
            }

            # After a rollback or a refused update the service runs the previous binaries again.
            function Restart-PreviousAgent {
                if (-not $ServiceName) { return $true }
                return (Start-AgentService $ServiceName 'previous')
            }

            Write-UpdateLog "Update helper started: agent pid $AgentPid, new binaries $Src, installation $Dest."
            $ServiceName = $null
            try {
                $ServiceName = Find-AgentService
            }
            catch {
                Write-UpdateLog "The service manager could not be queried: $($_.Exception.Message)"
            }

            $OwnsService = $false
            if ($ServiceName) {
                try {
                    $OwnsService = Stop-AgentService $ServiceName
                }
                catch {
                    Write-UpdateLog ("Service $ServiceName could not be stopped by the update helper " +
                        "($($_.Exception.Message)); the agent ends on its own and the service manager's recovery " +
                        "restart is the only restart path.")
                }
            }
            else {
                Write-UpdateLog "No Windows service runs $AgentExe; only the agent process is awaited."
            }

            # Wait for the agent process to exit so the EXE/DLLs are unlocked.
            Write-UpdateLog "Waiting for agent process $AgentPid to exit."
            if (-not (Wait-ProcessExit $AgentPid $AgentExitTimeoutSeconds)) {
                Write-UpdateLog "Update refused: agent process $AgentPid did not stop within $AgentExitTimeoutSeconds seconds."
                if ($OwnsService) { [void](Restart-PreviousAgent) }
                exit 3
            }
            Write-UpdateLog "Agent process $AgentPid has exited."

            # Keep one bounded rollback snapshot and restore it automatically if any copy fails.
            $RollbackReady = $false
            try {
                Remove-Item -LiteralPath $Rollback -Recurse -Force -ErrorAction SilentlyContinue
                New-Item -ItemType Directory -Path $Rollback -Force | Out-Null
                $UnsafeLink = Get-ChildItem -LiteralPath $Dest -Recurse -Force | Where-Object {
                    $_.Attributes -band [IO.FileAttributes]::ReparsePoint
                } | Select-Object -First 1
                if ($UnsafeLink) {
                    throw "Install directory contains a reparse point: $($UnsafeLink.FullName)"
                }
                Get-ChildItem -LiteralPath $Dest -Force | Where-Object {
                    $_.Name -ne 'appsettings.json' -and -not $_.Name.EndsWith('.bak')
                } | Copy-Item -Destination $Rollback -Recurse -Force
                if (Test-Path -LiteralPath $AgentExe) {
                    (Get-Item -LiteralPath $AgentExe).VersionInfo.FileVersion |
                        Set-Content -LiteralPath (Join-Path $Rollback 'rollback-version.txt')
                }
                $RollbackReady = $true
                Write-UpdateLog "Rollback snapshot of the current binaries written to $Rollback."

                # Mirror new binaries, preserving the operator's appsettings.json.
                Write-UpdateLog "Copying the new binaries into $Dest."
                Remove-Item -Path (Join-Path $Src 'appsettings.json') -ErrorAction SilentlyContinue
                Invoke-Replacement 'Copying the new binaries' {
                    Clear-Installation
                    Copy-Item -Path (Join-Path $Src '*') -Destination $Dest -Recurse -Force
                    Assert-InstalledFiles $Src 'New binaries'
                }
                Write-UpdateLog "New binaries copied."

                # The freshly started agent removes this marker only after a successful
                # backend heartbeat. Until then this updater remains the rollback guard.
                Set-Content -LiteralPath $Marker -Value '0'
                $Started = $true
                if ($OwnsService) {
                    $Started = Start-AgentService $ServiceName 'new'
                }
                elseif ($ServiceName) {
                    Write-UpdateLog "Waiting for the service manager to start the agent on the new binaries."
                }
                $Confirmed = $false
                if ($Started) {
                    Write-UpdateLog "Waiting up to $ConfirmationTimeoutSeconds seconds for the confirming heartbeat."
                    for ($i = 0; $i -lt $ConfirmationTimeoutSeconds; $i++) {
                        if (-not (Test-Path -LiteralPath $Marker)) {
                            $Confirmed = $true
                            break
                        }
                        Start-Sleep -Seconds 1
                    }
                }
                if ($Confirmed) {
                    Write-UpdateLog "Confirming heartbeat received; update complete."
                    exit 0
                }

                if ($Started) {
                    Write-UpdateLog "No confirming heartbeat within $ConfirmationTimeoutSeconds seconds; rolling back."
                }
                else {
                    Write-UpdateLog "The new agent did not start; rolling back without waiting for a heartbeat."
                }
                Stop-InstalledAgent
                Restore-PreviousBinaries
                Remove-Item -LiteralPath $Marker -Force -ErrorAction SilentlyContinue
                Write-UpdateLog 'No confirming heartbeat arrived; previous binaries restored automatically.'
                if (Restart-PreviousAgent) { exit 4 }
                exit 5
            }
            catch {
                $UpdateError = $_.Exception.Message
                if ($RollbackReady) {
                    try {
                        Stop-InstalledAgent
                        Restore-PreviousBinaries
                        Remove-Item -LiteralPath $Marker -Force -ErrorAction SilentlyContinue
                    }
                    catch {
                        Write-UpdateLog "Update failed: $UpdateError; automatic rollback also failed: $($_.Exception.Message)"
                        [void](Restart-PreviousAgent)
                        exit 2
                    }
                    Write-UpdateLog "Update failed: $UpdateError; previous binaries restored automatically."
                    [void](Restart-PreviousAgent)
                    exit 1
                }
                Write-UpdateLog "Update failed before replacement started: $UpdateError"
                [void](Restart-PreviousAgent)
                exit 1
            }
            """;
        File.WriteAllText(scriptPath, script);
        return scriptPath;
    }
}
