# SPDX-License-Identifier: EUPL-1.2
# SPDX-FileCopyrightText: 2026 Aetheus contributors
<#
.SYNOPSIS
    Test harness of scripts/aetheus-prod-provision.ps1 (AetheusProdProvisionScriptTests), never a production tool.
.DESCRIPTION
    Dot-sources the provision function with test doubles in place of what scripts/aetheus-prod.ps1 provides:
    Invoke-AetheusApi answers from memory, records every call and never reaches any server, and no PAT is involved.
    The provision response of the double carries a decoy secret value in a property the real DTO does not have, so
    the test can prove nothing but names is printed. Each scenario prints KEY: value lines that the C# test asserts.
#>
param(
    [Parameter(Mandatory)][string]$Scenario,
    [Parameter(Mandatory)][string]$ProvisionScript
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

# Parameters of scripts/aetheus-prod.ps1 read by the provision function.
$Command = 'provision'
$Project = 'harness'
$Apply = $Scenario -like '*apply*'
$script:ApiCalls = [System.Collections.Generic.List[string]]::new()
$script:Provisioned = $false

function Resolve-Project([string]$Reference) { return [pscustomobject]@{ id = 44; name = 'Harness' } }

function Invoke-AetheusApi {
    param([Parameter(Mandatory)][string]$Path, [string]$Method = 'GET', $Body)
    $script:ApiCalls.Add("$Method $Path" + $(if ($null -ne $Body) { ' body=' + (ConvertTo-Json -InputObject $Body -Compress) } else { '' }))
    if ($Method -eq 'GET' -and $Path -eq '/api/pipelines/setup/unmet?projectId=44') {
        if ($Scenario -like 'none*' -or ($script:Provisioned -and $Scenario -notlike '*-stuck*')) { return , @() }
        return , @(
            [pscustomobject]@{ kind = 'library'; name = 'harness.qa'; pipelines = @('harness-qa') },
            [pscustomobject]@{ kind = 'vault'; name = 'harness.qa'; pipelines = @('harness-qa', 'harness-deploy') })
    }
    if ($Method -eq 'POST' -and $Path -eq '/api/pipelines/setup/provision-unmet?projectId=44') {
        $script:Provisioned = $true
        return [pscustomobject]@{
            libraries = @([pscustomobject]@{ id = 1; name = 'harness.qa'; keys = @('QA_URL', 'QA_PORT'); filledKeys = @('QA_PORT'); keysCopiedFrom = 'Other / harness.qa' })
            vaults = @([pscustomobject]@{ id = 2; name = 'harness.qa'; keys = @('QA_PASSWORD'); filledKeys = @('QA_PASSWORD'); keysCopiedFrom = $null; secretValue = 'DECOY-SECRET-VALUE' })
        }
    }
    throw "harness: no answer scripted for $Method $Path"
}

. $ProvisionScript

try {
    Invoke-Provision | ForEach-Object { Write-Host "OUT: $_" }
    Write-Host 'OUTCOME: completed'
}
catch {
    Write-Host "OUTCOME: $($_.Exception.GetType().Name): $($_.Exception.Message)"
}
$posts = @($script:ApiCalls | Where-Object { $_ -like 'POST *' })
Write-Host "POSTS: $($posts.Count) $($posts -join ', ')"
Write-Host "APICALLS: $($script:ApiCalls -join ' | ')"
