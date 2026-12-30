# SPDX-License-Identifier: EUPL-1.2
# SPDX-FileCopyrightText: 2026 Aetheus contributors
<#
.SYNOPSIS
    Test harness of the watch and status commands of scripts/aetheus-prod.ps1 (AetheusProdWatchScriptTests), never a
    production tool.
.DESCRIPTION
    Takes the function definitions of the main script, without running it, and replaces Invoke-AetheusApi: it answers from
    memory, records every write and never reaches any server, and no PAT is involved. The exit code is the script's.
    Its answers have the shape of the real ones: the Gate's verdict in resolvedVariables (PipelineReleaseGateVariables) and on
    deployedRelease, whose status never says a release was refused, and the approvals of a run on their own route.
#>
param(
    [Parameter(Mandatory)][string]$Scenario,
    [Parameter(Mandatory)][string]$MainScript
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$syntax = [System.Management.Automation.Language.Parser]::ParseFile($MainScript, [ref]$null, [ref]$null)
# The top-level statements only: the methods of the script's exception class are function definitions too.
foreach ($statement in $syntax.EndBlock.Statements) {
    if ($statement -is [System.Management.Automation.Language.TypeDefinitionAst] -or
        $statement -is [System.Management.Automation.Language.FunctionDefinitionAst] -or
        ($statement -is [System.Management.Automation.Language.AssignmentStatementAst] -and $statement.Left.Extent.Text -like '$*ApprovalMark')) {
        . ([scriptblock]::Create($statement.Extent.Text))
    }
}

# Parameters and constants of scripts/aetheus-prod.ps1 read by these functions.
$Run = 6268
$AutoApprove = $true
$TimeoutMinutes = 1
$PollSeconds = 0
$LogLines = 5
$TerminalStatuses = @('Success', 'Failed', 'Cancelled', 'Partial', 'RolledBack', 'Rejected')
$FailedStepStatuses = @('Failed')

# The approval stages the pipelines really have: the project template's only one, then the two of aetheus-deploy-prod.
$ProjectStage = 'Approve the production deployment'
$RefusedStage = 'Approve a rejected or F-graded release'

# stage, Gate status, Gate grade ($null: the server wrote no verdict), and what each scenario adds.
$case = @{ Stage = $ProjectStage; Gate = 'accepted'; Grade = 'A'; Release = $true; Approvals = @(); Yaml = "parameters:`n  - name: candidateVersion`n"; Variables = $true; Recorded = $null; Steps = @() }
$byPerson = @{ id = 76; stageName = $ProjectStage; status = 'Approved'; resolvedByUserId = 3; comments = 'Deployed anyway: the red test is a known one.' }
switch ($Scenario) {
    'project-accepted' { }
    'project-f' { $case.Gate = 'rejected'; $case.Grade = 'F' }
    'project-rejected-graded-c' { $case.Gate = 'rejected'; $case.Grade = 'C' }
    'project-accepted-graded-f' { $case.Grade = 'F' }
    'project-unqualified' { $case.Gate = 'unqualified'; $case.Grade = 'none' }
    'project-unknown' { $case.Gate = 'unknown'; $case.Grade = 'unknown' }
    'project-no-verdict' { $case.Gate = $null; $case.Release = $false }
    'project-no-variables' { $case.Gate = $null; $case.Variables = $false }
    'project-refused-since' { $case.Recorded = @{ deployable = $false; assuranceGrade = 'F' } }
    'aetheus-f' { $case.Stage = $RefusedStage; $case.Gate = 'rejected'; $case.Grade = 'F' }
    'confirm' { $case.Stage = 'Confirm' }
    'confirm-f' { $case.Stage = 'Confirm'; $case.Gate = 'rejected'; $case.Grade = 'F' }
    'confirm-f-approved-by-person' { $case.Stage = 'Confirm'; $case.Gate = 'rejected'; $case.Grade = 'F'; $case.Approvals = @($byPerson) }
    'confirm-f-approved-by-watch' {
        $case.Stage = 'Confirm'; $case.Gate = 'rejected'; $case.Grade = 'F'
        $case.Approvals = @($byPerson + @{} | ForEach-Object { $_.comments = 'Auto-approved by scripts/aetheus-prod.ps1 watch -AutoApprove (orchestrator agent).'; $_ })
    }
    'confirm-f-approved-by-agent' {
        $case.Stage = 'Confirm'; $case.Gate = 'rejected'; $case.Grade = 'F'
        $case.Approvals = @($byPerson + @{} | ForEach-Object { $_.comments = 'Approved by the orchestrator agent (scripts/aetheus-prod.ps1).'; $_ })
    }
    'confirm-f-refused-by-person' { $case.Stage = 'Confirm'; $case.Gate = 'rejected'; $case.Grade = 'F'; $case.Approvals = @($byPerson + @{} | ForEach-Object { $_.status = 'Rejected'; $_ }) }
    'release-fast' { $case.Stage = 'Confirm'; $case.Gate = $null; $case.Release = $false; $case.Yaml = "variables:`n  AETHEUS_CANDIDATE_VERSION: c-abc`n" }
    'release-fast-red' {
        $case.Stage = 'Confirm'; $case.Gate = $null; $case.Release = $false; $case.Yaml = "variables:`n  AETHEUS_CANDIDATE_VERSION: c-abc`n"
        $case.Steps = @(@{ stageName = 'Tests'; stageOrder = 1; stepName = 'Unit tests'; status = 'Success'; isRejected = $true })
    }
    'refused' { $case.Gate = 'rejected'; $case.Grade = 'F' }
    'status' { $case.Approvals = @(@{ id = 77; stageName = $ProjectStage; status = 'Pending'; resolvedByUserId = $null; comments = $null; requestedAt = $null }) }
    'status-red' {
        $many = @(1..19 | ForEach-Object { "Zz.Bulk.Test$_" }) -join ', '
        $case.Steps = @(
            @{ stageName = 'Tests'; stageOrder = 1; stepName = 'Unit tests'; status = 'Success'; isRejected = $true
                outputVariables = @{ UNIT_TEST_GATE_STATUS = '1'; UNIT_TEST_FAILED_TESTS = 'Zz.Unit.IsRed, Zz.Unit.IsRedToo, +4 more' } },
            @{ stageName = 'Tests'; stageOrder = 1; stepName = 'Gate'; status = 'Success'; isRejected = $true
                outputVariables = @{ UNIT_TEST_GATE_STATUS = '1'; UNIT_TEST_FAILED_TESTS = 'Zz.Unit.IsRed, Zz.Unit.IsRedToo, +4 more' } },
            @{ stageName = 'QA'; stageOrder = 2; stepName = 'Browser tests'; status = 'Success'; isRejected = $true
                outputVariables = @{ QA_CURRENT_E2E_GATE_STATUS = '1'; QA_CURRENT_E2E_FAILED_TESTS = $many } },
            @{ stageName = 'QA'; stageOrder = 2; stepName = 'Integration'; status = 'Success'; isRejected = $false
                outputVariables = @{ QA_CURRENT_INTEGRATION_GATE_STATUS = '0'; QA_CURRENT_INTEGRATION_FAILED_TESTS = 'Zz.Stale.WasRed' } })
    }
    default { throw "harness: unknown scenario $Scenario" }
}

$ended = $Scenario -in 'refused', 'status', 'status-red'
$script:Reads = 0

function ConvertTo-Answer($Value) { ConvertFrom-Json (ConvertTo-Json -InputObject $Value -Depth 10) -NoEnumerate }

function Invoke-AetheusApi {
    param([Parameter(Mandatory)][string]$Path, [string]$Method = 'GET', $Body)
    if ($Method -ne 'GET') { Write-Host "WRITE: $Method $Path"; return [pscustomobject]@{ status = 'Approved' } }
    if ($Path -eq '/api/pipelines/approvals/pending') {
        if ($ended -or $script:Reads -gt 1) { return , @() }
        return , @([pscustomobject]@{ approvalId = 77; pipelineRunId = $Run; pipelineName = 'zz-deploy-prod'; pipelineRunNumber = 12; stageName = $case.Stage })
    }
    if ($Path -eq "/api/pipelines/runs/$Run/lineage") { return [pscustomobject]@{ downstream = @() } }
    if ($Path -eq "/api/pipelines/runs/$Run/approvals") { return , (ConvertTo-Answer @($case.Approvals)) }
    if ($Path -ne "/api/Pipelines/runs/$Run") { throw "harness: no answer scripted for $Method $Path" }
    $script:Reads++
    $variables = @{}
    if ($case.Variables) { $variables.BUILD_PROJECTNAME = 'zz-project' }
    if ($case.Gate) { $variables.RELEASE_GATE_STATUS = $case.Gate; $variables.RELEASE_GATE_GRADE = $case.Grade; $variables.RELEASE_GATE_APPROVAL = 'required' }
    $release = if ($case.Release) { @{ releaseId = 9; version = 'c-abc'; status = 'Published' } } else { $null }
    if ($case.Recorded) { $release += $case.Recorded }
    ConvertTo-Answer @{
        id = $Run; pipelineName = 'zz-deploy-prod'; buildNumber = 12; branchName = 'develop'; commitHash = 'abcdef0123456789'
        startedAt = $null; completedAt = $null; waitingReason = $null; cancellationReason = $null; cancelledBy = $null
        status = $(if ($script:Reads -gt 1 -or $ended) { 'Success' } else { 'Running' })
        resultRefused = ($Scenario -in 'refused', 'status-red'); gateGrade = 'F'; deployedRelease = $release
        resolvedVariables = $variables; parameters = @{}; yamlSnapshot = $case.Yaml
        warnings = @('problem:{"code":"X","english":"Version 1.0.5 is already published."}')
        steps = @($case.Steps | ForEach-Object {
                @{ stageName = $_.stageName; stageOrder = $_.stageOrder; stepName = $_.stepName; status = $_.status; isRejected = $_.isRejected
                    order = 1; serverName = $null; taskId = $null; exitCode = 0; failureReason = $null; triggeredRunId = $null
                    outputVariables = $(if ($_.ContainsKey('outputVariables')) { $_.outputVariables } else { @{} }) }
            })
        # The run never carries its approvals: they are on their own route.
        approvals = @(); triggeredRuns = @(); stageDependencies = $null; error = $null
    }
}

if ($Scenario -like 'status*') { Show-RunStatus } else { Invoke-Watch }
