# SPDX-License-Identifier: EUPL-1.2
# SPDX-FileCopyrightText: 2026 Aetheus contributors
<#
.SYNOPSIS
    Test harness of -WhatIf in scripts/aetheus-prod.ps1 (AetheusProdWhatIfScriptTests), never a production tool.
.DESCRIPTION
    Runs the real main script against an HTTP server of this process on localhost, which records every request, with a
    made-up token in a temporary file: the production API and the real token are never involved. A command that sends
    something is therefore seen on the wire, whatever function sent it. Prints KEY: value lines that the C# test asserts.

      run            run -WhatIf
      run-real       run without it (proves that the server sees a launch)
      commands       every command the script accepts, with -WhatIf and no other argument
      new-command    a copy of the scripts with one more command that sends a POST, unknown to the -WhatIf list, then on it
      senders        the functions that call the network or git themselves, read from the syntax trees
#>
param(
    [Parameter(Mandatory)][ValidateSet('run', 'run-real', 'commands', 'new-command', 'senders')][string]$Scenario,
    [Parameter(Mandatory)][string]$MainScript
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Get-Syntax([string]$Path) {
    $errors = $null
    $tree = [System.Management.Automation.Language.Parser]::ParseFile($Path, [ref]$null, [ref]$errors)
    if ($errors) { throw "harness: $Path does not parse: $($errors[0])" }
    return $tree
}

if ($Scenario -eq 'senders') {
    foreach ($file in Get-ChildItem -Path (Join-Path (Split-Path $MainScript) 'aetheus-prod*.ps1')) {
        $calls = (Get-Syntax $file.FullName).FindAll({
                param($node)
                $node -is [System.Management.Automation.Language.CommandAst] -and
                $node.GetCommandName() -in 'Invoke-WebRequest', 'Invoke-RestMethod', 'iwr', 'irm', 'curl', 'curl.exe', 'wget', 'git', 'git.exe', 'Start-Process', 'Start-BitsTransfer'
            }, $true)
        foreach ($call in $calls) {
            $owner = $call.Parent
            while ($null -ne $owner -and $owner -isnot [System.Management.Automation.Language.FunctionDefinitionAst]) { $owner = $owner.Parent }
            Write-Host "SENDER: $(if ($owner) { $owner.Name } else { $file.Name }) $($call.GetCommandName())"
        }
            foreach ($type in (Get-Syntax $file.FullName).FindAll({ param($node) $node -is [System.Management.Automation.Language.TypeExpressionAst] -and $node.TypeName.FullName -match 'HttpClient|WebClient|WebRequest|Sockets' }, $true)) {
                Write-Host "SENDER: $($file.Name) $($type.TypeName.FullName)"
            }
    }
    return
}

$answers = @{
    '/api/Pipelines'                          = '{"items":[{"id":12,"name":"zz-candidate","projectName":"zz-project"}],"hasNext":false}'
    '/api/Pipelines/12'                       = '{"id":12,"name":"zz-candidate","projectName":"zz-project"}'
    '/api/pipelines/setup/pipeline-readiness' = '{"checks":[{"kind":"NoDockerRunner","severity":"Blocking","items":["docker"]}],"repositoryInspected":true,"inspectedBranch":"main"}'
    '/api/Pipelines/12/preflight'             = '{"stages":[],"warnings":[],"gateWarnings":[]}'
    '/api/Pipelines/12/run'                   = '{"id":900,"pipelineName":"zz-candidate","buildNumber":3,"status":"Pending"}'
}
$requests = [System.Collections.Concurrent.ConcurrentQueue[string]]::new()
$probe = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
$probe.Start()
$port = $probe.LocalEndpoint.Port
$probe.Stop()
$listener = [System.Net.HttpListener]::new()
$listener.Prefixes.Add("http://localhost:$port/")
$listener.Start()
$server = [powershell]::Create().AddScript({
        param($Listener, $Requests, $Answers)
        while ($Listener.IsListening) {
            try { $context = $Listener.GetContext() } catch { return }
            $Requests.Enqueue("$($context.Request.HttpMethod) $($context.Request.RawUrl)")
            $body = $Answers[$context.Request.Url.AbsolutePath]
            if ($null -eq $body) { $context.Response.StatusCode = 404; $body = '{}' }
            $bytes = [Text.Encoding]::UTF8.GetBytes($body)
            $context.Response.ContentType = 'application/json'
            $context.Response.OutputStream.Write($bytes, 0, $bytes.Length)
            $context.Response.Close()
        }
    }).AddArgument($listener).AddArgument($requests).AddArgument($answers)
$running = $server.BeginInvoke()

$work = Join-Path ([IO.Path]::GetTempPath()) "zz-aetheus-prod-whatif-$([guid]::NewGuid().ToString('N'))"
[void](New-Item -ItemType Directory -Path $work)
$patFile = Join-Path $work 'pat.txt'
Set-Content -LiteralPath $patFile -Value 'aeth_pat_harnessFakeTokenNotARealSecret' -NoNewline

function Invoke-Script([string]$Path, [hashtable]$Arguments) {
    $requests.Clear()
    $errorText = [IO.StringWriter]::new()
    $console = [Console]::Error
    [Console]::SetError($errorText)
    $global:LASTEXITCODE = 0
    try { $lines = @(& $Path @Arguments -BaseUrl "http://localhost:$port" -PatFile $patFile) }
    finally { [Console]::SetError($console) }
    return [pscustomobject]@{ Exit = $global:LASTEXITCODE; Lines = $lines; Error = $errorText.ToString().Trim(); Requests = @($requests.ToArray()) }
}

function Write-Result($Result) {
    foreach ($line in $Result.Lines) { Write-Host "OUT: $line" }
    foreach ($request in $Result.Requests) { Write-Host "REQUEST: $request" }
    Write-Host "ERROR: $($Result.Error)"
    Write-Host "EXIT: $($Result.Exit)"
}

try {
    switch ($Scenario) {
        { $_ -in 'run', 'run-real' } {
            $arguments = @{ Command = 'run'; Pipeline = 'zz-candidate'; Branch = 'main'; Param = 'agentOs=linux,note=a b'; GateOverride = $true }
            if ($Scenario -eq 'run') { $arguments.WhatIf = $true }
            Write-Result (Invoke-Script $MainScript $arguments)
        }
        'commands' {
            $parameter = (Get-Syntax $MainScript).ParamBlock.Parameters | Where-Object { $_.Name.VariablePath.UserPath -eq 'Command' }
            $set = $parameter.Attributes | Where-Object { $_.TypeName.Name -eq 'ValidateSet' }
            foreach ($name in $set.PositionalArguments.Value) {
                $result = Invoke-Script $MainScript @{ Command = $name; WhatIf = $true }
                $state = if ($result.Exit -eq 2 -and $result.Error -match 'does not take -WhatIf') { 'refused' } else { 'accepted' }
                Write-Host "COMMAND: $name $state, $($result.Requests.Count) request(s)"
                foreach ($request in @($result.Requests | Where-Object { $_ -notlike 'GET *' })) { Write-Host "WRITE: $name $request" }
            }
        }
        'new-command' {
            Copy-Item -Path (Join-Path (Split-Path $MainScript) 'aetheus-prod*.ps1') -Destination $work
            $copy = Join-Path $work 'aetheus-prod.ps1'
            $text = (Get-Content -LiteralPath $copy -Raw).
                Replace("[ValidateSet('pipelines',", "[ValidateSet('zz-write', 'pipelines',").
                Replace("    switch (`$Command) {", "    switch (`$Command) {`n        'zz-write' { Invoke-AetheusApi -Method POST -Path '/api/Pipelines/12/run' }")
            Set-Content -LiteralPath $copy -Value $text
            Write-Host 'CASE: real'
            Write-Result (Invoke-Script $copy @{ Command = 'zz-write' })
            Write-Host 'CASE: unlisted'
            Write-Result (Invoke-Script $copy @{ Command = 'zz-write'; WhatIf = $true })
            Set-Content -LiteralPath $copy -Value $text.Replace("`$WhatIfCommands = @(", "`$WhatIfCommands = @('zz-write', ")
            Write-Host 'CASE: listed'
            Write-Result (Invoke-Script $copy @{ Command = 'zz-write'; WhatIf = $true })
        }
    }
}
finally {
    $listener.Stop()
    [void]$server.EndInvoke($running)
    $server.Dispose()
    Remove-Item -LiteralPath $work -Recurse -Force
}
exit 0
