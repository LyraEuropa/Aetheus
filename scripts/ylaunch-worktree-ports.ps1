# SPDX-License-Identifier: EUPL-1.2
# SPDX-FileCopyrightText: 2026 Aetheus contributors
#
# Port assignment of `launch-windows.ps1 -w` (D16-19), dot-sourced by scripts/launch-core.ps1 and by the test that
# runs these functions against a throw-away repository (tests/Aetheus.Back.Tests/Architecture/YlaunchWorktreePortsTests.cs).
#
# The per-worktree triplet (back-https / back-http / front) used to skip only the ports bound at that very moment:
# two worktrees that ran `-w` before either had started its back end (a build takes minutes) were handed the same
# triplet. Every port a sibling worktree already wrote into its own .ylaunch.local is now reserved too, and the
# whole "read the files, pick, write mine" step runs under one machine-wide mutex so two simultaneous `-w` cannot
# both read before either has written.

function Read-YlaunchLocalPorts {
    # The ports named by one .ylaunch.local (KEY=VALUE lines, # comments); an absent file gives none; a file that
    # exists but cannot be read (locked, a directory, no access) throws, so `-w` fails loudly instead of ignoring a
    # sibling's reservation and risking a duplicate port.
    param([Parameter(Mandatory)][string]$File)
    $ports = @()
    if (-not (Test-Path -LiteralPath $File)) { return $ports }
    foreach ($line in (Get-Content -LiteralPath $File -ErrorAction Stop)) {
        $t = $line.Trim()
        if (-not $t -or $t.StartsWith("#")) { continue }
        $i = $t.IndexOf("=")
        if ($i -lt 1) { continue }
        $key = $t.Substring(0, $i).Trim()
        $value = $t.Substring($i + 1).Trim()
        if ($key -in @("BACK_HTTPS_PORT", "BACK_HTTP_PORT", "FRONT_PORT") -and $value -match '^\d+$') {
            $ports += [int]$value
        }
    }
    return $ports
}

function Get-SiblingWorktreeReservedPorts {
    # Every port written in the .ylaunch.local of the OTHER worktrees of the repository that holds $Root
    # (the main checkout included). When git cannot list the worktrees a visible warning says the siblings are not
    # reserved, and only the ports occupied at that moment are avoided.
    param([Parameter(Mandatory)][string]$Root)
    $reserved = @()
    $listing = & git -C $Root worktree list --porcelain 2>$null
    if ($LASTEXITCODE -ne 0 -or -not $listing) {
        Write-Warning "git worktree list failed for '$Root' (exit $LASTEXITCODE): sibling worktree ports are not reserved, only the ports occupied right now are avoided."
        return $reserved
    }
    $self = [System.IO.Path]::GetFullPath($Root).TrimEnd('\', '/')
    foreach ($line in $listing) {
        if (-not $line.StartsWith("worktree ")) { continue }
        $path = [System.IO.Path]::GetFullPath($line.Substring("worktree ".Length)).TrimEnd('\', '/')
        if ([string]::Equals($path, $self, [System.StringComparison]::OrdinalIgnoreCase)) { continue }
        $reserved += Read-YlaunchLocalPorts (Join-Path $path ".ylaunch.local")
    }
    return $reserved
}

function Select-WorktreePortTriplet {
    # The first slot of 5302/5303/5402 upward, +2/+2/+1 per slot, whose three ports are neither reserved nor
    # refused by $IsFree (a scriptblock taking one port and answering whether it is free to listen on).
    # Never the 5301/5300/5401 defaults. Null when the 50 slots are all taken.
    param(
        [int[]]$Reserved = @(),
        [Parameter(Mandatory)][scriptblock]$IsFree
    )
    for ($slot = 1; $slot -le 50; $slot++) {
        $https = 5302 + ($slot - 1) * 2
        $http = 5303 + ($slot - 1) * 2
        $front = 5402 + ($slot - 1)
        if ($Reserved -contains $https -or $Reserved -contains $http -or $Reserved -contains $front) { continue }
        if ((& $IsFree $https) -and (& $IsFree $http) -and (& $IsFree $front)) {
            return @{ Https = $https; Http = $http; Front = $front }
        }
    }
    return $null
}

function Set-WorktreePortsFile {
    # `launch-windows.ps1 -w`: reads the sibling worktrees' files, picks a free triplet and writes $PortsFile as ONE step under
    # a machine-wide mutex, so two worktrees running -w at the same moment cannot both read before either has written.
    # An existing LABEL is kept (else the worktree folder name); WORKTREE is always the folder name. Returns
    # @{ Https; Http; Front; Label; Folder; Renewed }, or $null when no triplet is free; throws when the lock is not
    # obtained within 60 s.
    param(
        [Parameter(Mandatory)][string]$Root,
        [Parameter(Mandatory)][string]$PortsFile,
        [Parameter(Mandatory)][scriptblock]$IsFree,
        [string]$MutexName = "Global\Aetheus.Ylaunch.WorktreePorts"
    )
    $mutex = [System.Threading.Mutex]::new($false, $MutexName)
    $held = $false
    try {
        try { $held = $mutex.WaitOne([TimeSpan]::FromSeconds(60)) }
        catch [System.Threading.AbandonedMutexException] { $held = $true }
        if (-not $held) { throw "could not take the worktree-port lock '$MutexName' within 60 s (another -w is stuck?)" }

        # Reserve the ports of the other worktrees, and the file's own current ones so a re-run renews them.
        $reserved = @(Get-SiblingWorktreeReservedPorts $Root)
        $existingLabel = $null
        $hadFile = Test-Path -LiteralPath $PortsFile
        if ($hadFile) {
            $reserved += Read-YlaunchLocalPorts $PortsFile
            foreach ($line in Get-Content -LiteralPath $PortsFile) {
                $t = $line.Trim()
                if ($t.StartsWith("LABEL=")) { $existingLabel = $t.Substring(6).Trim() }
            }
        }
        $picked = Select-WorktreePortTriplet -Reserved $reserved -IsFree $IsFree
        if (-not $picked) { return $null }
        $folder = Split-Path $Root -Leaf
        $label = if ($existingLabel) { $existingLabel } else { $folder }
        @(
            "# Per-worktree ylaunch overrides (gitignored). Auto-generated by 'launch-windows.ps1 -w'.",
            "# Keys: BACK_HTTPS_PORT, BACK_HTTP_PORT, FRONT_PORT (port coexistence), LABEL (dev banner tag), WORKTREE (worktree id).",
            "BACK_HTTPS_PORT=$($picked.Https)",
            "BACK_HTTP_PORT=$($picked.Http)",
            "FRONT_PORT=$($picked.Front)",
            "LABEL=$label",
            "WORKTREE=$folder"
        ) -join "`n" | Set-Content -LiteralPath $PortsFile -Encoding utf8
        $picked.Label = $label
        $picked.Folder = $folder
        $picked.Renewed = $hadFile
        return $picked
    }
    finally {
        if ($held) { $mutex.ReleaseMutex() }
        $mutex.Dispose()
    }
}
