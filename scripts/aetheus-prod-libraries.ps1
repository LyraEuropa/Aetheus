# SPDX-License-Identifier: EUPL-1.2
# SPDX-FileCopyrightText: 2026 Aetheus contributors
<#
.SYNOPSIS
    The library-get and library-set commands of scripts/aetheus-prod.ps1: read and set one NON-SECRET value of a
    production variable library.
.DESCRIPTION
    Dot-sourced by scripts/aetheus-prod.ps1, never run on its own: its functions read that script's parameters
    ($Library, $Project, $Key, $Value, $ValueGiven, $WhatIf) and call its Resolve-Project, Get-AllPage and
    Invoke-AetheusApi, so the PAT stays in that script's variable.
    Routes (src/Aetheus.Back/Components/VariableLibraries/VariableLibrariesController.cs, [Authorize], Read to list,
    Write to create or update an entry; the caller's PAT must hold Write on the library):
      GET  api/variable-libraries?search=<name>&page=&pageSize=       -> paged { id, name, projectId, projectName, ... }
      GET  api/variable-libraries/{id}                                -> one library (404 when unknown or not readable)
      GET  api/variable-libraries/{id}/entries?page=&pageSize=        -> paged { id, key, value, versionCount }
      POST api/variable-libraries/{id}/entries      { key, value }    -> creates the entry (a new version 1)
      PUT  api/variable-libraries/{id}/entries/{entryId} { key, value } -> updates it (a new version, none when unchanged)
      GET  api/vaults/names                                           -> the vault names, only to tell "this is a vault"
    A variable library holds plain configuration values; its entries have NO secret flag. Secrets live in a vault
    (api/vaults), which this script never reads or writes. So the secret rule is enforced here, conservatively:
      - a name that matches only a vault is refused (use the vault in Aetheus);
      - a key whose name says it is a secret (password, secret, token, credential, passphrase, private/api/access/signing
        key) is refused by library-set, and library-get shows its value masked.
    The value of a library-set is a non-secret by construction, so it is echoed back (cut at 200 characters).
#>

$LibraryEntryMaxValueLength = 10000
$LibrarySecretKeyPattern = '(?i)PASSWORD|PASSWD|PASSPHRASE|SECRET|TOKEN|CREDENTIAL|(PRIVATE|API|ACCESS|SIGNING)[_.\- ]?KEY|(^|[_.\- ])(PWD|PAT)([_.\- ]|$)'

function Test-SecretLikeKey([string]$KeyName) {
    return $KeyName -match $LibrarySecretKeyPattern
}

# One library by id, or by exact (case-insensitive) name, narrowed by -Project. Refuses an unknown or ambiguous name,
# and says so when the name exists only as a vault.
function Resolve-VariableLibrary([string]$Reference, [string]$ProjectReference) {
    Assert-Argument (-not [string]::IsNullOrWhiteSpace($Reference)) "$Command needs -Library <id|name>."
    if ($Reference -match '^\d+$') { return Invoke-AetheusApi -Path "/api/variable-libraries/$Reference" }
    $candidates = @(Get-AllPage "/api/variable-libraries?search=$([Uri]::EscapeDataString($Reference))" | ForEach-Object { $_ } |
            Where-Object { [string]::Equals($_.name, $Reference, [StringComparison]::OrdinalIgnoreCase) })
    $scope = ''
    if (-not [string]::IsNullOrWhiteSpace($ProjectReference)) {
        $owner = Resolve-Project $ProjectReference
        $candidates = @($candidates | Where-Object { $null -ne $_.projectId -and [int]$_.projectId -eq [int]$owner.id })
        $scope = " in project $($owner.id) '$($owner.name)'"
    }
    if ($candidates.Count -eq 1) { return $candidates[0] }
    if ($candidates.Count -gt 1) {
        $list = ($candidates | ForEach-Object { "$($_.id) (project $(if ($_.projectName) { $_.projectName } else { '-' }))" }) -join ', '
        throw [System.ArgumentException]::new("Several variable libraries are named '$Reference'$scope`: $list. Pass the id, or -Project.")
    }
    $vaultNames = @((Invoke-AetheusApi -Path '/api/vaults/names') | ForEach-Object { $_ })
    if (@($vaultNames | Where-Object { [string]::Equals([string]$_, $Reference, [StringComparison]::OrdinalIgnoreCase) }).Count -gt 0) {
        throw [System.ArgumentException]::new("'$Reference' is a vault, not a variable library: $Command handles non-secret library values only. Use the vault in Aetheus.")
    }
    throw [System.ArgumentException]::new("No readable variable library is named '$Reference'$scope.")
}

function Get-LibraryEntryList([int]$LibraryId) {
    # Piped so the caller gets the entries themselves, not the one array Get-AllPage returns.
    return Get-AllPage "/api/variable-libraries/$LibraryId/entries" | ForEach-Object { $_ }
}

function Format-LibraryValue([string]$KeyName, [string]$Text) {
    if (Test-SecretLikeKey $KeyName) { return '******** (masked: the key name looks like a secret)' }
    if ($Text.Length -gt 200) { return $Text.Substring(0, 200) + "... ($($Text.Length) characters)" }
    return $Text
}

function Show-LibraryEntry {
    $library = Resolve-VariableLibrary $Library $Project
    $entries = @(Get-LibraryEntryList ([int]$library.id))
    if (-not [string]::IsNullOrWhiteSpace($Key)) {
        $entries = @($entries | Where-Object { [string]::Equals($_.key, $Key, [StringComparison]::OrdinalIgnoreCase) })
        Assert-Argument ($entries.Count -gt 0) "Library $($library.id) '$($library.name)' has no entry '$Key'."
    }
    Write-Output "Library $($library.id) '$($library.name)' (project $(if ($library.projectName) { $library.projectName } else { '-' })): $($entries.Count) entr$(if ($entries.Count -eq 1) { 'y' } else { 'ies' })"
    foreach ($entry in ($entries | Sort-Object -Property key)) {
        Write-Output ('  {0} = {1}' -f $entry.key, (Format-LibraryValue ([string]$entry.key) ([string]$entry.value)))
    }
}

function Set-LibraryEntry {
    Assert-Argument (-not [string]::IsNullOrWhiteSpace($Key)) 'library-set needs -Key <key>.'
    Assert-Argument $ValueGiven 'library-set needs -Value <value> (an empty string is a value).'
    Assert-Argument ($Value.Length -le $LibraryEntryMaxValueLength) "library-set: the value is longer than $LibraryEntryMaxValueLength characters."
    Assert-Argument (-not (Test-SecretLikeKey $Key)) "library-set refuses key '$Key': its name looks like a secret, and a variable library holds non-secret values only. Put it in a vault in Aetheus."
    $library = Resolve-VariableLibrary $Library $Project
    $libraryId = [int]$library.id
    $existing = @(Get-LibraryEntryList $libraryId | Where-Object { [string]::Equals($_.key, $Key, [StringComparison]::OrdinalIgnoreCase) })
    Assert-Argument ($existing.Count -le 1) "Library $libraryId '$($library.name)' holds several entries named '$Key' (case apart): fix it in Aetheus first."
    $target = "library $libraryId '$($library.name)' key $Key"
    if ($existing.Count -eq 1) {
        Assert-Argument ([string]::Equals($existing[0].key, $Key, [StringComparison]::Ordinal)) "Library $libraryId '$($library.name)' already has the key '$($existing[0].key)': use that exact case."
        if ([string]::Equals([string]$existing[0].value, $Value, [StringComparison]::Ordinal)) {
            Write-Output "Unchanged: $target already holds that value."
            return
        }
        $action = 'update'
        $entryId = [int]$existing[0].id
    }
    else {
        $action = 'create'
        $entryId = 0
    }
    Write-Output "Plan: $action $target = $(Format-LibraryValue $Key $Value)"
    if ($WhatIf) {
        Write-Output 'WhatIf: nothing sent.'
        return
    }
    $body = [ordered]@{ key = $Key; value = $Value }
    if ($action -eq 'create') {
        $saved = Invoke-AetheusApi -Method POST -Path "/api/variable-libraries/$libraryId/entries" -Body $body
    }
    else {
        $saved = Invoke-AetheusApi -Method PUT -Path "/api/variable-libraries/$libraryId/entries/$entryId" -Body $body
    }
    $readBack = @(Get-LibraryEntryList $libraryId | Where-Object { [string]::Equals($_.key, $Key, [StringComparison]::Ordinal) })
    if ($readBack.Count -ne 1 -or -not [string]::Equals([string]$readBack[0].value, $Value, [StringComparison]::Ordinal)) {
        throw [AetheusApiException]::new("library-set: $target was sent but the re-read does not hold the value.", 0, $false)
    }
    Write-Output "Done: $($action)d entry $($saved.id) of $target, re-read matches."
}
