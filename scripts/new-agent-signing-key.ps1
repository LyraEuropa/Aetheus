# SPDX-License-Identifier: EUPL-1.2
<#
.SYNOPSIS
    Generates an ECDSA P-256 key pair for signing agent release archives (ADR-063).

.DESCRIPTION
    Prints, on the console only (nothing is written to disk):
      1. the PRIVATE key (base64 PKCS#8, one line): put it in the pipeline secret vault as
         AGENT_SIGNING_PRIVATE_KEY, then close this window. It must never be committed, mailed or kept in a file.
      2. the entry to add to src/Aetheus.Shared/Components/Agents/trusted-agent-release-keys.json ("keys" array).
      3. the key id the signature carries (32 hex chars of the SHA-256 of the public key).

    Rotation: add the NEXT public key to the trusted file next to the current one, release, wait for the fleet, then
    switch the vault secret (ADR-063, "Rotation").

.PARAMETER Label
    Free text stored with the public key in the trusted file (who, when). Default: the current date.

.EXAMPLE
    pwsh scripts/new-agent-signing-key.ps1 -Label "agent release key 2026-11"
#>
[CmdletBinding()]
param(
    [string]$Label = ("agent release key " + (Get-Date -Format 'yyyy-MM-dd'))
)

$ErrorActionPreference = 'Stop'

$ecdsa = [System.Security.Cryptography.ECDsa]::Create([System.Security.Cryptography.ECCurve]::CreateFromFriendlyName('nistP256'))
try {
    $private = [Convert]::ToBase64String($ecdsa.ExportPkcs8PrivateKey())
    $publicDer = $ecdsa.ExportSubjectPublicKeyInfo()
    $public = [Convert]::ToBase64String($publicDer)
    $keyId = [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($publicDer)).Substring(0, 32).ToLowerInvariant()
}
finally {
    $ecdsa.Dispose()
}

$entry = [ordered]@{ label = $Label; publicKey = $public } | ConvertTo-Json -Compress

Write-Host ''
Write-Host '1. PRIVATE key - secret vault variable AGENT_SIGNING_PRIVATE_KEY (never commit it, never keep it in a file):' -ForegroundColor Yellow
Write-Host $private
Write-Host ''
Write-Host '2. Entry to add to the "keys" array of src/Aetheus.Shared/Components/Agents/trusted-agent-release-keys.json:' -ForegroundColor Yellow
Write-Host $entry
Write-Host ''
Write-Host "3. Key id carried by the signatures: $keyId" -ForegroundColor Yellow
Write-Host ''
