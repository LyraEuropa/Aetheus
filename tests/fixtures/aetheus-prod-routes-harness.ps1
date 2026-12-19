# SPDX-License-Identifier: EUPL-1.2
# SPDX-FileCopyrightText: 2026 Aetheus contributors
<#
.SYNOPSIS
    Test harness of scripts/aetheus-prod-routes.ps1 (AetheusProdRoutesScriptTests), never a production tool.
.DESCRIPTION
    Dot-sources the server and route functions with test doubles in place of what scripts/aetheus-prod.ps1 provides:
    Invoke-AetheusApi answers from an in-memory fleet (virtual hosts, certificates, agent tasks), applies the
    actions it receives to that memory, records every call and never reaches any server; no PAT is involved.
    Every host is an *.example.invalid name. Each scenario prints KEY: value lines that the C# test asserts.
    Scenarios: hosts:<text> | list:<server>[:<hosts>] | retire:<server>:<hosts>[:<flag,flag>] | discovery:<project>
    Flags: whatif, deletesite, deletecert, failtask (the agent task ends Failed), stale (the inventory never
    refreshes), hang (the task never ends).
#>
param(
    [Parameter(Mandatory)][string]$Scenario,
    [Parameter(Mandatory)][string]$ServersScript,
    [Parameter(Mandatory)][string]$RoutesScript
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

# Parameters of scripts/aetheus-prod.ps1 read by the route functions.
$Server = ''
$Project = ''
$RouteHost = @()
$DeleteSite = $false
$DeleteCertificate = $false
$WhatIf = $false
$Command = 'harness'

$Fleet = @(
    [pscustomobject]@{ id = 5; name = 'vps-alpha'; hostname = 'alpha.example.invalid'; status = 'Online' },
    [pscustomobject]@{ id = 6; name = 'sleepy'; hostname = 'sleepy.example.invalid'; status = 'Offline' }
)

function New-Vhost([string]$HostName, [int]$Port, [string]$File, [bool]$Enabled = $true, [string]$Owner = '') {
    $directory = if ($Enabled) { 'sites-enabled' } else { 'sites-available' }
    [pscustomobject]@{ serverName = $HostName; port = $Port; documentRoot = '/var/www'; configFile = "/etc/apache2/$directory/$File"; isEnabled = $Enabled; configFileForeignOwner = $Owner }
}

function New-Certificate([string]$Name, [string[]]$Domains) {
    [pscustomobject]@{ name = $Name; domains = $Domains; expiryDate = '2027-01-01T00:00:00Z' }
}

$script:Vhosts = [System.Collections.Generic.List[object]]::new()
foreach ($row in @(
        (New-Vhost 'app.example.invalid' 80 'app.conf'),
        (New-Vhost 'app.example.invalid' 443 'app-ssl.conf'),
        (New-Vhost 'api.example.invalid' 443 'api-ssl.conf'),
        (New-Vhost 'shared-a.example.invalid' 443 'shared.conf'),
        (New-Vhost 'shared-b.example.invalid' 443 'shared.conf'),
        (New-Vhost 'aetheus.example.invalid' 443 'control-ssl.conf'),
        (New-Vhost 'www.example.invalid' 443 'www.conf'),
        (New-Vhost 'aetheus.example.invalid' 80 'www.conf'),
        (New-Vhost 'cert.example.invalid' 443 'cert-ssl.conf'),
        (New-Vhost 'solo.example.invalid' 443 'solo-ssl.conf'),
        (New-Vhost 'old.example.invalid' 80 'old.conf' $false),
        (New-Vhost 'owned.example.invalid' 443 'owned-ssl.conf' $true 'root'))) { $script:Vhosts.Add($row) }

$script:Certificates = [System.Collections.Generic.List[object]]::new()
foreach ($row in @(
        (New-Certificate 'app.example.invalid' @('app.example.invalid', 'api.example.invalid')),
        (New-Certificate 'shared-a.example.invalid' @('shared-a.example.invalid', 'shared-b.example.invalid')),
        (New-Certificate 'cert.example.invalid' @('cert.example.invalid', 'aetheus.example.invalid')),
        (New-Certificate 'solo.example.invalid' @('solo.example.invalid', 'other.example.invalid')),
        (New-Certificate 'old.example.invalid' @('old.example.invalid')),
        (New-Certificate 'aetheus.example.invalid' @('aetheus.example.invalid')))) { $script:Certificates.Add($row) }

# An old task with the very name of a later one: it must never be taken for the task a new action queued.
$script:Tasks = [System.Collections.Generic.List[object]]::new()
$script:Tasks.Add([pscustomobject]@{ id = 100; name = 'Apache DisableSite - app-ssl.conf'; operation = 'ApacheDisableSite'; status = 'Success'; failureReason = $null })
$script:Flags = @()
$script:ApiCalls = [System.Collections.Generic.List[string]]::new()
$script:DiscoveryReads = 0

function Add-Task([string]$Name, [string]$Operation) {
    $status = if ($script:Flags -contains 'hang') { 'Running' } elseif ($script:Flags -contains 'failtask') { 'Failed' } else { 'Success' }
    $reason = if ($status -eq 'Failed') { 'simulated: configtest refused' } else { $null }
    $script:Tasks.Add([pscustomobject]@{ id = 100 + $script:Tasks.Count; name = $Name; operation = $Operation; status = $status; failureReason = $reason })
}

function Invoke-AetheusApi {
    param([Parameter(Mandatory)][string]$Path, [string]$Method = 'GET', $Body)
    $script:ApiCalls.Add("$Method $Path")
    $refreshes = $script:Flags -notcontains 'stale'
    if ($Method -eq 'GET' -and $Path -eq '/api/servers?page=1&pageSize=200') { return [pscustomobject]@{ items = $Fleet; hasNext = $false } }
    if ($Method -eq 'GET' -and $Path -match '^/api/servers/(\d+)$') { return @($Fleet | Where-Object { $_.id -eq [int]$Matches[1] })[0] }
    if ($Method -eq 'GET' -and $Path -match '^/api/servers/[56]/apache/vhosts$') { return , $script:Vhosts.ToArray() }
    if ($Method -eq 'GET' -and $Path -match '^/api/servers/[56]/certbot$') { return , $script:Certificates.ToArray() }
    if ($Method -eq 'GET' -and $Path -match '^/api/tasks\?serverId=5&page=1&pageSize=(\d+)$') {
        $newestFirst = @($script:Tasks | Sort-Object -Property id -Descending | Select-Object -First ([int]$Matches[1]))
        return [pscustomobject]@{ items = $newestFirst }
    }
    if ($Method -eq 'POST' -and $Path -eq '/api/servers/5/apache/action') {
        $file = [string]$Body.targetName
        if ($Body.action -eq 'DisableSite') {
            Add-Task "Apache DisableSite - $file" 'ApacheDisableSite'
            if ($refreshes) {
                foreach ($row in @($script:Vhosts | Where-Object { $_.configFile.EndsWith("/$file") })) { $row.isEnabled = $false }
            }
        }
        elseif ($Body.action -eq 'DeleteSite') {
            Add-Task "Apache DeleteSite - $file" 'ApacheDeleteSite'
            if ($refreshes) { [void]$script:Vhosts.RemoveAll([Predicate[object]] { param($row) $row.configFile.EndsWith("/$file") }) }
        }
        return $null
    }
    if ($Method -eq 'POST' -and $Path -eq '/api/servers/5/certbot/action') {
        $name = [string]$Body.certificateName
        Add-Task "Certbot Delete - $name" 'CertbotDelete'
        if ($refreshes) { [void]$script:Certificates.RemoveAll([Predicate[object]] { param($row) $row.name -eq $name }) }
        return $null
    }
    if ($Method -eq 'POST' -and $Path -eq '/api/projects/42/deletion/discovery') {
        return , @([pscustomobject]@{ taskId = 7; serverId = 5; serverName = 'vps-alpha'; state = 'Running'; resources = @(); unreadable = @() })
    }
    if ($Method -eq 'GET' -and $Path -eq '/api/projects/42/deletion/tasks?taskIds=7') {
        $script:DiscoveryReads++
        if ($script:DiscoveryReads -lt 2) {
            return , @([pscustomobject]@{ taskId = 7; serverId = 5; serverName = 'vps-alpha'; state = 'Running'; resources = @(); unreadable = @() })
        }
        return , @([pscustomobject]@{
                taskId = 7; serverId = 5; serverName = 'vps-alpha'; state = 'Succeeded'; failure = $null
                resources = @(
                    [pscustomobject]@{ kind = 'Container'; name = 'zz-web-1'; scope = 'docker'; environment = 'prod'; outcome = 'Found'; reason = $null },
                    [pscustomobject]@{ kind = 'Volume'; name = 'zz-data'; scope = 'docker'; environment = $null; outcome = 'Found'; reason = $null },
                    [pscustomobject]@{ kind = 'Network'; name = 'zz-net'; scope = 'docker'; environment = $null; outcome = 'Found'; reason = $null })
                unreadable = @()
            })
    }
    throw "harness: no answer scripted for $Method $Path"
}

function Resolve-Project([string]$Reference) {
    if ($Reference -eq 'zz-sample') { return [pscustomobject]@{ id = 42; name = 'zz-sample' } }
    throw [System.ArgumentException]::new("No readable project is named '$Reference'.")
}

. $ServersScript
. $RoutesScript
$RouteTaskPollSeconds = 0
$RouteTaskTimeoutSeconds = 1
$RouteRefreshAttempts = 2
$RouteRefreshSeconds = 0

# Scenario: <kind>:<argument>[:<hosts or flags>[:<flags>]]
$parts = $Scenario.Split(':')
try {
    switch ($parts[0]) {
        'hosts' { Write-Host "HOSTS: $((ConvertTo-RouteHostList @($parts[1])) -join ',')" }
        'list' {
            $Server = $parts[1]
            if ($parts.Count -gt 2) { $RouteHost = @($parts[2]) }
            Show-RouteList | ForEach-Object { Write-Host "OUT: $_" }
        }
        'retire' {
            $Server = $parts[1]
            $RouteHost = @($parts[2])
            $script:Flags = if ($parts.Count -gt 3) { $parts[3].Split(',') } else { @() }
            $WhatIf = $script:Flags -contains 'whatif'
            $DeleteSite = $script:Flags -contains 'deletesite'
            $DeleteCertificate = $script:Flags -contains 'deletecert'
            Invoke-RouteRetire | ForEach-Object { Write-Host "OUT: $_" }
        }
        'discovery' {
            $Project = $parts[1]
            Show-ProjectDiscovery | ForEach-Object { Write-Host "OUT: $_" }
        }
        default { throw "harness: unknown scenario $Scenario" }
    }
    Write-Host 'OUTCOME: completed'
}
catch {
    Write-Host "OUTCOME: $($_.Exception.GetType().Name): $($_.Exception.Message)"
}
$posts = @($script:ApiCalls | Where-Object { $_ -like 'POST *' })
Write-Host "POSTS: $($posts.Count) $($posts -join ', ')"
Write-Host "VHOSTS: $(@($script:Vhosts | ForEach-Object { "$($_.serverName):$($_.port)=$(if ($_.isEnabled) { 'on' } else { 'off' })" }) -join ' ')"
Write-Host "CERTS: $(@($script:Certificates | ForEach-Object { $_.name }) -join ' ')"
