# SPDX-License-Identifier: EUPL-1.2
# SPDX-FileCopyrightText: 2026 Aetheus contributors
<#
.SYNOPSIS
    Test harness of scripts/aetheus-prod-templates.ps1 (AetheusProdTemplatesScriptTests), never a production tool.
.DESCRIPTION
    Dot-sources the template functions with test doubles in place of what scripts/aetheus-prod.ps1 and the onboarding
    helpers provide: Invoke-AetheusApi answers from memory, records every call and never reaches any server, and no PAT
    is involved. Each scenario prints KEY: value lines that the C# test asserts.
#>
param(
    [Parameter(Mandatory)][string]$Scenario,
    [Parameter(Mandatory)][string]$TemplatesScript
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

# Parameters of scripts/aetheus-prod.ps1 read by the template functions.
$Name = 'application-quality'
$Template = 'application-quality'
$Version = 39
$Contains = $null
$Pipeline = '360'
$PlanOnly = $Scenario -like '*plan*'
if ($Scenario -eq 'versions') { $Contains = 'lines-valid' }
if ($Scenario -eq 'versions-old') { $Contains = 'lines-valid'; $Version = 37 }

$script:ApiCalls = [System.Collections.Generic.List[string]]::new()
$script:Saved = $null
$script:BaseYaml = "name: 'oe-mail-quality'`nextends: 'application-quality@37'  # pinned`nstages: []`n"
$script:StoredYaml = $script:BaseYaml
if ($Scenario -eq 'pin-twice') { $script:StoredYaml = "name: x`nextends: 'application-quality@37'`nextends: 'application-quality@36'`n" }
if ($Scenario -eq 'pin-other-template') { $script:StoredYaml = "name: x`nextends: 'application-deploy@3'`n" }
if ($Scenario -eq 'pin-none') { $script:StoredYaml = "name: x`nstages: []`n" }
if ($Scenario -eq 'pin-already') { $script:StoredYaml = $script:BaseYaml.Replace('@37', '@39') }

function Assert-Argument([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw [System.ArgumentException]::new($Message) }
}
function Format-Time($Value) { return "T($Value)" }
function ConvertTo-ComparableYaml([string]$Yaml) { return (($Yaml -replace "`r`n", "`n") -replace "`r", "`n").TrimEnd() }
function Resolve-PipelineId([string]$Reference) { return [int]$Reference }
function Get-AllPage([string]$Path) {
    $script:ApiCalls.Add("GET $Path")
    return , @(
        [pscustomobject]@{ version = 39; changelogEntry = 'Synchronized'; createdAt = '2026-12-17'; createdByUsername = 'system' },
        [pscustomobject]@{ version = 38; changelogEntry = 'Synchronized'; createdAt = '2026-12-16'; createdByUsername = 'system' })
}
function Get-RepositoryList([int]$ProjectId = 0) {
    $script:ApiCalls.Add("GET repos project $ProjectId")
    $mirror = $Scenario -ne 'pin-source-repo'
    return , @([pscustomobject]@{ id = 7; isExternalMirror = $mirror })
}

function Invoke-AetheusApi {
    param([Parameter(Mandatory)][string]$Path, [string]$Method = 'GET', $Body)
    $script:ApiCalls.Add("$Method $Path")
    if ($Method -eq 'GET' -and $Path -eq '/api/pipelines/templates') {
        return , @([pscustomobject]@{ id = 19; name = 'application-quality'; version = 39; organizationId = 1; isShared = $true; updatedAt = '2026-12-17' })
    }
    if ($Method -eq 'GET' -and $Path -like '/api/pipelines/templates/19/versions/*') {
        $number = [int]($Path -split '/')[-1]
        if ($number -gt 39) { return $null }
        $hasCheck = $number -ge 39
        return [pscustomobject]@{ version = $number; yamlContent = $(if ($hasCheck) { "a: 1`nCI_VALID=`$(coverage_lines x lines-valid)`n" } else { "a: 1`n" }) }
    }
    if ($Method -eq 'GET' -and $Path -eq '/api/Pipelines/360') {
        $yaml = if ($null -ne $script:Saved) { $script:Saved.yamlDefinition } elseif ($Scenario -eq 'pin-changed' -and @($script:ApiCalls | Where-Object { $_ -eq "GET /api/Pipelines/360" }).Count -ge 2) { $script:StoredYaml + "# edited`n" } else { $script:StoredYaml }
        return [pscustomobject]@{
            id = 360; name = 'oe-mail-quality'; description = 'd'; yamlDefinition = $yaml; projectId = 12; projectName = 'OE-Mail'
            sourceRepositoryId = $null; sourceBranch = $null; environmentId = $null; projectServerId = $null; aiRunnerProfileId = $null
            externalImportPath = $(if ($Scenario -eq 'pin-imported') { '.pipeline/q.yaml' } else { $null })
        }
    }
    if ($Method -eq 'GET' -and $Path -like '/api/Pipelines/360/repository-definition*') {
        return [pscustomobject]@{ exists = ($Scenario -eq 'pin-repo-backed') }
    }
    if ($Method -eq 'GET' -and $Path -eq '/api/Pipelines/360/source') {
        return [pscustomobject]@{ repositoryId = 7; cloneUrl = 'x'; path = '.pipeline/q.yaml'; branch = 'develop' }
    }
    if ($Method -eq 'GET' -and $Path -eq '/api/Pipelines/360/fleet-item') {
        return [pscustomobject]@{ pipelineId = 360; templateId = 19; templateName = 'application-quality'; pinnedVersion = 37; latestVersion = 39 }
    }
    if ($Method -eq 'POST' -and $Path -eq '/api/pipelines/360/fleet-update/preview') {
        return [pscustomobject]@{ orphanOverrides = $(if ($Scenario -eq 'pin-orphans') { @('stage:Quality/step:old') } else { @() }) }
    }
    if ($Method -eq 'PUT' -and $Path -eq '/api/Pipelines/360') {
        $script:Saved = [pscustomobject]$Body
        return [pscustomobject]@{ id = 360 }
    }
    throw "harness: no answer scripted for $Method $Path"
}

. $TemplatesScript

try {
    if ($Scenario -like 'versions*') { Show-TemplateVersion | ForEach-Object { Write-Host "OUT: $_" } }
    else { Invoke-PipelinePin | ForEach-Object { Write-Host "OUT: $_" } }
    Write-Host 'OUTCOME: completed'
}
catch {
    Write-Host "OUTCOME: $($_.Exception.GetType().Name): $($_.Exception.Message)"
}
$writes = @($script:ApiCalls | Where-Object { $_ -like 'PUT *' -or ($_ -like 'POST *' -and $_ -notlike '*fleet-update/preview') })
Write-Host "WRITES: $($writes.Count) $($writes -join ', ')"
if ($null -ne $script:Saved) {
    Write-Host "SAVED-YAML: $($script:Saved.yamlDefinition -replace "`n", '|')"
    Write-Host "SAVED-FIELDS: name=$($script:Saved.name) projectId=$($script:Saved.projectId) description=$($script:Saved.description)"
}
Write-Host "APICALLS: $($script:ApiCalls -join ' | ')"
