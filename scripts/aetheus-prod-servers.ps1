# SPDX-License-Identifier: EUPL-1.2
# SPDX-FileCopyrightText: 2026 Aetheus contributors
<#
.SYNOPSIS
    Server commands of scripts/aetheus-prod.ps1: name resolution, agent-version, agent-update.
.DESCRIPTION
    Dot-sourced by scripts/aetheus-prod.ps1, never run on its own: its functions read that script's parameters
    ($Server, $WhatIf) and call its Invoke-AetheusApi, so the PAT stays in that script's variable.
    Every call goes to the existing production API (src/Aetheus.Back/Components/Servers/ServersController.cs):
      GET api/servers (paged ServerDto), GET api/servers/{id} (ServerDetailDto), POST api/servers/{id}/agent/update.
    agent-update targets ONE server and never calls api/servers/agent/update-all. Its preconditions follow
    docs/runbooks/agent-compatibility-and-safe-update.md: an offline or disabled server is refused (the single-server
    endpoint does not check it, and an offline agent must never look updated), an update request already in flight
    is reported and not repeated, an agent already on the offered release is left alone. Work already running on the
    server is not a refusal: the backend reserves the server and queues the update once that work has drained.
#>

# Update request states that end a request; any other state means an update is in flight for that server.
$AgentUpdateTerminalStatuses = @('Confirmed', 'Failed')

function Get-ServerList {
    $all = [System.Collections.Generic.List[object]]::new()
    $page = 1
    do {
        $result = Invoke-AetheusApi -Path "/api/servers?page=$page&pageSize=200"
        foreach ($item in $result.items) { $all.Add($item) }
        $page++
    } while ($result.hasNext)
    return , $all.ToArray()
}

# The server id of -Server: a number is taken as the id; otherwise exactly one readable server must carry that name
# or hostname (case-insensitive). An unknown or ambiguous name is refused (ArgumentException, exit code 2).
function Resolve-ServerId([string]$Reference) {
    Assert-Argument (-not [string]::IsNullOrWhiteSpace($Reference)) 'This command needs -Server <id|name>.'
    if ($Reference -match '^\d+$') { return [int]$Reference }
    $all = Get-ServerList
    $exact = @($all | Where-Object {
            [string]::Equals($_.name, $Reference, [StringComparison]::OrdinalIgnoreCase) -or
            [string]::Equals($_.hostname, $Reference, [StringComparison]::OrdinalIgnoreCase) })
    if ($exact.Count -eq 1) { return [int]$exact[0].id }
    if ($exact.Count -gt 1) {
        throw [System.ArgumentException]::new("Several servers are named '$Reference': $(($exact | ForEach-Object { $_.id }) -join ', '). Pass the id.")
    }
    throw [System.ArgumentException]::new("No readable server is named '$Reference'.")
}

function Get-PropertyValue($Object, [string]$Name) {
    if ($null -eq $Object) { return $null }
    $property = $Object.PSObject.Properties[$Name]
    if ($null -eq $property) { return $null }
    return $property.Value
}

function Format-AgentUpdateRequest($Request) {
    if ($null -eq $Request) { return 'none' }
    $text = "request $($Request.requestId) $($Request.status) $($Request.observedVersion) -> $($Request.targetVersion), requested $(Format-Time $Request.requestedAt)"
    if ($Request.failureCode) { $text += ", failure $($Request.failureCode): $($Request.failureDiagnostic)" }
    return $text
}

function Write-AgentVersion($ServerDto) {
    $compatibility = Get-PropertyValue $ServerDto 'agentCompatibility'
    $installed = if ($ServerDto.agentVersion) { $ServerDto.agentVersion } else { '(not reported)' }
    $latest = if ($compatibility -and $compatibility.targetVersion) { $compatibility.targetVersion } else { '(no release published)' }
    $state = if ($compatibility) { [string]$compatibility.status } else { 'Unknown' }
    $protocol = if ($null -ne $ServerDto.agentProtocolVersion) { $ServerDto.agentProtocolVersion } else { '-' }
    Write-Output "Server $($ServerDto.id) $($ServerDto.name) ($($ServerDto.hostname))  $($ServerDto.status)  $($ServerDto.type)"
    Write-Output "  OS: $($ServerDto.osDescription)"
    Write-Output "  agent: $installed (protocol $protocol)  latest release: $latest  compatibility: $state"
    Write-Output "  last heartbeat: $(Format-Time $ServerDto.lastHeartbeat)"
    Write-Output "  update request: $(Format-AgentUpdateRequest (Get-PropertyValue $ServerDto 'agentUpdateRequest'))"
}

function Show-AgentVersion {
    if (-not [string]::IsNullOrWhiteSpace($Server)) {
        $serverId = Resolve-ServerId $Server
        Write-AgentVersion (Invoke-AetheusApi -Path "/api/servers/$serverId")
        return
    }
    $servers = Get-ServerList
    if ($servers.Count -eq 0) {
        Write-Output 'none'
        return
    }
    foreach ($item in ($servers | Sort-Object -Property id)) { Write-AgentVersion $item }
    Write-Output "$($servers.Count) server(s)"
}

function Invoke-AgentUpdate {
    Assert-Argument (-not [string]::IsNullOrWhiteSpace($Server)) 'agent-update needs -Server <id|name> (one server; update-all is never sent).'
    $serverId = Resolve-ServerId $Server
    $detail = Invoke-AetheusApi -Path "/api/servers/$serverId"
    Write-AgentVersion $detail
    $label = "server $serverId ($($detail.name))"

    if ([string]$detail.status -ne 'Online') {
        throw [AetheusApiException]::new("$label is $($detail.status): an agent that does not answer cannot be updated; nothing sent.", 0, $false)
    }
    $inFlight = Get-PropertyValue $detail 'agentUpdateRequest'
    if ($null -ne $inFlight -and [string]$inFlight.status -notin $AgentUpdateTerminalStatuses) {
        Write-Output "An update is already in flight for ${label}: $(Format-AgentUpdateRequest $inFlight). Nothing sent."
        return
    }
    $compatibility = Get-PropertyValue $detail 'agentCompatibility'
    if ($compatibility -and [string]$compatibility.status -eq 'UpToDate') {
        Write-Output "The agent of $label already runs the latest release ($($compatibility.targetVersion)). Nothing sent."
        return
    }

    $path = "/api/servers/$serverId/agent/update"
    if ($WhatIf) {
        Write-Output "WhatIf: would send POST $path (no body) for $label; nothing sent."
        return
    }
    $response = Invoke-AetheusApi -Method POST -Path $path
    Write-Output "POST $path -> outcome $($response.outcome), request $($response.requestId), status $($response.status), task $($response.taskId)"
    Write-Output "  $($response.sourceVersion) -> $($response.targetVersion); tasks to drain first: $($response.blockingTaskCount); existing request: $($response.existingRequest)"
    if ([string]$response.outcome -eq 'Offline') {
        throw [AetheusApiException]::new("$label is offline according to the API; no update was queued.", 0, $false)
    }
    Write-Output "Follow it with: agent-version -Server $serverId (Confirmed only after a heartbeat of the new session)."
}
