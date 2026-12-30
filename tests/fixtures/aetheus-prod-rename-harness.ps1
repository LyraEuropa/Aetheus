# SPDX-License-Identifier: EUPL-1.2
# SPDX-FileCopyrightText: 2026 Aetheus contributors
<#
.SYNOPSIS
    Test harness of scripts/aetheus-prod-rename.ps1 (AetheusProdRenameScriptTests), never a production tool.
.DESCRIPTION
    Dot-sources the rename functions with the real onboarding and template helpers they call, and takes Assert-Argument and
    ConvertTo-ParameterTable from the real scripts/aetheus-prod.ps1. Only Invoke-AetheusApi is a double: it answers from
    memory, applies a PUT to the stored object as the server does (every field of the request replaces the stored one, a
    field left out becomes null), records every call and never reaches a server; no PAT is involved.
#>
param(
    [Parameter(Mandatory)][string]$Scenario,
    [Parameter(Mandatory)][string]$ScriptsDirectory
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
foreach ($name in 'Assert-Argument', 'ConvertTo-ParameterTable') {
    $definition = $syntax.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name }, $true)
    . ([scriptblock]::Create($definition.Extent.Text))
}
. (Join-Path $ScriptsDirectory 'aetheus-prod-onboarding.ps1')
. (Join-Path $ScriptsDirectory 'aetheus-prod-templates.ps1')
. (Join-Path $ScriptsDirectory 'aetheus-prod-rename.ps1')

# Parameters of scripts/aetheus-prod.ps1 read by the rename functions.
$Command = $Scenario
$Project = '30'
$Pipeline = '241'
$Library = '62'
$Vault = '52'
$App = 10
$Rename = @()
$WhatIf = $Scenario -like '*-whatif'
$Name = if ($Scenario -like 'app*') { 'LE' } elseif ($Scenario -like 'pipeline*') { 'le-candidate' } elseif ($Scenario -like 'library*' -or $Scenario -like 'vault*') { 'le.prod' } else { 'LE' }
switch -Wildcard ($Scenario) {
    'project-taken' { $Name = 'atlas' }
    'project-unknown' { $Project = '999' }
    'project-same' { $Name = 'OE' }
    'pipeline-taken' { $Name = 'OE-CI' }
    'pipeline-unknown' { $Pipeline = '999' }
    'pipeline-references*' { $Rename = @('oe-candidate=le-candidate,oe-ci=le-ci,oe-deploy-prod=le-deploy-prod') }
    'pipeline-repo-renamed' { $Rename = @('oe-candidate=le-candidate') }
    'vault-analytics' { $Vault = '53'; $Name = 'le.analytics' }
    'app-unknown' { $App = 999 }
    'library-taken' { $Name = 'le.qa' }
}

$script:ApiCalls = [System.Collections.Generic.List[string]]::new()
$script:Sent = $null
$script:Store = @{
    '/api/Projects/30' = [ordered]@{
        id = 30; name = 'OE'; description = 'Component library'; repositoryUrl = 'https://api.example/git/30/omnieurope-blazor.git'
        defaultBranch = 'main'; status = 'Active'; tags = @('library'); artifactRetentionDays = 14; artifactLatestRetentionDays = 90
        releaseNumberingPattern = '1.x'; organizationId = 1; dataRetentionDays = 45; lastRunStatus = 'Success'; updatedAt = 'T0'
    }
    '/api/Pipelines/241' = [ordered]@{
        id = 241; name = 'oe-candidate'; description = 'Candidate'; projectId = 30; projectName = 'OE'; sourceRepositoryId = 28
        sourceBranch = 'main'; environmentId = 4; projectServerId = 5; aiRunnerProfileId = 6; ownerUsername = 'claude'
        externalImportPath = $(if ($Scenario -eq 'pipeline-imported') { '.pipeline/c.yaml' } else { $null }); lastRunStatus = 'Success'; updatedAt = 'T0'
        yamlDefinition = "name: 'oe-candidate'`nsource_branch: main`ntriggers:`n  schedule:`n    - cron: '0 3 * * *'`non_success:`n  - pipeline: oe-deploy-prod`nvariables:`n  CI: `"oe-ci`"`n  WINDOWS: `"oe-ci-windows`"`n  APPLICATION_PREFIX: `"oe`"`n"
    }
    '/api/variable-libraries/62' = [ordered]@{ id = 62; name = 'oe.prod'; description = 'd'; projectId = 30; projectName = 'OE'; environmentId = $null; projectServerId = 5; rowVersion = 7; entryCount = 12 }
    '/api/vaults/52' = [ordered]@{ id = 52; name = 'oe.prod'; description = 'd'; projectId = 30; projectName = 'OE'; environmentId = $null; projectServerId = $null; rowVersion = 3; secretCount = 4 }
    '/api/AppMonitoring/apps/10' = [ordered]@{
        id = 10; projectId = 30; projectName = 'LE'; environmentId = 4; serverId = 5; name = 'OE'; probeUrl = 'https://oe.example/health'
        probeIntervalSeconds = 120; probeTimeoutSeconds = 7; expectedStatusCode = 204; failureThreshold = 4; recoveryThreshold = 3
        enabled = $false; currentStatus = 'Up'; hasIngestKey = $true
    }
    '/api/vaults/53' = [ordered]@{ id = 53; name = 'oe.analytics'; description = 'd'; projectId = 30; projectName = 'OE'; environmentId = $null; projectServerId = $null; rowVersion = 3; secretCount = 1 }
}
$script:Lists = @{
    '/api/Projects' = @(@{ id = 30; name = 'OE' }, @{ id = 31; name = 'Atlas' })
    '/api/Pipelines' = @(@{ id = 241; name = 'oe-candidate'; projectId = 30 }, @{ id = 238; name = 'oe-ci'; projectId = 30 })
    '/api/variable-libraries' = @(@{ id = 62; name = 'oe.prod'; projectId = 30 }, @{ id = 61; name = 'le.qa'; projectId = 30 }, @{ id = 9; name = 'shared'; projectId = $null })
    '/api/vaults' = @(@{ id = 52; name = 'oe.prod'; projectId = 30 }, @{ id = 53; name = 'oe.analytics'; projectId = 30 }, @{ id = 60; name = 'mail'; projectId = 30 })
}
# An environment of the project holds a pipeline of the wanted name: the list of the project returns it, with no projectId.
if ($Scenario -eq 'pipeline-taken-by-environment') { $script:Lists['/api/Pipelines'] += @{ id = 300; name = 'le-candidate'; projectId = $null } }
if ($Scenario -eq 'project-missing-field') { $script:Store['/api/Projects/30'].Remove('artifactLatestRetentionDays') }

function Invoke-AetheusApi {
    param([Parameter(Mandatory)][string]$Path, [string]$Method = 'GET', $Body)
    $script:ApiCalls.Add("$Method $Path")
    $resource = ($Path -split '\?')[0]
    if ($Method -eq 'GET' -and $script:Lists.ContainsKey($resource)) {
        return [pscustomobject]@{ items = @($script:Lists[$resource] | ForEach-Object { [pscustomobject]$_ }); hasNext = $false }
    }
    if ($Method -eq 'GET' -and $resource -eq '/api/Pipelines/241/repository-definition') { return [pscustomobject]@{ exists = $Scenario -like 'pipeline-repo*' } }
    if ($Method -eq 'GET' -and $resource -eq '/api/Pipelines/241/source') { return [pscustomobject]@{ repositoryId = 28 } }
    if ($Method -eq 'GET' -and $resource -eq '/api/git/repos') { return [pscustomobject]@{ items = @([pscustomobject]@{ id = 28; isExternalMirror = $true }); hasNext = $false } }
    if (-not $script:Store.ContainsKey($resource)) { throw [AetheusApiException]::new("$Method $Path answered 404", 404, $false) }
    $stored = $script:Store[$resource]
    if ($Method -eq 'GET') {
        $reads = @($script:ApiCalls | Where-Object { $_ -eq "GET $Path" }).Count
        if ($Scenario -eq 'project-changed' -and $reads -eq 2) { $stored.description = 'edited by someone else' }
        return [pscustomobject]$stored
    }
    if ($Method -ne 'PUT') { throw "harness: no answer scripted for $Method $Path" }
    $script:Sent = $Body
    foreach ($field in $script:WrittenFields[($resource -replace '/\d+$', '')]) {
        $stored[$field] = $null
        if ($Body.Contains($field)) { $stored[$field] = $Body[$field] }
    }
    if ($stored.Contains('updatedAt')) { $stored.updatedAt = 'T1' }
    if ($stored.Contains('lastRunStatus')) { $stored.lastRunStatus = 'Running' }
    if ($Scenario -eq 'project-server-loses-field') { $stored.artifactRetentionDays = $null }
    if ($Scenario -eq 'pipeline-server-loses-field') { $stored.sourceRepositoryId = $null }
    return [pscustomobject]$stored
}

# The fields UpdateProjectRequest, UpdatePipelineRequest and the two resource requests write, kept here on purpose instead
# of read from the script under test: a field the script forgets becomes null in the store, and the test fails.
$script:WrittenFields = @{
    '/api/Projects' = 'name', 'description', 'repositoryUrl', 'defaultBranch', 'status', 'tags', 'artifactRetentionDays', 'artifactLatestRetentionDays', 'releaseNumberingPattern'
    '/api/Pipelines' = 'name', 'description', 'yamlDefinition', 'projectId', 'sourceRepositoryId', 'sourceBranch', 'environmentId', 'projectServerId', 'aiRunnerProfileId'
    '/api/variable-libraries' = 'name', 'description', 'projectId', 'environmentId', 'projectServerId'
    '/api/vaults' = 'name', 'description', 'projectId', 'environmentId', 'projectServerId'
    '/api/AppMonitoring/apps' = 'name', 'environmentId', 'serverId', 'probeUrl', 'probeIntervalSeconds', 'probeTimeoutSeconds', 'expectedStatusCode', 'failureThreshold', 'recoveryThreshold', 'enabled'
}
$before = @{}
foreach ($key in $script:Store.Keys) { $before[$key] = ConvertTo-Json ([pscustomobject]$script:Store[$key]) -Depth 5 | ConvertFrom-Json }

try {
    $work = switch -Wildcard ($Scenario) {
        'project*' { { Invoke-ProjectRename } }
        'pipeline*' { { Invoke-PipelineRename } }
        'library*' { { Invoke-ResourceRename 'library' $Library } }
        'vault*' { { Invoke-ResourceRename 'vault' $Vault } }
        'app*' { { Invoke-ApplicationRename } }
    }
    & $work | ForEach-Object { Write-Host "OUT: $_" }
    Write-Host 'OUTCOME: completed'
}
catch {
    Write-Host "OUTCOME: $($_.Exception.GetType().Name): $($_.Exception.Message)"
}
$writes = @($script:ApiCalls | Where-Object { $_ -notlike 'GET *' })
Write-Host "WRITES: $($writes.Count) $($writes -join ', ')"
foreach ($key in $script:Store.Keys) {
    $old = $before[$key]
    $new = ConvertTo-Json ([pscustomobject]$script:Store[$key]) -Depth 5 | ConvertFrom-Json
    $changed = @($old.PSObject.Properties.Name | Where-Object { (ConvertTo-Json $old.$_ -Compress) -cne (ConvertTo-Json $new.$_ -Compress) } | Sort-Object)
    if ($changed.Count -gt 0) { Write-Host "STORED: $key changed: $($changed -join ',')" }
}
if ($null -ne $script:Sent) {
    Write-Host "SENT-FIELDS: $(@($script:Sent.Keys | Sort-Object) -join ',')"
    if ($script:Sent.Contains('yamlDefinition')) { Write-Host "SENT-YAML: $(([string]$script:Sent.yamlDefinition) -replace "`n", '|')" }
}
