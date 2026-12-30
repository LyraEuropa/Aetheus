# SPDX-License-Identifier: EUPL-1.2
# SPDX-FileCopyrightText: 2026 Aetheus contributors
<#
.SYNOPSIS
    Test harness of scripts/aetheus-prod-servers.ps1 (AetheusProdServersScriptTests), never a production tool.
.DESCRIPTION
    Dot-sources the server functions with test doubles in place of what scripts/aetheus-prod.ps1 provides:
    Invoke-AetheusApi answers from an in-memory fleet, records every call and never reaches any server, and no PAT
    is involved. Each scenario prints KEY: value lines that the C# test asserts.
#>
param(
    [Parameter(Mandatory)][string]$Scenario,
    [Parameter(Mandatory)][string]$ServersScript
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

function Assert-Argument([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw [System.ArgumentException]::new($Message) }
}

function Format-Time($Value) { if ($null -eq $Value) { '-' } else { [string]$Value } }

# Parameters of scripts/aetheus-prod.ps1 read by the server functions.
$Server = ''
$WhatIf = $false
$Enable = $false
$Disable = $false

function New-Server([int]$Id, [string]$Name, [string]$Hostname, [string]$Status, [string]$Compatibility, $Request = $null) {
    [pscustomobject]@{
        id = $Id; name = $Name; hostname = $Hostname; status = $Status; type = 'Normal'
        osDescription = 'Ubuntu 24.04.4 LTS'; agentVersion = '1.7.21'; agentProtocolVersion = 2
        lastHeartbeat = '2026-12-13T10:00:00Z'
        agentCompatibility = [pscustomobject]@{ status = $Compatibility; targetVersion = '1.7.22' }
        agentUpdateRequest = $Request
        pipelineRunnerEnabled = $Id -ne 11
    }
}

$InFlight = [pscustomobject]@{
    requestId = 90; status = 'WaitingForIdle'; observedVersion = '1.7.21'; targetVersion = '1.7.22'
    requestedAt = '2026-12-13T09:00:00Z'; failureCode = $null; failureDiagnostic = $null
}
$Fleet = @(
    (New-Server 5 'vps-alpha' 'alpha.example.invalid' 'Online' 'UpdateRecommended'),
    (New-Server 7 'twin' 'twin-1.example.invalid' 'Online' 'UpdateRecommended'),
    (New-Server 8 'TWIN' 'twin-2.example.invalid' 'Online' 'UpdateRecommended'),
    (New-Server 9 'sleepy' 'sleepy.example.invalid' 'Offline' 'UpdateRecommended'),
    (New-Server 10 'busy' 'busy.example.invalid' 'Online' 'UpdateRecommended' $InFlight),
    (New-Server 11 'current' 'current.example.invalid' 'Online' 'UpToDate')
)
# ssh-config: a stored SSH report for server 5 only (invented values; server 11 never reported one).
function New-Setting($Value, $Source, [bool]$InMatch) {
    [pscustomobject]@{ value = $Value; source = $Source; overriddenInMatch = $InMatch }
}
$SshConfig = [pscustomobject]@{
    snapshot = [pscustomobject]@{
        collected = $true
        passwordAuthentication = New-Setting 'no' '/etc/ssh/sshd_config.d/50-zz.conf:3' $true
        permitRootLogin = New-Setting $null $null $false
        authorizedKeysFile = New-Setting '.ssh/authorized_keys' 'default' $false
        unreadableFiles = @('/etc/ssh/sshd_config.d/90-zz-closed.conf')
        authorizedKeys = @(
            [pscustomobject]@{ user = 'root'; path = '/root/.ssh/authorized_keys'; state = 'Unreadable'; keys = @() },
            [pscustomobject]@{ user = 'zz-login'; path = '/home/zz-login/.ssh/authorized_keys'; state = 'Read'; keys = @(
                    [pscustomobject]@{ keyType = 'ssh-ed25519'; fingerprint = 'SHA256:zz-never-printed' }) })
    }
    observedAt = '2026-12-10T08:00:00Z'
    lastReportedAt = '2026-12-13T09:30:00Z'
    recentChanges = @(1..6 | ForEach-Object {
            [pscustomobject]@{ detectedAt = "2026-12-0$($_)T00:00:00Z"; severity = 'Warning'; message = "zz change $_" } })
}
$Fleet[0] | Add-Member -NotePropertyName sshConfig -NotePropertyValue $SshConfig
$Fleet[5] | Add-Member -NotePropertyName sshConfig -NotePropertyValue $null
$script:ApiCalls = [System.Collections.Generic.List[string]]::new()

function Invoke-AetheusApi {
    param([Parameter(Mandatory)][string]$Path, [string]$Method = 'GET', $Body)
    $script:ApiCalls.Add("$Method $Path")
    if ($Method -eq 'GET' -and $Path -eq '/api/servers?page=1&pageSize=200') {
        return [pscustomobject]@{ items = $Fleet; hasNext = $false }
    }
    if ($Method -eq 'GET' -and $Path -match '^/api/servers/(\d+)$') {
        $match = @($Fleet | Where-Object { $_.id -eq [int]$Matches[1] })
        if ($match.Count -eq 1) { return $match[0] }
        throw [AetheusApiException]::new("GET $Path answered HTTP 404", 404, $false)
    }
    if ($Method -eq 'POST' -and $Path -match '^/api/servers/(\d+)/agent/update$') {
        return [pscustomobject]@{
            serverId = [int]$Matches[1]; requestId = 91; sourceVersion = '1.7.21'; targetVersion = '1.7.22'; taskId = 0
            status = 'WaitingForIdle'; blockingTaskCount = 1; existingRequest = $false; outcome = 'WaitingForIdle'
        }
    }
    if ($Method -eq 'GET' -and $Path -match '^/api/pipelines/runs/active\?serverId=(\d+)$') {
        $runs = if ([int]$Matches[1] -eq 10) { @([pscustomobject]@{ id = 640; pipelineName = 'demo-ci'; buildNumber = 12; status = 'Running' }) } else { @() }
        return , $runs
    }
    # Server 9 answers the change without applying it: the read-back must notice.
    if ($Method -eq 'POST' -and $Path -match '^/api/servers/(\d+)/pipeline-runner$') {
        $target = @($Fleet | Where-Object { $_.id -eq [int]$Matches[1] })[0]
        if ($target.id -ne 9) { $target.pipelineRunnerEnabled = $Body.enabled }
        return $target
    }
    throw "harness: no answer scripted for $Method $Path"
}

. $ServersScript

# Scenario: <command>:<server>[:whatif], or runner-show|runner-enable|runner-disable:<server>[:whatif]
$parts = $Scenario.Split(':')
$Server = $parts[1]
$WhatIf = $parts.Count -gt 2 -and $parts[2] -eq 'whatif'
$Enable = $parts[0] -eq 'runner-enable'
$Disable = $parts[0] -eq 'runner-disable'
try {
    switch ($parts[0]) {
        { $_ -like 'runner-*' } { Invoke-PipelineRunner | ForEach-Object { Write-Host "OUT: $_" }; break }
        'resolve' { Write-Host "RESOLVED: $(Resolve-ServerId $Server)" }
        'update' { Invoke-AgentUpdate | ForEach-Object { Write-Host "OUT: $_" } }
        'version' { Show-AgentVersion | ForEach-Object { Write-Host "OUT: $_" } }
        'ssh' { Show-SshConfig | ForEach-Object { Write-Host "OUT: $_" } }
        default { throw "harness: unknown scenario $Scenario" }
    }
    Write-Host 'OUTCOME: completed'
}
catch {
    Write-Host "OUTCOME: $($_.Exception.GetType().Name): $($_.Exception.Message)"
}
$posts = @($script:ApiCalls | Where-Object { $_ -like 'POST *' })
Write-Host "POSTS: $($posts.Count) $($posts -join ', ')"
Write-Host "APICALLS: $($script:ApiCalls -join ', ')"
