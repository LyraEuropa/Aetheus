# SPDX-License-Identifier: EUPL-1.2
# SPDX-FileCopyrightText: 2026 Aetheus contributors
<#
.SYNOPSIS
    Route commands of scripts/aetheus-prod.ps1: route-list, route-retire and project-discovery.
.DESCRIPTION
    Dot-sourced by scripts/aetheus-prod.ps1, never run on its own: its functions read that script's parameters
    ($Server, $RouteHost, $DeleteSite, $DeleteCertificate, $WhatIf, $Project) and call its Invoke-AetheusApi,
    Resolve-ServerId and Resolve-Project, so the PAT stays in that script's variable.

    Retiring a project's public route is the supported typed API sequence, never a shell command on the server:
      GET  api/servers/{id}/apache/vhosts                       the vhost inventory (ServerName, port, file, enabled)
      POST api/servers/{id}/apache/action  DisableSite|DeleteSite  (targetName = the site file, e.g. app.conf)
      GET  api/servers/{id}/certbot                              the certificate inventory
      POST api/servers/{id}/certbot/action Delete                (certificateName)
      GET  api/tasks?serverId={id}                               how the agent tasks of those actions are followed
    Order matters: every site file is disabled (and deleted) before any certificate is deleted, because Apache
    refuses to reload a vhost whose certificate files are gone.

    Guards, all checked on the plan before anything is sent:
      - a host that belongs to the control plane (a label equal to aetheus, or a first label starting with aetheus:
        aetheus.*, api.aetheus.*, app.aetheus.*) is refused;
      - no matching virtual host is a refusal (nothing to retire, probably a typo);
      - a site file that also serves a host which is not being retired is refused (disabling it would take that host
        down), and so is a certificate that also covers another name;
      - a Windows or offline server is refused when executing (the agent tasks would never run).
    The inventory the API exposes holds one ServerName per virtual host (the primary name of `apache2ctl -S`): a host
    that is only a ServerAlias of a site is not found, which ends in the "no matching virtual host" refusal.
#>

# Task statuses that end an agent task (TaskExecutionStatus); any other status means it is still going.
$RouteTaskTerminalStatuses = @('Success', 'Failed', 'Timeout', 'Cancelled', 'Skipped')
# Follow of an agent task, and of the inventory the agent refreshes after it; the test harness shortens them.
$RouteTaskPollSeconds = 5
$RouteTaskTimeoutSeconds = 300
$RouteRefreshAttempts = 8
$RouteRefreshSeconds = 10

$RouteHostPattern = '^(?=.{1,253}$)([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,}$'
$ApacheSiteFilePattern = '^[a-zA-Z0-9][a-zA-Z0-9_.\-]{0,127}\.conf$'
$CertificateNamePattern = '^[a-zA-Z0-9][a-zA-Z0-9._-]{0,199}$'

# The control plane (api.aetheus..., aetheus..., app.aetheus...) is never retired by this script.
function Test-ControlPlaneHost([string]$HostName) {
    $labels = $HostName.ToLowerInvariant().Split('.')
    return ($labels -contains 'aetheus') -or ($labels[0] -match '^aetheus')
}

# -RouteHost values (a comma, semicolon or space separated string delivered by `pwsh -File` counts as a list) as
# distinct lowercase plain host names. Wildcards, bare labels, IP addresses and the control plane are refused.
function ConvertTo-RouteHostList([string[]]$Values) {
    $hosts = [System.Collections.Generic.List[string]]::new()
    foreach ($value in @($Values)) {
        if ([string]::IsNullOrWhiteSpace($value)) { continue }
        foreach ($part in ($value -split '[,;\s]+')) {
            $name = $part.Trim().TrimEnd('.').ToLowerInvariant()
            if ($name.Length -eq 0) { continue }
            Assert-Argument ($name -match $RouteHostPattern) "'$name' is not a plain host name (a wildcard, a bare label or an address is refused)."
            Assert-Argument (-not (Test-ControlPlaneHost $name)) "Refusing '$name': it belongs to the Aetheus control plane (aetheus.*, api.aetheus.*), which route-retire never retires."
            if (-not $hosts.Contains($name)) { $hosts.Add($name) }
        }
    }
    Assert-Argument ($hosts.Count -gt 0) 'route-retire needs -RouteHost <h1,h2,...>.'
    return , $hosts.ToArray()
}

function Get-ApacheVhostList([int]$ServerId) {
    return , @(Invoke-AetheusApi -Path "/api/servers/$ServerId/apache/vhosts" | ForEach-Object { $_ })
}

function Get-CertbotCertificateList([int]$ServerId) {
    return , @(Invoke-AetheusApi -Path "/api/servers/$ServerId/certbot" | ForEach-Object { $_ })
}

# The file name of a vhost row: the last segment of ConfigFile ("/etc/apache2/sites-enabled/app.conf" -> "app.conf").
function Get-SiteFileName($Vhost) {
    $path = [string](Get-PropertyValue $Vhost 'configFile')
    return ($path -split '[\\/]')[-1]
}

function Get-VhostHost($Vhost) {
    return ([string](Get-PropertyValue $Vhost 'serverName')).Trim().ToLowerInvariant()
}

function Test-VhostEnabled($Vhost) {
    return [bool](Get-PropertyValue $Vhost 'isEnabled')
}

# The plan of route-retire, from the inventories, with no call and no side effect. Throws ArgumentException (exit 2)
# on every refusal listed in the file header, before anything could be sent.
function Get-RoutePlan([string[]]$Hosts, $Vhosts, $Certificates, [bool]$WithDeleteSite, [bool]$WithDeleteCertificate) {
    $Vhosts = @($Vhosts)
    $Certificates = @($Certificates)
    $matched = @($Vhosts | Where-Object { (Get-VhostHost $_) -in $Hosts })
    if ($matched.Count -eq 0) {
        $known = @($Vhosts | ForEach-Object { Get-VhostHost $_ } | Where-Object { $_ } | Sort-Object -Unique)
        $hint = if ($known.Count -gt 0) { " Hosts this server answers: $($known -join ', ')." } else { ' This server reports no virtual host.' }
        throw [System.ArgumentException]::new("No virtual host of this server has the ServerName $($Hosts -join ' or '); nothing to retire.$hint")
    }

    $files = [System.Collections.Generic.List[object]]::new()
    foreach ($group in ($matched | Group-Object -Property { Get-SiteFileName $_ })) {
        $file = $group.Name
        Assert-Argument ($file -match $ApacheSiteFilePattern) "Refusing site file '$file' (of $(@($group.Group | ForEach-Object { Get-VhostHost $_ }) -join ', ')): not a plain .conf site file name."
        $rows = @($Vhosts | Where-Object { (Get-SiteFileName $_) -ceq $file })
        $others = @($rows | ForEach-Object { Get-VhostHost $_ } | Where-Object { $_ -notin $Hosts } | Sort-Object -Unique)
        if ($others.Count -gt 0) {
            $controlPlane = @($others | Where-Object { Test-ControlPlaneHost $_ })
            if ($controlPlane.Count -gt 0) {
                throw [System.ArgumentException]::new("Refusing site file '$file': it also serves the control plane ($($controlPlane -join ', ')).")
            }
            throw [System.ArgumentException]::new("Refusing site file '$file': it also serves $($others -join ', '), which is not being retired; disabling it would take that host down.")
        }
        $owner = @($rows | ForEach-Object { [string](Get-PropertyValue $_ 'configFileForeignOwner') } | Where-Object { $_ } | Select-Object -First 1)
        if ($WithDeleteSite -and $owner.Count -gt 0) {
            throw [System.ArgumentException]::new("Refusing -DeleteSite: the file '$file' is owned by '$($owner[0])', so the agent cannot delete it. Run without -DeleteSite to disable it only.")
        }
        $files.Add([pscustomobject]@{
                File    = $file
                Enabled = (@($rows | Where-Object { Test-VhostEnabled $_ }).Count -gt 0)
                Serves  = @($rows | ForEach-Object { "$(Get-VhostHost $_):$(Get-PropertyValue $_ 'port')" })
                Delete  = $WithDeleteSite
            })
    }

    $certs = [System.Collections.Generic.List[object]]::new()
    if ($WithDeleteCertificate) {
        foreach ($certificate in $Certificates) {
            $name = [string](Get-PropertyValue $certificate 'name')
            $domains = @(@(Get-PropertyValue $certificate 'domains') | ForEach-Object { ([string]$_).Trim().ToLowerInvariant() } | Where-Object { $_ })
            $covers = ($name.ToLowerInvariant() -in $Hosts) -or (@($domains | Where-Object { $_ -in $Hosts }).Count -gt 0)
            if (-not $covers) { continue }
            $otherDomains = @($domains | Where-Object { $_ -notin $Hosts })
            if ($otherDomains.Count -gt 0) {
                $controlPlane = @($otherDomains | Where-Object { Test-ControlPlaneHost $_ })
                if ($controlPlane.Count -gt 0) {
                    throw [System.ArgumentException]::new("Refusing certificate '$name': it also covers the control plane ($($controlPlane -join ', ')).")
                }
                throw [System.ArgumentException]::new("Refusing certificate '$name': it also covers $($otherDomains -join ', '), which is not being retired.")
            }
            Assert-Argument ($name -match $CertificateNamePattern) "Refusing certificate '$name': not a plain certificate name."
            $certs.Add([pscustomobject]@{ Name = $name; Domains = $domains })
        }
    }

    $notes = [System.Collections.Generic.List[string]]::new()
    foreach ($name in $Hosts) {
        if (@($matched | Where-Object { (Get-VhostHost $_) -eq $name }).Count -eq 0) { $notes.Add("host $name has no virtual host on this server (nothing to disable for it)") }
        if ($WithDeleteCertificate -and @($certs | Where-Object { $_.Name.ToLowerInvariant() -eq $name -or $_.Domains -contains $name }).Count -eq 0) {
            $notes.Add("host $name has no certificate on this server (nothing to delete for it)")
        }
    }
    return [pscustomobject]@{ Hosts = $Hosts; Files = $files.ToArray(); Certificates = $certs.ToArray(); Notes = $notes.ToArray() }
}

function Write-RoutePlan($Plan, [string]$Label) {
    Write-Output "Route retirement plan on ${Label} for: $($Plan.Hosts -join ', ')"
    foreach ($file in $Plan.Files) {
        $steps = @()
        if ($file.Enabled) { $steps += 'DisableSite' } else { $steps += '(already disabled)' }
        if ($file.Delete) { $steps += 'DeleteSite' }
        Write-Output "  site file $($file.File): $($steps -join ' then ')  serves $($file.Serves -join ', ')"
    }
    foreach ($certificate in $Plan.Certificates) {
        Write-Output "  certificate $($certificate.Name): certbot Delete  covers $($certificate.Domains -join ', ')"
    }
    foreach ($note in $Plan.Notes) { Write-Output "  note: $note" }
}

# What is still wrong once the tasks ended, from fresh inventories: empty when the route is retired as planned.
function Get-RouteRetirementProblem($Plan, $Vhosts, $Certificates) {
    $problems = [System.Collections.Generic.List[string]]::new()
    foreach ($file in $Plan.Files) {
        $rows = @(@($Vhosts) | Where-Object { (Get-SiteFileName $_) -ceq $file.File })
        if ($file.Delete -and $rows.Count -gt 0) { $problems.Add("site file $($file.File) is still listed") }
        elseif (-not $file.Delete -and @($rows | Where-Object { Test-VhostEnabled $_ }).Count -gt 0) { $problems.Add("site file $($file.File) is still enabled") }
    }
    foreach ($certificate in $Plan.Certificates) {
        if (@(@($Certificates) | Where-Object { [string](Get-PropertyValue $_ 'name') -ceq $certificate.Name }).Count -gt 0) {
            $problems.Add("certificate $($certificate.Name) is still listed")
        }
    }
    return $problems.ToArray()
}

function Get-LatestTaskId([int]$ServerId) {
    $result = Invoke-AetheusApi -Path "/api/tasks?serverId=$ServerId&page=1&pageSize=1"
    $items = @($result.items)
    if ($items.Count -eq 0) { return 0 }
    return [int]$items[0].id
}

# Follows the task an action queued (the actions answer 200 with no task id): the first task of that server created
# after the action, of that operation and whose name carries the target. Returns it once it reached Success; any
# other final status, or no end within $RouteTaskTimeoutSeconds, is an error.
function Wait-ServerTask([int]$ServerId, [int]$AfterTaskId, [string]$Operation, [string]$NameFragment, [string]$Label) {
    $deadline = (Get-Date).AddSeconds($RouteTaskTimeoutSeconds)
    while ($true) {
        $result = Invoke-AetheusApi -Path "/api/tasks?serverId=$ServerId&page=1&pageSize=50"
        $task = @(@($result.items) | Where-Object {
                [int]$_.id -gt $AfterTaskId -and [string]$_.operation -eq $Operation -and ([string]$_.name).Contains($NameFragment)
            } | Sort-Object -Property { [int]$_.id } | Select-Object -First 1)
        if ($task.Count -eq 1) {
            $status = [string]$task[0].status
            if ($status -in $RouteTaskTerminalStatuses) {
                if ($status -ne 'Success') {
                    $why = if ($task[0].failureReason) { ": $($task[0].failureReason)" } else { '' }
                    throw [AetheusApiException]::new("$Label failed: task $($task[0].id) ended $status$why.", 0, $false)
                }
                return $task[0]
            }
        }
        if ((Get-Date) -ge $deadline) {
            $seen = if ($task.Count -eq 1) { "task $($task[0].id) is still $($task[0].status)" } else { 'no matching task appeared' }
            throw [AetheusApiException]::new("$Label did not end within $RouteTaskTimeoutSeconds s: $seen.", 0, $false)
        }
        Start-Sleep -Seconds $RouteTaskPollSeconds
    }
}

function Send-ServerAction([int]$ServerId, [string]$Module, $Body, [string]$Operation, [string]$NameFragment, [string]$Label) {
    $baseline = Get-LatestTaskId $ServerId
    [void](Invoke-AetheusApi -Method POST -Path "/api/servers/$ServerId/$Module/action" -Body $Body)
    $task = Wait-ServerTask $ServerId $baseline $Operation $NameFragment $Label
    Write-Output "  $Label -> task $($task.id) Success"
}

function Show-RouteList {
    $serverId = Resolve-ServerId $Server
    $detail = Invoke-AetheusApi -Path "/api/servers/$serverId"
    Write-Output "Server $serverId $($detail.name) ($($detail.hostname))  $($detail.status)"
    $filter = @()
    if (@($RouteHost).Count -gt 0) { $filter = ConvertTo-RouteHostList $RouteHost }
    $vhosts = @((Get-ApacheVhostList $serverId) | Where-Object { $filter.Count -eq 0 -or (Get-VhostHost $_) -in $filter })
    Write-Output 'Virtual hosts:'
    if ($vhosts.Count -eq 0) { Write-Output '  none' }
    else {
        Write-Output ('  {0,-40} {1,5} {2,-9} {3}' -f 'ServerName', 'Port', 'State', 'File')
        foreach ($vhost in ($vhosts | Sort-Object -Property @{ Expression = { Get-VhostHost $_ } }, port)) {
            $state = if (Test-VhostEnabled $vhost) { 'enabled' } else { 'disabled' }
            $owner = [string](Get-PropertyValue $vhost 'configFileForeignOwner')
            $suffix = if ($owner) { "  (owned by $owner)" } else { '' }
            Write-Output ('  {0,-40} {1,5} {2,-9} {3}{4}' -f (Get-VhostHost $vhost), (Get-PropertyValue $vhost 'port'), $state, (Get-PropertyValue $vhost 'configFile'), $suffix)
        }
    }
    $certificates = @((Get-CertbotCertificateList $serverId) | Where-Object {
            $filter.Count -eq 0 -or ([string](Get-PropertyValue $_ 'name')).ToLowerInvariant() -in $filter -or
            @(@(Get-PropertyValue $_ 'domains') | Where-Object { ([string]$_).ToLowerInvariant() -in $filter }).Count -gt 0 })
    Write-Output 'Certificates:'
    if ($certificates.Count -eq 0) { Write-Output '  none' }
    else {
        foreach ($certificate in ($certificates | Sort-Object -Property name)) {
            Write-Output "  $($certificate.name)  expires $(Format-Time $certificate.expiryDate)  domains $(@($certificate.domains) -join ', ')"
        }
    }
    Write-Output "$($vhosts.Count) virtual host(s), $($certificates.Count) certificate(s)"
}

function Invoke-RouteRetire {
    Assert-Argument (-not [string]::IsNullOrWhiteSpace($Server)) 'route-retire needs -Server <id|name>.'
    $hosts = ConvertTo-RouteHostList $RouteHost
    $serverId = Resolve-ServerId $Server
    $detail = Invoke-AetheusApi -Path "/api/servers/$serverId"
    $label = "server $serverId ($($detail.name))"
    $vhosts = Get-ApacheVhostList $serverId
    $certificates = @()
    if ($DeleteCertificate) { $certificates = Get-CertbotCertificateList $serverId }
    $plan = Get-RoutePlan $hosts $vhosts $certificates ([bool]$DeleteSite) ([bool]$DeleteCertificate)
    Write-RoutePlan $plan $label
    if ($WhatIf) {
        Write-Output "WhatIf: $label is $($detail.status); nothing sent."
        return
    }
    if ([string]$detail.status -ne 'Online') {
        throw [AetheusApiException]::new("$label is $($detail.status): its agent would never run the tasks; nothing sent.", 0, $false)
    }

    foreach ($file in $plan.Files | Where-Object { $_.Enabled }) {
        Send-ServerAction $serverId 'apache' @{ action = 'DisableSite'; targetName = $file.File } 'ApacheDisableSite' "DisableSite - $($file.File)" "DisableSite $($file.File)"
    }
    foreach ($file in $plan.Files | Where-Object { $_.Delete }) {
        Send-ServerAction $serverId 'apache' @{ action = 'DeleteSite'; targetName = $file.File } 'ApacheDeleteSite' "DeleteSite - $($file.File)" "DeleteSite $($file.File)"
    }
    foreach ($certificate in $plan.Certificates) {
        Send-ServerAction $serverId 'certbot' @{ action = 'Delete'; certificateName = $certificate.Name } 'CertbotDelete' "Delete - $($certificate.Name)" "certbot Delete $($certificate.Name)"
    }

    # The agent refreshes its inventory after the operation: read it again until it says what the plan expects.
    $problems = @()
    for ($attempt = 1; $attempt -le $RouteRefreshAttempts; $attempt++) {
        $vhosts = Get-ApacheVhostList $serverId
        $certificates = Get-CertbotCertificateList $serverId
        $problems = @(Get-RouteRetirementProblem $plan $vhosts $certificates)
        if ($problems.Count -eq 0) { break }
        Start-Sleep -Seconds $RouteRefreshSeconds
    }
    Write-Output "Final state on ${label}:"
    $remaining = @($vhosts | Where-Object { (Get-VhostHost $_) -in $hosts })
    if ($remaining.Count -eq 0) { Write-Output '  virtual hosts of these hosts: none' }
    foreach ($vhost in $remaining) {
        Write-Output "  virtual host $(Get-VhostHost $vhost):$(Get-PropertyValue $vhost 'port') $(if (Test-VhostEnabled $vhost) { 'enabled' } else { 'disabled' }) $(Get-PropertyValue $vhost 'configFile')"
    }
    $remainingCertificates = @($certificates | Where-Object {
            ([string](Get-PropertyValue $_ 'name')).ToLowerInvariant() -in $hosts -or
            @(@(Get-PropertyValue $_ 'domains') | Where-Object { ([string]$_).ToLowerInvariant() -in $hosts }).Count -gt 0 })
    if ($remainingCertificates.Count -eq 0) { Write-Output '  certificates of these hosts: none' }
    foreach ($certificate in $remainingCertificates) { Write-Output "  certificate $($certificate.name) domains $(@($certificate.domains) -join ', ')" }
    if ($problems.Count -gt 0) {
        throw [AetheusApiException]::new("route-retire: every task succeeded but the inventory still shows: $($problems -join '; '). The agent may not have refreshed it yet; check with route-list.", 0, $false)
    }
    Write-Output 'Route retired as planned.'
}

# --- project-discovery: what the agents find of a project on its servers, the read of the deletion dialog -----------
# Read-only: the discovery tasks only list containers, volumes, networks and the like; nothing is removed (that is the
# separate cleanup endpoint, which this script never calls).

function Get-DiscoveryState($Task) {
    $state = [string]$Task.state
    switch ($state) { '0' { return 'Running' } '1' { return 'Succeeded' } '2' { return 'Failed' } default { return $state } }
}

function Write-DiscoveryTask($Task) {
    Write-Output "Server $($Task.serverId) $($Task.serverName): task $($Task.taskId) $(Get-DiscoveryState $Task)"
    $failure = Get-PropertyValue $Task 'failure'
    if ($failure) { Write-Output "  failure: $failure" }
    $resources = @($Task.resources)
    if ($resources.Count -eq 0) { Write-Output '  resources found: none' }
    foreach ($resource in ($resources | Sort-Object -Property kind, name)) {
        $environmentName = Get-PropertyValue $resource 'environment'
        $reasonText = Get-PropertyValue $resource 'reason'
        $environment = if ($environmentName) { " [$environmentName]" } else { '' }
        $reason = if ($reasonText) { " ($reasonText)" } else { '' }
        Write-Output "  $($resource.kind) $($resource.name)  scope $($resource.scope)$environment  $($resource.outcome)$reason"
    }
    foreach ($unreadable in @($Task.unreadable)) { Write-Output "  unreadable: $($unreadable.kind) $($unreadable.scope): $($unreadable.reason)" }
}

function Show-ProjectDiscovery {
    $target = Resolve-Project $Project
    $queued = @((Invoke-AetheusApi -Method POST -Path "/api/projects/$($target.id)/deletion/discovery") | ForEach-Object { $_ })
    Write-Output "Discovery of project $($target.id) '$($target.name)': $($queued.Count) server task(s) queued (read-only, nothing is removed)."
    if ($queued.Count -eq 0) {
        Write-Output 'No server of the project is ready for a discovery.'
        return
    }
    $query = ($queued | ForEach-Object { "taskIds=$($_.taskId)" }) -join '&'
    $deadline = (Get-Date).AddSeconds($RouteTaskTimeoutSeconds)
    while ($true) {
        $tasks = @((Invoke-AetheusApi -Path "/api/projects/$($target.id)/deletion/tasks?$query") | ForEach-Object { $_ })
        $running = @($tasks | Where-Object { (Get-DiscoveryState $_) -eq 'Running' })
        if ($tasks.Count -ge $queued.Count -and $running.Count -eq 0) { break }
        if ((Get-Date) -ge $deadline) {
            throw [AetheusApiException]::new("discovery of project $($target.id) did not end within $RouteTaskTimeoutSeconds s ($($running.Count) task(s) still running).", 0, $false)
        }
        Start-Sleep -Seconds $RouteTaskPollSeconds
    }
    foreach ($task in $tasks) { Write-DiscoveryTask $task }
    $failed = @($tasks | Where-Object { (Get-DiscoveryState $_) -ne 'Succeeded' })
    if ($failed.Count -gt 0) {
        throw [AetheusApiException]::new("discovery of project $($target.id) did not read everything: $($failed.Count) task(s) failed; the list above is incomplete.", 0, $false)
    }
}
