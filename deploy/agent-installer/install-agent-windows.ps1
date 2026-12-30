# SPDX-License-Identifier: EUPL-1.2
# SPDX-FileCopyrightText: 2026 Aetheus contributors
<#
.SYNOPSIS
    Aetheus Agent - Windows Installation Script

.DESCRIPTION
    Run from inside the extracted agent directory (e.g. C:\Program Files\AetheusAgent).
    Prompts for server URL, registration token and optional agent name,
    writes appsettings.json, registers a Windows service and starts it.
    Self-elevates to Administrator if needed.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\install-agent-windows.ps1
    powershell -ExecutionPolicy Bypass -File .\install-agent-windows.ps1 -ServerUrl "https://example.com" -Token "TOKEN"
#>
# CmdletBinding: an unknown parameter is a binding error, never silently ignored while the installer runs.
[CmdletBinding()]
param(
    [string]$ServerUrl,
    [string]$Token,
    [string]$Name,
    [string]$InstallDir = "C:\Program Files\AetheusAgent",
    [string]$WorkDir = "C:\ProgramData\AetheusAgent",
    [string]$ServiceName = "AetheusAgent",
    # DEV ONLY: skip TLS certificate validation (backend API + pipeline git clones).
    # Auto-enabled when the server URL is localhost. Never use in production.
    [switch]$AllowInsecureCerts,
    # Skip the pipeline-runner host-tool install (Git via winget/choco).
    # Application SDKs are provided by locked OCI images.
    [switch]$NoPipelineRunner,
    # ADR-065: the agent's service account joins docker-users by default when Docker Desktop is installed, so it
    # reaches the Linux engine of the signed-in user's Docker Desktop (security scanners, jscpd, QA stack, container
    # steps). That access is administrator-equivalent, like the docker group on Linux: the install warns, and an
    # interactive install asks for an explicit yes first (a refusal continues as -NoDocker). -NoDocker leaves it out.
    [switch]$NoDocker,
    # Kept for the install commands written before ADR-065: Docker access is now the default.
    [switch]$EnableDocker,
    # Suppress acknowledgement prompts for automated/local smoke installations.
    [switch]$NonInteractive,
    # Internal test hook: validate path safety before elevation or filesystem mutation.
    [switch]$ValidatePathsOnly,
    # Internal test hook: classify the agent log text in this file as the enrollment check does, then exit.
    [string]$ClassifyEnrollmentLog,
    # Internal test hook: decide the docker-users step from the 'net localgroup docker-users' output in this file
    # (the single line GROUP-MISSING when the group does not exist), as the install does, then exit.
    [string]$ClassifyDockerAccess,
    # Internal test hook: with -ClassifyDockerAccess, the answer typed at the docker-users acknowledgement.
    [string]$DockerAnswer,
    # Internal (self-elevation): path of a transient file holding the registration
    # token, so the token never appears on the elevated process's command line.
    [string]$TokenFile,
    # Internal (self-elevation): the elevated run records its output here, and the unelevated caller prints
    # it once the elevated window has closed, so a failed elevated install is never a bare "exit 1".
    [string]$TranscriptFile,
    # Internal test hook: check the token of -TokenFile with -ServerUrl as the install does, print the verdict, then exit.
    [switch]$CheckTokenOnly,
    # Internal test hook: replay the transcript in this file as the unelevated caller does, then exit.
    [string]$ReplayTranscript
)

$ErrorActionPreference = "Stop"

# The agent logs to the Windows Event Log under this source (Program.cs of Aetheus.Agent.Windows), as the
# Linux agent logs to journald (ADR-064). The installer registers it and proves enrollment from its events.
$EventLogSource = "Aetheus Agent"

# The verdict on the agent's own log lines: READY once it enrolled AND sent the initial heartbeat that
# publishes its contract, FAILED on an enrollment failure line, PENDING otherwise. The same signals
# install-agent-linux.sh reads from journald, and like it a failure line wins.
function Get-AgentEnrollmentVerdict {
    param([AllowEmptyString()][string]$Text)
    if ($Text -match 'Enrollment failed|Enrollment HTTP call.*failed|No registration token configured|credentials is missing or unreadable') {
        return "FAILED"
    }
    $enrolled = $Text -match 'Enrolled successfully|Agent already enrolled|Agent is enrolled and ready'
    $contractReady = $Text.Contains('Initial heartbeat sent; agent contract is ready')
    if ($enrolled -and $contractReady) { return "READY" }
    return "PENDING"
}

# Prints the elevated run's own lines from its transcript. The transcript wraps them in a header (host, versions)
# between two lines of asterisks and, because the elevated run ends with "exit" rather than Stop-Transcript, in a
# footer that PowerShell 5.1 opens with "PS>$global:?" and its value "True" (the lone "True" seen at the end of
# every install, O-16). Only the lines between the header and that footer are the installer's.
function Write-ElevatedTranscript {
    param([Parameter(Mandatory = $true)][string]$Path)
    $lines = @(Get-Content -LiteralPath $Path)
    $separators = @(for ($n = 0; $n -lt $lines.Count; $n++) { if ($lines[$n] -match '^\*{10,}') { $n } })
    $first = if ($separators.Count -ge 2) { $separators[1] + 1 } else { 0 }
    for ($n = $first; $n -lt $lines.Count; $n++) {
        if ($lines[$n] -match '^\*{10,}' -or $lines[$n] -eq 'PS>$global:?') { break }
        Write-Host $lines[$n]
    }
}

if ($ReplayTranscript) {
    Write-ElevatedTranscript -Path $ReplayTranscript
    exit 0
}

# The service's security descriptor with one more allow entry for the agent's own account, nothing else:
# SERVICE_QUERY_CONFIG (CC, 0x1: the helper finds the service by its binary path, Win32_Service.PathName),
# SERVICE_QUERY_STATUS (LC, 0x4: status polls), SERVICE_START (RP, 0x10: sc.exe start) and SERVICE_STOP (WP, 0x20:
# sc.exe stop). The self-update helper runs as that account and owns the stop, file replacement and start of the
# agent (WindowsAgentUpdaterScript): a stop it asks for is a clean one, so the service manager's recovery restart
# does not fire on half-copied binaries. It stops through sc.exe, which needs SERVICE_STOP only, never through
# Stop-Service, whose .NET Framework ServiceController enumerates the dependent services first
# (SERVICE_ENUMERATE_DEPENDENTS, SW, not granted). Never change-config (DC), write-DAC (WD), write-owner (WO) or
# delete (SD): an account that could rewrite its own binary path, logon account or permissions could raise itself.
# The entry goes at the end of the DACL, after any deny entry, and is not added twice.
function Get-ServiceControlSddl {
    param([Parameter(Mandatory = $true)][string]$Sddl, [Parameter(Mandatory = $true)][string]$Sid)
    $ace = "(A;;CCLCRPWP;;;$Sid)"
    if ($Sddl.Contains($ace)) { return $Sddl }
    $saclAt = $Sddl.IndexOf('S:')
    if ($saclAt -lt 0) { return $Sddl + $ace }
    return $Sddl.Insert($saclAt, $ace)
}

# ADR-065: what the install does about docker-users. SKIPPED with -NoDocker, NO_GROUP without Docker Desktop (no
# docker-users group), ALREADY_MEMBER when the account is listed, ADD otherwise. A virtual service account
# (NT SERVICE\<name>) is a valid member: the engine pipe of Docker Desktop grants docker-users read and write, and the
# membership is in the service token from its next start.
function Get-DockerAccessDecision {
    param([bool]$Disabled, [bool]$GroupExists, [string[]]$Members, [string]$Identity)
    if ($Disabled) { return "SKIPPED" }
    if (-not $GroupExists) { return "NO_GROUP" }
    if (@($Members | ForEach-Object { $_.Trim() }) -contains $Identity) { return "ALREADY_MEMBER" }
    return "ADD"
}

# docker-users is administrator-equivalent: the Docker engine runs privileged containers and mounts any host path,
# like the docker group on Linux. Before an ADD the install says so in a warning; an interactive install then adds the
# account only on an explicit yes, and anything else continues without Docker (DECLINED, as -NoDocker). -NonInteractive
# keeps the default (ADD) for automated installs.
$DockerAccessWarning = "Docker access for the agent: its service account joins docker-users, which is administrator-equivalent " +
    "(the agent's pipelines could run privileged containers and read or change any file of this PC through Docker). " +
    "It lets security scanners, jscpd and QA steps run on this agent. Use -NoDocker to leave it out (ADR-065)."

function Confirm-DockerAccess {
    param([string]$Decision, [bool]$Interactive, [scriptblock]$ReadAnswer)
    if ($Decision -ne "ADD" -or -not $Interactive) { return $Decision }
    $answer = [string](& $ReadAnswer)
    if ($answer.Trim() -match '^(?i:y|yes|o|oui)$') { return "ADD" }
    return "DECLINED"
}

if ($ClassifyDockerAccess) {
    $lines = @(Get-Content -LiteralPath $ClassifyDockerAccess)
    $groupExists = -not ($lines.Count -eq 1 -and $lines[0] -eq "GROUP-MISSING")
    $decision = Get-DockerAccessDecision -Disabled $NoDocker.IsPresent -GroupExists $groupExists -Members $lines -Identity "NT SERVICE\$ServiceName"
    $decision = Confirm-DockerAccess -Decision $decision -Interactive (-not $NonInteractive) -ReadAnswer { $DockerAnswer }
    Write-Output ("DOCKER_" + $decision)
    exit 0
}

if ($ClassifyEnrollmentLog) {
    Write-Output ("ENROLLMENT_" + (Get-AgentEnrollmentVerdict -Text ([System.IO.File]::ReadAllText($ClassifyEnrollmentLog))))
    exit 0
}

# The machine identity the agent will enroll with (MachineIdentity.cs of Aetheus.Agent.Core: same key, same normalization),
# or nothing when this PC has none.
function Get-MachineIdHash {
    $hive = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]::Registry64)
    try {
        $key = $hive.OpenSubKey('SOFTWARE\Microsoft\Cryptography')
        $raw = if ($key) { [string]$key.GetValue('MachineGuid') } else { '' }
    } finally { $hive.Dispose() }
    if ([string]::IsNullOrWhiteSpace($raw)) { return $null }
    $hmac = New-Object System.Security.Cryptography.HMACSHA256 (,[System.Text.Encoding]::UTF8.GetBytes('Aetheus.MachineIdentity.v1'))
    try { $hash = $hmac.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($raw.Trim().ToLowerInvariant())) } finally { $hmac.Dispose() }
    return -join ($hash | ForEach-Object { $_.ToString('x2') })
}

# INST-27: asks the server whether this token would install this PC, before anything of the agent already here is stopped or
# removed (parity with check_registration_token of install-agent-linux.sh). The token is not consumed; it travels in the
# request body only. Returns ACCEPTED, OLDER_SERVER, the server's refusal code, or HTTP_<status> (HTTP_0: no answer).
function Get-RegistrationTokenVerdict {
    param([string]$BaseUrl, [string]$RegistrationToken, [string]$AgentName, [bool]$SkipCertificateCheck)
    $body = @{ registrationToken = $RegistrationToken }
    $machine = Get-MachineIdHash
    # Without a machine identity only the token is asked about: the hostname alone cannot tell which server this is.
    if ($machine) { $body.hostname = $AgentName; $body.machineIdHash = $machine }
    $request = @{
        Uri = "$($BaseUrl.TrimEnd('/'))/api/auth/registration-token-check"; Method = 'Post'; UseBasicParsing = $true; TimeoutSec = 15
        ContentType = 'application/json; charset=utf-8'; ErrorAction = 'Stop'
        Body = [System.Text.Encoding]::UTF8.GetBytes(($body | ConvertTo-Json -Compress))
    }
    # PowerShell 7 ignores the ServicePointManager bypass: it needs the switch itself.
    if ($SkipCertificateCheck -and $PSVersionTable.PSVersion.Major -ge 6) { $request.SkipCertificateCheck = $true }
    try {
        $status = [int](Invoke-WebRequest @request).StatusCode
        if ($status -eq 204) { return 'ACCEPTED' }
        return "HTTP_$status"
    } catch {
        $response = if ($_.Exception.PSObject.Properties['Response']) { $_.Exception.Response } else { $null }
        $status = if ($response) { [int]$response.StatusCode } else { 0 }
        if ($status -eq 404 -or $status -eq 405) { return 'OLDER_SERVER' }
        $answer = [string]$_.ErrorDetails.Message
        # Windows PowerShell 5.1 leaves the body in the response stream, already read once.
        if (-not $answer -and $response -is [System.Net.HttpWebResponse]) {
            $stream = $response.GetResponseStream()
            if ($stream.CanSeek) { $stream.Position = 0 }
            $reader = New-Object System.IO.StreamReader($stream, [System.Text.Encoding]::UTF8)
            try { $answer = $reader.ReadToEnd() } finally { $reader.Dispose() }
        }
        if ($answer -match '"code"\s*:\s*"([A-Za-z]+)"') { return $Matches[1] }
        return "HTTP_$status"
    }
}

# What the refusal means and what to do, or nothing when the installation can go on.
function Get-RegistrationTokenRefusal {
    param([string]$Verdict, [string]$BaseUrl)
    $newToken = '  Open the "add an agent" page again: it makes a new token. Then run its command.'
    switch ($Verdict) {
        'ACCEPTED' { return }
        'OLDER_SERVER' { return }
        'RegistrationTokenUsed' { return 'This registration token was already used: a token installs one agent only.', $newToken }
        'RegistrationTokenExpired' { return 'This registration token has expired.', $newToken }
        'RegistrationTokenUnknown' { return 'This server does not know this registration token.', "  Copy it again in full from the `"add an agent`" page, and check that $BaseUrl is the server that made it." }
        'ServerActiveInAnotherOrganization' { return 'This machine is still an active server of another organization.', '  Retire that server, or have an administrator move it, then run this command again. This token stays usable.' }
        'HTTP_429' { return 'Too many installation attempts from this address: wait one minute, then run this command again.' }
        default { return "The server did not confirm this registration token ($Verdict). Run this command again in a moment." }
    }
}

if ($CheckTokenOnly) {
    $verdict = Get-RegistrationTokenVerdict -BaseUrl $ServerUrl -RegistrationToken ([System.IO.File]::ReadAllText($TokenFile).Trim()) -AgentName $Name -SkipCertificateCheck $false
    Write-Output "TOKEN_$verdict"
    Get-RegistrationTokenRefusal -Verdict $verdict -BaseUrl $ServerUrl | Write-Output
    exit 0
}

function Resolve-AgentDirectory {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$Label,
        [switch]$AllowProgramFiles
    )

    if ([string]::IsNullOrWhiteSpace($Path) -or -not [System.IO.Path]::IsPathRooted($Path)) {
        throw "$Label must be an absolute path."
    }

    $fullPath = [System.IO.Path]::GetFullPath($Path).TrimEnd('\', '/')
    $root = [System.IO.Path]::GetPathRoot($fullPath).TrimEnd('\', '/')
    if ([string]::Equals($fullPath, $root, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "$Label must not be a volume root."
    }

    $forbiddenRoots = @($env:WINDIR)
    if (-not $AllowProgramFiles) {
        $forbiddenRoots += @($env:ProgramFiles, ${env:ProgramFiles(x86)})
    }
    foreach ($forbidden in $forbiddenRoots | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }) {
        $canonicalForbidden = [System.IO.Path]::GetFullPath($forbidden).TrimEnd('\', '/')
        if ([string]::Equals($fullPath, $canonicalForbidden, [System.StringComparison]::OrdinalIgnoreCase) -or
            $fullPath.StartsWith($canonicalForbidden + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "$Label must not be inside the protected directory '$canonicalForbidden'."
        }
    }

    $cursor = $fullPath
    while (-not (Test-Path -LiteralPath $cursor)) {
        $parent = [System.IO.Path]::GetDirectoryName($cursor)
        if ([string]::IsNullOrWhiteSpace($parent) -or $parent -eq $cursor) { break }
        $cursor = $parent
    }
    while (Test-Path -LiteralPath $cursor) {
        $item = Get-Item -LiteralPath $cursor -Force
        if (($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "$Label must not traverse a symbolic link, junction or reparse point ('$cursor')."
        }
        $parent = [System.IO.Path]::GetDirectoryName($cursor)
        if ([string]::IsNullOrWhiteSpace($parent) -or $parent -eq $cursor) { break }
        $cursor = $parent
    }

    return $fullPath
}

function Test-AgentPathContains {
    param([string]$Parent, [string]$Child)
    return [string]::Equals($Parent, $Child, [System.StringComparison]::OrdinalIgnoreCase) -or
        $Child.StartsWith($Parent.TrimEnd('\', '/') + '\', [System.StringComparison]::OrdinalIgnoreCase)
}

$InstallDir = Resolve-AgentDirectory -Path $InstallDir -Label "InstallDir" -AllowProgramFiles
$WorkDir = Resolve-AgentDirectory -Path $WorkDir -Label "WorkDir"
if ((Test-AgentPathContains -Parent $InstallDir -Child $WorkDir) -or
    (Test-AgentPathContains -Parent $WorkDir -Child $InstallDir)) {
    throw "InstallDir and WorkDir must not overlap."
}
if ($ValidatePathsOnly) {
    Write-Output "PATHS_VALID"
    exit 0
}

# --- Token handover from the unelevated instance (kept off the command line) ---
if (-not $Token -and $TokenFile -and (Test-Path $TokenFile)) {
    $Token = (Get-Content -Path $TokenFile -Raw).Trim()
    Remove-Item -Path $TokenFile -Force -ErrorAction SilentlyContinue
}

# --- Self-elevation ---
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Write-Host "[INFO]  Not running as Administrator. Requesting elevation..." -ForegroundColor Yellow
    $argList = "-ExecutionPolicy Bypass -File `"$($MyInvocation.MyCommand.Path)`""
    if ($ServerUrl) { $argList += " -ServerUrl `"$ServerUrl`"" }
    $handoverFile = $null
    if ($Token) {
        # Never put the token on the elevated argv (process command lines are
        # visible to other local users): hand it over via a transient file.
        $handoverFile = Join-Path $env:TEMP ("aetheus-agent-token-" + [guid]::NewGuid().ToString("N") + ".tmp")
        Set-Content -Path $handoverFile -Value $Token -NoNewline -Encoding UTF8
        $argList += " -TokenFile `"$handoverFile`""
    }
    if ($Name)      { $argList += " -Name `"$Name`"" }
    if ($InstallDir) { $argList += " -InstallDir `"$InstallDir`"" }
    if ($WorkDir)    { $argList += " -WorkDir `"$WorkDir`"" }
    if ($ServiceName) { $argList += " -ServiceName `"$ServiceName`"" }
    if ($AllowInsecureCerts) { $argList += " -AllowInsecureCerts" }
    if ($NoPipelineRunner)   { $argList += " -NoPipelineRunner" }
    if ($EnableDocker)       { $argList += " -EnableDocker" }
    if ($NoDocker)           { $argList += " -NoDocker" }
    if ($NonInteractive)     { $argList += " -NonInteractive" }
    $transcriptPath = Join-Path $env:TEMP ("aetheus-agent-install-" + [guid]::NewGuid().ToString("N") + ".log")
    $argList += " -TranscriptFile `"$transcriptPath`""
    try {
        $proc = Start-Process -FilePath "powershell.exe" -ArgumentList $argList -Verb RunAs -Wait -PassThru
        # The elevated window closes with its output: replay it here, failure lines included.
        if (Test-Path -LiteralPath $transcriptPath) { Write-ElevatedTranscript -Path $transcriptPath }
        # Start-Process does not populate $LASTEXITCODE: without -PassThru a
        # failed elevated install would be reported as success (exit 0).
        exit $proc.ExitCode
    } finally {
        if ($handoverFile) { Remove-Item -Path $handoverFile -Force -ErrorAction SilentlyContinue }
        Remove-Item -LiteralPath $transcriptPath -Force -ErrorAction SilentlyContinue
    }
}

if ($TranscriptFile) { Start-Transcript -LiteralPath $TranscriptFile -Force | Out-Null }

function Write-Info  { param([string]$m) Write-Host "[INFO]  $m"  -ForegroundColor Green }
function Write-Warn  { param([string]$m) Write-Host "[WARN]  $m"  -ForegroundColor Yellow }
function Write-Err   { param([string]$m) Write-Host "[ERROR] $m"  -ForegroundColor Red }

# --- TLS 1.2 (PS5 needs this explicitly) ---
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

# --- Prompts ---
if (-not $ServerUrl) { $ServerUrl = Read-Host "Aetheus server URL (e.g. https://aetheus.example.com)" }
if (-not $ServerUrl) { Write-Err "Server URL is required."; exit 1 }
$ServerUrl = $ServerUrl.TrimEnd('/')

# --- Skip certificate validation for localhost or explicit dev opt-in (self-signed dev certs) ---
$uri = [System.Uri]::new($ServerUrl)
$insecureTls = $AllowInsecureCerts -or $uri.Host -in @("localhost", "127.0.0.1", "::1")
if ($insecureTls) {
    try {
        Add-Type -TypeDefinition @"
using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
public static class SSLValidator {
    public static void Ignore() {
        ServicePointManager.ServerCertificateValidationCallback = delegate { return true; };
    }
}
"@
        [SSLValidator]::Ignore()
        Write-Info "TLS certificate validation bypassed (localhost detected)"
    } catch {
        Write-Warn "Could not disable TLS validation ($($_.Exception.Message)); continuing with validation active - downloads from a self-signed backend may fail."
    }
}

if (-not $Token) {
    $secureToken = Read-Host "Registration token (input hidden)" -AsSecureString
    $Token = [Runtime.InteropServices.Marshal]::PtrToStringAuto(
        [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secureToken))
}
if (-not $Token) { Write-Err "Registration token is required."; exit 1 }

# Show masked token for confirmation
if ($Token.Length -gt 10) {
    $first5 = $Token.Substring(0, 5)
    $last5  = $Token.Substring($Token.Length - 5)
    Write-Info "Token received: $first5...$last5 ($($Token.Length) chars)"
} else {
    Write-Info "Token received: $($Token.Length) chars"
}

# Default agent name = hostname (no prompt)
if (-not $Name) { $Name = [System.Net.Dns]::GetHostName() }
Write-Info "Agent name: $Name"

# --- Locate binaries ---
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$exeSource = Join-Path $scriptDir "Aetheus.Agent.Windows.exe"
if (-not (Test-Path $exeSource)) {
    Write-Err "Aetheus.Agent.Windows.exe not found in $scriptDir. Extract the agent archive first."
    exit 1
}

# --- Check the token before the previous agent is touched ---
$tokenVerdict = Get-RegistrationTokenVerdict -BaseUrl $ServerUrl -RegistrationToken $Token -AgentName $Name -SkipCertificateCheck $insecureTls
$tokenRefusal = @(Get-RegistrationTokenRefusal -Verdict $tokenVerdict -BaseUrl $ServerUrl)
if ($tokenRefusal.Count -gt 0) {
    $tokenRefusal | ForEach-Object { Write-Err $_ }
    Write-Err "Nothing was changed on this machine: an agent already installed keeps running as it was."
    if (-not $NonInteractive) { Read-Host "Press Enter to exit" }
    exit 1
}
if ($tokenVerdict -eq 'OLDER_SERVER') { Write-Info "This server does not check a token beforehand (older version): it will be checked at the enrollment." }
else { Write-Info "The server accepts this registration token for this machine." }

# --- Stop and remove existing service BEFORE copying files (exe is locked while running) ---
$existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($existing) {
    Write-Warn "Service $ServiceName already exists. Stopping and removing..."
    if ($existing.Status -ne 'Stopped') { Stop-Service -Name $ServiceName -Force }
    sc.exe delete $ServiceName | Out-Null
    Start-Sleep -Seconds 2
}

# --- Clean stale enrollment state so the agent re-enrolls with the new token ---
foreach ($staleFile in @(".credentials", ".enrollment-state")) {
    $stalePath = Join-Path $workDir $staleFile
    if (Test-Path $stalePath) {
        Write-Info "Removing stale $staleFile from previous installation..."
        # The agent leaves its credentials readable by itself and SYSTEM only (EnrollmentService), so an
        # administrator must take the file back before deleting it, or every re-installation stops here.
        & takeown.exe /F $stalePath /A | Out-Null
        & icacls.exe $stalePath /grant "*S-1-5-32-544:F" | Out-Null
        if ($LASTEXITCODE -ne 0) { Write-Err "Could not take back $stalePath from the previous agent."; exit 1 }
        Remove-Item -LiteralPath $stalePath -Force
    }
}

# --- Copy to InstallDir ---
if ($scriptDir -ne $InstallDir) {
    Write-Info "Copying agent files to $InstallDir..."
    New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
    Copy-Item -Path (Join-Path $scriptDir "*") -Destination $InstallDir -Recurse -Force
}

$exePath = Join-Path $InstallDir "Aetheus.Agent.Windows.exe"

# --- Configuration ---
New-Item -ItemType Directory -Path $workDir -Force | Out-Null

# --- Install timestamp marker ---
$installedAtPath = Join-Path $workDir ".installed-at"
[System.IO.File]::WriteAllText($installedAtPath, [DateTime]::UtcNow.ToString("o"))
Write-Info "Recorded install timestamp at $installedAtPath"

$configPath = Join-Path $InstallDir "appsettings.json"
# PS5-compatible ordered hashtable
$aetheus = New-Object System.Collections.Specialized.OrderedDictionary
$aetheus.Add("ServerUrl", $ServerUrl)
$aetheus.Add("RegistrationToken", $Token)
$aetheus.Add("Name", $Name)
$aetheus.Add("PollingIntervalSeconds", 10)
$aetheus.Add("HeartbeatIntervalSeconds", 30)
$aetheus.Add("MaxConcurrentTasks", 2)
$aetheus.Add("WorkDirectory", $workDir)
$aetheus.Add("LogRetentionDays", 30)
$aetheus.Add("DockerStorageMaintenance", [ordered]@{
    PolicyVersion = 3
    Enabled = $true
    DryRun = $false
    DeploymentOnly = $false
    AllowBuildsOnDeploymentTarget = $false
    MaintenanceIntervalMinutes = 60
    MaxCacheAgeHours = 168
    PressureCacheAgeHours = 24
    ReservedSpaceGiB = 5
    MaxCacheGiB = 15
    MinFreeSpaceGiB = 20
    PressureUsedPercent = 80
    NuGetCacheRetentionDays = 30
})

# Auto-enable insecure certs for localhost (self-signed dev cert) or explicit -AllowInsecureCerts.
# Also covers pipeline git clones (the agent sets GIT_SSL_NO_VERIFY when this is on).
if ($insecureTls) {
    $aetheus.Add("AllowInsecureCerts", $true)
    Write-Warn "AllowInsecureCerts enabled (DEV mode): TLS validation bypassed for backend API and pipeline git clones"
}

$config = New-Object System.Collections.Specialized.OrderedDictionary
$config.Add("Aetheus", $aetheus)
# EventLog is the agent's journal (ADR-064): the host default keeps it at Warning, which would hide the
# enrollment lines the installer proves the installation with.
$config.Add("Logging", [ordered]@{
    LogLevel = [ordered]@{ Default = "Information" }
    # The Application log is shared with the whole machine, unlike the agent's own journald unit: the HTTP
    # client and retry pipeline lines (four or five per request, about 30,000 a day) stay at Warning there.
    EventLog = [ordered]@{ LogLevel = [ordered]@{
        Default = "Information"
        "System.Net.Http.HttpClient" = "Warning"
        Polly = "Warning"
    } }
})

Write-Info "Writing configuration to $configPath..."
$config | ConvertTo-Json -Depth 6 | Set-Content -Path $configPath -Encoding UTF8

# --- Pipeline-runner module: install the host Git dependency ---
# winget first (built into Windows 10/11), choco as fallback. Best-effort: a failure
# is a warning, not fatal.
function Install-WithPackageManager {
    param([string]$Command, [string]$WingetId, [string]$ChocoId, [string]$Label)
    if (Get-Command $Command -ErrorAction SilentlyContinue) {
        Write-Info "  $Label already present."
        return
    }
    Write-Info "  Installing $Label (pipeline-runner module)..."
    if (Get-Command winget -ErrorAction SilentlyContinue) {
        # Machine scope: the service account sees the machine PATH only, never an installing user's own.
        winget install --id $WingetId --scope machine --silent --accept-package-agreements --accept-source-agreements --disable-interactivity 2>$null
        if (Get-Command $Command -ErrorAction SilentlyContinue) { Write-Info "  $Label installed via winget."; return }
    }
    if (Get-Command choco -ErrorAction SilentlyContinue) {
        choco install $ChocoId -y 2>$null
        if (Get-Command $Command -ErrorAction SilentlyContinue) { Write-Info "  $Label installed via choco."; return }
    }
    Write-Warn "  Could not install $Label automatically - install it manually if your pipelines need it."
}

if (-not $NoPipelineRunner) {
    Write-Info "Pipeline-runner module: ensuring build/clone toolchain..."
    Install-WithPackageManager -Command "git"    -WingetId "Git.Git"               -ChocoId "git"        -Label "git"
    # Refresh PATH so a freshly-installed Git is visible to this session.
    $env:Path = [System.Environment]::GetEnvironmentVariable("Path", "Machine") + ";" +
                [System.Environment]::GetEnvironmentVariable("Path", "User")
}

# --- Faithful backend probe (parity with install-agent-linux.sh) ---
# Runs the agent binary in --probe-backend mode: one-shot HTTP GET /health/live using
# the same .NET HTTP stack the service will use, so TLS/DNS/proxy issues invisible to
# Invoke-WebRequest surface NOW instead of inside a service start-timeout. The probe
# runs from the install dir so it reads the exact appsettings.json the service will.
Write-Info "Probing backend with the agent runtime (TLS/DNS faithfulness check)..."
Push-Location $InstallDir
try {
    & $exePath --probe-backend 2>&1 | ForEach-Object { Write-Host "  $_" }
    $probeRc = $LASTEXITCODE
} finally {
    Pop-Location
}
if ($probeRc -ne 0) {
    Write-Err "The agent runtime cannot reach $ServerUrl (probe exit $probeRc). Fix connectivity/TLS and re-run the installer."
    if (-not $NonInteractive) { Read-Host "Press Enter to exit" }
    exit 1
}

# --- Register service ---
Write-Info "Registering Windows service $ServiceName..."
$serviceIdentity = "NT SERVICE\$ServiceName"
# sc.exe reads each option and its value as two arguments ("obj=" then the account): an option glued to its
# value in one quoted argument is not recognised and the creation fails. New-Service takes the quoted binary
# path through the service API, so a path under "Program Files" is never an unquoted service path.
New-Service -Name $ServiceName -BinaryPathName "`"$exePath`"" -DisplayName "Aetheus Agent" -StartupType Automatic | Out-Null
$scOutput = & sc.exe config $ServiceName obj= $serviceIdentity
if ($LASTEXITCODE -ne 0) {
    Write-Err "Could not run $ServiceName under the restricted virtual service account $serviceIdentity : $($scOutput -join ' ')"
    & sc.exe delete $ServiceName | Out-Null
    exit 1
}
# The detached self-updater runs as the same restricted virtual service account and must
# atomically replace and, on failure, restore files in this one directory. Modify is scoped
# to the agent installation only; Program Files inheritance and SYSTEM/Administrators ACLs remain.
& icacls.exe $InstallDir /grant:r "${serviceIdentity}:(OI)(CI)M" /T /C | Out-Null
if ($LASTEXITCODE -ne 0) { Write-Err "Could not grant self-update access to $serviceIdentity on $InstallDir."; exit 1 }
& icacls.exe $workDir /grant:r "${serviceIdentity}:(OI)(CI)M" /T /C | Out-Null
if ($LASTEXITCODE -ne 0) { Write-Err "Could not grant modify access to $serviceIdentity on $workDir."; exit 1 }
# The self-update helper (same account) stops and starts the service itself: see Get-ServiceControlSddl.
$serviceSid = ([System.Security.Principal.NTAccount]$serviceIdentity).Translate([System.Security.Principal.SecurityIdentifier]).Value
$currentSddl = @(& sc.exe sdshow $ServiceName) | Where-Object { $_ -match '^D:' } | Select-Object -First 1
if ($LASTEXITCODE -ne 0 -or -not $currentSddl) { Write-Err "Could not read the security descriptor of $ServiceName."; exit 1 }
$sdOutput = & sc.exe sdset $ServiceName (Get-ServiceControlSddl -Sddl $currentSddl.Trim() -Sid $serviceSid)
if ($LASTEXITCODE -ne 0) {
    Write-Err "Could not grant $serviceIdentity the query, start and stop rights on $ServiceName : $($sdOutput -join ' ')"
    exit 1
}
sc.exe description $ServiceName "Aetheus Infrastructure Agent" | Out-Null
sc.exe failure $ServiceName reset= 60 actions= restart/10000/restart/10000/restart/10000 | Out-Null
# The liveness watchdog ends the process with exit code 1 and counts on the service manager to start it
# again, as Restart=always does on Linux (so does a self-update whose helper could not stop the service
# itself). Without this flag the SCM applies the restart actions to a crash only, not to a service that
# stopped with an error exit code.
& sc.exe failureflag $ServiceName 1 | Out-Null
if ($LASTEXITCODE -ne 0) { Write-Err "Could not enable the restart actions on error exits for $ServiceName."; exit 1 }

# --- Pipeline workspace root ---
# The backend places every Windows run workspace under C:\w (PipelineCommandBuilder.GetDefaultWorkspace,
# mirrored by HostWorkspaceResolver.ExpectedWorkspace), as it places Linux ones under the agent work
# directory. The restricted service account may not create a folder at the root of the system drive, so
# the installer creates it, owner-only like the Linux work directory: SYSTEM, Administrators, the agent.
$WorkspaceRoot = Resolve-AgentDirectory -Path "C:\w" -Label "WorkspaceRoot"
if (Test-Path -LiteralPath $WorkspaceRoot) {
    Write-Warn "$WorkspaceRoot already exists: granting $serviceIdentity modify access, its other permissions unchanged."
    & icacls.exe $WorkspaceRoot /grant "${serviceIdentity}:(OI)(CI)M" /C | Out-Null
} else {
    New-Item -ItemType Directory -Path $WorkspaceRoot -Force | Out-Null
    & icacls.exe $WorkspaceRoot /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" "${serviceIdentity}:(OI)(CI)M" | Out-Null
}
if ($LASTEXITCODE -ne 0) { Write-Err "Could not grant $serviceIdentity access to the pipeline workspace root $WorkspaceRoot."; exit 1 }

# --- Docker engine access (ADR-065: on by default when Docker Desktop is installed, -NoDocker to leave it out) ---
$dockerMembers = @()
$dockerGroupExists = $false
if (-not $NoDocker) {
    $dockerMembers = @(& net.exe localgroup docker-users 2>$null)
    $dockerGroupExists = ($LASTEXITCODE -eq 0)
}
$dockerDecision = Get-DockerAccessDecision -Disabled $NoDocker.IsPresent -GroupExists $dockerGroupExists -Members $dockerMembers -Identity $serviceIdentity
if ($dockerDecision -eq "ADD") {
    Write-Warn $DockerAccessWarning
    $dockerDecision = Confirm-DockerAccess -Decision $dockerDecision -Interactive (-not $NonInteractive) -ReadAnswer {
        Read-Host "Add $serviceIdentity to docker-users (administrator-equivalent)? [y/N]"
    }
}
switch ($dockerDecision) {
    "SKIPPED" { Write-Info "Docker access left out (-NoDocker): security, jscpd and QA steps need an agent with Docker." }
    "DECLINED" { Write-Warn "Docker access left out (not acknowledged), as with -NoDocker: security, jscpd and QA steps need an agent with Docker. Run the install again to grant it." }
    "NO_GROUP" { Write-Warn "The docker-users group does not exist (Docker Desktop not installed): steps that need Docker stay unavailable on this agent." }
    "ALREADY_MEMBER" { Write-Info "$serviceIdentity is already a member of docker-users." }
    "ADD" {
        & net.exe localgroup docker-users $serviceIdentity /add | Out-Null
        if ($LASTEXITCODE -ne 0) { Write-Err "Could not add $serviceIdentity to docker-users."; exit 1 }
        Write-Warn "Added $serviceIdentity to docker-users: the agent now has administrator-equivalent Docker engine access."
    }
}
if ($dockerGroupExists -and $dockerDecision -ne "DECLINED") {
    Write-Info "Docker answers the agent only while Docker Desktop runs in a signed-in session: start it at sign-in (and sign in automatically on a dedicated PC), or run Docker Engine in WSL (ADR-065)."
}

# --- Event Log source: the agent's journal ---
if (-not [System.Diagnostics.EventLog]::SourceExists($EventLogSource)) {
    [System.Diagnostics.EventLog]::CreateEventSource($EventLogSource, "Application")
    Write-Info "Registered the '$EventLogSource' source in the Application event log."
}

# The agent's events since $Since, oldest first. A message the source cannot render falls back to the
# event's raw strings, which carry the logged text.
function Read-AgentEventText {
    param([datetime]$Since)
    try {
        $events = @(Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = $EventLogSource; StartTime = $Since } -ErrorAction Stop)
    } catch {
        if ($_.FullyQualifiedErrorId -like 'NoMatchingEventsFound*') { return "" }
        throw
    }
    return (($events | Sort-Object TimeCreated | ForEach-Object {
        if ($_.Message) { $_.Message } else { ($_.Properties | ForEach-Object { $_.Value }) -join ' ' }
    }) -join "`n")
}

Write-Info "Starting service..."
$startedAt = (Get-Date).AddSeconds(-1)
Start-Service -Name $ServiceName

Start-Sleep -Seconds 3
$svc = Get-Service -Name $ServiceName
if ($svc.Status -ne 'Running') {
    Write-Err "Service failed to start. Check the Application event log (source '$EventLogSource')."
    if (-not $NonInteractive) { Read-Host "Press Enter to exit" }
    exit 1
}

Write-Info "Aetheus Agent is running!"
Write-Info ""

# --- Verify connection to backend ---
Write-Info "Verifying connection to $ServerUrl..."
$connected = $false
$lastHealthError = ""
$healthRequest = @{ Uri = "$ServerUrl/health/live"; UseBasicParsing = $true; TimeoutSec = 5; ErrorAction = 'Stop' }
# PowerShell 7 ignores the ServicePointManager bypass set above: it needs the switch itself.
if ($insecureTls -and $PSVersionTable.PSVersion.Major -ge 6) { $healthRequest.SkipCertificateCheck = $true }
for ($i = 1; $i -le 10; $i++) {
    try {
        $r = Invoke-WebRequest @healthRequest
        if ($r.StatusCode -eq 200) {
            $connected = $true
            break
        }
        $lastHealthError = "HTTP $($r.StatusCode)"
    } catch {
        $lastHealthError = $_.Exception.Message
    }
    Write-Info "  Attempt $i/10 - waiting..."
    Start-Sleep -Seconds 3
}

if ($connected) {
    Write-Info "Connection to backend verified!"
} else {
    Write-Err "Could not reach $ServerUrl/health/live ($lastHealthError). Installation cannot be validated."
    Stop-Service -Name $ServiceName -ErrorAction SilentlyContinue
    exit 1
}

# --- Verify agent registration (the agent's own Event Log lines, as Linux reads journald) ---
Write-Info "Waiting up to 45s for enrollment and initial compatibility heartbeat..."
$verdict = "PENDING"
$agentText = ""
for ($i = 1; $i -le 45; $i++) {
    $agentText = Read-AgentEventText -Since $startedAt
    $verdict = Get-AgentEnrollmentVerdict -Text $agentText
    if ($verdict -ne "PENDING") { break }
    $svc = Get-Service -Name $ServiceName
    if ($svc.Status -ne 'Running') {
        Write-Err "Service stopped unexpectedly."
        break
    }
    Start-Sleep -Seconds 1
}
$registered = $verdict -eq "READY"
if ($verdict -eq "FAILED") {
    Write-Err "Enrollment problem detected in the agent's events:"
    $agentText -split "`n" | Where-Object { $_ -match 'Enrollment|registration token|credentials' } | Select-Object -Last 3 | ForEach-Object { Write-Err "  $_" }
}

if ($registered) {
    Write-Info ""
    Write-Info "==========================================="
    Write-Info "  Agent '$Name' registered successfully!"
    Write-Info "==========================================="
} else {
    Write-Err "Agent enrollment could not be proven from logs. Installation failed closed."
    Stop-Service -Name $ServiceName -ErrorAction SilentlyContinue
    exit 1
}

Write-Info ""
Write-Info "  Status : Get-Service $ServiceName"
Write-Info "  Stop   : Stop-Service $ServiceName"
Write-Info "  Logs   : Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = '$EventLogSource' } -MaxEvents 50"
Write-Info ""
if (-not $NonInteractive) { Read-Host "Press Enter to exit" }
