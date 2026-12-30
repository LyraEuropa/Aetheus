# SPDX-License-Identifier: EUPL-1.2
# SPDX-FileCopyrightText: 2026 Aetheus contributors
#
# Testcontainers run scope of the launcher's test runs (ylaunch -t, -ti, -ta, -c), the local twin of the pipelines'
# TestcontainersRunScope (src/Aetheus.Agent.Core/Functions/TestcontainersRunScope.cs) and of the Linux suite's cleanup
# (linux-suite.ps1). Ryuk, the Testcontainers reaper, runs privileged with the Docker socket mounted: on a workstation
# declared a development one, a run outside a pipeline raised a Sec-Audit container-risk alert (D18-RYUK, 2026-12-18).
# The run therefore disables Ryuk and does its job itself:
#   - the test processes get AETHEUS_TESTCONTAINERS_RUN (unique) and AETHEUS_TESTCONTAINERS_STARTED_AT, which
#     tests/Aetheus.Back.IntegrationTests/SharedPostgresContainer.cs copies onto its containers as the
#     aetheus.testcontainers.run and aetheus.testcontainers.started-at labels;
#   - when the run ends (success, failure or Ctrl+C) the containers carrying this run's label are removed;
#   - before the tests start, the labelled containers whose start is older than one hour (longer than any local run, so
#     their run is over) are removed: the cleanup after a run whose launcher was killed. A container of a run that may
#     still be running, and every container without our labels, is never touched.
# A Docker failure is reported and tolerated: the cleanup never fails a graded test run.
#
# Dot-sourced by launch-core.ps1 (and used by linux-suite.ps1 for its own label cleanup).

$testcontainersRunLabel = "aetheus.testcontainers.run"
$testcontainersStartedAtLabel = "aetheus.testcontainers.started-at"
# Above the longest local run, as the pipeline scope's StaleAfter is above its longest step.
$testcontainersStaleAfterSeconds = 3600

function Test-TestcontainersDockerAvailable {
    return [bool](Get-Command docker -ErrorAction SilentlyContinue)
}

# Removes the given container ids, with their anonymous volumes. Returns the count asked for (0 when nothing to do).
function Remove-TestcontainersContainers([string[]]$Ids, [string]$Kind) {
    $ids = @($Ids | Where-Object { $_ })
    if ($ids.Count -eq 0) { return 0 }
    & docker rm -f -v @ids 2>&1 | Out-Null
    $exit = $LASTEXITCODE
    $color = if ($exit -eq 0) { "DarkGray" } else { "Yellow" }
    Write-Host "  Testcontainers: removed $($ids.Count) $Kind container(s) (exit $exit)." -ForegroundColor $color
    return $ids.Count
}

# Removes the Testcontainers containers labelled with exactly this run id, and nothing else.
function Remove-TestcontainersRun([string]$Run) {
    if ([string]::IsNullOrWhiteSpace($Run) -or -not (Test-TestcontainersDockerAvailable)) { return 0 }
    $ids = @(& docker ps -a -q --filter "label=org.testcontainers=true" --filter "label=$testcontainersRunLabel=$Run" 2>$null)
    if ($LASTEXITCODE -ne 0) {
        Write-Host "  Testcontainers: this run's containers could not be listed; skipped." -ForegroundColor Yellow
        return 0
    }
    return Remove-TestcontainersContainers $ids "this run's"
}

# Selects from "<id> <started-at>" rows the ids whose started-at (unix seconds) is before the limit. A row without a
# numeric started-at is never selected.
function Select-StaleTestcontainerIds([string[]]$Rows, [long]$Limit) {
    $stale = foreach ($row in @($Rows)) {
        $parts = "$row".Trim() -split ' ', 2
        $started = 0L
        if ($parts.Count -eq 2 -and [long]::TryParse($parts[1].Trim(), [ref]$started) -and $started -lt $Limit) { $parts[0] }
    }
    return @($stale)
}

# Removes the Testcontainers containers of an earlier run that carry our started-at label and are older than the
# threshold.
function Remove-StaleTestcontainers([long]$NowUnix = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()) {
    if (-not (Test-TestcontainersDockerAvailable)) { return 0 }
    $rows = @(& docker ps -a --filter "label=org.testcontainers=true" --filter "label=$testcontainersStartedAtLabel" `
        --format "{{.ID}} {{.Label ""$testcontainersStartedAtLabel""}}" 2>$null)
    if ($LASTEXITCODE -ne 0) {
        Write-Host "  Testcontainers: the stale containers could not be listed; skipped." -ForegroundColor Yellow
        return 0
    }
    return Remove-TestcontainersContainers (Select-StaleTestcontainerIds $rows ($NowUnix - $testcontainersStaleAfterSeconds)) "stale"
}

# Starts the scope: removes the stale containers, then sets the variables the test processes inherit. Returns the scope
# to give to Stop-TestcontainersRunScope.
function Start-TestcontainersRunScope {
    $names = @("TESTCONTAINERS_RYUK_DISABLED", "AETHEUS_TESTCONTAINERS_RUN", "AETHEUS_TESTCONTAINERS_STARTED_AT")
    $scope = @{
        Run      = "aetheus-local-{0:yyyyMMddHHmmss}-{1}" -f [DateTime]::UtcNow, ([guid]::NewGuid().ToString("N").Substring(0, 6))
        Previous = @{}
    }
    foreach ($name in $names) { $scope.Previous[$name] = [Environment]::GetEnvironmentVariable($name) }
    Remove-StaleTestcontainers | Out-Null
    $env:TESTCONTAINERS_RYUK_DISABLED = "true"
    $env:AETHEUS_TESTCONTAINERS_RUN = $scope.Run
    $env:AETHEUS_TESTCONTAINERS_STARTED_AT = [string][DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    return $scope
}

# Ends the scope: removes this run's containers and puts the variables back as they were.
function Stop-TestcontainersRunScope([hashtable]$Scope) {
    try { Remove-TestcontainersRun $Scope.Run | Out-Null }
    finally {
        foreach ($name in $Scope.Previous.Keys) { [Environment]::SetEnvironmentVariable($name, $Scope.Previous[$name]) }
    }
}
