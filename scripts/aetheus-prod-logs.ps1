# SPDX-License-Identifier: EUPL-1.2
# SPDX-FileCopyrightText: 2026 Aetheus contributors
<#
.SYNOPSIS
    The logs command of scripts/aetheus-prod.ps1: the log of any step of a pipeline run, successful steps included.
.DESCRIPTION
    Dot-sourced by scripts/aetheus-prod.ps1, never run on its own: its function reads that script's parameters
    ($Run, $Step, $LogLines) and calls its Invoke-AetheusApi, so the PAT stays in that script's variable. Read only.
    status shows the log of the failed steps alone; a successful step can still have done the wrong thing (D18-wc18: a
    Windows CI whose coverage came out empty), and the run page's logs tab reads the same routes:
      GET api/Pipelines/runs/{id}          -> the run and its steps (stageName, stepName, status, exitCode, taskId, serverName)
      GET api/logs/task/{taskId}?maxLines  -> the last maxLines lines of that task's log (the API clamps it to 20000)
    Each log line is "  | <yyyy-MM-dd HH:mm:ss.fff> UTC | <message>": the time Aetheus stored for it, always in UTC. The "  | "
    that starts a log line and the message that ends it are as before the time was added.
#>

# The timestamp of a log line in UTC, to the millisecond. A value without a zone is already UTC, as the API stores it.
function Format-LogTime($Value) {
    $time = if ($Value -is [datetime]) { $Value } else { [datetime]::Parse([string]$Value, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::RoundtripKind) }
    if ($time.Kind -eq [DateTimeKind]::Local) { $time = $time.ToUniversalTime() }
    return $time.ToString('yyyy-MM-dd HH:mm:ss.fff', [Globalization.CultureInfo]::InvariantCulture) + ' UTC'
}

# Every step of -Run whose "stage / step" holds -Step (ordinal, case insensitive; every step without -Step), with the
# last -LogLines lines of its log. A step that never got a task (skipped, not reached) is named, without a log.
function Show-StepLog {
    Assert-Argument ($Run -gt 0) 'logs needs -Run <id>.'
    $runDto = Invoke-AetheusApi -Path "/api/Pipelines/runs/$Run"
    $steps = @($runDto.steps | Where-Object {
            [string]::IsNullOrEmpty($Step) -or ("$($_.stageName) / $($_.stepName)").IndexOf($Step, [StringComparison]::OrdinalIgnoreCase) -ge 0
        })
    Assert-Argument ($steps.Count -gt 0) "no step of run $Run matches '$Step'."
    Write-Output "Run $($runDto.id)  $($runDto.pipelineName) #$($runDto.buildNumber)  $($runDto.status)"
    foreach ($item in $steps) {
        $where = if ($item.serverName) { " on $($item.serverName)" } else { '' }
        $exit = if ($null -ne $item.exitCode) { " (exit $($item.exitCode))" } else { '' }
        if ($null -eq $item.taskId) {
            Write-Output "Step: $($item.stageName) / $($item.stepName)  $($item.status)$exit$where, no task: no log."
            continue
        }
        $logs = @(Invoke-AetheusApi -Path "/api/logs/task/$($item.taskId)?maxLines=$LogLines" | ForEach-Object { $_ })
        Write-Output "Step: $($item.stageName) / $($item.stepName)  $($item.status)$exit$where, task $($item.taskId): last $($logs.Count) log line(s), times in UTC"
        foreach ($line in $logs) { Write-Output "  | $(Format-LogTime $line.timestamp) | $($line.message)" }
    }
}
