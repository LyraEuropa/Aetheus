# SPDX-License-Identifier: EUPL-1.2
# SPDX-FileCopyrightText: 2026 Aetheus contributors
<#
.SYNOPSIS
    Test harness of scripts/aetheus-prod-logs.ps1 (AetheusProdLogsScriptTests), never a production tool.
.DESCRIPTION
    Dot-sources the logs function with test doubles in place of what scripts/aetheus-prod.ps1 provides:
    Invoke-AetheusApi answers from memory, records every call and never reaches any server, and no PAT is involved.
    Each scenario prints KEY: value lines that the C# test asserts.
#>
param(
    [Parameter(Mandatory)][string]$Scenario,
    [Parameter(Mandatory)][string]$LogsScript
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Parameters of scripts/aetheus-prod.ps1 read by the logs function.
$Run = if ($Scenario -eq 'no-run') { 0 } else { 5403 }
$Step = switch ($Scenario) { 'one-step' { 'ci commands (WINDOWS)' } 'no-match' { 'nothing like this' } default { $null } }
$LogLines = 2

$script:ApiCalls = [System.Collections.Generic.List[string]]::new()

function Assert-Argument([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw [System.ArgumentException]::new($Message) }
}

function Invoke-AetheusApi {
    param([Parameter(Mandatory)][string]$Path, [string]$Method = 'GET', $Body)
    $script:ApiCalls.Add("$Method $Path")
    if ($Method -eq 'GET' -and $Path -eq '/api/Pipelines/runs/5403') {
        return [pscustomobject]@{
            id = 5403; pipelineName = 'oe-mail-ci'; buildNumber = 3; status = 'Success'
            steps = @(
                [pscustomobject]@{ stageName = 'Build'; stepName = 'Run project CI commands'; status = 'Skipped'; exitCode = $null; taskId = $null; serverName = $null },
                [pscustomobject]@{ stageName = 'Build'; stepName = 'Run project CI commands (Windows)'; status = 'Success'; exitCode = 0; taskId = 62279; serverName = 'DESKTOP' },
                [pscustomobject]@{ stageName = 'Seal inputs'; stepName = 'Seal the source commit'; status = 'Success'; exitCode = 0; taskId = 62280; serverName = 'DESKTOP' })
        }
    }
    if ($Method -eq 'GET' -and $Path -like '/api/logs/task/*') {
        $task = ($Path -split '[/?]')[4]
        # Parsed as scripts/aetheus-prod.ps1 parses an answer: a UTC time, then the same instant written with an offset.
        return , (ConvertFrom-Json -NoEnumerate -InputObject (
                '[{"message":"task T line 1","timestamp":"2026-12-29T21:59:58.1234567Z"},{"message":"task T line 2","timestamp":"2026-12-30T00:00:01.5+02:00"}]' -replace ' T ', " $task "))
    }
    throw "harness: no answer scripted for $Method $Path"
}

. $LogsScript

try {
    Show-StepLog | ForEach-Object { Write-Host "OUT: $_" }
    Write-Host 'OUTCOME: completed'
}
catch {
    Write-Host "OUTCOME: $($_.Exception.GetType().Name): $($_.Exception.Message)"
}
$writes = @($script:ApiCalls | Where-Object { $_ -notlike 'GET *' })
Write-Host "WRITES: $($writes.Count)"
Write-Host "APICALLS: $($script:ApiCalls -join ' | ')"
