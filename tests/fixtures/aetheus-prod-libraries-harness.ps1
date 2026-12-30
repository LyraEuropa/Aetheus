# SPDX-License-Identifier: EUPL-1.2
# SPDX-FileCopyrightText: 2026 Aetheus contributors
<#
.SYNOPSIS
    Test harness of scripts/aetheus-prod-libraries.ps1 (AetheusProdLibrariesScriptTests), never a production tool.
.DESCRIPTION
    Dot-sources the real Get-AllPage (scripts/aetheus-prod-onboarding.ps1) and the library functions, with test doubles
    in place of what scripts/aetheus-prod.ps1 provides: Invoke-AetheusApi answers from an in-memory set of variable
    libraries and vaults, applies the writes it receives to that memory, records every call and never reaches any
    server; no PAT is involved. The memory holds a decoy secret in an entry whose key name looks like a secret, so the
    test can prove library-get never prints it.
    Scenario: "<command>|<arg>=<value>|..." with command library-get or library-set and the script parameters
    Library, Project, Key, Value (leave Value out for "not given"), WhatIf (any text turns it on).
    Flag in the scenario text: "dropwrites" makes the double accept a write and store nothing (re-read mismatch).
    Each run prints KEY: value lines that the C# test asserts.
#>
param(
    [Parameter(Mandatory)][string]$Scenario,
    [Parameter(Mandatory)][string]$LibrariesScript,
    [Parameter(Mandatory)][string]$OnboardingScript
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

$parts = $Scenario -split '\|'
$Command = $parts[0]
$Library = $null; $Project = $null; $Key = $null; $Value = ''; $ValueGiven = $false; $WhatIf = $false
$dropWrites = $false
foreach ($part in ($parts | Select-Object -Skip 1)) {
    if ($part -eq 'dropwrites') { $dropWrites = $true; continue }
    $index = $part.IndexOf('=')
    $name = $part.Substring(0, $index)
    $text = $part.Substring($index + 1)
    switch ($name) {
        'Library' { $Library = $text }
        'Project' { $Project = $text }
        'Key' { $Key = $text }
        'Value' { $Value = $text; $ValueGiven = $true }
        'WhatIf' { $WhatIf = $true }
    }
}

. $OnboardingScript

# Overrides the onboarding one: two projects, no network.
function Resolve-Project([string]$Reference) {
    Assert-Argument (-not [string]::IsNullOrWhiteSpace($Reference)) "$Command needs -Project <id|name>."
    if ($Reference -in '44', 'Harness') { return [pscustomobject]@{ id = 44; name = 'Harness' } }
    if ($Reference -in '45', 'Other') { return [pscustomobject]@{ id = 45; name = 'Other' } }
    throw [System.ArgumentException]::new("No readable project is named '$Reference'.")
}

$script:ApiCalls = [System.Collections.Generic.List[string]]::new()
$script:Libraries = @(
    [pscustomobject]@{ id = 7; name = 'harness.qa'; projectId = 44; projectName = 'Harness' },
    [pscustomobject]@{ id = 8; name = 'shared.name'; projectId = 44; projectName = 'Harness' },
    [pscustomobject]@{ id = 9; name = 'shared.name'; projectId = 45; projectName = 'Other' })
$script:Entries = @{
    7 = [System.Collections.Generic.List[object]]::new(@(
            [pscustomobject]@{ id = 70; key = 'QA_URL'; value = 'https://old.example.invalid'; versionCount = 1 },
            [pscustomobject]@{ id = 71; key = 'ADMIN_PASSWORD'; value = 'DECOY-SECRET-VALUE'; versionCount = 1 },
            [pscustomobject]@{ id = 72; key = 'HOST_PREFIX'; value = ''; versionCount = 1 }))
    8 = [System.Collections.Generic.List[object]]::new()
    9 = [System.Collections.Generic.List[object]]::new()
}
$script:Vaults = @('vault.only', 'harness.qa')

function Invoke-AetheusApi {
    param([Parameter(Mandatory)][string]$Path, [string]$Method = 'GET', $Body)
    $script:ApiCalls.Add("$Method $Path" + $(if ($null -ne $Body) { ' body=' + (ConvertTo-Json -InputObject $Body -Compress) } else { '' }))
    if ($Method -eq 'GET' -and $Path -like '/api/variable-libraries?search=*') {
        $search = [Uri]::UnescapeDataString(($Path -replace '^[^=]*=', '' -replace '&.*$', ''))
        $items = @($script:Libraries | Where-Object { $_.name -like "*$search*" })
        return [pscustomobject]@{ items = $items; hasNext = $false }
    }
    if ($Method -eq 'GET' -and $Path -match '^/api/variable-libraries/(\d+)$') {
        $found = @($script:Libraries | Where-Object { $_.id -eq [int]$Matches[1] })
        if ($found.Count -eq 0) { throw [AetheusApiException]::new("GET $Path answered HTTP 404: (empty body)", 404, $false) }
        return $found[0]
    }
    if ($Method -eq 'GET' -and $Path -match '^/api/variable-libraries/(\d+)/entries\?') {
        return [pscustomobject]@{ items = @($script:Entries[[int]$Matches[1]]); hasNext = $false }
    }
    if ($Method -eq 'POST' -and $Path -match '^/api/variable-libraries/(\d+)/entries$') {
        $entry = [pscustomobject]@{ id = 900 + $script:Entries[[int]$Matches[1]].Count; key = $Body.key; value = $Body.value; versionCount = 1 }
        if (-not $dropWrites) { $script:Entries[[int]$Matches[1]].Add($entry) }
        return $entry
    }
    if ($Method -eq 'PUT' -and $Path -match '^/api/variable-libraries/(\d+)/entries/(\d+)$') {
        $entry = $script:Entries[[int]$Matches[1]] | Where-Object { $_.id -eq [int]$Matches[2] }
        if (-not $dropWrites) { $entry.value = $Body.value }
        return $entry
    }
    if ($Method -eq 'GET' -and $Path -eq '/api/vaults/names') { return , @($script:Vaults) }
    throw "harness: no answer scripted for $Method $Path"
}

. $LibrariesScript

try {
    $output = if ($Command -eq 'library-get') { Show-LibraryEntry } else { Set-LibraryEntry }
    $output | ForEach-Object { Write-Host "OUT: $_" }
    Write-Host 'OUTCOME: completed'
}
catch {
    Write-Host "OUTCOME: $($_.Exception.GetType().Name): $($_.Exception.Message)"
}
$writes = @($script:ApiCalls | Where-Object { $_ -notlike 'GET *' })
Write-Host "WRITES: $($writes.Count) $($writes -join ', ')"
Write-Host "APICALLS: $($script:ApiCalls -join ' | ')"
