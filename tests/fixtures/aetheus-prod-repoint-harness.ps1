# SPDX-License-Identifier: EUPL-1.2
# SPDX-FileCopyrightText: 2026 Aetheus contributors
<#
.SYNOPSIS
    Test harness of scripts/aetheus-prod-repoint.ps1 (AetheusProdRepointScriptTests), never a production tool.
.DESCRIPTION
    Dot-sources the repoint functions with the real helpers they call. The API is an in-memory double and Get-RemoteHead
    (the only network read) answers a repository that has a single branch, main; nothing reaches a server and no PAT is involved.
    With -ApiBase, the real Invoke-AetheusApi of the main script talks HTTP to the fake server a test listens with on this
    machine, with a made-up token, and the switch waits 2 seconds for its answer instead of its production time.
#>
param(
    [Parameter(Mandatory)][string]$Scenario,
    [Parameter(Mandatory)][string]$ScriptsDirectory,
    [string]$ApiBase = ''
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

$syntax = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $ScriptsDirectory 'aetheus-prod.ps1'), [ref]$null, [ref]$null)
$fromMain = if ($ApiBase) { 'Assert-Argument', 'Format-Body', 'Invoke-AetheusApi' } else { @('Assert-Argument') }
foreach ($name in $fromMain) {
    $definition = $syntax.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name }, $true)
    . ([scriptblock]::Create($definition.Extent.Text))
}
foreach ($file in 'onboarding', 'templates', 'rename', 'repoint') { . (Join-Path $ScriptsDirectory "aetheus-prod-$file.ps1") }

function Get-RemoteHead([string]$Url) {
    return [pscustomobject]@{ Default = 'main'; Heads = [ordered]@{ main = 'a' * 40 } }
}

# Parameters of scripts/aetheus-prod.ps1 read by the repoint functions.
$Command = 'repo-repoint'
$Name = ''
$Project = '51'
# source-branch: the owner changes and the name stays, so the mirror keeps its slug.
$Repository = if ($Scenario -eq 'source-branch') { 'https://github.com/LyraEuropa/OmniEurope.Widget.git' } else { 'https://github.com/LyraEuropa/LyraEuropa.Widget.git' }
$BranchGiven = $Scenario -ne 'no-branch'
$Branch = if ($Scenario -eq 'unknown-branch') { 'release' } elseif ($BranchGiven) { 'main' } else { 'develop' }
$Only = @()
$WhatIf = $Scenario -eq 'whatif'

$script:Writes = [System.Collections.Generic.List[string]]::new()
$script:SwitchTimeout = $null
$script:External = @{ ownerOrGroup = 'OmniEurope'; repositoryName = 'OmniEurope.Widget'; providerType = 'GitHub'; baseUrl = $null; slug = 'omnieurope-widget'; defaultBranch = 'develop'; isProjectSource = $true; mirrorStatus = 'Ready'; cloneUrl = 'old' }
$script:ProjectRow = @{
    id = 51; name = 'OE-Widget'; description = 'd'; repositoryUrl = 'old'; defaultBranch = 'develop'; status = 'Active'; tags = @(); artifactRetentionDays = 14
    artifactLatestRetentionDays = $null; releaseNumberingPattern = $null; updatedAt = 'T0'
}
function New-Row([int]$Id, [string]$PipelineName, $Repository, $SourceBranch, [string]$Yaml) {
    return @{ id = $Id; name = $PipelineName; description = 'd'; yamlDefinition = $Yaml; projectId = 51; projectName = 'OE-Widget'; sourceRepositoryId = $Repository; sourceBranch = $SourceBranch
        environmentId = $null; projectServerId = $null; aiRunnerProfileId = $null; updatedAt = 'T0' }
}
$script:Pipelines = @{
    '1' = New-Row 1 'ci' $null 'develop' "name: ci`nsource_branch: `"develop`"`nstages:`n  - source_branch: develop`n"
    '2' = New-Row 2 'default' $null $null "name: default`n"
    '3' = New-Row 3 'other' 45 'develop' "name: other`nsource_branch: develop`n"
    '4' = New-Row 4 'on-main' 60 'main' "name: on-main`nsource_branch: main`n"
}
# An earlier run already switched: the project reads the new address, its pipelines still ask for the former branch.
if ($Scenario -eq 'already') { $script:External.ownerOrGroup = 'LyraEuropa'; $script:External.repositoryName = 'LyraEuropa.Widget' }
switch ($Scenario) {
    'source-slug' { $script:Pipelines['3'] = New-Row 3 'deploy' 45 $null "name: deploy`nsource:`n  # the public copy`n  repository: `"OmniEurope-widget`"`n  match_branch: develop`n  branch: main`nstages:`n  - branch: develop`n" }
    'source-branch' { $script:Pipelines['3'] = New-Row 3 'deploy' 45 $null "name: deploy`nsource: { repository: omnieurope-widget, branch: develop }`n" }
    'source-moved' { $script:Pipelines['3'] = New-Row 3 'deploy' 45 $null "name: deploy`nsource:`n  repository: lyraeuropa-widget`n  branch: main`n" }
}

if ($ApiBase) {
    # Read by the real Invoke-AetheusApi: never the token file.
    function Get-PatToken { return 'aeth_pat_zz-fake-server-only' }
    $RepointTimeoutSec = 2
}
else {
    function Invoke-AetheusApi {
        param([Parameter(Mandatory)][string]$Path, [string]$Method = 'GET', $Body, [int]$TimeoutSec = 100)
        if ($Method -ne 'GET') { $script:Writes.Add("$Method $Path") }
        $resource = ($Path -split '\?')[0]
        if ($resource -eq '/api/Projects/51') { return [pscustomobject]$script:ProjectRow.Clone() }
        if ($resource -eq '/api/external-repos/project/51') { if ($Scenario -eq 'none') { return $null } else { return [pscustomobject]$script:External } }
        if ($resource -eq '/api/git/repos') { return [pscustomobject]@{ items = @([pscustomobject]@{ id = 60; slug = 'omnieurope-widget' }, [pscustomobject]@{ id = 45; slug = 'other' }); hasNext = $false } }
        if ($resource -eq '/api/Pipelines') { return [pscustomobject]@{ items = @(1..4 | ForEach-Object { [pscustomobject]@{ id = $_ } }); hasNext = $false } }
        if ($Method -eq 'PUT' -and $resource -eq '/api/external-repos/project/51/address') {
            $script:SwitchTimeout = $TimeoutSec
            $script:ProjectRow.repositoryUrl = 'new'
            $script:ProjectRow.defaultBranch = 'main'
            if ($Scenario -eq 'loses-field') { $script:ProjectRow.artifactRetentionDays = $null }
            $warning = if ($Scenario -eq 'source-moved') { 'The former mirror (51/omnieurope-widget.git) could not be deleted.' } else { $null }
            return [pscustomobject]@{ ownerOrGroup = 'LyraEuropa'; repositoryName = 'LyraEuropa.Widget'; mirrorStatus = 'Ready'; slug = 'lyraeuropa-widget'; defaultBranch = 'main'; cloneUrl = 'new'; warning = $warning }
        }
        if ($resource -match '^/api/Pipelines/(\d)$') {
            $row = $script:Pipelines[$Matches[1]]
            if ($Method -eq 'PUT') { foreach ($field in 'name', 'description', 'yamlDefinition', 'projectId', 'sourceRepositoryId', 'sourceBranch', 'environmentId', 'projectServerId', 'aiRunnerProfileId') { $row[$field] = $Body[$field] } }
            return [pscustomobject]$row.Clone()
        }
        throw "harness: no answer scripted for $Method $Path"
    }
}

try {
    Invoke-RepositoryRepoint | ForEach-Object { Write-Host "OUT: $_" }
    Write-Host 'OUTCOME: completed'
}
catch {
    Write-Host "OUTCOME: $($_.Exception.GetType().Name): $($_.Exception.Message)"
}
# In HTTP mode the fake server records what reached it.
if ($ApiBase) { return }
Write-Host "SWITCH TIMEOUT: $($script:SwitchTimeout)"
Write-Host "WRITES: $($script:Writes.Count) $($script:Writes -join ', ')"
foreach ($id in '1', '2', '3', '4') { Write-Host "PIPELINE $id`: $($script:Pipelines[$id].sourceBranch) $($script:Pipelines[$id].yamlDefinition -replace "`n", '|')" }
