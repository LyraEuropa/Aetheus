# SPDX-License-Identifier: EUPL-1.2
# SPDX-FileCopyrightText: 2026 Aetheus contributors
<#
.SYNOPSIS
    Drives the production Aetheus from an agent: pipelines, launch, status, approvals, watch, health probes, and the
    onboarding of a project (projects, grades, findings, repositories, migration, pipelines).
.DESCRIPTION
    One front door for the REST calls of docs/self-deploy-guide.md ("Deployer depuis un agent"), so an unattended
    agent deploys without hand-written requests and never lets the 7-minute Confirm of aetheus-deploy-prod expire.

      pipelines [-Filter text]                                id, name and project of every readable pipeline
      run -Pipeline <id|name> [-Branch develop] [-Param k=v,k2=v2] [-GateOverride]
                                                              advisory preflight, then launch with a fresh idempotency key
      status -Run <id> [-LogLines 40]                         status, stages, steps, log tail of each failed step
                                                              (-LogLines: lines of that tail, 1 to 20000, default 40)
      approvals [-Run <id>]                                   pending approvals (of one run, or every readable one)
      approve -Approval <id> [-Comment text]                  approves one pending approval
      watch -Run <id> [-AutoApprove] [-TimeoutMinutes 180]    follows the run and every run it starts or chains,
                                                              until they all end; -AutoApprove approves their
                                                              approvals as soon as they appear
      health [-Url <base>]                                    anonymous /health/live and /health/ready probes
      reboot-schedule -Server <id|name>                       the daily reboot Aetheus schedules for that server (O-31)
      set-reboot-schedule -Server <id|name> [-Hour 2] [-Minute 5] [-TimeZone Europe/Paris] [-Disable]
                                                              saves it (enabled unless -Disable); the reboot happens
                                                              only when the Linux host asks for one
      agent-version [-Server <id|name>]                       per server: id, name, OS, reported agent version, latest
                                                              published release, compatibility, last heartbeat and the
                                                              agent update request (every server without -Server)
      agent-update -Server <id|name> [-WhatIf]                queues the agent self-update of that ONE server (never
                                                              update-all); refuses an offline or disabled server and an
                                                              unknown or ambiguous name; -WhatIf prints the request and
                                                              sends nothing (functions in scripts/aetheus-prod-servers.ps1)

    Routes of a server (functions in scripts/aetheus-prod-routes.ps1, runbook in docs/self-deploy-guide.md):
      route-list -Server <id|name> [-RouteHost h1,h2]         Apache virtual hosts (name, port, state, file) and
                                                              certbot certificates, read only
      route-retire -Server <id|name> -RouteHost h1,h2 [-DeleteSite] [-DeleteCertificate] [-WhatIf]
                                                              retires a public route through the typed API: plan,
                                                              DisableSite of each matching site file, optional
                                                              DeleteSite, then optional certbot Delete (never before
                                                              the sites), each agent task awaited, final state re-read;
                                                              refuses aetheus.* and api.aetheus.* hosts, a host with no
                                                              virtual host, and a site file or certificate that also
                                                              serves another host; -WhatIf stops after the plan
      provision -Project <id|name> [-Apply]                   the libraries and vaults the project's pipelines require and it
                                                              lacks (names only); -Apply creates them (key names, values
                                                              empty or generated server-side, never printed), then re-reads
                                                              what remains; without -Apply a read-only dry run
                                                              (functions in scripts/aetheus-prod-provision.ps1)
      template-versions -Name <template> [-Version N] [-Contains text]
                                                              read only: the published versions of a pipeline template
                                                              (latest, date, changelog); -Contains lists the lines of that
                                                              version (the latest without -Version) holding the text
                                                              (functions in scripts/aetheus-prod-templates.ps1)
      pipeline-pin -Pipeline <id|name> -Template <name> -Version N [-PlanOnly]
                                                              moves the 'extends: <name>@old' pin of one STORED pipeline
                                                              definition to @N: shows the changed line, checks the
                                                              template version and the overrides it would orphan, then
                                                              saves through PUT api/Pipelines/{id} and reads it back;
                                                              refuses a repo-backed or read-only imported definition and
                                                              a pipeline without exactly one such pin; -PlanOnly stops
                                                              after the diff
      logs -Run <id> [-Step text] [-LogLines N]                read only: the last -LogLines lines of the log of every step
                                                              of the run whose "stage / step" holds -Step, successful
                                                              steps included (status shows the failed ones only)
                                                              (functions in scripts/aetheus-prod-logs.ps1)
      project-discovery -Project <id|name>                    read-only discovery of what the project deployed on its
                                                              servers (containers, volumes, networks, virtual hosts,
                                                              certificates...), nothing is removed

    Onboarding a project (functions in scripts/aetheus-prod-onboarding.ps1, runbook in docs/self-deploy-guide.md):
      projects [-Filter text]                                 id, name, pipelines count and repository of every project
      grades [-Filter text]                                   grade, open, critical and high findings, last analysis
                                                              (the tiles of the /analysis page)
      repos [-Project <id|name>]                              Aetheus repositories (of one project) with clone URL
      repo-create -Project <id|name> -Name <repo> [-Branch develop] [-Description text]
                                                              creates an Aetheus-hosted repository, prints its clone URL
      repo-push -Repo <id> -Source <url|path> [-Branch develop]
                                                              pushes every branch (-Branch first) and tag of the source
                                                              into the repository, then compares both sides ref by ref
      repo-sync -Repo <id> [-Branch develop]                  fetches now the mirror of an external repository (the
                                                              "Synchroniser" endpoint) instead of waiting for the
                                                              scheduled fetch, then prints the head of -Branch it serves
      project-create -Name <name> [-Repository aetheus|<https url>] [-Branch develop] [-Organization <id>]
                                                              creates the project, with its Aetheus repository or the
                                                              mirror of a public external repository
      project-delete -Project <id|name>                       deletes a dummy project (name starting with zz-) only
      pipelines-register -Project <id|name> [-Branch develop] creates the pipelines of the .pipeline/*.yaml files of
                                                              the project's repository (imports them from a mirror)
      pipelines-copy -From <id|name> -Project <id|name> [-Prefix p] [-SourcePrefix p] [-Only a,b] [-Branch develop] [-PlanOnly]
                                                              copies a project's pipelines like the setup wizard
      findings -Project <id|name> [-Severity High] [-Status Open]
                                                              a project's findings (Open by default): id, severity,
                                                              category, scanner, rule, location, first seen, status

    The PAT is read from -PatFile (default %USERPROFILE%\.aetheus\prod-pat.txt, or AETHEUS_PAT_FILE) and sent only to
    -BaseUrl (default AETHEUS_API_URL, else the production API) as a bearer token. It is never printed; health never
    sends it.

    Exit codes: 0 the command did what it says (watch: every followed run ended Success); 1 API refusal, run not
    successful or unexpected error; 2 wrong arguments; 3 watch timeout; 4 PAT missing, malformed or rejected (401).
.EXAMPLE
    pwsh -NoProfile -File scripts/aetheus-prod.ps1 run -Pipeline aetheus-candidate -Branch develop
.EXAMPLE
    pwsh -NoProfile -File scripts/aetheus-prod.ps1 watch -Run 4567 -AutoApprove
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory, Position = 0)]
    [ValidateSet('pipelines', 'run', 'status', 'logs', 'approvals', 'approve', 'watch', 'health',
        'projects', 'grades', 'repos', 'repo-create', 'repo-push', 'repo-sync', 'project-create', 'project-delete',
        'pipelines-register', 'pipelines-copy', 'findings', 'reboot-schedule', 'set-reboot-schedule',
        'agent-version', 'agent-update', 'template-versions', 'pipeline-pin', 'route-list', 'route-retire', 'project-discovery', 'provision')]
    [string]$Command,

    [string]$Filter,
    [string]$Pipeline,
    [string]$Branch = 'develop',
    [string[]]$Param = @(),
    [switch]$GateOverride,
    [int]$Run,
    [int]$Approval,
    [ValidateLength(1, 500)]
    [string]$Comment = 'Approved by the orchestrator agent (scripts/aetheus-prod.ps1).',
    [switch]$AutoApprove,
    [ValidateRange(1, 1440)]
    [int]$TimeoutMinutes = 180,
    [ValidateRange(5, 300)]
    [int]$PollSeconds = 20,
    # Log lines shown per failed step by status; the API clamps maxLines to 20000.
    [ValidateRange(1, 20000)]
    [int]$LogLines = 40,
    [string]$Url,
    [string]$Project,
    [ValidateLength(1, 100)]
    [string]$Name,
    [ValidateLength(0, 500)]
    [string]$Description,
    [string]$Repository,
    [int]$Organization,
    [int]$Repo,
    [string]$Source,
    [string]$From,
    [ValidatePattern('^[a-z0-9]+(-[a-z0-9]+)*$')]
    [string]$Prefix,
    [ValidatePattern('^[a-z0-9]+(-[a-z0-9]+)*$')]
    [string]$SourcePrefix,
    [string[]]$Only = @(),
    [switch]$PlanOnly,
    # pipeline-pin: the template whose extends pin moves and the version it moves to; template-versions: -Version and
    # -Contains show which lines of that version hold the text.
    [string]$Template,
    [ValidateRange(1, 100000)]
    [int]$Version,
    [string]$Contains,
    # logs: the steps of -Run whose "stage / step" holds this text (every step without it).
    [string]$Step,
    # provision: create what is missing (without it, a read-only dry run).
    [switch]$Apply,
    [ValidateSet('Critical', 'High', 'Medium', 'Low', 'Info', 'None')]
    [string]$Severity,
    [ValidateSet('Open', 'Fixed', 'Accepted', 'FalsePositive', 'Mitigated')]
    [string]$Status = 'Open',
    # reboot-schedule, set-reboot-schedule (O-31): the server by id, name or hostname; the daily time in an IANA zone.
    [string]$Server,
    [ValidateRange(0, 23)]
    [int]$Hour = 2,
    [ValidateRange(0, 59)]
    [int]$Minute = 5,
    [string]$TimeZone = 'Europe/Paris',
    [switch]$Disable,
    # agent-update, route-retire: print the request or the plan it would send, send nothing.
    [switch]$WhatIf,
    # route-list, route-retire: the public host names of the route (a comma separated list is accepted), and what
    # else route-retire removes after disabling the site files.
    [string[]]$RouteHost = @(),
    [switch]$DeleteSite,
    [switch]$DeleteCertificate,
    [string]$BaseUrl = $(if ($env:AETHEUS_API_URL) { $env:AETHEUS_API_URL } else { 'https://api.aetheus.sonytumen.com' }),
    [string]$PatFile = $(if ($env:AETHEUS_PAT_FILE) { $env:AETHEUS_PAT_FILE } else { Join-Path $env:USERPROFILE '.aetheus\prod-pat.txt' })
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

# The current production PAT (ReadWrite, created 2026-11-26) expires on this day; renew it the day before
# (decision 2026-11-26) and update this date with it. Only used for the hint, the server decides.
$KnownPatExpiry = [datetime]::new(2026, 12, 26)
$TerminalStatuses = @('Success', 'Failed', 'Cancelled', 'Partial', 'RolledBack', 'Rejected')
$FailedStepStatuses = @('Failed', 'Timeout')
$ApiBase = $BaseUrl.TrimEnd('/')
$script:PatToken = $null

class AetheusApiException : System.Exception {
    [int]$StatusCode
    [bool]$Transient

    AetheusApiException([string]$message, [int]$statusCode, [bool]$transient) : base($message) {
        $this.StatusCode = $statusCode
        $this.Transient = $transient
    }
}

class AetheusAuthException : System.Exception {
    AetheusAuthException([string]$message) : base($message) {}
}

function Write-Failure([string]$Message) {
    [Console]::Error.WriteLine("aetheus-prod: $Message")
}

function Get-Stamp {
    (Get-Date).ToString('HH:mm:ss')
}

function Format-Time($Value) {
    if ($null -eq $Value) { return '-' }
    $time = if ($Value -is [datetime]) { $Value } else { [datetime]::Parse([string]$Value, [Globalization.CultureInfo]::InvariantCulture) }
    if ($time.Kind -eq [DateTimeKind]::Local) { $time = $time.ToUniversalTime() }
    return $time.ToString('yyyy-MM-dd HH:mm:ss') + ' UTC'
}

function Format-Body([string]$Content) {
    if ([string]::IsNullOrWhiteSpace($Content)) { return '(empty body)' }
    $flat = ($Content -replace '\s+', ' ').Trim()
    if ($flat.Length -gt 1500) { return $flat.Substring(0, 1500) + ' ...' }
    return $flat
}

function Get-PatToken {
    if ($script:PatToken) { return $script:PatToken }
    $renewHint = "Create a ReadWrite personal access token in Aetheus (profile, personal access tokens), save it alone in that file, or pass -PatFile / set AETHEUS_PAT_FILE."
    if (-not (Test-Path -LiteralPath $PatFile -PathType Leaf)) {
        throw [AetheusAuthException]::new("PAT file not found: $PatFile. $renewHint")
    }
    $raw = Get-Content -LiteralPath $PatFile -Raw
    $value = if ($null -eq $raw) { '' } else { $raw.Trim() }
    if (-not $value.StartsWith('aeth_pat_', [StringComparison]::Ordinal)) {
        throw [AetheusAuthException]::new("$PatFile does not hold an Aetheus PAT (no aeth_pat_ prefix; its content is not shown). $renewHint")
    }
    $daysLeft = [int][Math]::Floor(($KnownPatExpiry - (Get-Date).Date).TotalDays)
    if ($daysLeft -le 3) {
        Write-Output "note: the production PAT is known to expire on $($KnownPatExpiry.ToString('yyyy-MM-dd')) ($daysLeft day(s) left); renew it before then." |
            Out-Host
    }
    $script:PatToken = $value
    return $value
}

# Calls the production API with the PAT. Returns the parsed JSON (an empty array stays an empty array, never
# $null or a one-element array), or $null for an empty body. Throws AetheusAuthException on 401 and
# AetheusApiException otherwise, with the HTTP status and the body.
function Invoke-AetheusApi {
    param(
        [Parameter(Mandatory)][string]$Path,
        [string]$Method = 'GET',
        [object]$Body = $null
    )
    $token = Get-PatToken
    $request = @{
        Uri                = "$ApiBase$Path"
        Method             = $Method
        Headers            = @{ Authorization = "Bearer $token"; Accept = 'application/json' }
        SkipHttpErrorCheck = $true
        TimeoutSec         = 100
    }
    if ($null -ne $Body) {
        $request.Body = ConvertTo-Json -InputObject $Body -Depth 10 -Compress
        $request.ContentType = 'application/json'
    }
    try {
        $response = Invoke-WebRequest @request
    }
    catch {
        throw [AetheusApiException]::new("$Method $Path got no answer from ${ApiBase}: $($_.Exception.Message)", 0, $true)
    }
    $status = [int]$response.StatusCode
    $content = if ($response.Content -is [byte[]]) { [Text.Encoding]::UTF8.GetString($response.Content) } else { [string]$response.Content }
    if ($status -eq 401) {
        throw [AetheusAuthException]::new(
            "PAT rejected by $ApiBase (HTTP 401 on $Method $Path): expired (the known one expires $($KnownPatExpiry.ToString('yyyy-MM-dd'))), revoked, or not the production token. File: $PatFile.")
    }
    if ($status -ge 400) {
        $transient = $status -in 408, 429, 502, 503, 504
        throw [AetheusApiException]::new("$Method $Path answered HTTP ${status}: $(Format-Body $content)", $status, $transient)
    }
    if ([string]::IsNullOrWhiteSpace($content)) { return $null }
    $parsed = ConvertFrom-Json -InputObject $content -Depth 64 -NoEnumerate
    return , $parsed
}

function Assert-Argument([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw [System.ArgumentException]::new($Message) }
}

function Get-PipelineList {
    $all = [System.Collections.Generic.List[object]]::new()
    $page = 1
    do {
        $result = Invoke-AetheusApi -Path "/api/Pipelines?page=$page&pageSize=200"
        foreach ($item in $result.items) { $all.Add($item) }
        $page++
    } while ($result.hasNext)
    return , $all.ToArray()
}

function Resolve-PipelineId([string]$Reference) {
    if ($Reference -match '^\d+$') { return [int]$Reference }
    $pipelines = Get-PipelineList
    $exact = @($pipelines | Where-Object { [string]::Equals($_.name, $Reference, [StringComparison]::OrdinalIgnoreCase) })
    if ($exact.Count -eq 1) { return [int]$exact[0].id }
    if ($exact.Count -gt 1) {
        $ids = ($exact | ForEach-Object { "$($_.id) ($($_.projectName))" }) -join ', '
        throw [System.ArgumentException]::new("Several pipelines are named '$Reference': $ids. Pass the id.")
    }
    $close = @($pipelines | Where-Object { $_.name -like "*$Reference*" } | Select-Object -First 10 | ForEach-Object { "$($_.id) $($_.name)" })
    $hint = if ($close.Count -gt 0) { " Close names: $($close -join ', ')." } else { '' }
    throw [System.ArgumentException]::new("No readable pipeline is named '$Reference'.$hint")
}

function ConvertTo-ParameterTable([string[]]$Pairs) {
    $table = [ordered]@{}
    foreach ($pair in $Pairs) {
        # `pwsh -File ... -Param a=1,b=2` delivers one string: split it before each "name=".
        foreach ($entry in ($pair -split ',(?=[A-Za-z_][\w.-]*=)')) {
            if ([string]::IsNullOrWhiteSpace($entry)) { continue }
            $index = $entry.IndexOf('=')
            Assert-Argument ($index -ge 1) "-Param expects name=value, got '$entry'."
            $table[$entry.Substring(0, $index).Trim()] = $entry.Substring($index + 1)
        }
    }
    return $table
}

function Show-PipelineList {
    $pipelines = Get-PipelineList
    if ($Filter) {
        $pipelines = @($pipelines | Where-Object { $_.name -like "*$Filter*" -or ($null -ne $_.projectName -and $_.projectName -like "*$Filter*") })
    }
    if ($pipelines.Count -eq 0) {
        Write-Output 'none'
        return
    }
    Write-Output ('{0,6}  {1,-45} {2}' -f 'Id', 'Name', 'Project')
    foreach ($item in ($pipelines | Sort-Object -Property name)) {
        $project = if ($item.projectName) { $item.projectName } else { '-' }
        Write-Output ('{0,6}  {1,-45} {2}' -f $item.id, $item.name, $project)
    }
    Write-Output "$($pipelines.Count) pipeline(s)"
}

function Invoke-PipelineLaunch {
    Assert-Argument (-not [string]::IsNullOrWhiteSpace($Pipeline)) 'run needs -Pipeline <id|name>.'
    $pipelineId = Resolve-PipelineId $Pipeline
    $parameters = ConvertTo-ParameterTable $Param
    $branchQuery = [Uri]::EscapeDataString($Branch)

    $preflight = Invoke-AetheusApi -Method POST -Path "/api/Pipelines/$pipelineId/preflight?sourceBranch=$branchQuery" -Body @{ parameters = $parameters }
    Write-Output "Preflight of pipeline $pipelineId on ${Branch}:"
    foreach ($stage in $preflight.stages) {
        $owner = if ($stage.pipelineName) { "$($stage.pipelineName) / " } else { '' }
        if ($stage.resolved) {
            $pending = if ($stage.agentUpdatePending) { ' (waits for its agent update)' } else { '' }
            Write-Output "  ok          $owner$($stage.stageName) -> $($stage.serverName)$pending"
        }
        else {
            Write-Output "  unresolved  $owner$($stage.stageName): $($stage.reason)"
        }
    }
    foreach ($warning in $preflight.warnings) { Write-Output "  warning: $warning" }
    foreach ($gate in $preflight.gateWarnings) { Write-Output "  gate: $(ConvertTo-Json -InputObject $gate -Compress -Depth 5)" }
    # The preflight above is advisory (it previews child pipelines without their runtime outputs); the run
    # endpoint repeats the blocking checks and refuses within seconds, with its reason, when one fails.

    $body = [ordered]@{
        parameters     = $parameters
        sourceBranch   = $Branch
        idempotencyKey = "agent-$pipelineId-$([guid]::NewGuid().ToString('N'))"
    }
    if ($GateOverride) { $body.gateOverride = $true }
    $runDto = Invoke-AetheusApi -Method POST -Path "/api/Pipelines/$pipelineId/run" -Body $body
    Write-Output "Launched $($runDto.pipelineName) #$($runDto.buildNumber) on ${Branch}: $($runDto.status)"
    Write-Output "Run id: $($runDto.id)"
}

function Get-StageState($Steps) {
    $statuses = @($Steps | ForEach-Object { [string]$_.status })
    $blocking = @($Steps | Where-Object { $_.status -in $FailedStepStatuses -and -not $_.continueOnError -and -not $_.isAdvisory })
    if ($blocking.Count -gt 0) { return 'Failed' }
    if (@($statuses | Where-Object { $_ -in 'Running', 'Assigned' }).Count -gt 0) { return 'Running' }
    if (@($statuses | Where-Object { $_ -notin 'Success', 'Skipped' }).Count -eq 0) {
        if (@($statuses | Where-Object { $_ -ne 'Skipped' }).Count -eq 0) { return 'Skipped' }
        return 'Success'
    }
    if ($statuses -contains 'Cancelled') { return 'Cancelled' }
    if (@($statuses | Where-Object { $_ -in $FailedStepStatuses }).Count -gt 0) { return 'Partial' }
    return 'Pending'
}

# Stages in the order the run lists their steps, each with its derived state.
function Get-StageList($RunDto) {
    $order = [System.Collections.Generic.List[string]]::new()
    $byStage = @{}
    foreach ($step in $RunDto.steps) {
        $name = [string]$step.stageName
        if (-not $byStage.ContainsKey($name)) {
            $byStage[$name] = [System.Collections.Generic.List[object]]::new()
            $order.Add($name)
        }
        $byStage[$name].Add($step)
    }
    $stages = foreach ($name in $order) {
        [pscustomobject]@{ Name = $name; State = (Get-StageState $byStage[$name].ToArray()); Steps = $byStage[$name].ToArray() }
    }
    return , @($stages)
}

function Get-FailureReason($RunDto) {
    $failed = @($RunDto.steps | Where-Object { $_.status -in $FailedStepStatuses -and -not $_.continueOnError -and -not $_.isAdvisory })
    if ($failed.Count -gt 0) {
        $step = $failed[0]
        $reason = if ($step.failureReason) { $step.failureReason } else { "exit code $($step.exitCode)" }
        return "$($step.stageName) / $($step.stepName): $reason"
    }
    if ($RunDto.cancellationReason) { return "cancelled: $($RunDto.cancellationReason)" }
    if ($RunDto.waitingReason) { return $RunDto.waitingReason }
    return $null
}

# Runs this run started through a trigger step, then the runs chained after it (on_success, lineage).
function Get-ChildRunList($RunDto) {
    $children = [System.Collections.Generic.List[object]]::new()
    foreach ($step in $RunDto.steps) {
        if ($null -ne $step.triggeredRunId) {
            $children.Add([pscustomobject]@{ RunId = [int]$step.triggeredRunId; Via = "step $($step.stageName) / $($step.stepName)" })
        }
    }
    $lineage = Invoke-AetheusApi -Path "/api/pipelines/runs/$($RunDto.id)/lineage"
    foreach ($link in $lineage.downstream) {
        $children.Add([pscustomobject]@{ RunId = [int]$link.runId; Via = "chained after run $($RunDto.id) ($($link.pipelineName) #$($link.buildNumber))" })
    }
    return , $children.ToArray()
}

function Show-RunStatus {
    Assert-Argument ($Run -gt 0) 'status needs -Run <id>.'
    $runDto = Invoke-AetheusApi -Path "/api/Pipelines/runs/$Run"
    $commit = if ($runDto.commitHash) { ([string]$runDto.commitHash).Substring(0, [Math]::Min(10, ([string]$runDto.commitHash).Length)) } else { '-' }
    Write-Output "Run $($runDto.id)  $($runDto.pipelineName) #$($runDto.buildNumber)  $($runDto.status)"
    Write-Output "  branch $($runDto.branchName) @ $commit  started $(Format-Time $runDto.startedAt)  ended $(Format-Time $runDto.completedAt)"
    if ($runDto.waitingReason) { Write-Output "  waiting: $($runDto.waitingReason)" }
    if ($runDto.cancellationReason) { Write-Output "  cancelled by $($runDto.cancelledBy): $($runDto.cancellationReason)" }

    $stages = Get-StageList $runDto
    Write-Output 'Stages:'
    foreach ($stage in $stages) {
        Write-Output ('  {0,-10} {1}' -f $stage.State, $stage.Name)
        if ($stage.State -in 'Success', 'Skipped') { continue }
        foreach ($step in $stage.Steps) {
            $where = if ($step.serverName) { " on $($step.serverName)" } else { '' }
            $task = if ($null -ne $step.taskId) { ", task $($step.taskId)" } else { '' }
            Write-Output ('      {0,-10} {1}{2}{3}' -f $step.status, $step.stepName, $where, $task)
        }
    }

    $pending = @($runDto.approvals | Where-Object { $_.status -eq 'Pending' })
    if ($pending.Count -eq 0) { Write-Output 'Pending approvals: none' }
    foreach ($item in $pending) {
        Write-Output "Pending approval $($item.id): stage $($item.stageName), requested $(Format-Time $item.requestedAt)"
    }

    $children = Get-ChildRunList $runDto
    foreach ($child in $children) { Write-Output "Started run $($child.RunId) ($($child.Via))" }

    $failed = @($runDto.steps | Where-Object { $_.status -in $FailedStepStatuses } | Select-Object -First 3)
    foreach ($step in $failed) {
        Write-Output "Failed: $($step.stageName) / $($step.stepName) (exit $($step.exitCode)): $($step.failureReason)"
        if ($null -eq $step.taskId) { continue }
        $logs = Invoke-AetheusApi -Path "/api/logs/task/$($step.taskId)?maxLines=$LogLines"
        Write-Output "  last $(@($logs).Count) log line(s) of task $($step.taskId):"
        foreach ($line in $logs) { Write-Output "  | $($line.message)" }
    }
}

function Show-PendingApproval {
    if ($Run -gt 0) {
        $items = @(Invoke-AetheusApi -Path "/api/pipelines/runs/$Run/approvals" | ForEach-Object { $_ } | Where-Object { $_.status -eq 'Pending' })
        if ($items.Count -eq 0) {
            Write-Output 'none'
            return
        }
        foreach ($item in $items) {
            Write-Output "approval $($item.id)  run $($item.pipelineRunId) #$($item.pipelineRunNumber)  stage $($item.stageName)  requested $(Format-Time $item.requestedAt)"
        }
        return
    }
    $pending = Invoke-AetheusApi -Path '/api/pipelines/approvals/pending'
    if ($pending.Count -eq 0) {
        Write-Output 'none'
        return
    }
    foreach ($item in $pending) {
        $environment = if ($item.environmentName) { "  environment $($item.environmentName)" } else { '' }
        Write-Output "approval $($item.approvalId)  run $($item.pipelineRunId) #$($item.pipelineRunNumber)  $($item.pipelineName)  stage $($item.stageName)$environment  requested $(Format-Time $item.requestedAt)"
    }
}

function Approve-PipelineApproval([int]$ApprovalId, [string]$Text) {
    return Invoke-AetheusApi -Method POST -Path "/api/pipelines/approvals/$ApprovalId/decide" -Body @{ decision = 'Approved'; comments = $Text }
}

function Invoke-ApproveCommand {
    Assert-Argument ($Approval -gt 0) 'approve needs -Approval <id>.'
    $result = Approve-PipelineApproval $Approval $Comment
    Write-Output "approval $($result.id) of run $($result.pipelineRunId) (stage $($result.stageName)): $($result.status)"
    if ($result.status -ne 'Approved') {
        throw [AetheusApiException]::new("approval $Approval is $($result.status), not Approved.", 0, $false)
    }
}

function Sync-WatchedRun($State, $RunDto) {
    $label = "run $($RunDto.id) $($RunDto.pipelineName) #$($RunDto.buildNumber)"
    $State.Label = $label
    $status = [string]$RunDto.status
    if ($status -ne $State.Status) {
        $why = if ($RunDto.waitingReason) { " ($($RunDto.waitingReason))" } else { '' }
        $previous = if ($State.Status) { $State.Status } else { 'new' }
        Write-Output "$(Get-Stamp) $label`: $previous -> $status$why"
        $State.Status = $status
    }
    foreach ($stage in (Get-StageList $RunDto)) {
        $known = $State.Stages[$stage.Name]
        if ($stage.State -ne $known) {
            if ($null -ne $known -or $stage.State -ne 'Pending') {
                Write-Output "$(Get-Stamp)   $label stage $($stage.Name): $(if ($known) { $known } else { 'new' }) -> $($stage.State)"
            }
            $State.Stages[$stage.Name] = $stage.State
        }
    }
    $State.Terminal = $status -in $TerminalStatuses
    $State.Reason = Get-FailureReason $RunDto
}

function Initialize-WatchState {
    [pscustomobject]@{ Status = $null; Label = $null; Stages = @{}; Terminal = $false; Reason = $null; ChecksAfterEnd = 0 }
}

function Invoke-Watch {
    Assert-Argument ($Run -gt 0) 'watch needs -Run <id>.'
    $deadline = (Get-Date).AddMinutes($TimeoutMinutes)
    $runs = [ordered]@{}
    $runs[[string]$Run] = Initialize-WatchState
    $decided = [System.Collections.Generic.HashSet[int]]::new()
    $announced = [System.Collections.Generic.HashSet[int]]::new()
    $outageSince = $null
    $mode = if ($AutoApprove) { 'approving every approval of these runs' } else { 'approvals are reported, not decided' }
    Write-Output "$(Get-Stamp) watching run $Run every $PollSeconds s for at most $TimeoutMinutes min; $mode."

    while ($true) {
        try {
            foreach ($key in @($runs.Keys)) {
                $state = $runs[$key]
                # A finished run is read twice more so a run chained after its end (on_success) is still seen.
                if ($state.Terminal -and $state.ChecksAfterEnd -ge 2) { continue }
                $runDto = Invoke-AetheusApi -Path "/api/Pipelines/runs/$key"
                Sync-WatchedRun $state $runDto
                foreach ($child in (Get-ChildRunList $runDto)) {
                    $childKey = [string]$child.RunId
                    if ($runs.Contains($childKey)) { continue }
                    $runs[$childKey] = Initialize-WatchState
                    Write-Output "$(Get-Stamp) following run $childKey ($($child.Via))"
                }
                if ($state.Terminal) { $state.ChecksAfterEnd++ }
            }

            $pending = Invoke-AetheusApi -Path '/api/pipelines/approvals/pending'
            foreach ($item in $pending) {
                $approvalId = [int]$item.approvalId
                if (-not $runs.Contains([string]$item.pipelineRunId)) { continue }
                $what = "approval $approvalId ($($item.pipelineName) #$($item.pipelineRunNumber), stage $($item.stageName))"
                if (-not $AutoApprove) {
                    if ($announced.Add($approvalId)) {
                        Write-Output "$(Get-Stamp) $what is waiting; decide it with: approve -Approval $approvalId"
                    }
                    continue
                }
                if ($decided.Contains($approvalId)) { continue }
                try {
                    $result = Approve-PipelineApproval $approvalId 'Auto-approved by scripts/aetheus-prod.ps1 watch -AutoApprove (orchestrator agent).'
                    Write-Output "$(Get-Stamp) $what decided: $($result.status)"
                    [void]$decided.Add($approvalId)
                }
                catch [AetheusApiException] {
                    if ($_.Exception.StatusCode -ne 409) { throw }
                    Write-Output "$(Get-Stamp) $what was already decided: $($_.Exception.Message)"
                    [void]$decided.Add($approvalId)
                }
            }

            if ($null -ne $outageSince) {
                Write-Output "$(Get-Stamp) the API answers again (unreachable for $([int]((Get-Date) - $outageSince).TotalSeconds) s)."
                $outageSince = $null
            }
        }
        catch [AetheusApiException] {
            # A blue-green swap, the backend restart of a deployment or the nightly VPS reboot (about 02:05
            # Paris) cut the API for a while; that is not the run's outcome, so keep polling until the timeout.
            if (-not $_.Exception.Transient) { throw }
            if ($null -eq $outageSince) {
                $outageSince = Get-Date
                Write-Output "$(Get-Stamp) API unreachable, still polling: $($_.Exception.Message)"
            }
        }

        $open = @($runs.Values | Where-Object { -not $_.Terminal -or $_.ChecksAfterEnd -lt 2 })
        if ($open.Count -eq 0) { break }
        if ((Get-Date) -ge $deadline) {
            $active = ($runs.GetEnumerator() | Where-Object { -not $_.Value.Terminal } | ForEach-Object { "$($_.Key) ($($_.Value.Status))" }) -join ', '
            Write-Failure "watch timed out after $TimeoutMinutes min; still active: $active."
            exit 3
        }
        Start-Sleep -Seconds $PollSeconds
    }

    $summary = ($runs.Values | ForEach-Object { "$($_.Label): $($_.Status)" }) -join '; '
    $unsuccessful = @($runs.Values | Where-Object { $_.Status -ne 'Success' })
    if ($unsuccessful.Count -eq 0) {
        Write-Output "FINAL Success: $summary"
        return
    }
    $first = $unsuccessful[0]
    $reason = if ($first.Reason) { ": $($first.Reason)" } else { '' }
    Write-Output "FINAL $($first.Status): $($first.Label) ended $($first.Status)$reason | all: $summary"
    exit 1
}

function Invoke-Health {
    $base = if ($Url) { $Url.TrimEnd('/') } else { $ApiBase }
    Assert-Argument ($base -match '^https?://') "health needs an http(s) base address, got '$base'."
    $healthy = $true
    foreach ($probe in '/health/live', '/health/ready') {
        $watch = [System.Diagnostics.Stopwatch]::StartNew()
        try {
            $response = Invoke-WebRequest -Uri "$base$probe" -SkipHttpErrorCheck -TimeoutSec 30
            $code = [int]$response.StatusCode
            $text = Format-Body ([string]$response.Content)
        }
        catch {
            $code = 0
            $text = "no answer: $($_.Exception.Message)"
        }
        Write-Output "$base$probe -> HTTP $code $text ($($watch.ElapsedMilliseconds) ms)"
        if ($code -ne 200) { $healthy = $false }
    }
    if (-not $healthy) {
        Write-Failure "$base is not healthy."
        exit 1
    }
}

. (Join-Path $PSScriptRoot 'aetheus-prod-onboarding.ps1')
# Resolve-ServerId (used by the reboot commands below too), agent-version and agent-update.
. (Join-Path $PSScriptRoot 'aetheus-prod-servers.ps1')
# route-list, route-retire and project-discovery (they use Resolve-ServerId and Resolve-Project).
. (Join-Path $PSScriptRoot 'aetheus-prod-routes.ps1')
# provision (uses Resolve-Project).
. (Join-Path $PSScriptRoot 'aetheus-prod-provision.ps1')
# template-versions and pipeline-pin (use Resolve-PipelineId, Get-AllPage and Get-RepositoryList).
. (Join-Path $PSScriptRoot 'aetheus-prod-templates.ps1')
# logs (uses Invoke-AetheusApi).
. (Join-Path $PSScriptRoot 'aetheus-prod-logs.ps1')

# --- O-31: the daily reboot Aetheus schedules for a server (read, set). Kept apart from the pipeline commands. ---------

function Write-RebootSchedule($Schedule) {
    Write-Output ("Server {0} ({1}): {2} at {3:D2}:{4:D2} {5}, version {6}, updated {7} by {8}" -f $Schedule.serverId,
        $Schedule.serverName, $(if ($Schedule.enabled) { 'enabled' } else { 'disabled' }), [int]$Schedule.hour,
        [int]$Schedule.minute, $Schedule.timeZoneId, $Schedule.version, (Format-Time $Schedule.updatedAtUtc), $Schedule.updatedBy)
    Write-Output "  next occurrence: $(Format-Time $Schedule.nextRunUtc)"
    Write-Output "  last outcome: $($Schedule.lastOutcome) at $(Format-Time $Schedule.lastOutcomeAtUtc), skip reason $($Schedule.skipReason), detail: $($Schedule.outcomeDetail)"
    Write-Output "  agent can reboot (host.reboot capability): $($Schedule.agentCanReboot)"
}

function Show-RebootSchedule {
    $serverId = Resolve-ServerId $Server
    $schedule = Invoke-AetheusApi -Path "/api/servers/$serverId/reboot-schedule"
    if ($null -eq $schedule) {
        Write-Output "Server ${serverId}: no reboot scheduled by Aetheus."
        return
    }
    Write-RebootSchedule $schedule
}

function Set-RebootSchedule {
    $serverId = Resolve-ServerId $Server
    $body = @{ hour = $Hour; minute = $Minute; timeZoneId = $TimeZone; enabled = (-not $Disable) }
    Write-RebootSchedule (Invoke-AetheusApi -Path "/api/servers/$serverId/reboot-schedule" -Method 'PUT' -Body $body)
}

try {
    switch ($Command) {
        'projects' { Show-ProjectList }
        'grades' { Show-GradeList }
        'repos' { Show-RepositoryList }
        'repo-create' { Invoke-RepositoryCreate }
        'repo-push' { Invoke-RepositoryPush }
        'repo-sync' { Invoke-RepositorySync }
        'project-create' { Invoke-ProjectCreate }
        'project-delete' { Invoke-ProjectDelete }
        'pipelines-register' { Invoke-PipelineRegister }
        'pipelines-copy' { Invoke-PipelineCopy }
        'findings' { Show-FindingList }
        'pipelines' { Show-PipelineList }
        'run' { Invoke-PipelineLaunch }
        'status' { Show-RunStatus }
        'approvals' { Show-PendingApproval }
        'approve' { Invoke-ApproveCommand }
        'watch' { Invoke-Watch }
        'health' { Invoke-Health }
        'reboot-schedule' { Show-RebootSchedule }
        'set-reboot-schedule' { Set-RebootSchedule }
        'agent-version' { Show-AgentVersion }
        'agent-update' { Invoke-AgentUpdate }
        'route-list' { Show-RouteList }
        'route-retire' { Invoke-RouteRetire }
        'project-discovery' { Show-ProjectDiscovery }
        'provision' { Invoke-Provision }
        'template-versions' { Show-TemplateVersion }
        'pipeline-pin' { Invoke-PipelinePin }
        'logs' { Show-StepLog }
    }
}
catch [AetheusAuthException] {
    Write-Failure $_.Exception.Message
    exit 4
}
catch [System.ArgumentException] {
    Write-Failure $_.Exception.Message
    exit 2
}
catch [AetheusApiException] {
    Write-Failure $_.Exception.Message
    exit 1
}
catch {
    Write-Failure "unexpected error: $($_.Exception.Message) ($($_.InvocationInfo.PositionMessage -replace '\s+', ' '))"
    exit 1
}
