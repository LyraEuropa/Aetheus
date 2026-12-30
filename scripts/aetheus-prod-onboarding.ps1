# SPDX-License-Identifier: EUPL-1.2
# SPDX-FileCopyrightText: 2026 Aetheus contributors
<#
.SYNOPSIS
    Onboarding commands of scripts/aetheus-prod.ps1: projects, grades, repositories, migration, pipelines.
.DESCRIPTION
    Dot-sourced by scripts/aetheus-prod.ps1, never run on its own: its functions read that script's parameters
    ($Project, $Name, $Branch...) and call its Invoke-AetheusApi, so the PAT stays in that script's variable.
    Every call goes to the existing production API (controllers of src/Aetheus.Back):
      api/Projects, api/Analysis/portfolio/projects, api/git/repos, api/external-repos,
      api/projects/{id}/external-pipelines, api/Pipelines, api/pipelines/setup/copy(-plan), api/Users/me.
    The Git push of repo-push authenticates with the PAT through environment variables of the git child process
    (GIT_CONFIG_COUNT / GIT_CONFIG_KEY_n / GIT_CONFIG_VALUE_n), so it is on no command line and never printed; those
    git calls run with an empty credential.helper and GIT_TERMINAL_PROMPT=0, so a rejected PAT fails without any
    prompt or Git Credential Manager window, and the variables are removed again on every path.
#>

# The dummy projects the agent may create and delete in production without asking (user decision 2026-11-24) are
# named with this prefix, in lowercase only (-cmatch: 'ZZ-' or 'Zz-' do not qualify); project-delete refuses any
# other project, whose deletion stays the user's.
$DummyProjectPattern = '^zz-'

function Test-DummyProjectName([string]$ProjectName) {
    return $ProjectName -cmatch $DummyProjectPattern
}

function Get-AllPage([string]$Path) {
    $all = [System.Collections.Generic.List[object]]::new()
    $page = 1
    $separator = if ($Path.Contains('?')) { '&' } else { '?' }
    do {
        $result = Invoke-AetheusApi -Path "$Path${separator}page=$page&pageSize=200"
        foreach ($item in $result.items) { $all.Add($item) }
        $page++
    } while ($result.hasNext)
    return , $all.ToArray()
}

# The pipelines the project itself owns, whose names are unique. The list of a project also holds those of its environments
# and servers (projectId null), which may carry the same name.
function Get-ProjectOwnedPipelineList([int]$ProjectId) {
    return , @(Get-AllPage "/api/Pipelines?projectId=$ProjectId" | ForEach-Object { $_ } | Where-Object { $_.projectId -eq $ProjectId })
}

function Get-ProjectList { return Get-AllPage '/api/Projects' }

function Get-RepositoryList([int]$ProjectId = 0) {
    $path = if ($ProjectId -gt 0) { "/api/git/repos?projectId=$ProjectId" } else { '/api/git/repos' }
    return Get-AllPage $path
}

function Resolve-Project([string]$Reference) {
    Assert-Argument (-not [string]::IsNullOrWhiteSpace($Reference)) "$Command needs -Project <id|name>."
    if ($Reference -match '^\d+$') { return Invoke-AetheusApi -Path "/api/Projects/$Reference" }
    $projects = Get-ProjectList
    $exact = @($projects | Where-Object { [string]::Equals($_.name, $Reference, [StringComparison]::OrdinalIgnoreCase) })
    if ($exact.Count -eq 1) { return Invoke-AetheusApi -Path "/api/Projects/$($exact[0].id)" }
    $close = @($projects | Where-Object { $_.name -like "*$Reference*" } | Select-Object -First 10 | ForEach-Object { "$($_.id) $($_.name)" })
    $hint = if ($close.Count -gt 0) { " Close names: $($close -join ', ')." } else { '' }
    throw [System.ArgumentException]::new("No readable project is named '$Reference'.$hint")
}

# The project's own source repository: neither the mirror of an external repository, nor an additional source, nor
# the configuration repository (ADR-057).
function Get-SourceRepository([int]$ProjectId) {
    $own = @(Get-RepositoryList $ProjectId | Where-Object { -not $_.isExternalMirror -and -not $_.isAdditionalSource -and -not $_.isConfiguration })
    if ($own.Count -eq 0) { return $null }
    return $own[0]
}

function Get-RepositoryKind($Repository) {
    if ($Repository.isConfiguration) { return 'configuration' }
    if ($Repository.isExternalMirror) { if ($Repository.isAdditionalSource) { return 'mirror+' } return 'mirror' }
    if ($Repository.isAdditionalSource) { return 'additional' }
    return 'source'
}

function Show-ProjectList {
    $projects = Get-ProjectList
    if ($Filter) { $projects = @($projects | Where-Object { $_.name -like "*$Filter*" }) }
    if ($projects.Count -eq 0) {
        Write-Output 'none'
        return
    }
    $cloneUrls = @{}
    foreach ($repository in (Get-RepositoryList)) { $cloneUrls[[string]$repository.id] = $repository.cloneUrl }
    Write-Output ('{0,5}  {1,-28} {2,9}  {3}' -f 'Id', 'Name', 'Pipelines', 'Repository')
    foreach ($item in ($projects | Sort-Object -Property name)) {
        $repository = if ($null -ne $item.internalRepositoryId -and $cloneUrls.ContainsKey([string]$item.internalRepositoryId)) {
            $cloneUrls[[string]$item.internalRepositoryId]
        }
        elseif ($item.repositoryUrl) { $item.repositoryUrl }
        else { '-' }
        $deleting = if ($item.deletionStartedAt) { ' (being deleted)' } else { '' }
        Write-Output ('{0,5}  {1,-28} {2,9}  {3}{4}' -f $item.id, $item.name, $item.pipelineCount, $repository, $deleting)
    }
    Write-Output "$($projects.Count) project(s)"
}

# The project tiles of the /analysis portfolio page (AnalysisPortfolio.razor): the global grade is
# Grade.OverallGrade, then the open, critical and high findings and the last analysis.
function Show-GradeList {
    $summaries = @(Invoke-AetheusApi -Path '/api/Analysis/portfolio/projects' | ForEach-Object { $_ })
    if ($Filter) { $summaries = @($summaries | Where-Object { $_.projectName -like "*$Filter*" }) }
    if ($summaries.Count -eq 0) {
        Write-Output 'none'
        return
    }
    Write-Output ('{0,-28} {1,-6} {2,5} {3,9} {4,5}  {5}' -f 'Project', 'Grade', 'Open', 'Critical', 'High', 'Last analysis')
    foreach ($item in ($summaries | Sort-Object -Property projectName)) {
        $grade = if ($null -ne $item.grade -and $null -ne $item.grade.overallGrade) { [string]$item.grade.overallGrade } else { '-' }
        Write-Output ('{0,-28} {1,-6} {2,5} {3,9} {4,5}  {5}' -f $item.projectName, $grade, $item.openCount, $item.criticalCount, $item.highCount, (Format-Time $item.lastAnalysisAt))
    }
    Write-Output "$($summaries.Count) project(s)"
}

function Show-RepositoryList {
    $projectId = if ($Project) { [int](Resolve-Project $Project).id } else { 0 }
    $repositories = Get-RepositoryList $projectId
    if ($repositories.Count -eq 0) {
        Write-Output 'none'
        return
    }
    Write-Output ('{0,5}  {1,-24} {2,-24} {3,-13} {4,-10} {5}' -f 'Id', 'Project', 'Slug', 'Kind', 'Default', 'Clone URL')
    foreach ($item in ($repositories | Sort-Object -Property projectName, slug)) {
        $empty = if ($item.isEmpty) { ' (empty)' } else { '' }
        Write-Output ('{0,5}  {1,-24} {2,-24} {3,-13} {4,-10} {5}{6}' -f $item.id, $item.projectName, $item.slug, (Get-RepositoryKind $item), $item.defaultBranch, $item.cloneUrl, $empty)
    }
    Write-Output "$($repositories.Count) repository(ies)"
}

function New-ProjectRepository([int]$ProjectId, [string]$RepositoryName) {
    $body = [ordered]@{ projectId = $ProjectId; name = $RepositoryName; defaultBranch = $Branch }
    if ($Description) { $body.description = $Description }
    $repository = Invoke-AetheusApi -Method POST -Path '/api/git/repos' -Body $body
    Write-Output "Repository $($repository.id) '$($repository.slug)' of project $ProjectId, default branch $($repository.defaultBranch)"
    Write-Output "Clone URL: $($repository.cloneUrl)"
}

function Invoke-RepositoryCreate {
    Assert-Argument (-not [string]::IsNullOrWhiteSpace($Name)) 'repo-create needs -Name <repository name>.'
    $target = Resolve-Project $Project
    if ($WhatIf) {
        Write-Output "WhatIf: POST /api/git/repos not sent: repository '$Name' in project $($target.id) '$($target.name)', default branch $Branch$(if ($Description) { ", description '$Description'" })."
        return
    }
    New-ProjectRepository ([int]$target.id) $Name
}

# The organization a new project goes to. With several the server refuses a project that names none (ORG25-2): said
# here before anything is sent, with the ids to choose from.
function Resolve-CreationOrganization {
    $organizations = @(Invoke-AetheusApi -Path '/api/organizations/administered' | ForEach-Object { $_ } | Sort-Object -Property id)
    $choices = ($organizations | ForEach-Object { "$($_.id) $($_.name)" }) -join ', '
    if ($Organization -gt 0) {
        Assert-Argument (@($organizations | Where-Object { [int]$_.id -eq $Organization }).Count -eq 1) "No organization $Organization. Organizations: $choices."
        return $Organization
    }
    Assert-Argument ($organizations.Count -eq 1) "project-create needs -Organization <id>: the platform has $($organizations.Count) organizations ($choices)."
    return [int]$organizations[0].id
}

function Invoke-ProjectCreate {
    Assert-Argument (-not [string]::IsNullOrWhiteSpace($Name)) 'project-create needs -Name <project name>.'
    $external = $Repository -and $Repository -ne 'aetheus'
    Assert-Argument (-not $external -or $Repository -match '^https://') "-Repository is 'aetheus' or the https address of an external repository, got '$Repository'."
    $taken = @(Get-ProjectList | Where-Object { [string]::Equals($_.name, $Name, [StringComparison]::OrdinalIgnoreCase) })
    Assert-Argument ($taken.Count -eq 0) "A project named '$Name' already exists (id $($taken | ForEach-Object { $_.id }))."
    $organizationId = Resolve-CreationOrganization

    $body = [ordered]@{ name = $Name; description = $(if ($Description) { $Description } else { '' }); defaultBranch = $Branch; organizationId = $organizationId }
    if ($external) { $body.repositoryUrl = $Repository }
    $created = Invoke-AetheusApi -Method POST -Path '/api/Projects' -Body $body
    Write-Output "Project $($created.id) '$($created.name)' created (organization $($created.organizationId), default branch $($created.defaultBranch))"
    Write-Output "Project id: $($created.id)"

    if ($Repository -eq 'aetheus') {
        New-ProjectRepository ([int]$created.id) $Name
    }
    elseif ($external) {
        # Recette R-4: the project mirrors the address it names, read anonymously (public repository); its pipelines
        # are imported explicitly afterwards (pipelines-register), never synced from the mirror.
        $mirror = Invoke-AetheusApi -Method POST -Path "/api/external-repos/project/$($created.id)/mirror-address"
        $fetchError = if ($mirror.lastFetchError) { ", last fetch error: $($mirror.lastFetchError)" } else { '' }
        Write-Output "Mirror of $($mirror.providerType) $($mirror.ownerOrGroup)/$($mirror.repositoryName): $($mirror.mirrorStatus), fetched $(Format-Time $mirror.lastFetchedAt)$fetchError"
        Write-Output "Mirror clone URL: $($mirror.cloneUrl)"
    }
}

function Invoke-ProjectDelete {
    $target = Resolve-Project $Project
    Assert-Argument (Test-DummyProjectName $target.name) "project-delete only deletes dummy projects (name starting with lowercase 'zz-'); '$($target.name)' is a real project, its deletion is the user's."
    $preview = Invoke-AetheusApi -Path "/api/Projects/$($target.id)/deletion-preview"
    Write-Output "Deleting project $($target.id) '$($target.name)': $(ConvertTo-Json -InputObject $preview -Compress -Depth 5)"
    [void](Invoke-AetheusApi -Method DELETE -Path "/api/Projects/$($target.id)")
    $deadline = (Get-Date).AddMinutes(10)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 3
        try {
            $state = Invoke-AetheusApi -Path "/api/Projects/$($target.id)"
        }
        catch [AetheusApiException] {
            if ($_.Exception.StatusCode -ne 404) { throw }
            Write-Output "Project $($target.id) '$($target.name)' deleted (GET /api/Projects/$($target.id) answers 404)."
            return
        }
        if ($state.deletionFailure) {
            throw [AetheusApiException]::new("deletion of project $($target.id) failed: $($state.deletionFailure)", 0, $false)
        }
    }
    throw [AetheusApiException]::new("project $($target.id) still exists 10 minutes after its deletion was accepted.", 0, $false)
}

# Prepended to every git call that talks to Aetheus with the PAT: an empty credential.helper clears the list of
# helpers for that call, so a rejected PAT (401) fails it instead of falling back to Git Credential Manager and
# opening a sign-in window.
$NoCredentialHelper = @('-c', 'credential.helper=')

function Invoke-Git {
    param([Parameter(Mandatory)][string[]]$Arguments, [switch]$Quiet, [switch]$WithoutCredentialHelper)
    $all = if ($WithoutCredentialHelper) { @($NoCredentialHelper) + $Arguments } else { $Arguments }
    if ($WhatIf) { throw [AetheusApiException]::new("git $($Arguments[0]) not run: $Command was called with -WhatIf and tried to write. This is a defect of the script.", 0, $false) }
    $output = & git @all 2>&1
    $code = $LASTEXITCODE
    if (-not $Quiet -or $code -ne 0) {
        foreach ($line in $output) { Write-Output "  git: $line" }
    }
    if ($code -ne 0) {
        throw [AetheusApiException]::new("git $($Arguments[0]) failed with exit code $code.", 0, $false)
    }
}

function Get-GitRefTable([string[]]$Lines) {
    $refs = @{}
    foreach ($line in $Lines) {
        $parts = ([string]$line).Trim() -split '\s+'
        if ($parts.Count -ne 2) { continue }
        $name = $parts[1]
        if ($name -notmatch '^refs/(heads|tags)/' -or $name.EndsWith('^{}')) { continue }
        $refs[$name] = $parts[0]
    }
    return $refs
}

# Restores the environment variables repo-push set (which removes the PAT from this process) and deletes its
# temporary mirror. Each step runs even when another fails; the failures are returned, not thrown, so the caller
# decides whether they would hide an earlier error.
function Clear-RepositoryPushState([hashtable]$Saved, [string]$WorkDirectory) {
    $failures = [System.Collections.Generic.List[string]]::new()
    foreach ($key in @($Saved.Keys)) {
        # A variable absent before is removed: PowerShell turns $null into '' for a [string] argument, which would
        # leave the variable defined (empty), so the removal passes [NullString]::Value.
        try {
            if ($null -eq $Saved[$key]) { [Environment]::SetEnvironmentVariable($key, [NullString]::Value) }
            else { [Environment]::SetEnvironmentVariable($key, $Saved[$key]) }
        }
        catch { $failures.Add("restoring $key failed: $($_.Exception.Message)") }
    }
    try {
        if (Test-Path -LiteralPath $WorkDirectory) { Remove-Item -LiteralPath $WorkDirectory -Recurse -Force -ErrorAction Stop }
    }
    catch { $failures.Add("deleting $WorkDirectory failed: $($_.Exception.Message)") }
    return , $failures.ToArray()
}

# repo-push -WhatIf: the refs a push would send, read from the source alone (nothing is cloned, no PAT is given to git).
function Write-RepositoryPushPlan([string]$CloneUrl) {
    $lines = @(& git ls-remote $Source 'refs/heads/*' 'refs/tags/*' 2>&1)
    if ($LASTEXITCODE -ne 0) { throw [AetheusApiException]::new("git ls-remote $Source failed: $($lines -join ' ')", 0, $false) }
    $refs = Get-GitRefTable $lines
    Assert-Argument ($refs.ContainsKey("refs/heads/$Branch")) "$Source has no branch '$Branch' to push first (-Branch)."
    $first = "refs/heads/$Branch"
    $names = @($first) + @($refs.Keys | Where-Object { $_ -cne $first } | Sort-Object)
    foreach ($name in $names) { Write-Output "  $name $($refs[$name])" }
    $tags = @($names | Where-Object { $_ -like 'refs/tags/*' }).Count
    Write-Output "WhatIf: nothing pushed to ${CloneUrl}: $($names.Count - $tags) branch(es) and $tags tag(s) of $Source would be sent."
}

# Pushes every branch and tag of -Source (a repository URL, using the user's own Git credentials, or a local path)
# into the Aetheus repository -Repo: -Branch first, so the pipelines its .pipeline/ files create are bound to it,
# then every branch, then every tag; then compares both sides ref by ref.
function Invoke-RepositoryPush {
    Assert-Argument ($Repo -gt 0) 'repo-push needs -Repo <Aetheus repository id> (see repos).'
    Assert-Argument (-not [string]::IsNullOrWhiteSpace($Source)) 'repo-push needs -Source <repository URL or local path>.'
    $target = Invoke-AetheusApi -Path "/api/git/repos/$Repo"
    Assert-Argument (-not $target.isExternalMirror) "repository $Repo is the mirror of an external repository: it is fetched, never pushed to."
    $cloneUrl = [string]$target.cloneUrl
    if ($WhatIf) {
        Write-RepositoryPushPlan $cloneUrl
        return
    }
    $user = Invoke-AetheusApi -Path '/api/Users/me'
    $token = Get-PatToken

    $work = Join-Path ([IO.Path]::GetTempPath()) "aetheus-repo-push-$([guid]::NewGuid().ToString('N'))"
    $saved = @{}
    $variables = [ordered]@{
        GIT_CONFIG_COUNT    = '1'
        GIT_CONFIG_KEY_0    = "http.$cloneUrl.extraHeader"
        GIT_CONFIG_VALUE_0  = 'Authorization: Basic ' + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes("$($user.username):$token"))
        GIT_TERMINAL_PROMPT = '0'
        GCM_INTERACTIVE     = 'never'
        GIT_TRACE_REDACT    = '1'
    }
    $failure = $null
    try {
        Write-Output "Mirroring $Source into $work"
        Invoke-Git -Arguments @('clone', '--mirror', '--quiet', $Source, $work)
        $sourceRefs = Get-GitRefTable (& git -C $work for-each-ref --format='%(objectname) %(refname)' refs/heads refs/tags)
        Assert-Argument ($sourceRefs.ContainsKey("refs/heads/$Branch")) "$Source has no branch '$Branch' to push first (-Branch)."
        $tagCount = @($sourceRefs.Keys | Where-Object { $_ -like 'refs/tags/*' }).Count

        # The PAT reaches git only through these variables of this process, inherited by the git child: on no
        # command line, in no file, and git's own traces redact it.
        foreach ($key in $variables.Keys) {
            $saved[$key] = [Environment]::GetEnvironmentVariable($key)
            [Environment]::SetEnvironmentVariable($key, $variables[$key])
        }
        Write-Output "Pushing $Branch to $cloneUrl as $($user.username)"
        Invoke-Git -WithoutCredentialHelper -Arguments @('-C', $work, 'push', '--quiet', $cloneUrl, "refs/heads/${Branch}:refs/heads/$Branch")
        Write-Output 'Pushing every branch'
        Invoke-Git -WithoutCredentialHelper -Arguments @('-C', $work, 'push', '--quiet', $cloneUrl, 'refs/heads/*:refs/heads/*')
        if ($tagCount -gt 0) {
            Write-Output "Pushing $tagCount tag(s)"
            Invoke-Git -WithoutCredentialHelper -Arguments @('-C', $work, 'push', '--quiet', $cloneUrl, 'refs/tags/*:refs/tags/*')
        }
        $remoteLines = & git @NoCredentialHelper ls-remote $cloneUrl 2>&1
        if ($LASTEXITCODE -ne 0) { throw [AetheusApiException]::new("git ls-remote $cloneUrl failed: $($remoteLines -join ' ')", 0, $false) }
        $targetRefs = Get-GitRefTable $remoteLines
    }
    catch {
        $failure = $_
        throw
    }
    finally {
        # A cleanup failure never replaces the error that stopped the push: it is reported as a warning beside it,
        # and only becomes the error itself when the push had succeeded.
        $cleanupFailures = Clear-RepositoryPushState -Saved $saved -WorkDirectory $work
        if ($cleanupFailures.Count -gt 0) {
            $detail = $cleanupFailures -join '; '
            if ($failure) {
                Write-Warning "repo-push cleanup also failed after the error '$($failure.Exception.Message)': $detail"
            }
            else {
                throw [AetheusApiException]::new("repo-push cleanup failed: $detail", 0, $false)
            }
        }
    }

    $missing = @($sourceRefs.Keys | Where-Object { $targetRefs[$_] -ne $sourceRefs[$_] } | Sort-Object)
    $branches = @($sourceRefs.Keys | Where-Object { $_ -like 'refs/heads/*' }).Count
    foreach ($ref in $missing) { Write-Output "  differs: $ref source $($sourceRefs[$ref]) aetheus $($targetRefs[$ref])" }
    if ($missing.Count -gt 0) {
        throw [AetheusApiException]::new("$($missing.Count) ref(s) of $Source are not identical in $cloneUrl.", 0, $false)
    }
    Write-Output "Identical: $branches branch(es) and $tagCount tag(s) of $Source are in $cloneUrl at the same commits."
}

# Fetches the mirror of an external repository now (POST api/external-repos/project/{id}/sync, the endpoint of the
# "Synchroniser" button), instead of waiting for the scheduled fetch (every FetchIntervalMinutes, 15 by default). Refuses
# a repository that is not a mirror, and one the endpoint would not fetch (it fetches the one mirror the project names
# as its source). Then reads the branch head back from the mirror through the API (the commit Aetheus serves), so the fetch is proved.
function Invoke-RepositorySync {
    Assert-Argument ($Repo -gt 0) 'repo-sync needs -Repo <Aetheus repository id> (see repos).'
    $target = Invoke-AetheusApi -Path "/api/git/repos/$Repo"
    Assert-Argument ($target.isExternalMirror) "repository $Repo is not the mirror of an external repository: there is nothing to fetch."
    $attached = Invoke-AetheusApi -Path "/api/external-repos/project/$($target.projectId)"
    Assert-Argument (($null -ne $attached) -and ($attached.slug -ceq $target.slug)) (
        "the sync endpoint of project $($target.projectId) does not fetch repository $Repo ('$($target.slug)')" +
        $(if ($null -ne $attached) { ": it fetches '$($attached.slug)'." } else { ': the project has no external source.' }))
    $synced = Invoke-AetheusApi -Method POST -Path "/api/external-repos/project/$($target.projectId)/sync"
    Write-Output "Mirror $($target.slug) of repository ${Repo}: $($synced.mirrorStatus), fetched $(Format-Time $synced.lastFetchedAt)"
    if ([string]$synced.mirrorStatus -ne 'Ready') {
        throw [AetheusApiException]::new("repository $Repo could not be fetched: $($synced.lastFetchError)", 0, $false)
    }
    $commits = Invoke-AetheusApi -Path "/api/git/repos/$Repo/commits?ref=$([uri]::EscapeDataString($Branch))&page=1&pageSize=1"
    $head = @($commits.items) | Select-Object -First 1
    Assert-Argument ($null -ne $head) "the mirror serves no commit on branch '$Branch'."
    Write-Output "Head of ${Branch} served by the mirror: $($head.sha) $($head.message)"
}

function ConvertTo-ComparableYaml([string]$Yaml) {
    if ($null -eq $Yaml) { return '' }
    return (($Yaml -replace "`r`n", "`n") -replace "`r", "`n").TrimEnd()
}

# The name a .pipeline/ file gives its pipeline: its top-level `name:`, else the file name (PipelineDefinitionSynchronizer).
function Get-DefinitionName([string]$Yaml, [string]$FileName) {
    $match = [regex]::Match($Yaml, '(?m)^name:[ \t]*["'']?([^"''\r\n#]+?)["'']?[ \t]*(#.*)?$')
    if ($match.Success) { return $match.Groups[1].Value.Trim() }
    return [IO.Path]::GetFileNameWithoutExtension($FileName)
}

function Register-ExternalPipeline([int]$ProjectId) {
    $refreshed = Invoke-AetheusApi -Method POST -Path "/api/external-repos/project/$ProjectId/sync"
    Write-Output "Mirror refreshed: $($refreshed.mirrorStatus), fetched $(Format-Time $refreshed.lastFetchedAt)"
    $candidates = Invoke-AetheusApi -Path "/api/projects/$ProjectId/external-pipelines"
    foreach ($unreadable in $candidates.unreadableRepositories) { Write-Output "  unreadable mirror: $unreadable" }
    $script:RegisterFailures += @($candidates.unreadableRepositories).Count
    if (@($candidates.items).Count -eq 0) { Write-Output 'No .pipeline/*.yaml file in the mirror.' }
    foreach ($item in $candidates.items) {
        $label = "$($item.repositoryName):$($item.filePath) -> $($item.name)"
        switch ([string]$item.state) {
            'Imported' { Write-Output "  up to date  $label (pipeline $($item.pipelineId))" }
            { $_ -in 'Available', 'ChangedSinceImport' } {
                $imported = Invoke-AetheusApi -Method POST -Path "/api/projects/$ProjectId/external-pipelines" -Body ([ordered]@{
                        repositoryId = [int]$item.repositoryId; filePath = $item.filePath; commitSha = $item.commitSha })
                Write-Output "  imported    $label (pipeline $($imported.id), commit $($item.commitSha.Substring(0, 10)))"
            }
            default {
                Write-Output "  $($item.state.ToString().ToLowerInvariant().PadRight(11)) $label : $(@($item.problems) -join '; ')"
                $script:RegisterFailures++
            }
        }
    }
}

function Register-RepositoryPipeline($TargetProject) {
    $projectId = [int]$TargetProject.id
    $repository = Get-SourceRepository $projectId
    Assert-Argument ($null -ne $repository) "project $projectId '$($TargetProject.name)' has neither an Aetheus repository nor an external mirror: repo-create first."
    $branchQuery = [Uri]::EscapeDataString($Branch)
    try {
        $tree = Get-AllPage "/api/git/repos/$($repository.id)/tree?ref=$branchQuery&path=.pipeline"
    }
    catch [AetheusApiException] {
        # An empty repository, a missing branch or a branch without .pipeline/ answers 404: nothing to register.
        if ($_.Exception.StatusCode -ne 404) { throw }
        $tree = @()
    }
    $files = @($tree | Where-Object { [string]$_.type -eq 'Blob' -and $_.name -match '\.ya?ml$' } | Sort-Object -Property name)
    if ($files.Count -eq 0) {
        Write-Output "No .pipeline/*.yaml file on $Branch of repository $($repository.slug)."
        return
    }
    $existing = @{}
    foreach ($pipeline in (Get-ProjectOwnedPipelineList $projectId)) { $existing[([string]$pipeline.name).ToLowerInvariant()] = $pipeline }
    foreach ($file in $files) {
        $path = [Uri]::EscapeDataString(".pipeline/$($file.name)")
        $blob = Invoke-AetheusApi -Path "/api/git/repos/$($repository.id)/blob?ref=$branchQuery&path=$path"
        $yaml = [string]$blob.content
        $pipelineName = Get-DefinitionName $yaml $file.name
        $known = $existing[$pipelineName.ToLowerInvariant()]
        if ($null -ne $known) {
            $stored = Invoke-AetheusApi -Path "/api/Pipelines/$($known.id)"
            if ((ConvertTo-ComparableYaml $stored.yamlDefinition) -eq (ConvertTo-ComparableYaml $yaml)) {
                Write-Output "  up to date  .pipeline/$($file.name) -> $pipelineName (pipeline $($known.id))"
            }
            else {
                $bound = if ($stored.sourceBranch) { $stored.sourceBranch } else { 'the default branch' }
                Write-Output "  differs     .pipeline/$($file.name) -> $pipelineName (pipeline $($known.id), bound to $bound): push $Branch again to sync it, or check the branch it is bound to"
                $script:RegisterFailures++
            }
            continue
        }
        $body = [ordered]@{
            name = $pipelineName; description = ''; yamlDefinition = $yaml
            projectId = $projectId; sourceRepositoryId = [int]$repository.id; sourceBranch = $Branch
        }
        $created = Invoke-AetheusApi -Method POST -Path '/api/Pipelines' -Body $body
        Write-Output "  created     .pipeline/$($file.name) -> $pipelineName (pipeline $($created.id))"
    }
}

function Invoke-PipelineRegister {
    $target = Resolve-Project $Project
    $externalSource = $false
    $mirror = Invoke-AetheusApi -Path "/api/external-repos/project/$($target.id)"
    if ($null -ne $mirror) { $externalSource = [bool]$mirror.isProjectSource }
    $script:RegisterFailures = 0
    if ($externalSource) { Register-ExternalPipeline ([int]$target.id) } else { Register-RepositoryPipeline $target }
    if ($script:RegisterFailures -gt 0) {
        throw [AetheusApiException]::new("$($script:RegisterFailures) definition(s) of project '$($target.name)' are not registered as they are in its repository.", 0, $false)
    }
}

function ConvertTo-PipelinePrefix([string]$Text) {
    return (($Text.ToLowerInvariant() -replace '[^a-z0-9]+', '-').Trim('-'))
}

function Write-CopyPlan($Plan) {
    foreach ($item in $Plan.pipelines) {
        $created = if ($null -ne $item.createdPipelineId) { " -> pipeline $($item.createdPipelineId)" } else { '' }
        Write-Output ('  {0,-10} {1} => {2}{3}' -f $item.status, $item.sourceName, $item.newName, $created)
        foreach ($issue in $item.issues) { Write-Output "             $($issue.kind): $($issue.detail)" }
    }
    foreach ($kind in @(@('libraries', 'library'), @('vaults', 'vault'))) {
        foreach ($resource in $Plan.($kind[0])) {
            $state = if ($resource.alreadyExists) { 'exists' } elseif ($null -ne $resource.createdId) { "created $($resource.createdId)" } else { 'to create' }
            Write-Output "  $($kind[1]) $($resource.sourceName) => $($resource.newName) ($state, keys: $(@($resource.keys) -join ', '))"
        }
    }
}

# The setup wizard's copy (api/pipelines/setup/copy): the pipelines of -From, renamed from -SourcePrefix to -Prefix,
# written to -Branch of the target project's repository, with the structure (names only) of their libraries and vaults.
function Invoke-PipelineCopy {
    Assert-Argument (-not [string]::IsNullOrWhiteSpace($From)) 'pipelines-copy needs -From <source project id|name>.'
    $source = Resolve-Project $From
    $target = Resolve-Project $Project
    $prefix = if ($Prefix) { $Prefix } else { ConvertTo-PipelinePrefix $target.name }
    $sourcePrefix = if ($SourcePrefix) { $SourcePrefix } else { ConvertTo-PipelinePrefix $source.name }
    $ids = @()
    if ($Only.Count -gt 0) {
        $sourcePipelines = Get-ProjectOwnedPipelineList $source.id
        foreach ($wanted in ($Only -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })) {
            $match = @($sourcePipelines | Where-Object { [string]::Equals($_.name, $wanted, [StringComparison]::OrdinalIgnoreCase) })
            Assert-Argument ($match.Count -eq 1) "project '$($source.name)' has no pipeline named '$wanted'."
            $ids += [int]$match[0].id
        }
    }
    $body = [ordered]@{
        sourceProjectId = [int]$source.id; targetProjectId = [int]$target.id
        prefix = $prefix; sourcePrefix = $sourcePrefix; targetBranch = $Branch; pipelineIds = $ids
    }
    $plan = Invoke-AetheusApi -Method POST -Path '/api/pipelines/setup/copy-plan' -Body $body
    Write-Output "Copy plan of '$($source.name)' ($sourcePrefix-*) into '$($target.name)' ($prefix-*) on ${Branch}:"
    Write-CopyPlan $plan
    if ($PlanOnly) { return }
    $result = Invoke-AetheusApi -Method POST -Path '/api/pipelines/setup/copy' -Body $body
    Write-Output 'Copied:'
    Write-CopyPlan $result.plan
    # What would stop the copies from running (the wizard's readiness): to fix in the project, not a failed copy.
    if (@($result.readiness.checks).Count -eq 0) { Write-Output 'Readiness: nothing blocks the copies.' }
    foreach ($check in $result.readiness.checks) {
        Write-Output "Readiness $($check.severity) $($check.kind): $(@($check.items) -join ', ')"
    }
    $notCopied = @($result.plan.pipelines | Where-Object { [string]$_.status -eq 'NotCopied' })
    if ($notCopied.Count -gt 0) {
        throw [AetheusApiException]::new("$($notCopied.Count) pipeline(s) not copied: $(($notCopied | ForEach-Object { $_.sourceName }) -join ', ').", 0, $false)
    }
}

# -Status of the main script also holds the release statuses (releases, release-status): findings refuses them.
$FindingStatuses = @('Open', 'Fixed', 'Accepted', 'FalsePositive', 'Mitigated')

# Where a finding is: the file and line of its latest occurrence, else its package or image.
function Get-FindingLocation($Item) {
    $occurrence = $Item.latestOccurrence
    if ($null -ne $occurrence -and $occurrence.filePath) {
        if ($null -ne $occurrence.startLine) { return "$($occurrence.filePath):$($occurrence.startLine)" }
        return $occurrence.filePath
    }
    if ($null -ne $occurrence -and $occurrence.symbol) { return $occurrence.symbol }
    return '-'
}

# The findings of a project (api/Analysis/projects/{id}/findings), Open by default: what lies behind the open, critical and
# high counts of the grades command.
function Show-FindingList {
    Assert-Argument ($Status -in $FindingStatuses) "findings: -Status must be one of $($FindingStatuses -join ', '), not '$Status'."
    $target = Resolve-Project $Project
    $query = "/api/Analysis/projects/$($target.id)/findings?status=$Status"
    if ($Severity) { $query += "&severity=$Severity" }
    $findings = Get-AllPage $query
    if ($findings.Count -eq 0) {
        Write-Output 'none'
        return
    }
    Write-Output ('{0,7}  {1,-8} {2,-13} {3,-18} {4,-40} {5,-45} {6,-23} {7}' -f 'Id', 'Severity', 'Category', 'Scanner', 'Rule', 'Location', 'First seen', 'Status')
    foreach ($item in $findings) {
        $occurrence = $item.latestOccurrence
        $scanner = if ($null -ne $occurrence -and $occurrence.scannerKey) { $occurrence.scannerKey } else { '-' }
        $location = Get-FindingLocation $item
        Write-Output ('{0,7}  {1,-8} {2,-13} {3,-18} {4,-40} {5,-45} {6,-23} {7}' -f $item.id, $item.severity, $item.category, $scanner, $item.ruleId, $location, (Format-Time $item.firstSeenAt), $item.status)
        Write-Output "         $($item.title)"
    }
    $bySeverity = ($findings | Group-Object -Property severity | Sort-Object -Property Name | ForEach-Object { "$($_.Count) $($_.Name)" }) -join ', '
    Write-Output "$($findings.Count) finding(s) $Status of project '$($target.name)': $bySeverity"
}

# finding-accept records an accepted risk (POST api/Analysis/findings/{id}/decisions, Project.Admin) on open findings:
# only what the user decided. The limits of the reason are those of CreateAnalysisFindingDecisionRequest, and a finding
# of the CVE watch is left out because its acceptance needs a length (AcceptedRiskDuration). A test compares them.
$AcceptReasonMinLength = 10
$AcceptReasonMaxLength = 2000
$CveWatchScannerKey = 'cve-watch'

# -Finding as ids. They are split here: `pwsh -File` delivers "1,2" as one string, which [int] would read as 12.
function ConvertTo-FindingIdList([string[]]$Values) {
    $ids = @(foreach ($entry in ($Values -split ',')) {
            $digits = $entry.Trim()
            Assert-Argument ($digits -match '^[1-9][0-9]{0,8}$') "finding-accept: -Finding takes finding ids, not '$entry'."
            [int]$digits
        })
    return , @($ids | Select-Object -Unique)
}

# Every id is checked against the project's open findings before the first write: one refusal writes nothing.
function Invoke-FindingAccept {
    Assert-Argument ($Finding.Count -gt 0) 'finding-accept needs -Finding <id[,id...]>.'
    $ids = ConvertTo-FindingIdList $Finding
    $why = $Text.Trim()
    Assert-Argument ($why.Length -ge $AcceptReasonMinLength -and $why.Length -le $AcceptReasonMaxLength) "finding-accept: -Text, the reason, needs $AcceptReasonMinLength to $AcceptReasonMaxLength characters (got $($why.Length))."
    $target = Resolve-Project $Project
    $open = @{}
    foreach ($item in (Get-AllPage "/api/Analysis/projects/$($target.id)/findings?status=Open" | ForEach-Object { $_ })) {
        $open[[int]$item.id] = $item
    }
    $refusals = @(foreach ($id in $ids) {
            if (-not $open.ContainsKey($id)) { "$id is not an open finding of project '$($target.name)'"; continue }
            $item = $open[$id]
            if ($item.severity -in 'Critical', 'High') { "$id is $($item.severity)" }
            elseif ($null -ne $item.latestOccurrence -and $item.latestOccurrence.scannerKey -eq $CveWatchScannerKey) {
                "$id belongs to the CVE watch, whose acceptance needs a length"
            }
        })
    Assert-Argument ($refusals.Count -eq 0) "finding-accept: nothing written: $($refusals -join '; ')."

    Write-Output "Project $($target.id) '$($target.name)': $($ids.Count) open finding(s) to accept"
    foreach ($id in $ids) {
        $item = $open[$id]
        Write-Output ('  {0,7}  {1,-8} {2,-40} {3}' -f $id, $item.severity, $item.ruleId, (Get-FindingLocation $item))
    }
    Write-Output "  reason: $why"
    if ($WhatIf) {
        Write-Output "WhatIf: $($ids.Count) decision(s) not sent."
        return
    }

    $accepted = [System.Collections.Generic.List[int]]::new()
    $others = [System.Collections.Generic.List[int]]::new()
    foreach ($id in $ids) {
        try {
            $decision = Invoke-AetheusApi -Method POST -Path "/api/Analysis/findings/$id/decisions" -Body ([ordered]@{ status = 'Accepted'; reason = $why })
            if ($decision.status -ne 'Accepted') { throw [AetheusApiException]::new('the answer holds no Accepted decision', 0, $false) }
            $accepted.Add($id)
            Write-Output "  ${id}: accepted"
        }
        catch {
            # Reported, never dropped: the other ids are still tried and the command ends in failure.
            $others.Add($id)
            Write-Output "  ${id}: NOT confirmed: $($_.Exception.Message)"
        }
    }
    $done = if ($accepted.Count -gt 0) { $accepted -join ', ' } else { 'none' }
    if ($others.Count -gt 0) {
        throw [AetheusApiException]::new("finding-accept: accepted: $done; not accepted or not confirmed: $($others -join ', ') (check their finding page).", 0, $false)
    }
    Write-Output "Accepted: $done"
}

# VER-27: the package a library project publishes on nuget.org. -Name sets it, -Disable clears it, neither only shows it.
# The server reads the latest stable version at once, so the line read back says what the project now shows.
function Invoke-ProjectNuGetPackage {
    $stored = Resolve-Project $Project
    Assert-Argument (-not ($Disable -and $Name)) 'project-nuget takes -Name <package id> or -Disable, not both.'
    if (-not $Disable -and -not $Name) {
        Write-ProjectNuGetPackage $stored
        return
    }
    $packageId = if ($Disable) { $null } else { $Name }
    $path = "/api/Projects/$($stored.id)/nuget-package"
    if ($WhatIf) {
        Write-ProjectNuGetPackage $stored
        Write-Output "WhatIf: PUT $path not sent; packageId would be $(if ($packageId) { "'$packageId'" } else { '(none)' })."
        return
    }
    [void](Invoke-AetheusApi -Method PUT -Path $path -Body @{ packageId = $packageId })
    Write-ProjectNuGetPackage (Invoke-AetheusApi -Path "/api/Projects/$($stored.id)")
}

function Write-ProjectNuGetPackage($Stored) {
    $package = $Stored.nuGetPackage
    if ($null -eq $package) {
        Write-Output "Project $($Stored.id) '$($Stored.name)': no published package."
        return
    }
    $version = if ($package.version) { $package.version } else { 'unknown' }
    Write-Output "Project $($Stored.id) '$($Stored.name)': package $($package.packageId), version $version, state $($package.state), read $(Format-Time $package.checkedAt)."
}
