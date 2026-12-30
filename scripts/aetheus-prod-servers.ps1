# SPDX-License-Identifier: EUPL-1.2
# SPDX-FileCopyrightText: 2026 Aetheus contributors
<#
.SYNOPSIS
    Server commands of scripts/aetheus-prod.ps1: name resolution, agent-version, agent-update, pipeline-runner, ssh-config.
.DESCRIPTION
    Dot-sourced by scripts/aetheus-prod.ps1, never run on its own: its functions read that script's parameters
    ($Server, $WhatIf, $Enable, $Disable) and call its Invoke-AetheusApi, so the PAT stays in that script's variable.
    Every call goes to the existing production API (src/Aetheus.Back/Components/Servers/ServersController.cs):
      GET api/servers (paged ServerDto), GET api/servers/{id} (ServerDetailDto), POST api/servers/{id}/agent/update,
      POST api/servers/{id}/pipeline-runner, GET api/pipelines/runs/active?serverId={id} (PipelinesController.cs).
    agent-update targets ONE server and never calls api/servers/agent/update-all. Its preconditions follow
    docs/runbooks/agent-compatibility-and-safe-update.md: an offline or disabled server is refused (the single-server
    endpoint does not check it, and an offline agent must never look updated), an update request already in flight
    is reported and not repeated, an agent already on the offered release is left alone. Work already running on the
    server is not a refusal: the backend reserves the server and queues the update once that work has drained.
    pipeline-runner -Disable is refused while an active run has a step on the server: that run's workspace is there, and
    its next steps would be placed on another server without it. Only the runs the PAT can read are seen.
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

function Format-SshSetting($Setting) {
    $value = Get-PropertyValue $Setting 'value'
    $source = Get-PropertyValue $Setting 'source'
    if ($null -eq $value) { $value = 'unknown' }
    if ($null -eq $source) { $source = 'unknown' }
    $text = "$value (source $source)"
    if (Get-PropertyValue $Setting 'overriddenInMatch') { $text += ', overridden in a Match block' }
    return $text
}

# Read only: the SSH report the server's agent stored (ServerDetailDto.SshConfig). Key lists are printed as counts; a
# recent change about one key is printed with the message the server stored, which names its type and fingerprint.
function Show-SshConfig {
    $serverId = Resolve-ServerId $Server
    $detail = Invoke-AetheusApi -Path "/api/servers/$serverId"
    Write-Output "Server $serverId $($detail.name)"
    $ssh = Get-PropertyValue $detail 'sshConfig'
    if ($null -eq $ssh) {
        Write-Output '  SSH: no report stored (the agent never reported one); every setting is unknown.'
        return
    }
    $snapshot = $ssh.snapshot
    Write-Output "  Collected: $($snapshot.collected)"
    Write-Output "  PasswordAuthentication: $(Format-SshSetting $snapshot.passwordAuthentication)"
    Write-Output "  PermitRootLogin: $(Format-SshSetting $snapshot.permitRootLogin)"
    Write-Output "  AuthorizedKeysFile: $(Format-SshSetting $snapshot.authorizedKeysFile)"
    $unreadable = @($snapshot.unreadableFiles)
    Write-Output "  UnreadableFiles: $(if ($unreadable.Count) { $unreadable -join ', ' } else { 'none' })"
    $files = @($snapshot.authorizedKeys)
    Write-Output "  AuthorizedKeys: $($files.Count) file(s)"
    foreach ($file in $files) {
        $count = if ([string]$file.state -eq 'Read') { "$(@($file.keys).Count) key(s)" }
        elseif ([string]$file.state -eq 'Absent') { '0 key(s)' }
        else { 'keys unknown' }
        Write-Output "    $($file.user): $($file.state), $count"
    }
    Write-Output "  ObservedAt: $(Format-Time $ssh.observedAt)"
    Write-Output "  LastReportedAt: $(Format-Time (Get-PropertyValue $ssh 'lastReportedAt'))"
    $changes = @($ssh.recentChanges | Sort-Object -Property detectedAt -Descending | Select-Object -First 5)
    Write-Output "  Recent changes (5 most recent): $(if ($changes.Count) { $changes.Count } else { 'none' })"
    foreach ($change in $changes) {
        Write-Output "    $(Format-Time $change.detectedAt) $($change.severity): $($change.message)"
    }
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

function Format-RunnerState($ServerDto) {
    switch (Get-PropertyValue $ServerDto 'pipelineRunnerEnabled') {
        $true { return 'enabled' }
        $false { return 'disabled' }
        default { return 'unknown (the server never sent a heartbeat)' }
    }
}

function Invoke-PipelineRunner {
    Assert-Argument (-not ($Enable -and $Disable)) 'pipeline-runner takes -Enable or -Disable, not both.'
    $serverId = Resolve-ServerId $Server
    $detail = Invoke-AetheusApi -Path "/api/servers/$serverId"
    $label = "server $serverId ($($detail.name))"
    $state = Format-RunnerState $detail
    Write-Output "Pipeline runner of ${label}: $state"
    $runs = @(Invoke-AetheusApi -Path "/api/pipelines/runs/active?serverId=$serverId" | ForEach-Object { $_ })
    $names = @($runs | ForEach-Object { "$($_.id) $($_.pipelineName) #$($_.buildNumber) ($($_.status))" })
    Write-Output "  active runs using it: $(if ($names.Count -gt 0) { $names -join ', ' } else { 'none' })"
    if (-not $Enable -and -not $Disable) { return }

    $wanted = if ($Enable) { 'enabled' } else { 'disabled' }
    if ($state -eq $wanted) {
        Write-Output "Already $wanted. Nothing sent."
        return
    }
    if ($Disable -and $names.Count -gt 0) {
        throw [AetheusApiException]::new("$label is used by active run(s) $($names -join ', '): their next steps would leave their workspace. Wait for their end; nothing sent.", 0, $false)
    }
    $path = "/api/servers/$serverId/pipeline-runner"
    $body = @{ enabled = [bool]$Enable }
    if ($WhatIf) {
        Write-Output "WhatIf: would send POST $path $(ConvertTo-Json $body -Compress) for $label; nothing sent."
        return
    }
    $null = Invoke-AetheusApi -Method POST -Path $path -Body $body
    $after = Format-RunnerState (Invoke-AetheusApi -Path "/api/servers/$serverId")
    if ($after -ne $wanted) {
        throw [AetheusApiException]::new("$label reads '$after' after the change, expected '$wanted'.", 0, $false)
    }
    Write-Output "Pipeline runner of ${label}: $after (read back)."
}
