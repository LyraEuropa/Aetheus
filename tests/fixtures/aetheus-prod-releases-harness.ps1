# SPDX-License-Identifier: EUPL-1.2
# SPDX-FileCopyrightText: 2026 Aetheus contributors
<#
.SYNOPSIS
    Test harness of scripts/aetheus-prod-releases.ps1 and of the finding-accept function of
    scripts/aetheus-prod-onboarding.ps1 (AetheusProdReleasesScriptTests), never a production tool.
.DESCRIPTION
    Dot-sources the functions with test doubles in place of what scripts/aetheus-prod.ps1 and the onboarding
    helpers provide: Invoke-AetheusApi answers from memory, records every call and never reaches any server, and no PAT
    is involved. Each scenario prints KEY: value lines that the C# test asserts. The scenario 'constants' reads what
    the two scripts declare, so the test can compare it with the C# types; it runs nothing.
#>
param(
    [Parameter(Mandatory)][string]$Scenario,
    [Parameter(Mandatory)][string]$ReleasesScript,
    [string]$OnboardingScript,
    [string]$MainScript
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

class AetheusApiException : System.Exception {
    [int]$StatusCode
    [bool]$Transient
    AetheusApiException([string]$message, [int]$statusCode, [bool]$transient) : base($message) {
        $this.StatusCode = $statusCode
        $this.Transient = $transient
    }
}

# Parameters of scripts/aetheus-prod.ps1 read by the functions.
$Command = if ($Scenario -like 'list*') { 'releases' } elseif ($Scenario -like 'accept*') { 'finding-accept' } else { 'release-status' }
# One string, as `pwsh -File` delivers a comma separated list.
$Finding = @('7001,7002')
$Text = '  Decided by the user on 2026-12-11: sibling components.  '
$Project = 'Lexaidos'
$Status = 'Open'
$StatusGiven = $false
$Limit = 0
$Release = 90
$Reason = '  nothing serves it any more  '
$WhatIf = $Scenario -like '*whatif*'
if ($Command -eq 'release-status') { $Status = 'Superseded'; $StatusGiven = $true }
switch ($Scenario) {
    'list-status' { $Status = 'deployed'; $StatusGiven = $true }
    'list-limit' { $Limit = 1 }
    'list-empty' { $Status = 'Building'; $StatusGiven = $true }
    'list-finding-status' { $Status = 'Fixed'; $StatusGiven = $true }
    'restore-no-id' { $Release = 0 }
    'restore-no-status' { $Status = 'Open'; $StatusGiven = $false }
    'restore-finding-status' { $Status = 'Open' }
    'restore-untargetable' { $Status = 'Archived' }
    'restore-no-reason' { $Reason = '' }
    'restore-blank-reason' { $Reason = "  `t " }
    'restore-long-reason' { $Reason = 'x' * 501 }
    'restore-unchanged' { $Status = 'Deployed' }
    'restore-archived' { $Release = 70 }
    'restore-deployed-whatif' { $Release = 80; $Status = 'Deployed' }
    'accept-foreign' { $Finding = @('7001,9999') }
    'accept-high' { $Finding = @('7001', '7003') }
    'accept-critical' { $Finding = @('7004') }
    'accept-cve-watch' { $Finding = @('7001,7005') }
    'accept-no-id' { $Finding = @() }
    'accept-bad-id' { $Finding = @('7001,,7002') }
    'accept-short-reason' { $Text = '  too short  ' }
    'accept-long-reason' { $Text = 'x' * 2001 }
}

$script:ApiCalls = [System.Collections.Generic.List[string]]::new()
$script:Sent = $null
$script:Decisions = [System.Collections.Generic.List[string]]::new()

function Assert-Argument([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw [System.ArgumentException]::new($Message) }
}
function Format-Time($Value) {
    if ($null -eq $Value) { return '-' }
    return ([datetime]$Value).ToString('yyyy-MM-dd')
}
function Resolve-Project([string]$Reference) {
    $script:ApiCalls.Add("GET project $Reference")
    return [pscustomobject]@{ id = 7; name = 'Lexaidos' }
}

function New-Release([int]$Id, [string]$Version, [string]$State, $PublishedAt, [string]$Environment) {
    return [pscustomobject]@{
        id = $Id; projectId = 7; projectName = 'Lexaidos'; version = $Version; status = $State
        commitHash = "$Id$Id$Id$Id$Id$Id$Id"; publishedAt = $PublishedAt; detectedAt = [datetime]'2026-09-01'
        environmentName = $(if ($Environment) { $Environment } else { $null })
    }
}
$script:Releases = @(
    (New-Release 90 'v0.1.6' 'Deployed' ([datetime]'2026-11-22') 'production'),
    (New-Release 80 'v0.1.5' 'Superseded' ([datetime]'2026-11-21') ''),
    (New-Release 70 'v0.1.4' 'Archived' $null ''))

function New-Finding([int]$Id, [string]$Severity, [string]$Scanner, $FilePath, $Line, $Symbol) {
    return [pscustomobject]@{
        id = $Id; severity = $Severity; status = 'Open'; ruleId = "$Scanner-rule"
        latestOccurrence = [pscustomobject]@{ scannerKey = $Scanner; filePath = $FilePath; startLine = $Line; symbol = $Symbol }
    }
}

function Get-AllPage([string]$Path) {
    $script:ApiCalls.Add("GET $Path")
    return , @($script:Releases)
}

function Invoke-AetheusApi {
    param([Parameter(Mandatory)][string]$Path, [string]$Method = 'GET', $Body)
    $script:ApiCalls.Add("$Method $Path")
    # finding-accept runs with the real Resolve-Project and Get-AllPage of the onboarding script, over two pages.
    if ($Method -eq 'GET' -and $Path -eq '/api/Projects?page=1&pageSize=200') {
        return [pscustomobject]@{ items = @([pscustomobject]@{ id = 7; name = 'Lexaidos' }); hasNext = $false }
    }
    if ($Method -eq 'GET' -and $Path -eq '/api/Projects/7') { return [pscustomobject]@{ id = 7; name = 'Lexaidos' } }
    if ($Method -eq 'GET' -and $Path -eq '/api/Analysis/projects/7/findings?status=Open&page=1&pageSize=200') {
        return [pscustomobject]@{ hasNext = $true; items = @(
                (New-Finding 7001 'Low' 'jscpd' 'src/A.cs' 10 $null),
                (New-Finding 7003 'High' 'opengrep' 'src/C.cs' 30 $null),
                (New-Finding 7004 'Critical' 'gitleaks' 'src/D.cs' 40 $null)) }
    }
    if ($Method -eq 'GET' -and $Path -eq '/api/Analysis/projects/7/findings?status=Open&page=2&pageSize=200') {
        return [pscustomobject]@{ hasNext = $false; items = @(
                (New-Finding 7002 'Medium' 'jscpd' $null $null 'OmniMediaTile'),
                (New-Finding 7005 'Low' 'cve-watch' $null $null 'yamldotnet')) }
    }
    if ($Method -eq 'POST' -and $Path -match '^/api/Analysis/findings/(\d+)/decisions$') {
        # 'accept-partial': the API refuses the first id; the second must still be sent.
        if ($Scenario -eq 'accept-partial' -and $Matches[1] -eq '7001') {
            throw [AetheusApiException]::new("POST $Path answered HTTP 403: refused", 403, $false)
        }
        $script:Decisions.Add("$($Matches[1]) status=$($Body.status) reason=[$($Body.reason)]")
        return [pscustomobject]@{ status = [string]$Body.status }
    }
    if ($Method -eq 'GET' -and $Path -match '^/api/releases/(\d+)$') {
        $found = @($script:Releases | Where-Object { $_.id -eq [int]$Matches[1] })[0]
        return $found.PSObject.Copy()
    }
    if ($Method -eq 'POST' -and $Path -match '^/api/releases/(\d+)/status$') {
        $script:Sent = $Body
        $found = @($script:Releases | Where-Object { $_.id -eq [int]$Matches[1] })[0]
        # 'restore-not-recorded': the server answers but keeps the old status, which the re-read must catch.
        if ($Scenario -ne 'restore-not-recorded') { $found.status = [string]$Body.status }
        return $found
    }
    throw "harness: no answer scripted for $Method $Path"
}

. $ReleasesScript
# Its Resolve-Project and Get-AllPage replace the doubles above for the finding scenarios.
if ($Command -eq 'finding-accept' -or $Scenario -eq 'constants') { . $OnboardingScript }

if ($Scenario -eq 'constants') {
    $set = (Get-Command $MainScript).Parameters['Status'].Attributes |
        Where-Object { $_ -is [System.Management.Automation.ValidateSetAttribute] }
    Write-Host "STATUS-SET: $($set.ValidValues -join ',')"
    Write-Host "RELEASE-STATUSES: $($ReleaseStatuses -join ',')"
    Write-Host "TARGETS: $($ReleaseStatusTargets -join ',')"
    Write-Host "REASON-MAX: $ReleaseReasonMaxLength"
    Write-Host "ACCEPT-REASON: $AcceptReasonMinLength-$AcceptReasonMaxLength"
    Write-Host "CVE-WATCH-KEY: $CveWatchScannerKey"
    exit 0
}

try {
    if ($Command -eq 'releases') { Show-ReleaseList | ForEach-Object { Write-Host "OUT: $_" } }
    elseif ($Command -eq 'finding-accept') { Invoke-FindingAccept | ForEach-Object { Write-Host "OUT: $_" } }
    else { Invoke-ReleaseStatusRestore | ForEach-Object { Write-Host "OUT: $_" } }
    Write-Host 'OUTCOME: completed'
}
catch {
    Write-Host "OUTCOME: $($_.Exception.GetType().Name): $($_.Exception.Message)"
}
$writes = @($script:ApiCalls | Where-Object { $_ -notlike 'GET *' })
Write-Host "WRITES: $($writes.Count) $($writes -join ', ')"
foreach ($decision in $script:Decisions) { Write-Host "DECIDED: $decision" }
if ($null -ne $script:Sent) { Write-Host "SENT: status=$($script:Sent.status) reason=[$($script:Sent.reason)]" }
Write-Host "APICALLS: $($script:ApiCalls.Count) $($script:ApiCalls -join ' | ')"
