# SPDX-License-Identifier: EUPL-1.2
# SPDX-FileCopyrightText: 2026 Aetheus contributors
<#
.SYNOPSIS
    Test harness of scripts/aetheus-prod-onboarding.ps1 (AetheusProdOnboardingScriptTests), never a production tool.
.DESCRIPTION
    Dot-sources the onboarding functions with test doubles in place of what scripts/aetheus-prod.ps1 provides:
    Invoke-AetheusApi answers from memory and never reaches any server, Get-PatToken returns a fake token, and a
    `git` function shadows the git executable, so no network, no real repository and no real PAT are involved.
    Each scenario prints KEY: value lines that the C# test asserts.
#>
param(
    [Parameter(Mandatory)][string]$Scenario,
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

class AetheusAuthException : System.Exception {
    AetheusAuthException([string]$message) : base($message) {}
}

function Assert-Argument([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw [System.ArgumentException]::new($Message) }
}

# Parameters of scripts/aetheus-prod.ps1 read by the onboarding functions.
$Command = 'harness'
$Project = ''
$Repo = 7
$Source = 'C:\harness\source-repository'
$Branch = 'develop'
$WhatIf = $Scenario -like '*whatif'

$FakeToken = 'aeth_pat_harnessFakeTokenNotARealSecret'
$FakeUser = 'harness-user'
$FakeHeader = 'Authorization: Basic ' + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes("${FakeUser}:$FakeToken"))
$CloneUrl = 'https://aetheus.invalid/git/harness.git'
$Sha = '0123456789abcdef0123456789abcdef01234567'
$script:ApiCalls = [System.Collections.Generic.List[string]]::new()
$script:WorkDirectory = $null

function Get-PatToken { return $FakeToken }

# The same rendering as scripts/aetheus-prod.ps1.
function Format-Time($Value) {
    if ($null -eq $Value) { return '-' }
    $time = if ($Value -is [datetime]) { $Value } else { [datetime]::Parse([string]$Value, [Globalization.CultureInfo]::InvariantCulture) }
    if ($time.Kind -eq [DateTimeKind]::Local) { $time = $time.ToUniversalTime() }
    return $time.ToString('yyyy-MM-dd HH:mm:ss') + ' UTC'
}

function Invoke-AetheusApi {
    param([Parameter(Mandatory)][string]$Path, [string]$Method = 'GET', $Body)
    $script:ApiCalls.Add("$Method $Path")
    if ($Method -eq 'GET' -and $Path -eq "/api/git/repos/$Repo") {
        return [pscustomobject]@{ isExternalMirror = ($Scenario -like 'sync-*' -and $Scenario -ne 'sync-not-a-mirror'); cloneUrl = $CloneUrl; projectId = 42; slug = 'harness-mirror' }
    }
    if ($Scenario -like 'register-*' -or $Scenario -like 'copy-*') {
        # The list of a project: its own pipeline 10, and 11 of one of its environments, which carries the same name.
        $listed = @(
            if ($Scenario -ne 'register-environment-only') { [pscustomobject]@{ id = 10; name = 'atlas-ci'; projectId = 42; environmentId = $null } }
            [pscustomobject]@{ id = 11; name = 'atlas-ci'; projectId = $null; environmentId = 4 })
        switch ("$Method $Path") {
            'GET /api/external-repos/project/42' { return $null }
            'GET /api/git/repos?projectId=42&page=1&pageSize=200' { return [pscustomobject]@{ items = @([pscustomobject]@{ id = 7; slug = 'atlas'; isExternalMirror = $false; isAdditionalSource = $false; isConfiguration = $false }); hasNext = $false } }
            'GET /api/git/repos/7/tree?ref=develop&path=.pipeline&page=1&pageSize=200' { return [pscustomobject]@{ items = @([pscustomobject]@{ type = 'Blob'; name = 'atlas-ci.yaml' }); hasNext = $false } }
            'GET /api/git/repos/7/blob?ref=develop&path=.pipeline%2Fatlas-ci.yaml' { return [pscustomobject]@{ content = 'name: atlas-ci' } }
            'GET /api/Pipelines?projectId=42&page=1&pageSize=200' { return [pscustomobject]@{ items = $listed; hasNext = $false } }
            'GET /api/Pipelines/10' { return [pscustomobject]@{ yamlDefinition = 'name: atlas-ci'; sourceBranch = 'develop' } }
            'GET /api/Pipelines/11' { return [pscustomobject]@{ yamlDefinition = 'name: of-the-environment'; sourceBranch = $null } }
            'POST /api/Pipelines' { return [pscustomobject]@{ id = 12 } }
            'POST /api/pipelines/setup/copy-plan' {
                Write-Host "COPIED-IDS: $($Body.pipelineIds -join ',')"
                return [pscustomobject]@{ pipelines = @(); libraries = @(); vaults = @() }
            }
        }
    }
    if ($Method -eq 'GET' -and $Path -eq '/api/external-repos/project/42') {
        if ($Scenario -eq 'sync-no-external-source') { return $null }
        return [pscustomobject]@{ slug = $(if ($Scenario -eq 'sync-other-mirror') { 'another-mirror' } else { 'harness-mirror' }) }
    }
    if ($Method -eq 'POST' -and $Path -eq '/api/external-repos/project/42/sync') {
        $failed = $Scenario -eq 'sync-fetch-fails'
        return [pscustomobject]@{ mirrorStatus = $(if ($failed) { 'Error' } else { 'Ready' }); lastFetchedAt = '2026-12-17T18:40:00Z'; lastFetchError = $(if ($failed) { 'could not resolve host github.com' } else { $null }) }
    }
    if ($Method -eq 'GET' -and $Path -eq "/api/git/repos/$Repo/commits?ref=develop&page=1&pageSize=1") {
        return [pscustomobject]@{ items = @([pscustomobject]@{ sha = $Sha; message = 'feat: harness head' }) }
    }
    if ($Method -eq 'GET' -and $Path -eq '/api/organizations/administered') {
        # One object per response, an array included, as Invoke-RestMethod hands it over.
        $organizations = @([pscustomobject]@{ id = 8; name = 'Dacer' }, [pscustomobject]@{ id = 3; name = 'Aetheus' })
        return , $(if ($Scenario -eq 'project-single') { @($organizations[1]) } else { $organizations })
    }
    if ($Method -eq 'POST' -and $Path -eq '/api/Projects') {
        return [pscustomobject]@{ id = 42; name = $Body.name; organizationId = $Body.organizationId; defaultBranch = $Body.defaultBranch }
    }
    if ($Method -eq 'GET' -and $Path -eq '/api/Users/me') { return [pscustomobject]@{ username = $FakeUser } }
    throw "harness: no answer scripted for $Method $Path"
}

. $OnboardingScript

# The name the in-memory project of the dummy-guard scenario carries; Resolve-Project calls the API double above
# otherwise, the guard under test runs on the name it returns.
function Resolve-Project([string]$Reference) { return [pscustomobject]@{ id = 42; name = $Reference } }

function Get-GitVerb([object[]]$Arguments) {
    for ($i = 0; $i -lt $Arguments.Count; $i++) {
        if ($Arguments[$i] -in '-c', '-C') { $i++; continue }
        return [string]$Arguments[$i]
    }
    return ''
}

# Shadows the git executable. Records, for every call that talks to Aetheus, whether the credential helper is
# cleared on its command line, whether prompts are off and whether the PAT is in any file of the temporary mirror.
function git {
    $arguments = @($args | ForEach-Object { [string]$_ })
    $verb = Get-GitVerb $arguments
    $helperCleared = $false
    for ($i = 0; $i -lt $arguments.Count - 1; $i++) {
        if ($arguments[$i] -ceq '-c' -and $arguments[$i + 1] -ceq 'credential.helper=') { $helperCleared = $true }
    }
    switch ($verb) {
        'clone' {
            $script:WorkDirectory = $arguments[-1]
            [void](New-Item -ItemType Directory -Path $script:WorkDirectory)
            Set-Content -LiteralPath (Join-Path $script:WorkDirectory 'config') -Value "[core]`n`tbare = true"
            $global:LASTEXITCODE = 0
            return
        }
        'for-each-ref' {
            $global:LASTEXITCODE = 0
            return @("$Sha refs/heads/develop", "$Sha refs/tags/v1")
        }
        { $_ -eq 'ls-remote' -and $WhatIf } {
            Write-Host "GITCALL: $($arguments -join ' ') patInEnv=$($null -ne $env:GIT_CONFIG_VALUE_0)"
            $global:LASTEXITCODE = 0
            return @("$Sha`trefs/heads/develop", "$Sha`trefs/heads/main", "$Sha`trefs/tags/v1", "$Sha`trefs/tags/v1^{}")
        }
        { $_ -in 'push', 'ls-remote' } {
            $inFiles = @(Get-ChildItem -LiteralPath $script:WorkDirectory -Recurse -File |
                    Select-String -SimpleMatch -Pattern $FakeToken, ([Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes("${FakeUser}:$FakeToken")))).Count -gt 0
            Write-Host ("GITCALL: {0} helperCleared={1} prompt={2} gcmInteractive={3} headerInEnv={4} tokenInFiles={5}" -f $verb, $helperCleared,
                $env:GIT_TERMINAL_PROMPT, $env:GCM_INTERACTIVE, ($env:GIT_CONFIG_VALUE_0 -ceq $FakeHeader), $inFiles)
            if ($verb -eq 'push' -and $Scenario -like 'push-rejected*') {
                $global:LASTEXITCODE = 128
                return "fatal: Authentication failed for '$CloneUrl'"
            }
            $global:LASTEXITCODE = 0
            if ($verb -eq 'ls-remote') { return @("$Sha`trefs/heads/develop", "$Sha`trefs/tags/v1") }
            return
        }
        default { throw "harness: unexpected git call: $($arguments -join ' ')" }
    }
}

if ($Scenario -like '*cleanup-fails') {
    # Shadows the cmdlet inside the function under test: the deletion of the temporary mirror fails.
    function Remove-Item { throw [System.IO.IOException]::new('simulated: the mirror is locked') }
}

switch -Wildcard ($Scenario) {
    'dummy-names' {
        foreach ($name in 'zz-a', 'ZZ-a', 'Zz-a', 'zZ-a', 'Wordmorrow', 'a-zz-b') {
            Write-Host "DUMMY: $name=$(Test-DummyProjectName $name)"
        }
    }
    'delete-*' {
        $Project = $Scenario.Substring('delete-'.Length)
        try {
            Invoke-ProjectDelete
            Write-Host 'OUTCOME: completed'
        }
        catch {
            Write-Host "OUTCOME: $($_.Exception.GetType().Name)"
        }
        Write-Host "APICALLS: $($script:ApiCalls.Count) $($script:ApiCalls -join ', ')"
    }
    'project-*' {
        function Get-ProjectList { return @() }
        $Name = 'zz-harness'
        $Repository = ''
        $Description = ''
        $Organization = switch ($Scenario) { 'project-named' { 8 } 'project-unknown' { 99 } default { 0 } }
        try {
            Invoke-ProjectCreate | ForEach-Object { Write-Host "OUT: $_" }
            Write-Host 'OUTCOME: completed'
        }
        catch {
            Write-Host "OUTCOME: $($_.Exception.GetType().Name): $($_.Exception.Message)"
        }
        Write-Host "APICALLS: $($script:ApiCalls.Count) $($script:ApiCalls -join ', ')"
    }
    'create-whatif' {
        $Project = '42'
        $Name = 'harness-new'
        $Description = 'text'
        Invoke-RepositoryCreate | ForEach-Object { Write-Host "OUT: $_" }
        Write-Host "APICALLS: $($script:ApiCalls.Count) $($script:ApiCalls -join ', ')"
    }
    'push-whatif' {
        Invoke-RepositoryPush | ForEach-Object { Write-Host "OUT: $_" }
        Write-Host "APICALLS: $($script:ApiCalls.Count) $($script:ApiCalls -join ', ')"
        Write-Host "CLONED: $($null -ne $script:WorkDirectory)"
        break
    }
    'push-*' {
        # A variable the caller already had is given back its own value, not removed.
        [Environment]::SetEnvironmentVariable('GIT_TERMINAL_PROMPT', 'caller-value')
        # The others start absent, whatever the machine running the test defines, so their removal is observable.
        foreach ($key in 'GIT_CONFIG_COUNT', 'GIT_CONFIG_KEY_0', 'GIT_CONFIG_VALUE_0', 'GCM_INTERACTIVE') {
            [Environment]::SetEnvironmentVariable($key, [NullString]::Value)
        }
        try {
            Invoke-RepositoryPush 3>&1 | ForEach-Object { Write-Host "OUT: $_" }
            Write-Host 'OUTCOME: completed'
        }
        catch {
            Write-Host "OUTCOME: $($_.Exception.GetType().Name): $($_.Exception.Message)"
        }
        foreach ($key in 'GIT_CONFIG_COUNT', 'GIT_CONFIG_KEY_0', 'GIT_CONFIG_VALUE_0', 'GCM_INTERACTIVE') {
            Write-Host "ENVAFTER: $key=$($null -ne [Environment]::GetEnvironmentVariable($key))"
        }
        Write-Host "PROMPTAFTER: $([Environment]::GetEnvironmentVariable('GIT_TERMINAL_PROMPT'))"
        $leaked = @(Get-ChildItem env: | Where-Object { $_.Value -like "*$FakeToken*" -or $_.Value -ceq $FakeHeader }).Count
        Write-Host "PATINENV: $leaked"
        Write-Host "MIRRORLEFT: $(Test-Path -LiteralPath $script:WorkDirectory)"
        # The shadowed Remove-Item left the mirror behind on purpose; the real cmdlet removes it now.
        if (Test-Path -LiteralPath $script:WorkDirectory) { Microsoft.PowerShell.Management\Remove-Item -LiteralPath $script:WorkDirectory -Recurse -Force }
    }
    { $_ -like 'register-*' -or $_ -like 'copy-*' } {
        $Project = 'atlas'
        $From = 'source'
        $Prefix = ''
        $SourcePrefix = ''
        $Only = @('atlas-ci')
        $PlanOnly = $true
        try {
            $(if ($Scenario -like 'copy-*') { Invoke-PipelineCopy } else { Invoke-PipelineRegister }) | ForEach-Object { Write-Host "OUT: $_" }
            Write-Host 'OUTCOME: completed'
        }
        catch {
            Write-Host "OUTCOME: $($_.Exception.GetType().Name): $($_.Exception.Message)"
        }
        Write-Host "APICALLS: $($script:ApiCalls.Count) $($script:ApiCalls -join ', ')"
    }
    'sync-*' {
        try {
            Invoke-RepositorySync 3>&1 | ForEach-Object { Write-Host "OUT: $_" }
            Write-Host 'OUTCOME: completed'
        }
        catch {
            Write-Host "OUTCOME: $($_.Exception.GetType().Name): $($_.Exception.Message)"
        }
        Write-Host "APICALLS: $($script:ApiCalls.Count) $($script:ApiCalls -join ', ')"
    }
    default { throw "harness: unknown scenario $Scenario" }
}
