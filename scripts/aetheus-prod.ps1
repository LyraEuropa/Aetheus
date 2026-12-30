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
      run -Pipeline <id|name> [-Branch develop] [-Param k=v,k2=v2] [-GateOverride] [-WhatIf]
                                                              advisory preflight, then launch with a fresh idempotency key;
                                                              -GateOverride asks to deploy the release despite the Gate;
                                                              -WhatIf launches nothing and sends no POST: it prints the
                                                              pipeline, the branch, the parameters and what the server's
                                                              readiness check finds (runners, libraries, vaults, files, on
                                                              the branch that check reads). The server chosen for each stage
                                                              is only known by the preflight, a POST: it is not shown
      status -Run <id> [-LogLines 40]                         status, stages, steps, log tail of each failed step
                                                              (-LogLines: lines of that tail, 1 to 20000, default 40)
      approvals [-Run <id>]                                   pending approvals (of one run, or every readable one)
      approve -Approval <id> [-Comment text]                  approves one pending approval
      watch -Run <id> [-AutoApprove] [-TimeoutMinutes 180] [-PollSeconds 20]
                                                              follows the run and every run it starts or chains,
                                                              until they all end; -AutoApprove approves their
                                                              approvals as soon as they appear, except those of a
                                                              release rejected, graded F or without a known verdict
                                                              (only the stage Confirm is approved then, once someone
                                                              approved that release in the run); exit 5 when every run
                                                              succeeded but one is graded F (its result is refused)
      health [-Url <base>]                                    anonymous /health/live and /health/ready probes
      reboot-schedule -Server <id|name>                       the daily reboot Aetheus schedules for that server (O-31)
      set-reboot-schedule -Server <id|name> [-Hour 2] [-Minute 5] [-TimeZone Europe/Paris] [-Disable]
                                                              saves it (enabled unless -Disable); the reboot happens
                                                              every day, as soon as nothing runs on the server
      agent-version [-Server <id|name>]                       per server: id, name, OS, reported agent version, latest
                                                              published release, compatibility, last heartbeat and the
                                                              agent update request (every server without -Server)
      ssh-config -Server <id|name>                            read only: the SSH report the server's agent stored
                                                              (PasswordAuthentication, PermitRootLogin,
                                                              AuthorizedKeysFile, unreadable files, key count per
                                                              login user, dates, 5 most recent changes)
      agent-update -Server <id|name> [-WhatIf]                queues the agent self-update of that ONE server (never
                                                              update-all); refuses an offline or disabled server and an
                                                              unknown or ambiguous name; -WhatIf prints the request and
                                                              sends nothing (functions in scripts/aetheus-prod-servers.ps1)
      pipeline-runner -Server <id|name> [-Enable|-Disable] [-WhatIf]
                                                              the "pipeline runner" switch of that server: shows its state
                                                              and the active runs that use the server; -Disable keeps every
                                                              new pipeline step away from it and is refused while such a run
                                                              is active (it is named); the state is read again after the
                                                              change; -WhatIf prints the request and sends nothing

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
      library-get -Library <id|name> [-Project <id|name>] [-Key k]
                                                              read only: the entries of one variable library (a name that
                                                              several libraries share needs -Project or the id); the value of
                                                              a key whose name looks like a secret is shown masked
      library-set -Library <id|name> [-Project <id|name>] -Key k -Value v [-WhatIf]
                                                              creates or updates ONE entry of a variable library with a
                                                              NON-SECRET value (an empty string is a value), then re-reads
                                                              it; refuses a name that is only a vault and a key whose name
                                                              looks like a secret (password, secret, token, credential,
                                                              passphrase, private/api/access/signing key): secrets live in
                                                              a vault; -WhatIf prints the plan, sends nothing; an unchanged
                                                              value sends nothing (functions in scripts/aetheus-prod-libraries.ps1)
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
      logs -Run <id> [-Step text] [-LogLines N]                read only: the last -LogLines lines (1 to 20000, default 40)
                                                              of the log of every step of the run whose "stage / step"
                                                              holds -Step (every step without it), successful steps included
                                                              (status shows the failed ones only); each line is
                                                              "  | <date> <time> UTC | <message>", always in UTC
                                                              (functions in scripts/aetheus-prod-logs.ps1)
      project-discovery -Project <id|name>                    read-only discovery of what the project deployed on its
                                                              servers (containers, volumes, networks, virtual hosts,
                                                              certificates...), nothing is removed

    Renaming (functions in scripts/aetheus-prod-rename.ps1, runbook in docs/runbooks/renommer-projet-pipeline.md):
      project-rename -Project <id> -Name <new> [-WhatIf]      one PUT with every other field as read, then a re-read that
                                                              lists what differs; prints the libraries and vaults named
                                                              after the project's slug, to rename right after it
      pipeline-rename -Pipeline <id> -Name <new> [-Rename old=new,old2=new2] [-WhatIf]
                                                              same, history kept; -Rename also replaces whole pipeline
                                                              names in its definition (its own name:, the pipelines it
                                                              starts); a repository-backed definition is committed there
      apps [-Project <id|name>]                               read only: the supervised applications (id, project, name)
      app-rename -App <id> -Name <new> [-WhatIf]              same, its ingest key and history kept
      library-rename -Library <id> -Name <new> [-WhatIf]      same, entries untouched
      vault-rename -Vault <id> -Name <new> [-WhatIf]          same, secrets never read nor written; refuses an analytics
                                                              vault, whose name is stored on the monitored application
      repo-repoint -Project <id> -Repository <https url> [-Branch main] [-Only id,id] [-WhatIf]
                                                              the external repository of a project moved: its mirror reads
                                                              the new address in place, history kept; -Branch moves the
                                                              pipelines whose branch the new repository lacks (and -Only)
      pipeline-source -Pipeline <id> -Repo <id> [-Branch develop] [-WhatIf]
                                                              the pipeline reads that repository of its project; its id, file
                                                              path, triggers and every other setting stay, its branch too
                                                              without -Branch; refuses
                                                              while one of its runs is not over. Aetheus commits its
                                                              definition in a hosted repository: pull it afterwards
      repo-detach -Project <id> -Repo <id> [-WhatIf] [-AcceptMissingTags] [-ConfirmName <project name>]
                                                              NO WAY BACK: deletes the project's mirror for the hosted
                                                              repository -Repo, which becomes the project's source even
                                                              beside an older one. Synchronizes the mirror first, then
                                                              refuses when that fails, while a pipeline does not name
                                                              another repository, when a branch or a tag of the mirror is
                                                              not whole in -Repo (-AcceptMissingTags accepts the tags) or
                                                              a run is not over; prints what is lost, the references it
                                                              does not compare, and the folder the server could not
                                                              delete. Sends nothing without -ConfirmName

    Onboarding a project (functions in scripts/aetheus-prod-onboarding.ps1, runbook in docs/self-deploy-guide.md):
      projects [-Filter text]                                 id, name, pipelines count and repository of every project
      grades [-Filter text]                                   grade, open, critical and high findings, last analysis
                                                              (the tiles of the /analysis page)
      repos [-Project <id|name>]                              Aetheus repositories (of one project) with clone URL
      repo-create -Project <id|name> -Name <repo> [-Branch develop] [-Description text] [-WhatIf]
                                                              creates an Aetheus-hosted repository, prints its clone URL
      repo-push -Repo <id> -Source <url|path> [-Branch develop] [-WhatIf]
                                                              pushes every branch (-Branch first) and tag of the source
                                                              into the repository, then compares both sides ref by ref;
                                                              -WhatIf lists them and pushes nothing
      repo-sync -Repo <id> [-Branch develop]                  fetches now the mirror of an external repository (the
                                                              "Synchroniser" endpoint) instead of waiting for the
                                                              scheduled fetch, then prints the head of -Branch it serves
      project-create -Name <name> [-Repository aetheus|<https url>] [-Branch develop] [-Organization <id>] [-Description text]
                                                              creates the project, with its Aetheus repository or the
                                                              mirror of a public external repository; -Organization is
                                                              required when the platform has several organizations
      project-delete -Project <id|name>                       deletes a dummy project (name starting with zz-) only
      project-nuget -Project <id|name> [-Name <package id>|-Disable] [-WhatIf]
                                                              the package a library project publishes on nuget.org, whose
                                                              latest stable version the project shows; without -Name nor
                                                              -Disable it only shows it
      pipelines-register -Project <id|name> [-Branch develop] creates the pipelines of the .pipeline/*.yaml files of
                                                              the project's repository (imports them from a mirror)
      pipelines-copy -From <id|name> -Project <id|name> [-Prefix p] [-SourcePrefix p] [-Only a,b] [-Branch develop] [-PlanOnly]
                                                              copies a project's pipelines like the setup wizard
      findings -Project <id|name> [-Severity High] [-Status Open]
                                                              a project's findings (Open by default): id, severity,
                                                              category, scanner, rule, location, first seen, status
      finding-accept -Project <id|name> -Finding <id[,id...]> -Text "<reason>" [-WhatIf]
                                                              records an accepted risk on open findings of that project,
                                                              only what the user decided (the reason, 10 to 2000
                                                              characters, gives the date of the decision); one id that
                                                              is not open there, is Critical or High or belongs to the
                                                              CVE watch refuses the whole call before any write

    Releases (functions in scripts/aetheus-prod-releases.ps1, runbook in docs/self-deploy-guide.md):
      releases -Project <id|name> [-Status <status>] [-Limit n]
                                                              read only: id, version, status, commit, creation date and
                                                              environment of the project's releases, newest publication
                                                              first; -Status keeps one release status, -Limit the first n
      release-status -Release <id> -Status <status> -Reason "<text>" [-WhatIf]
                                                              corrects the recorded status of one release (Deployed,
                                                              Superseded, Published or Failed; nothing is deployed):
                                                              shows version, current and asked status, sends the change
                                                              with its audited reason, reads the release again; -WhatIf
                                                              shows the same and sends nothing

    -WhatIf shows what a command would do and sends no writing request. Only the commands whose line above names it take it;
    every other one, those that only read included, refuses it before any request (exit 2). pipeline-pin and pipelines-copy
    have -PlanOnly instead, and provision changes nothing without -Apply.

    The PAT is read from -PatFile (default %USERPROFILE%\.aetheus\prod-pat.txt, or AETHEUS_PAT_FILE) and sent only to
    -BaseUrl (default AETHEUS_API_URL, else the production API) as a bearer token. It is never printed; health never
    sends it.

    Exit codes: 0 the command did what it says (watch: every followed run ended Success); 1 API refusal, run not
    successful or unexpected error; 2 wrong arguments; 3 watch timeout; 4 PAT missing, malformed or rejected (401);
    5 watch: every run ended Success but one result is refused (failed tests, graded F): nothing to deploy as it stands.
.EXAMPLE
    pwsh -NoProfile -File scripts/aetheus-prod.ps1 run -Pipeline aetheus-candidate -Branch develop
.EXAMPLE
    pwsh -NoProfile -File scripts/aetheus-prod.ps1 watch -Run 4567 -AutoApprove
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory, Position = 0)]
    [ValidateSet('pipelines', 'run', 'status', 'logs', 'approvals', 'approve', 'watch', 'health', 'releases', 'release-status', 'finding-accept',
        'projects', 'grades', 'repos', 'repo-create', 'repo-push', 'repo-sync', 'project-create', 'project-delete',
        'pipelines-register', 'pipelines-copy', 'findings', 'reboot-schedule', 'set-reboot-schedule',
        'project-rename', 'pipeline-rename', 'library-rename', 'vault-rename', 'repo-repoint', 'pipeline-source', 'repo-detach', 'apps', 'app-rename', 'project-nuget',
        'library-get', 'library-set', 'agent-version', 'agent-update', 'pipeline-runner', 'ssh-config', 'template-versions', 'pipeline-pin', 'route-list', 'route-retire', 'project-discovery', 'provision')]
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
    # Log lines shown per failed step by status and per step by logs; the API clamps maxLines to 20000.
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
    # library-get, library-set: a variable library by id or name (-Project narrows a name), one -Key and, for library-set,
    # its non-secret -Value (an empty string is a value).
    [string]$Library,
    # vault-rename: the vault by id (its secrets are never read nor written). pipeline-rename: names replaced in the definition.
    [string]$Vault,
    [string[]]$Rename = @(),
    # app-rename: the supervised application by id (see apps).
    [int]$App,
    [ValidateLength(1, 100)]
    [string]$Key,
    [string]$Value,
    # provision: create what is missing (without it, a read-only dry run).
    [switch]$Apply,
    [ValidateSet('Critical', 'High', 'Medium', 'Low', 'Info', 'None')]
    [string]$Severity,
    # findings takes a finding status (Open by default); releases and release-status take a release status. One
    # parameter, so the set holds both and each command refuses the statuses that are not its own.
    [ValidateSet('Open', 'Fixed', 'Accepted', 'FalsePositive', 'Mitigated',
        'Detected', 'Building', 'Published', 'Failed', 'RolledBack', 'Promoted', 'Deployed', 'Superseded', 'Archived')]
    [string]$Status = 'Open',
    # finding-accept: the ids of the open findings (comma separated) and why their risk is accepted.
    [string[]]$Finding = @(),
    [string]$Text,
    # releases: the most releases listed (all without it).
    [ValidateRange(1, 100000)]
    [int]$Limit,
    # release-status: the release whose record is corrected and why.
    [int]$Release,
    [string]$Reason,
    # reboot-schedule, set-reboot-schedule (O-31): the server by id, name or hostname; the daily time in an IANA zone.
    [string]$Server,
    [ValidateRange(0, 23)]
    [int]$Hour = 2,
    [ValidateRange(0, 59)]
    [int]$Minute = 5,
    [string]$TimeZone = 'Europe/Paris',
    [switch]$Disable,
    # pipeline-runner: turn the runner switch on (-Disable turns it off; neither only shows it).
    [switch]$Enable,
    # The commands of $WhatIfCommands print the plan and send nothing; the others refuse it.
    [switch]$WhatIf,
    # repo-detach: the exact name of the project, which confirms a deletion with no way back.
    [string]$ConfirmName,
    # repo-detach: the tags of the mirror that the kept repository lacks, or has elsewhere, may be lost.
    [switch]$AcceptMissingTags,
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
# library-set: -Value may be the empty string, which a [string] parameter cannot tell from absent.
$ValueGiven = $PSBoundParameters.ContainsKey('Value')
# repo-repoint, pipeline-source: -Branch has a default, and moving pipelines to a branch is only done when it was asked.
$BranchGiven = $PSBoundParameters.ContainsKey('Branch')
# releases and release-status: -Status counts only when given (its default is the one of findings).
$StatusGiven = $PSBoundParameters.ContainsKey('Status')
$script:PatToken = $null
# The commands that show what they would do with -WhatIf; Assert-WhatIfKnown refuses it for every other one, and
# Invoke-AetheusApi and Invoke-Git send nothing under it, so a command listed here by mistake still changes nothing.
$WhatIfCommands = @('run', 'agent-update', 'pipeline-runner', 'route-retire', 'library-set', 'project-rename', 'pipeline-rename',
    'app-rename', 'library-rename', 'vault-rename', 'repo-repoint', 'pipeline-source', 'repo-detach', 'repo-create', 'repo-push',
    'project-nuget', 'finding-accept', 'release-status')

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
        [object]$Body = $null,
        [int]$TimeoutSec = 100
    )
    if ($WhatIf -and $Method -ne 'GET') {
        throw [AetheusApiException]::new("$Method $Path not sent: $Command was called with -WhatIf and tried to write. This is a defect of the script.", 0, $false)
    }
    $token = Get-PatToken
    $request = @{
        Uri                = "$ApiBase$Path"
        Method             = $Method
        Headers            = @{ Authorization = "Bearer $token"; Accept = 'application/json' }
        SkipHttpErrorCheck = $true
        TimeoutSec         = $TimeoutSec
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

function Assert-WhatIfKnown {
    if (-not $WhatIf -or $Command -in $WhatIfCommands) { return }
    $instead = switch ($Command) {
        { $_ -in 'pipeline-pin', 'pipelines-copy' } { ' Use -PlanOnly to see its plan.' }
        'provision' { ' Without -Apply it only shows what is missing.' }
    }
    throw [System.ArgumentException]::new("$Command does not take -WhatIf: nothing was sent.$instead")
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

# run -WhatIf: the launch as it would be asked, and what the server's readiness check finds, read with GET only. The preflight
# that names the server of each stage is a POST, so it is left out and said so.
function Show-LaunchPlan([int]$PipelineId, $Parameters) {
    $stored = Invoke-AetheusApi -Path "/api/Pipelines/$PipelineId"
    Write-Output "Pipeline $($stored.id) '$($stored.name)' of project '$(if ($stored.projectName) { $stored.projectName } else { '-' })'"
    Write-Output "  branch: $Branch"
    if ($Parameters.Count -eq 0) { Write-Output '  parameters: none given' }
    foreach ($key in $Parameters.Keys) { Write-Output "  parameter $key = $($Parameters[$key])" }
    if ($GateOverride) { Write-Output '  gate override: asked' }
    $readiness = Invoke-AetheusApi -Path "/api/pipelines/setup/pipeline-readiness?pipelineId=$PipelineId"
    $inspected = if ($readiness.repositoryInspected) { "files read on branch $($readiness.inspectedBranch)" } else { 'files not read' }
    Write-Output "Runner and setup checks ($inspected):"
    if (@($readiness.checks).Count -eq 0) { Write-Output '  nothing found that would stop it' }
    foreach ($check in $readiness.checks) { Write-Output "  $($check.severity) $($check.kind): $(@($check.items) -join ', ')" }
    Write-Output '  not shown: the server of each stage (only the preflight names it, and it is a POST)'
    Write-Output "WhatIf: POST /api/Pipelines/$PipelineId/run not sent, nothing launched."
}

function Invoke-PipelineLaunch {
    Assert-Argument (-not [string]::IsNullOrWhiteSpace($Pipeline)) 'run needs -Pipeline <id|name>.'
    $pipelineId = Resolve-PipelineId $Pipeline
    $parameters = ConvertTo-ParameterTable $Param
    if ($WhatIf) {
        Show-LaunchPlan $pipelineId $parameters
        return
    }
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

# PIPE-28: a run whose tests failed ends Success, graded F, and its result is refused. A server older than that has no such field.
function Test-ResultRefused($RunDto) {
    $null -ne $RunDto.PSObject.Properties['resultRefused'] -and [bool]$RunDto.resultRefused
}

# One value of a JSON object the API may leave out; null when it is absent.
function Get-Field($Object, [string]$Name) {
    if ($null -eq $Object) { return $null }
    $property = $Object.PSObject.Properties[$Name]
    if ($null -eq $property) { return $null }
    return $property.Value
}

# PIPE-28: the failed tests a run published (<SUITE>_FAILED_TESTS beside a <SUITE>_GATE_STATUS that is not 0), each once, 20
# at most. A suite's own list may already end with "+N more": those are added to the rest.
function Get-FailedTestText($RunDto) {
    $outputs = @($RunDto.steps | ForEach-Object { Get-Field $_ 'outputVariables' } | Where-Object { $_ } | ForEach-Object { $_.PSObject.Properties })
    $suites = @($outputs | Where-Object { $_.Name -like '*_GATE_STATUS' -and [string]$_.Value -notin '', '0' } | ForEach-Object { $_.Name -replace '_GATE_STATUS$', '_FAILED_TESTS' })
    $names = [System.Collections.Generic.List[string]]::new()
    $more = 0
    foreach ($list in @($outputs | Where-Object { $_.Name -in $suites } | ForEach-Object { [string]$_.Value } | Select-Object -Unique)) {
        foreach ($name in ($list -split ', ')) {
            if ($name -match '^\+(\d+) more$') { $more += [int]$Matches[1] }
            elseif ($name.Trim() -and -not $names.Contains($name)) { $names.Add($name) }
        }
    }
    if ($names.Count -eq 0) { return $null }
    $more += [Math]::Max(0, $names.Count - 20)
    $tail = if ($more -gt 0) { ", +$more more" } else { '' }
    return (@($names | Select-Object -First 20) -join ', ') + $tail
}

function Show-RunStatus {
    Assert-Argument ($Run -gt 0) 'status needs -Run <id>.'
    $runDto = Invoke-AetheusApi -Path "/api/Pipelines/runs/$Run"
    $commit = if ($runDto.commitHash) { ([string]$runDto.commitHash).Substring(0, [Math]::Min(10, ([string]$runDto.commitHash).Length)) } else { '-' }
    Write-Output "Run $($runDto.id)  $($runDto.pipelineName) #$($runDto.buildNumber)  $($runDto.status)"
    Write-Output "  branch $($runDto.branchName) @ $commit  started $(Format-Time $runDto.startedAt)  ended $(Format-Time $runDto.completedAt)"
    if (Test-ResultRefused $runDto) { Write-Output "  result refused (failed tests or a refused candidate): grade $($runDto.gateGrade), nothing deploys it on its own" }
    $failedTests = Get-FailedTestText $runDto
    if ($failedTests) { Write-Output "  failed tests: $failedTests" }
    if ($runDto.waitingReason) { Write-Output "  waiting: $($runDto.waitingReason)" }
    # A launch refused before its first stage has no step to read: its reason is only here (run 6168).
    if ($runDto.PSObject.Properties['warnings']) {
        foreach ($warning in $runDto.warnings) {
            # A stored problem carries its sentence in English beside its code.
            $text = [string]$warning
            if ($text.StartsWith('problem:')) { $text = ($text.Substring(8) | ConvertFrom-Json).english }
            Write-Output "  warning: $text"
        }
    }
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

    $pending = @(Invoke-AetheusApi -Path "/api/pipelines/runs/$Run/approvals" | ForEach-Object { $_ } | Where-Object { $_.status -eq 'Pending' })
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

# How the comments of an agent's own decisions start (watch -AutoApprove, and approve without -Comment): what tells them from a
# person's.
$AutoApprovalMark = 'Auto-approved by scripts/aetheus-prod.ps1 watch -AutoApprove'
$AgentApprovalMark = 'Approved by the orchestrator agent'

# PIPE-28: why the release a run deploys must not be approved by itself, null when nothing says so. The server writes the Gate's
# verdict on every run that declares candidateVersion, as RELEASE_GATE_STATUS (accepted, rejected, unqualified, unknown) and
# RELEASE_GATE_GRADE (A to F, none, unknown), from the release itself: the same values whatever the project and the name of its
# approval stage. deployedRelease carries the release as it is recorded now (deployable, assuranceGrade). Only an accepted
# release graded A to E goes on; a missing or unreadable verdict is a refusal. A run that restores no release and whose
# version is not recorded yet (aetheus-release-fast builds its own) has no verdict to read.
function Get-ReleaseRefusal($RunDto) {
    foreach ($step in $RunDto.steps) {
        if (Get-Field $step 'isRejected') { return "the run's own step $($step.stageName) / $($step.stepName) refuses what it built" }
    }
    $variables = Get-Field $RunDto 'resolvedVariables'
    $status = [string](Get-Field $variables 'RELEASE_GATE_STATUS')
    $grade = [string](Get-Field $variables 'RELEASE_GATE_GRADE')
    $release = Get-Field $RunDto 'deployedRelease'
    $goodGrades = 'A', 'B', 'C', 'D', 'E'
    if ($null -ne $release -and ($null -ne (Get-Field $release 'deployable') -or -not $status)) {
        $recordedGrade = [string](Get-Field $release 'assuranceGrade')
        if ((Get-Field $release 'deployable') -ne $true -or $recordedGrade -notin $goodGrades) {
            return "its release $(Get-Field $release 'version') is not accepted by the Gate (deployable '$(Get-Field $release 'deployable')', grade '$recordedGrade')"
        }
        if (-not $status) { return $null }
    }
    if ($status -eq 'accepted' -and $grade -in $goodGrades) { return $null }
    if (-not $status -and -not $grade) {
        # The variables are written before the first step starts: with none of them at all, nothing is known yet.
        if ($null -eq $variables -or @($variables.PSObject.Properties).Count -eq 0) { return 'the Gate verdict on its release is unknown' }
        $yaml = [string](Get-Field $RunDto 'yamlSnapshot')
        if ($yaml -and $yaml -notmatch '(?m)^\s*-\s*name:\s*["'']?candidateVersion\b' -and
            $null -eq (Get-Field (Get-Field $RunDto 'parameters') 'candidateVersion')) { return $null }
    }
    return "the Gate verdict on its release is $(if ($status) { $status } else { 'unknown' }), grade $(if ($grade) { $grade } else { 'unknown' })"
}

# True when a person approved this release in this run: an approval of another stage than Confirm, decided by an account and
# carrying neither the comment of watch nor the default one of approve, which say an agent decided. The run itself does not
# carry its approvals: they have their own route.
function Test-ReleaseApprovedByPerson([int]$RunId) {
    foreach ($item in (Invoke-AetheusApi -Path "/api/pipelines/runs/$RunId/approvals")) {
        $comment = [string](Get-Field $item 'comments')
        if ($item.status -eq 'Approved' -and $item.stageName -ne 'Confirm' -and $null -ne (Get-Field $item 'resolvedByUserId') -and
            -not $comment.StartsWith($AutoApprovalMark, [StringComparison]::Ordinal) -and
            -not $comment.StartsWith($AgentApprovalMark, [StringComparison]::Ordinal)) { return $true }
    }
    return $false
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
    $State.Refused = Test-ResultRefused $RunDto
    $State.ReleaseRefusal = Get-ReleaseRefusal $RunDto
}

function Initialize-WatchState {
    [pscustomobject]@{ Status = $null; Label = $null; Stages = @{}; Terminal = $false; Reason = $null; ChecksAfterEnd = 0; Refused = $false; ReleaseRefusal = $null }
}

function Invoke-Watch {
    Assert-Argument ($Run -gt 0) 'watch needs -Run <id>.'
    $deadline = (Get-Date).AddMinutes($TimeoutMinutes)
    $runs = [ordered]@{}
    $runs[[string]$Run] = Initialize-WatchState
    $decided = [System.Collections.Generic.HashSet[int]]::new()
    $announced = [System.Collections.Generic.HashSet[int]]::new()
    $outageSince = $null
    $mode = if ($AutoApprove) { 'approving the approvals of these runs, except for a release the Gate did not accept with a grade A to E' } else { 'approvals are reported, not decided' }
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
                $itemRun = $runs[[string]$item.pipelineRunId]
                # A run found in this very pass has not been read yet: the next one decides, on its release.
                if ($null -eq $itemRun.Status) { continue }
                # PIPE-28: a version the Gate did not accept with a grade A to E goes online only when someone decides it for that
                # version. Once a person has, the stage Confirm of the same run follows (it expires in 7 minutes and rolls back).
                if ($itemRun.ReleaseRefusal -and -not ($item.stageName -eq 'Confirm' -and (Test-ReleaseApprovedByPerson $item.pipelineRunId))) {
                    if ($announced.Add($approvalId)) {
                        Write-Output "$(Get-Stamp) $what is NOT approved automatically: $($itemRun.ReleaseRefusal); once a person has decided it: approve -Approval $approvalId -Comment '<who decided it, and why>'"
                    }
                    continue
                }
                try {
                    $result = Approve-PipelineApproval $approvalId "$AutoApprovalMark (orchestrator agent)."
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
        $refused = @($runs.Values | Where-Object { $_.Refused })
        if ($refused.Count -gt 0) {
            Write-Output "FINAL Success with a refused result (grade F: failed tests or a refused candidate, not deployable): $(($refused | ForEach-Object { $_.Label }) -join '; ') | all: $summary"
            exit 5
        }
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
# Resolve-ServerId (used by the reboot commands below too), agent-version, agent-update, pipeline-runner and ssh-config.
. (Join-Path $PSScriptRoot 'aetheus-prod-servers.ps1')
# route-list, route-retire and project-discovery (they use Resolve-ServerId and Resolve-Project).
. (Join-Path $PSScriptRoot 'aetheus-prod-routes.ps1')
# provision (uses Resolve-Project).
. (Join-Path $PSScriptRoot 'aetheus-prod-provision.ps1')
# library-get and library-set (use Resolve-Project, Get-AllPage and Invoke-AetheusApi).
. (Join-Path $PSScriptRoot 'aetheus-prod-libraries.ps1')
# template-versions and pipeline-pin (use Resolve-PipelineId, Get-AllPage and Get-RepositoryList).
. (Join-Path $PSScriptRoot 'aetheus-prod-templates.ps1')
# project-rename, pipeline-rename, library-rename and vault-rename.
. (Join-Path $PSScriptRoot 'aetheus-prod-rename.ps1')
# repo-repoint, pipeline-source and repo-detach (use the rename helpers).
. (Join-Path $PSScriptRoot 'aetheus-prod-repoint.ps1')
# logs (uses Invoke-AetheusApi).
. (Join-Path $PSScriptRoot 'aetheus-prod-logs.ps1')
# releases and release-status (use Resolve-Project, Get-AllPage and Invoke-AetheusApi).
. (Join-Path $PSScriptRoot 'aetheus-prod-releases.ps1')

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
    Assert-WhatIfKnown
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
        'finding-accept' { Invoke-FindingAccept }
        'releases' { Show-ReleaseList }
        'release-status' { Invoke-ReleaseStatusRestore }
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
        'ssh-config' { Show-SshConfig }
        'pipeline-runner' { Invoke-PipelineRunner }
        'route-list' { Show-RouteList }
        'route-retire' { Invoke-RouteRetire }
        'project-discovery' { Show-ProjectDiscovery }
        'provision' { Invoke-Provision }
        'library-get' { Show-LibraryEntry }
        'library-set' { Set-LibraryEntry }
        'template-versions' { Show-TemplateVersion }
        'pipeline-pin' { Invoke-PipelinePin }
        'logs' { Show-StepLog }
        'project-rename' { Invoke-ProjectRename }
        'pipeline-rename' { Invoke-PipelineRename }
        'library-rename' { Invoke-ResourceRename 'library' $Library }
        'vault-rename' { Invoke-ResourceRename 'vault' $Vault }
        'repo-repoint' { Invoke-RepositoryRepoint }
        'pipeline-source' { Invoke-PipelineSource }
        'repo-detach' { Invoke-RepositoryDetach }
        'apps' { Show-SupervisedApplicationList }
        'app-rename' { Invoke-ApplicationRename }
        'project-nuget' { Invoke-ProjectNuGetPackage }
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
