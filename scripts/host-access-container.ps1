# SPDX-License-Identifier: EUPL-1.2
# SPDX-FileCopyrightText: 2026 Aetheus contributors
#
# Names of the containers the launcher and its scripts start with access to the host (privileged, Docker socket).
# The container-risk alert of Aetheus remembers an alerted container by its NAME, for 30 days: a container left to
# Docker's random names, or named after a run id, is a new container at every run and alerts at every run. These
# containers therefore keep the same name from run to run:
#   - the name ends with the folder of the repository's MAIN checkout and a short hash of its path, so every worktree
#     of one clone shares it (a worktree per lot would otherwise be a new name each);
#   - a run that finds the name held by another run takes the next one (<name>-2 ... <name>-9), so that two
#     checkouts can run at once; the claim is Docker's own refusal of a duplicate name, never a lock file;
#   - a leftover of an interrupted run, stopped for longer than its run could still need it, is removed by its id,
#     without -f, before the name is claimed. A running container is never removed.
# The name passes from one run to the next, so it never designates "my container": a run acts on the one it created by
# the id it was given.
# The monitoring is not changed: such a container still alerts the first time it is seen.
#
# Dot-sourced by launch-core.ps1; used there, by linux-suite.ps1 and by vps-bench.ps1.

$hostAccessContainerSlots = 9
# A container still "created" after this long was never started: the run that made it was killed.
$hostAccessContainerStaleCreatedSeconds = 3600
# A container that has just stopped still belongs to its run, which copies the results out of it before removing it.
$hostAccessContainerStaleStoppedSeconds = 300

# "<main checkout folder>-<8 hex of its full path>" for any checkout or worktree of a repository. A folder without .git
# (an exported source tree) is its own repository. A checkout git cannot read is an error: its own path would be another
# name for each worktree, hence one more alert.
function Get-RepositoryContainerId([string]$Root) {
    $repository = $Root
    if (Test-Path -LiteralPath (Join-Path $Root ".git")) {
        $answer = @(& git -C $Root rev-parse --path-format=absolute --git-common-dir 2>&1)
        if ($LASTEXITCODE -ne 0) {
            throw "The repository of $Root could not be read, so its test containers have no stable name (git exit $LASTEXITCODE): $($answer -join ' ')"
        }
        $common = $answer | Where-Object { $_ -isnot [System.Management.Automation.ErrorRecord] } | Select-Object -First 1
        if ((Split-Path $common -Leaf) -eq ".git") { $repository = Split-Path $common -Parent }
    }
    $path = [System.IO.Path]::GetFullPath($repository).TrimEnd('\', '/')
    $hash = [System.Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData(
            [System.Text.Encoding]::UTF8.GetBytes($path.ToLowerInvariant()))).Substring(0, 8).ToLowerInvariant()
    return ((Split-Path $path -Leaf).ToLowerInvariant() -replace '[^a-z0-9_.-]', '-') + "-$hash"
}

# Removes the container that holds this name when it is a leftover: exited or dead for a while, or created long ago and
# never started.
function Remove-StoppedHostAccessContainer([string]$Name) {
    $found = @(& docker container inspect --format '{{.Id}} {{.State.Status}} {{.Created}} {{.State.FinishedAt}}' $Name 2>$null) | Select-Object -First 1
    if (-not $found) { return }
    $id, $status, $created, $finished = "$found" -split ' '
    $since, $limit = switch ($status) {
        { $_ -in 'exited', 'dead' } { $finished, $hostAccessContainerStaleStoppedSeconds }
        'created' { $created, $hostAccessContainerStaleCreatedSeconds }
        default { return }
    }
    $sinceAt = [DateTimeOffset]::Parse($since, [System.Globalization.CultureInfo]::InvariantCulture)
    if (([DateTimeOffset]::UtcNow - $sinceAt).TotalSeconds -le $limit) { return }
    $answer = @(& docker rm $id 2>&1 | ForEach-Object { "$_" })
    if ($LASTEXITCODE -eq 0) {
        Write-Host "  Removed the stopped container '$Name' left by an earlier run." -ForegroundColor DarkGray
    } else {
        Write-Host "  The stopped container '$Name' left by an earlier run was not removed (exit $LASTEXITCODE): $($answer -join ' ')" -ForegroundColor Yellow
    }
}

# Runs $Docker (a `docker run` or `docker create` taking the container name as its argument) under the first free
# name of the series. Returns the name it ran under, the exit code, the output, and for a `docker create` the Id of the
# new container; Name is null when every name is held by another container.
function Use-HostAccessContainerName([string]$BaseName, [scriptblock]$Docker) {
    foreach ($slot in 1..$hostAccessContainerSlots) {
        $name = if ($slot -eq 1) { $BaseName } else { "$BaseName-$slot" }
        Remove-StoppedHostAccessContainer $name
        $lines = @(& $Docker $name 2>&1 | ForEach-Object { "$_" })
        $exitCode = $LASTEXITCODE
        if ($exitCode -ne 0 -and ($lines -match 'Conflict\. The container name "[^"]+" is already in use')) { continue }
        # `docker create` prints the id last, after the lines of an image pull.
        $id = $lines | Where-Object { $_ -match '^[0-9a-f]{64}$' } | Select-Object -Last 1
        return @{ Name = $name; Id = $id; ExitCode = $exitCode; Lines = $lines }
    }
    return @{ Name = $null; Id = $null; ExitCode = 125
              Lines = @("The container names $BaseName to $BaseName-$hostAccessContainerSlots are all held by other containers: remove the leftovers.") }
}
