# SPDX-License-Identifier: EUPL-1.2
# SPDX-FileCopyrightText: 2026 Aetheus contributors
<#
.SYNOPSIS
    Test harness of the pipeline-source and repo-detach commands (AetheusProdRehostScriptTests), never a production tool.
.DESCRIPTION
    Dot-sources scripts/aetheus-prod-repoint.ps1 with the real helpers it calls; only the API is an in-memory double, which
    records every call that is not a GET. Its objects carry the field names and the enum spelling of PipelineDto,
    PipelineRunDto, PipelineSourceDto, GitLightRepoDto, GitLightBranchDto, GitLightTagDto, GitLightCommitDto,
    GitLightTreeEntryDto, GitLightBlobDto, ExternalRepoDto, ProjectDetailDto, DependencyUpdatesOverviewDto and
    CveWatchProjectDto. AetheusProdRehostScriptHttpIntegrationTests runs the same commands against the real server.
#>
param(
    [Parameter(Mandatory)][ValidateSet('source', 'detach')][string]$Action,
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
foreach ($functionName in 'Assert-Argument', 'Format-Time') {
    $definition = $syntax.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $functionName }, $true)
    . ([scriptblock]::Create($definition.Extent.Text))
}
foreach ($file in 'onboarding', 'templates', 'rename', 'repoint') { . (Join-Path $ScriptsDirectory "aetheus-prod-$file.ps1") }

# Parameters of scripts/aetheus-prod.ps1 read by the two commands.
$Command = if ($Action -eq 'source') { 'pipeline-source' } else { 'repo-detach' }
$Name = ''
$Project = '50'
$Pipeline = '1'
$BranchGiven = $Scenario -like 'branch-*'
$Branch = if ($Scenario -eq 'branch-missing') { 'release' } else { 'develop' }
$Repo = switch ($Scenario) { 'other-project' { 70 } 'unknown' { 99 } 'configuration' { 65 } 'to-mirror' { 59 } 'keep-mirror' { 59 } default { 63 } }
$WhatIf = $Scenario -like 'whatif*'
$AcceptMissingTags = $Scenario -eq 'tags-accepted'
$ConfirmName = switch ($Scenario) { 'no-confirm' { '' } 'whatif' { '' } 'whatif-stale' { '' } 'wrong-confirm' { 'le-widget' } default { 'LE-Widget' } }

$Old = '1' * 40
$New = '2' * 40
$Foreign = '3' * 40
$Yaml = "name: ci`nsource_branch: `"develop`"`nstages: []`n"
$script:Writes = [System.Collections.Generic.List[string]]::new()
$script:Body = $null
$script:Detached = $false

function New-Repository([int]$Id, [string]$RepositoryName, [int]$ProjectId, [bool]$Mirror) {
    return [pscustomobject]@{ id = $Id; projectId = $ProjectId; projectName = 'LE-Widget'; name = $RepositoryName; slug = $RepositoryName.ToLowerInvariant().Replace('.', '-'); description = $null
        defaultBranch = 'develop'; isEmpty = $false; cloneUrl = "https://aetheus.invalid/git/$ProjectId/$Id.git"; createdAt = 'T0'; lastPushAt = $null
        isAdditionalSource = $false; isExternalMirror = $Mirror; isConfiguration = $false; isChosenSource = $false }
}
$script:Repositories = @((New-Repository 59 'OmniEurope.Widget' 50 $true), (New-Repository 63 'LyraEuropa.Widget' 50 $false), (New-Repository 65 'le-config' 50 $false))
$script:Repositories[2].isConfiguration = $true
if ($Scenario -eq 'empty') { $script:Repositories[1].isEmpty = $true }
if ($Scenario -eq 'other-default') { $script:Repositories[1].defaultBranch = 'main' }
if ($Scenario -eq 'old-server') { foreach ($item in $script:Repositories) { $item.PSObject.Properties.Remove('isChosenSource') } }
if ($Scenario -like 'older-*') { $script:Repositories += New-Repository 45 'widget-mcp' 50 $false }

function New-Pipeline([int]$Id, [string]$PipelineName, $RepositoryId) {
    return @{ id = $Id; name = $PipelineName; description = 'd'; yamlDefinition = $Yaml.Replace('name: ci', "name: $PipelineName"); triggerType = 'Push'; projectId = 50; projectName = 'LE-Widget'
        sourceRepositoryId = $RepositoryId; sourceBranch = 'develop'; environmentId = 7; environmentName = 'prod'; projectServerId = 8; projectServerName = 'vps'; aiRunnerProfileId = 9
        lastRunStatus = 'Success'; lastRunAt = 'T0'; recentRuns = @(); createdAt = 'T0'; updatedAt = 'T0'; ownerUsername = 'owner'; ownerInactive = $false
        externalImportPath = $null; externalImportCommit = $null }
}
$bound = if ($Action -eq 'detach') { 63 } else { $null }
$script:Pipelines = @{ '1' = New-Pipeline 1 'ci' $bound; '2' = New-Pipeline 2 'candidate' $bound }
if ($BranchGiven) {
    # A pipeline on main in every place that names a branch: its own two, a push filter and the pipeline it launches.
    $script:Pipelines['1'].sourceBranch = if ($Scenario -eq 'branch-unset') { $null } else { 'main' }
    $script:Pipelines['1'].yamlDefinition = "name: ci`nsource_branch: main # the branch it runs on`nbranches:`n  - main`nstages:`n  - pipeline: other`n    source_branch: main`n"
}
switch ($Scenario) {
    'branch-bound' { $script:Pipelines['1'].sourceRepositoryId = 63 }
    'branch-done' { $script:Pipelines['1'].sourceRepositoryId = 63; $script:Pipelines['1'].sourceBranch = 'develop'; $script:Pipelines['1'].yamlDefinition = $Yaml }
    'already' { $script:Pipelines['1'].sourceRepositoryId = 63 }
    'to-mirror' { $script:Pipelines['1'].sourceRepositoryId = 63 }
    'imported' { $script:Pipelines['1'].externalImportPath = '.pipeline/ci.yaml' }
    'no-project' { $script:Pipelines['1'].projectId = $null }
    'other-default' { $script:Pipelines['1'].sourceBranch = $null }
    'no-branch' { $script:Pipelines['1'].sourceBranch = 'release' }
    'unbound' { $script:Pipelines['1'].sourceRepositoryId = $null; $script:Pipelines['2'].sourceRepositoryId = 59 }
    'workspace' { $script:Pipelines['2'].yamlDefinition = "name: candidate`nsource:`n  repository: omnieurope-widget`n" }
}
$script:ProjectRow = @{ id = 50; name = 'LE-Widget'; description = 'd'; repositoryUrl = 'mirror-url'; internalRepositoryId = 59; defaultBranch = 'develop'; status = 'Active'; tags = @()
    artifactRetentionDays = 14; artifactLatestRetentionDays = $null; releaseNumberingPattern = $null; updatedAt = 'T0' }

# The commits of each branch, newest first. The hosted repository is one commit ahead on develop, as after pipeline-source.
$script:Histories = @{ '59 develop' = @($Old); '59 main' = @($Old); '63 develop' = @($New, $Old); '63 main' = @($Old) }
switch ($Scenario) {
    'missing-branch' { $script:Histories.Remove('63 main') }
    'diverged' { $script:Histories['63 develop'] = @($Foreign) }
    'no-mirror-branch' { $script:Histories.Remove('59 develop'); $script:Histories.Remove('59 main') }
    # The commit is on the second page of 200: the first one is full.
    'far-behind' { $script:Histories['63 develop'] = @(1..200 | ForEach-Object { '{0:x40}' -f $_ }) + @($Old) }
}
function New-Page($Items) { return [pscustomobject]@{ items = @($Items); totalCount = @($Items).Count; hasNext = $false } }

function Read-GitResource([string]$Path, [hashtable]$Query) {
    if ($Path -notmatch '^/api/git/repos/(\d+)(/([a-z-]+))?$') { return $null }
    $id = $Matches[1]
    $part = if ($Matches.ContainsKey(3)) { $Matches[3] } else { '' }
    $name = if ($Query.ContainsKey('ref')) { $Query.ref -replace '^refs/heads/', '' } else { '' }
    switch ($part) {
        '' {
            if ($id -eq '70') { return New-Repository 70 'elsewhere' 51 $false }
            throw [AetheusApiException]::new("GET $Path answered HTTP 404", 404, $false)
        }
        'branches' {
            return New-Page @($script:Histories.Keys | Where-Object { $_.StartsWith("$id ") } | Sort-Object | ForEach-Object {
                    [pscustomobject]@{ name = ($_ -split ' ')[1]; isDefault = $false; lastCommitSha = $script:Histories[$_][0].Substring(0, 7); lastCommitDate = 'T0'; lastCommitMessage = 'm' } })
        }
        'commits' {
            $size = [int]$Query.pageSize
            $all = @($script:Histories["$id $name"])
            return [pscustomobject]@{ items = @($all | Select-Object -Skip (([int]$Query.page - 1) * $size) -First $size | ForEach-Object { [pscustomobject]@{ sha = $_; message = 'm' } }); totalCount = $all.Count; hasNext = $false }
        }
        'tags' {
            $tags = @{ '59' = [ordered]@{ '1.0.0' = '1111111' }; '63' = [ordered]@{ '1.0.0' = '11111111' } }
            if ($Scenario -like 'tags-*') { $tags['59']['v-moved'] = '1111111'; $tags['59']['v-old'] = '4444444'; $tags['63']['v-moved'] = '2222222'; $tags['63']['V-OLD'] = '4444444' }
            return New-Page @($tags[$id].Keys | ForEach-Object { [pscustomobject]@{ name = $_; sha = $tags[$id][$_] } })
        }
        'tree' {
            if ($Scenario -notlike 'file-*' -and $Scenario -notlike 'branch-file-*') { return New-Page @() }
            $entry = if ($Scenario -eq 'file-elsewhere') { 'build.yml' } else { 'ci.yaml' }
            return New-Page @([pscustomobject]@{ name = 'configs'; path = '.pipeline/configs'; type = 'Tree'; size = $null; mode = '040000' }, [pscustomobject]@{ name = $entry; path = ".pipeline/$entry"; type = 'Blob'; size = 9; mode = '100644' })
        }
        'blob' {
            $content = switch ($Scenario) { 'branch-file-stored' { $script:Pipelines['1'].yamlDefinition } 'file-same' { $Yaml.Replace("`n", "`r`n") } 'file-unrelated' { "name: something-else`n" } default { "name: ci`nstages: [other]`n" } }
            return [pscustomobject]@{ path = $Query.path; content = $content; size = 9; isBinary = $false }
        }
        'branch-protection' { return [pscustomobject]@{ items = @(); totalCount = 2; hasNext = $true } }
    }
    throw "harness: no answer scripted for GET $Path"
}

function Invoke-AetheusApi {
    param([Parameter(Mandatory)][string]$Path, [string]$Method = 'GET', $Body, [int]$TimeoutSec = 100)
    $resource, $text = $Path -split '\?', 2
    $query = @{}
    foreach ($pair in @("$text" -split '&' | Where-Object { $_ })) { $key, $value = $pair -split '=', 2; $query[$key] = [uri]::UnescapeDataString($value) }
    if ($Method -ne 'GET') { $script:Writes.Add("$Method $Path") }
    if ($Method -eq 'DELETE' -and $resource -eq '/api/external-repos/project/50') {
        if ($Scenario -eq 'delete-refused') { throw [AetheusApiException]::new("DELETE $Path answered HTTP 403", 403, $false) }
        if ($Scenario -eq 'delete-half') { throw [AetheusApiException]::new("DELETE $Path answered HTTP 500", 500, $false) }
        $script:Detached = $true
        $script:ProjectRow.repositoryUrl = $null
        $script:ProjectRow.internalRepositoryId = if ($Scenario -ne 'older-ignored' -and $query.sourceRepositoryId -eq '63') { 63 } else { @($script:Repositories.id | Where-Object { $_ -ne 59 } | Sort-Object)[0] }
        $script:Repositories = @($script:Repositories | Where-Object { $_.id -ne 59 })
        if ($Scenario -eq 'pipeline-lost') { $script:Pipelines['2'].sourceRepositoryId = $null }
        if ($Scenario -eq 'folder-left') { return [pscustomobject]@{ warning = 'The folder 50/omnieurope-widget.git could not be deleted' } }
        if ($Scenario -eq 'delete-silent') { throw [AetheusApiException]::new("DELETE $Path got no answer", 0, $true) }
        return $null
    }
    switch -Regex ($resource) {
        '^/api/Projects/50$' { return [pscustomobject]$script:ProjectRow.Clone() }
        '^/api/external-repos/project/50(/sync)?$' {
            if ($Method -eq 'POST' -and $Scenario -eq 'sync-moves') { $script:Histories['59 main'] = @($New, $Old) }
            $failed = ($Method -eq 'POST' -and $Scenario -eq 'sync-failed') -or $Scenario -eq 'whatif-stale'
            if ($script:Detached -or $Scenario -eq 'none') { return $null }
            return [pscustomobject]@{ gitConnectionId = 12; projectId = 50; providerType = 'GitHub'; ownerOrGroup = 'OmniEurope'; repositoryName = 'OmniEurope.Widget'; baseUrl = $null; authType = 'HttpsToken'
                mirrorStatus = $(if ($failed) { 'Error' } else { 'Ready' }); lastFetchedAt = '2026-12-28T20:00:00Z'; lastFetchError = $(if ($failed -or $Scenario -eq 'sync-error') { 'repository not found' } else { $null }); defaultBranch = 'develop'; cloneUrl = 'mirror-url'; slug = 'omnieurope-widget'; isProjectSource = $true; warning = $null }
        }
        '^/api/git/repos$' { return New-Page $script:Repositories }
        '^/api/git/repos/' { return Read-GitResource $resource $query }
        '^/api/git/connections/12/pull-requests$' { return [pscustomobject]@{ items = @([pscustomobject]@{ id = 1 }); totalCount = 3; hasNext = $true } }
        '^/api/git/connections/12/branch-policies$' { return , @([pscustomobject]@{ id = 1 }) }
        '^/api/projects/50/dependency-updates$' { return [pscustomobject]@{ enabled = $true; items = @([pscustomobject]@{ id = 1 }, [pscustomobject]@{ id = 2 }) } }
        '^/api/analysis/cve-watch/projects/50$' {
            if ($Scenario -eq 'no-inventory') { throw [AetheusApiException]::new("GET $Path answered HTTP 404", 404, $false) }
            $inventories = if ($Scenario -eq 'no-confirm') { @() } else { @([pscustomobject]@{ origin = 'Repository'; repositoryName = 'OmniEurope.Widget'; itemCount = 41 }, [pscustomobject]@{ origin = 'Repository'; repositoryName = 'LyraEuropa.Widget'; itemCount = 40 }) }
            return [pscustomobject]@{ projectId = 50; inventories = $inventories }
        }
        '^/api/Pipelines/runs/active$' {
            if ($Scenario -eq 'runs-unknown') { throw [AetheusApiException]::new("GET $Path answered HTTP 403", 403, $false) }
            if ($Scenario -eq 'runs-full') { return , @(1..100 | ForEach-Object { [pscustomobject]@{ id = $_; pipelineId = 2; pipelineName = 'candidate'; status = 'Pending' } }) }
            if ($Scenario -eq 'run-active') { return , @([pscustomobject]@{ id = 900; pipelineId = 1; pipelineName = 'ci'; status = 'WaitingForApproval' }) }
            if ($Scenario -eq 'run-elsewhere') { return , @([pscustomobject]@{ id = 901; pipelineId = 2; pipelineName = 'candidate'; status = 'Running' }) }
            return , @()
        }
        '^/api/Pipelines$' { return New-Page @('1', '2' | ForEach-Object { [pscustomobject]@{ id = [int]$_ } }) }
        '^/api/Pipelines/(\d+)/source$' {
            $row = $script:Pipelines[$Matches[1]]
            $repositoryId = $row.sourceRepositoryId ?? 59
            return [pscustomobject]@{ repositoryId = $repositoryId; cloneUrl = 'url'; path = ".pipeline/$($row.name).yaml"; branch = $row.sourceBranch ?? 'develop'; commitHash = $New }
        }
        '^/api/Pipelines/(\d+)$' {
            $id = $Matches[1]
            if (-not $script:Pipelines.ContainsKey($id)) { throw [AetheusApiException]::new("GET $Path answered HTTP 404", 404, $false) }
            $row = $script:Pipelines[$id]
            if ($Method -eq 'PUT') {
                $script:Body = $Body
                # The server writes every field of UpdatePipelineRequest: one that is left out is erased.
                foreach ($field in 'name', 'description', 'yamlDefinition', 'projectId', 'sourceRepositoryId', 'sourceBranch', 'environmentId', 'projectServerId', 'aiRunnerProfileId') { $row[$field] = $Body[$field] }
                $row.updatedAt = 'T1'
                if ($Scenario -eq 'loses-field') { $row.environmentId = $null }
            }
            return [pscustomobject]$row.Clone()
        }
    }
    throw "harness: no answer scripted for $Method $Path"
}

try {
    & $(if ($Action -eq 'source') { 'Invoke-PipelineSource' } else { 'Invoke-RepositoryDetach' }) | ForEach-Object { Write-Host "OUT: $_" }
    Write-Host 'OUTCOME: completed'
}
catch {
    Write-Host "OUTCOME: $($_.Exception.GetType().Name): $($_.Exception.Message)"
}
Write-Host "WRITES: $($script:Writes.Count) $($script:Writes -join ', ')"
if ($null -ne $script:Body) { Write-Host "BODY: $(ConvertTo-Json -InputObject $script:Body -Compress)" }
