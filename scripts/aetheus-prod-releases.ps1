# SPDX-License-Identifier: EUPL-1.2
# SPDX-FileCopyrightText: 2026 Aetheus contributors
<#
.SYNOPSIS
    The releases and release-status commands of scripts/aetheus-prod.ps1: list the releases of a project and correct
    the recorded status of one release.
.DESCRIPTION
    Dot-sourced by scripts/aetheus-prod.ps1, never run on its own: its functions read that script's parameters
    ($Project, $Status, $StatusGiven, $Limit, $Release, $Reason, $WhatIf) and call its Resolve-Project, Get-AllPage and
    Invoke-AetheusApi, so the PAT stays in that script's variable.
    Routes (src/Aetheus.Back/Components/Releases/ReleasesController.cs):
      GET  api/releases?projectId=&page=&pageSize=   -> paged releases, newest publication first
      GET  api/releases/{id}                         -> one release
      POST api/releases/{id}/status { status, reason } -> ReleaseStatusRestoreService: release.status.restore and
                                                        Project.Admin; the reason is written to the audit log
#>

# The values of ReleaseStatus (src/Aetheus.Shared/Components/Git/ReleaseStatus.cs), and those a status can be restored
# to with their reason length (src/Aetheus.Shared/Components/Releases/ReleaseStatusRestore.cs). A test compares them.
$ReleaseStatuses = @('Detected', 'Building', 'Published', 'Failed', 'RolledBack', 'Promoted', 'Deployed', 'Superseded', 'Archived')
$ReleaseStatusTargets = @('Deployed', 'Superseded', 'Published', 'Failed')
$ReleaseReasonMaxLength = 500

# The publication, else the detection (ReleaseDto.CreatedAt, which the API does not send); before 2000 means never.
function Get-ReleaseCreation($Item) {
    foreach ($value in $Item.publishedAt, $Item.detectedAt) {
        if ($null -ne $value -and ([datetime]$value).Year -ge 2000) { return $value }
    }
    return $null
}

function Format-ReleaseCommit([string]$Commit) {
    if ([string]::IsNullOrEmpty($Commit)) { return '-' }
    return $Commit.Substring(0, [Math]::Min(10, $Commit.Length))
}

function Get-ReleaseList([int]$ProjectId) {
    # Piped so the caller gets the releases themselves, not the one array Get-AllPage returns.
    return Get-AllPage "/api/releases?projectId=$ProjectId" | ForEach-Object { $_ }
}

function Show-ReleaseList {
    Assert-Argument (-not $StatusGiven -or $Status -in $ReleaseStatuses) "releases: -Status must be one of $($ReleaseStatuses -join ', '), not '$Status'."
    $target = Resolve-Project $Project
    $items = @(Get-ReleaseList ([int]$target.id))
    if ($StatusGiven) { $items = @($items | Where-Object { $_.status -eq $Status }) }
    $filtered = if ($StatusGiven) { " with status $(@($ReleaseStatuses -eq $Status)[0])" } else { '' }
    if ($items.Count -eq 0) {
        Write-Output "none: no release of project '$($target.name)'$filtered"
        return
    }
    $shown = if ($Limit -gt 0) { @($items | Select-Object -First $Limit) } else { $items }
    Write-Output ('{0,6}  {1,-28} {2,-11} {3,-10}  {4,-23} {5}' -f 'Id', 'Version', 'Status', 'Commit', 'Created', 'Environment')
    foreach ($item in $shown) {
        $environment = if ($item.environmentName) { $item.environmentName } else { '-' }
        Write-Output ('{0,6}  {1,-28} {2,-11} {3,-10}  {4,-23} {5}' -f $item.id, $item.version, $item.status,
            (Format-ReleaseCommit $item.commitHash), (Format-Time (Get-ReleaseCreation $item)), $environment)
    }
    $cut = if ($shown.Count -lt $items.Count) { ", first $($shown.Count) shown" } else { '' }
    Write-Output "$($items.Count) release(s) of project '$($target.name)'$filtered$cut"
}

# Corrects the RECORD of a release (nothing is deployed or removed). Every argument is checked before any call; the
# release is shown before the change and read again after it, so what is printed last is what Aetheus really holds.
function Invoke-ReleaseStatusRestore {
    $allowed = $ReleaseStatusTargets -join ', '
    Assert-Argument ($Release -gt 0) 'release-status needs -Release <id>.'
    Assert-Argument $StatusGiven "release-status needs -Status, one of $allowed."
    Assert-Argument ($Status -in $ReleaseStatusTargets) "release-status: -Status must be one of $allowed, not '$Status'."
    $asked = @($ReleaseStatusTargets -eq $Status)[0]
    $text = $Reason.Trim()
    Assert-Argument ($text.Length -gt 0) 'release-status needs -Reason "<text>" (it is written to the audit log).'
    Assert-Argument ($text.Length -le $ReleaseReasonMaxLength) "release-status: -Reason is longer than $ReleaseReasonMaxLength characters."

    $current = Invoke-AetheusApi -Path "/api/releases/$Release"
    Write-Output "Release $($current.id) of project $($current.projectId) '$($current.projectName)': version $($current.version), commit $(Format-ReleaseCommit $current.commitHash)"
    Write-Output "  current status: $($current.status)"
    Write-Output "  asked status:   $asked"
    Write-Output "  reason:         $text"
    if ($current.status -eq $asked) {
        Write-Output "Unchanged: release $($current.id) is already $asked."
        return
    }
    if ($current.status -eq 'Archived') {
        throw [AetheusApiException]::new("release-status: release $($current.id) is Archived, Aetheus restores no status of an archived release.", 0, $false)
    }
    # Only one release of a project is Deployed: the server moves the others to Superseded in the same change.
    if ($asked -eq 'Deployed') {
        foreach ($other in @(Get-ReleaseList ([int]$current.projectId) | Where-Object { $_.status -eq 'Deployed' -and $_.id -ne $current.id })) {
            Write-Output "  also moved to Superseded: release $($other.id), version $($other.version)"
        }
    }
    if ($WhatIf) {
        Write-Output "WhatIf: POST /api/releases/$($current.id)/status not sent."
        return
    }
    [void](Invoke-AetheusApi -Method POST -Path "/api/releases/$($current.id)/status" -Body ([ordered]@{ status = $asked; reason = $text }))
    $recorded = Invoke-AetheusApi -Path "/api/releases/$($current.id)"
    Write-Output "Recorded: release $($recorded.id), version $($recorded.version), is now $($recorded.status) (read again)."
    if ($recorded.status -ne $asked) {
        throw [AetheusApiException]::new("release-status: $asked was sent for release $($current.id) but the re-read holds $($recorded.status).", 0, $false)
    }
}
