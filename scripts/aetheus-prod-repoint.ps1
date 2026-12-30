# SPDX-License-Identifier: EUPL-1.2
# SPDX-FileCopyrightText: 2026 Aetheus contributors
<#
.SYNOPSIS
    The repo-repoint, pipeline-source and repo-detach commands of scripts/aetheus-prod.ps1: a project whose external
    repository moved reads the new address, or leaves its mirror for a repository hosted by Aetheus.
.DESCRIPTION
    Dot-sourced by scripts/aetheus-prod.ps1, never run on its own: its functions read that script's parameters
    ($Project, $Pipeline, $Repo, $Repository, $Branch, $BranchGiven, $Only, $ConfirmName, $AcceptMissingTags, $WhatIf) and call its helpers and those of aetheus-prod-rename.ps1.
    PUT api/external-repos/project/{id}/address switches the mirror in place: its id, the pipelines, runs, grades and findings
    stay; its slug, its default branch and the project's clone URL follow the new repository. A pipeline that reads a branch
    the new repository does not have could no longer run: it is refused without -Branch, and moved to it with one.
    A pipeline whose source: block names the mirror by its slug breaks when that slug changes, or when the branch it asks for
    is not in the new repository: the plan shows it and nothing is sent, as the server would refuse the switch (409). The server
    also refuses while a run of the project is queued or running.
    -WhatIf reads the project and the new repository (git ls-remote) and sends nothing.
    The switch can last long (a wait for the mirror, then a clone). When its answer does not come, the project is read again:
    the pipelines are moved only if that read shows the new address.

    Leaving a mirror for a hosted repository of the same project (runbook: docs/self-deploy-guide.md):
      pipeline-source  PUT api/Pipelines/{id} with every field as read and the new sourceRepositoryId; -Branch also writes that
                       branch in sourceBranch and in the definition's own source_branch. The server then writes
                       the definition file in a hosted repository (one commit), and removes it from the hosted one it leaves.
      repo-detach      DELETE api/external-repos/project/{id}?sourceRepositoryId=: the kept repository becomes the project's
                       source, before any older one; the mirror's row, disk copy, connection and credential are
                       deleted, with what hangs on them, and nothing brings them back. The server deletes the rows
                       together or not at all, then the disk copy, and says when that copy stays; it compares nothing
                       (ExternalRepoService.DetachUnderGateAsync): every refusal is made here, on a mirror synchronized
                       a moment before. Without -ConfirmName nothing is sent, the synchronization included.
#>

# Seconds the switch may take to answer: up to 10 minutes waiting for the mirror (ExternalMirrorGate), 45 seconds probing
# the new repository, then up to 10 minutes cloning it (GitLongRunningTimeout), with a margin.
$RepointTimeoutSec = 1500

# The branches and the default branch of a public repository, read anonymously.
function Get-RemoteHead([string]$Url) {
    $lines = @(& git -c credential.helper= ls-remote --symref $Url HEAD 'refs/heads/*' 2>&1)
    if ($LASTEXITCODE -ne 0) {
        throw [AetheusApiException]::new("git ls-remote $Url failed: $($lines -join ' ')", 0, $false)
    }
    $default = $null
    $heads = [ordered]@{}
    foreach ($line in $lines) {
        if ("$line" -match '^ref: refs/heads/(\S+)\s+HEAD$') { $default = $Matches[1] }
        elseif ("$line" -match '^([0-9a-f]{40,64})\s+refs/heads/(\S+)$') { $heads[$Matches[2]] = $Matches[1] }
    }
    return [pscustomobject]@{ Default = $default; Heads = $heads }
}

# The address an external repository is read at, as PUT .../address takes it.
function Get-ExternalAddress($External) {
    $site = if ($External.baseUrl) { ([string]$External.baseUrl).TrimEnd('/') } elseif ($External.providerType -eq 'GitLab') { 'https://gitlab.com' } else { 'https://github.com' }
    return "$site/$($External.ownerOrGroup)/$($External.repositoryName).git"
}

# As the server compares two addresses: the host whatever its case, the owner and the name exactly.
function Test-SameAddress([string]$Left, [string]$Right) {
    $one = [uri]$Left
    $two = [uri]$Right
    return $one.Host -eq $two.Host -and
        ($one.AbsolutePath.Trim('/') -replace '\.git$', '') -ceq ($two.AbsolutePath.Trim('/') -replace '\.git$', '')
}

# The switch of the address. When its answer does not come (a timeout, a gateway), the server may have stored it, or may
# still be at it: the repository is read again, and only a read that shows the new address lets the command go on.
function Invoke-AddressSwitch([string]$Url, [int[]]$Waiting) {
    try {
        return Invoke-AetheusApi -Method PUT -Path "/api/external-repos/project/$Project/address" -Body @{ repositoryUrl = $Url } -TimeoutSec $RepointTimeoutSec
    }
    catch [AetheusApiException] {
        if (-not $_.Exception.Transient) { throw }
        $unanswered = $_.Exception.Message
    }
    $left = if ($Waiting.Count -gt 0) { "Pipeline(s) $($Waiting -join ', ') were not moved." } else { 'No pipeline had to be moved.' }
    try { $read = Invoke-AetheusApi -Path "/api/external-repos/project/$Project" }
    catch [AetheusApiException] {
        throw [AetheusApiException]::new("$unanswered. The repository could not be read again either ($($_.Exception.Message)): whether the switch is stored is unknown. $left Run the same command with -WhatIf to see the address the project reads, then without it.", 0, $false)
    }
    if ($null -eq $read -or -not (Test-SameAddress (Get-ExternalAddress $read) $Url)) {
        $reads = if ($null -eq $read) { 'has no external repository' } else { "still reads $(Get-ExternalAddress $read)" }
        throw [AetheusApiException]::new("$unanswered. Read again: project $Project $reads, so the switch is not stored. The server may still be working on it. $left Wait, run the same command with -WhatIf to see the address the project reads, then without it.", 0, $false)
    }
    Write-Host "No answer to the switch ($unanswered). Read again: project $Project reads the new address, so the switch is stored. A warning of the server about the former mirror was lost with its answer."
    return $read
}

# The top-level source_branch: of a definition; an indented one names the branch of another pipeline.
$SourceBranchPattern = '(?m)^source_branch[ \t]*:[ \t]*["'']?([^"''\r\n#]*?)["'']?[ \t]*(#[^\r\n]*)?(?=\r?$)'

function Get-PipelineSourceBranch($Stored) {
    $match = [regex]::Match([string]$Stored.yamlDefinition, $SourceBranchPattern)
    if ($match.Success -and $match.Groups[1].Value) { return $match.Groups[1].Value }
    if ($Stored.sourceBranch) { return [string]$Stored.sourceBranch }
    return $null
}

# The two places a pipeline keeps its branch, set to $NewBranch where they hold one.
function New-BranchBody($Target, $Stored, [string]$NewBranch) {
    $body = New-RenameBody $Target $Stored
    if ($Stored.sourceBranch) { $body.sourceBranch = $NewBranch }
    $body.yamlDefinition = [regex]::Replace([string]$Stored.yamlDefinition, $SourceBranchPattern, { param($match) "source_branch: `"$NewBranch`"" })
    return $body
}

# The repository and the branch a definition takes its workspace from: its top-level source: block, null without one.
function Get-PipelineWorkspaceSource($Stored) {
    $block = [regex]::Match([string]$Stored.yamlDefinition, '(?m)^source[ \t]*:[^\r\n]*(\r?\n([ \t]+[^\r\n]*|[ \t]*#[^\r\n]*|[ \t]*(?=\r?\n)))*')
    if (-not $block.Success) { return $null }
    $text = [regex]::Replace($block.Value, '(?m)(^|[ \t])#[^\r\n]*', '')
    $values = @{}
    foreach ($key in 'repository', 'branch') {
        $match = [regex]::Match($text, "(?<![\w-])$key[ \t]*:[ \t]*[""']?([^""'\s,}]+)")
        $values[$key] = if ($match.Success) { $match.Groups[1].Value } else { $null }
    }
    if (-not $values.repository) { return $null }
    return [pscustomobject]@{ Repository = $values.repository; Branch = $values.branch }
}

# The slug the server gives the mirror of $Url (ExternalRepoService.Slugify): the repository's name, with its owner when taken.
function Get-MirrorSlug([string]$Url, [string[]]$Taken) {
    $parts = @(([uri]$Url).AbsolutePath.Trim('/') -replace '\.git$', '' -split '/')
    $name = $parts[-1]
    foreach ($candidate in $name, "$(@($parts | Select-Object -SkipLast 1) -join '/')-$name") {
        $slug = ($candidate.ToLowerInvariant() -replace '[ _./]', '-' -replace '[^\p{L}\p{Nd}-]', '' -replace '-{2,}', '-').Trim('-')
        if ($Taken -notcontains $slug) { break }
    }
    return $slug
}

function Invoke-RepositoryRepoint {
    Assert-Argument ($Project -match '^\d+$') 'repo-repoint needs -Project <id> (see projects).'
    Assert-Argument ($Repository -match '^https://') 'repo-repoint needs -Repository <https address of a public repository>.'
    $stored = Get-RenameTarget $RenameTargets.project $Project
    $external = Invoke-AetheusApi -Path "/api/external-repos/project/$Project"
    Assert-Argument ($null -ne $external) "project $Project '$($stored.name)' has no external repository: nothing changed."
    $remote = Get-RemoteHead $Repository
    Assert-Argument ($null -ne $remote.Default) "$Repository has no commit on a default branch: nothing changed."
    Assert-Argument (-not $BranchGiven -or $remote.Heads.Contains($Branch)) "$Repository has no branch '$Branch' (it has: $(@($remote.Heads.Keys) -join ', ')): nothing changed."
    $repositories = @(Get-RepositoryList ([int]$Project) | ForEach-Object { $_ })
    $mirror = @($repositories | Where-Object { $_.slug -ceq $external.slug })
    Assert-Argument ($mirror.Count -eq 1) "the mirror '$($external.slug)' of project $Project was not found: nothing changed."

    $already = Test-SameAddress (Get-ExternalAddress $external) $Repository
    Write-Output "Project $Project '$($stored.name)': $($external.ownerOrGroup)/$($external.repositoryName) (default branch $($external.defaultBranch)) -> $Repository (default branch $($remote.Default))"
    $slug = Get-MirrorSlug $Repository @($repositories | Where-Object { $_.id -ne $mirror[0].id } | ForEach-Object { $_.slug })
    Write-Output "  mirror: $($external.slug)$(if ($slug -ne $external.slug) { " -> $slug" })"
    foreach ($head in $remote.Heads.Keys) { Write-Output "  new repository: $head $($remote.Heads[$head])" }

    $target = $RenameTargets.pipeline
    $moves = [System.Collections.Generic.List[object]]::new()
    $broken = 0
    foreach ($summary in @(Get-AllPage "/api/Pipelines?projectId=$Project" | ForEach-Object { $_ })) {
        $pipeline = Get-RenameTarget $target $summary.id
        $readsMirror = if ($null -ne $pipeline.sourceRepositoryId) { [int]$pipeline.sourceRepositoryId -eq [int]$mirror[0].id } else { $external.isProjectSource }
        $source = Get-PipelineWorkspaceSource $pipeline
        $namesMirror = $null -ne $source -and $source.Repository -in $external.slug, $slug
        if ($namesMirror) {
            $lostSlug = $source.Repository -ne $slug
            $lostBranch = $source.Branch -and -not $remote.Heads.Contains($source.Branch)
            $branchText = if ($source.Branch) { ", branch: $($source.Branch)" } else { ", its default branch, now $($remote.Default)" }
            if ($lostSlug -or $lostBranch) {
                $broken++
                Write-Output "  source pipeline $($pipeline.id) '$($pipeline.name)': repository: $($external.slug)$(if ($lostSlug) { " -> $slug" })$branchText$(if ($lostBranch) { ' -> not in the new repository' })"
            }
            else { Write-Output "  keep   pipeline $($pipeline.id) '$($pipeline.name)' takes its workspace from $slug$branchText" }
        }
        if (-not $readsMirror) {
            if ($namesMirror) { continue }
            Write-Output "  keep   pipeline $($pipeline.id) '$($pipeline.name)' (reads repository $($pipeline.sourceRepositoryId))"
            continue
        }
        $current = Get-PipelineSourceBranch $pipeline
        $asked = [string]$pipeline.id -cin @($Only | ForEach-Object { $_ -split ',' })
        if (-not $asked -and ($null -eq $current -or $remote.Heads.Contains($current))) {
            Write-Output "  keep   pipeline $($pipeline.id) '$($pipeline.name)' on $(if ($current) { $current } else { "the default branch, now $($remote.Default)" })"
            continue
        }
        Write-Output "  branch pipeline $($pipeline.id) '$($pipeline.name)': $current -> $(if ($BranchGiven) { $Branch } else { '?' })"
        $moves.Add($pipeline)
    }
    Assert-Argument ($broken -eq 0) "$broken pipeline(s) above take their workspace from this mirror by a name or a branch that would be gone: write the new ones in their source: block first (nothing changed)."
    Assert-Argument ($moves.Count -eq 0 -or $BranchGiven) "$($moves.Count) pipeline(s) above read a branch the new repository does not have: push that branch there first, or add -Branch <one of its branches> to move them (nothing changed)."

    if ($WhatIf) { Write-Output "WhatIf: PUT /api/external-repos/project/$Project/address not sent." }
    else {
        $after = Invoke-AddressSwitch $Repository @($moves | ForEach-Object { $_.id })
        Write-Output "Mirror: $($after.ownerOrGroup)/$($after.repositoryName), $($after.mirrorStatus), slug '$($after.slug)', default branch $($after.defaultBranch), clone URL $($after.cloneUrl)"
        if ($after.PSObject.Properties['warning'] -and $after.warning) { Write-Output "Warning: $($after.warning)" }
        $moved = Get-RenameTarget $RenameTargets.project $Project
        $lost = @(Compare-RenameRead $stored $moved (@('repositoryUrl', 'defaultBranch') + $RenameVolatileFields + $RenameActivityFields))
        foreach ($item in $lost) { Write-Output "  differs: $($item.Field): $(Format-FieldText $item.Before) -> $(Format-FieldText $item.After)" }
        if ($lost.Count -gt 0) { throw [AetheusApiException]::new("project $Project now reads the new repository, but the fields above changed with it.", 0, $false) }
    }
    foreach ($pipeline in $moves) {
        $body = New-BranchBody $target $pipeline $Branch
        $changed = @(@('sourceBranch', 'yamlDefinition') | Where-Object { (ConvertTo-FieldText $body[$_]) -cne (ConvertTo-FieldText $pipeline.$_) })
        if ($changed.Count -eq 0) { continue }
        Write-LineDiff ([string]$pipeline.yamlDefinition) ([string]$body.yamlDefinition)
        Save-Rename $target $pipeline $body $changed
    }
    # An earlier run already switched: what this one read is the new address, never the way back.
    $former = if ($already) { '<former address>' } else { Get-ExternalAddress $external }
    if ($already) { Write-Output "The project already read this address: the former one is not known here (audit line 'Repointed' of the external repository)." }
    $back = "repo-repoint -Project $Project -Repository $former"
    foreach ($group in @($moves | Group-Object -Property { Get-PipelineSourceBranch $_ })) {
        Write-Output "Way back: $back -Branch $($group.Name) -Only $(@($group.Group | ForEach-Object { $_.id }) -join ',')"
    }
    if ($moves.Count -eq 0) { Write-Output "Way back: $back" }
}

# --- A mirror left for a repository hosted by Aetheus -------------------------------------------------------------------

# Seconds a detachment may take to answer: up to 10 minutes waiting for the mirror (ExternalMirrorGate), then the deletion.
$DetachTimeoutSec = 900

# Seconds the synchronization before it may take: the same wait, then up to 10 minutes of git (GitLongRunningTimeout).
$MirrorSyncTimeoutSec = 1500

# The most unfinished runs GET api/Pipelines/runs/active returns: a full list may hide others.
$ActiveRunLimit = 100

# Whether the project kept this repository as its source (an older server does not say).
function Test-ChosenSource($Item) { return $null -ne $Item.PSObject.Properties['isChosenSource'] -and $Item.isChosenSource }

# The repository a pipeline that names none reads (ProjectPrimaryRepository): the one the project kept as its source, else its
# mirror, else the lowest id.
function Get-PrimaryRepository($Repositories) {
    $candidates = @($Repositories | Where-Object { -not $_.isAdditionalSource -and -not $_.isConfiguration } | Sort-Object -Property { [int]$_.id })
    $mirrors = @($candidates | Where-Object { $_.isExternalMirror })
    return @(@($candidates | Where-Object { Test-ChosenSource $_ }) + $mirrors + $candidates) | Select-Object -First 1
}

function Format-RepositoryLabel($Item) {
    return "$($Item.id) '$($Item.slug)' ($(Get-RepositoryKind $Item))"
}

# -Repo among the repositories of the project; a refusal says whether it is unknown or belongs to another project.
function Select-ProjectRepository($Repositories, [int]$ProjectId) {
    $own = @($Repositories | Where-Object { [int]$_.id -eq $Repo })
    if ($own.Count -eq 1) {
        Assert-Argument (-not $own[0].isConfiguration) "repository $Repo '$($own[0].slug)' holds the configuration files of project ${ProjectId}, never its source: nothing changed."
        return $own[0]
    }
    try { $other = Invoke-AetheusApi -Path "/api/git/repos/$Repo" }
    catch [AetheusApiException] {
        if ($_.Exception.StatusCode -notin 403, 404) { throw }
        $other = $null
    }
    Assert-Argument ($null -ne $other) "no readable repository has the id ${Repo}: nothing changed."
    throw [System.ArgumentException]::new("repository $Repo '$($other.slug)' belongs to project $($other.projectId), not to project ${ProjectId}: nothing changed.")
}

# The runs of the project (of one pipeline with -PipelineId) that are queued, running, waiting for an approval or for a
# resume. Unknown says why the API did not tell, null when it did.
function Get-UnfinishedRun([int]$ProjectId, [int]$PipelineId = 0) {
    try { $active = @(Invoke-AetheusApi -Path "/api/Pipelines/runs/active?projectId=$ProjectId" | ForEach-Object { $_ }) }
    catch [AetheusApiException] {
        if ($_.Exception.StatusCode -notin 403, 404) { throw }
        return [pscustomobject]@{ Runs = @(); Unknown = $_.Exception.Message }
    }
    $runs = @($active | Where-Object { $PipelineId -eq 0 -or [int]$_.pipelineId -eq $PipelineId })
    $unknown = if ($active.Count -ge $ActiveRunLimit) { "the API lists $ActiveRunLimit unfinished runs at most, and returned as many" } else { $null }
    return [pscustomobject]@{ Runs = $runs; Unknown = $unknown }
}

function Format-RunList($Runs) {
    return (@($Runs | ForEach-Object { "$($_.id) of '$($_.pipelineName)' ($($_.status))" }) -join ', ')
}

function Get-BranchReference([string]$Name) { return [uri]::EscapeDataString("refs/heads/$Name") }

# The definition files of a branch that carry the pipeline's name or stand at its path: what the server would adopt or overwrite.
function Get-DefinitionFile([string]$RefName, [string]$Path, [string]$PipelineName) {
    $reference = Get-BranchReference $RefName
    foreach ($entry in @(Get-AllPage "/api/git/repos/$Repo/tree?ref=$reference&path=.pipeline" | ForEach-Object { $_ })) {
        if ($entry.type -cne 'Blob' -or $entry.name -notmatch '\.ya?ml$') { continue }
        $blob = Invoke-AetheusApi -Path "/api/git/repos/$Repo/blob?ref=$reference&path=$([uri]::EscapeDataString([string]$entry.path))"
        if ($entry.path -ceq $Path -or (Get-DefinitionName ([string]$blob.content) $entry.name) -eq $PipelineName) {
            [pscustomobject]@{ Path = [string]$entry.path; Content = [string]$blob.content }
        }
    }
}

# The lines of a definition that name a branch and that -Branch leaves as they are: a push filter, the branch another pipeline
# is launched on, the branch of a source: block. Only its own source_branch: moves.
function Write-OtherBranchLine([string]$Yaml) {
    $lines = @(($Yaml -replace "`r`n", "`n") -split "`n")
    for ($index = 0; $index -lt $lines.Count; $index++) {
        if ($lines[$index] -cnotmatch '^\s*(-\s+)?(source_branch|branch|branches)[ \t]*:(.*)$' -or $lines[$index] -cmatch '^source_branch[ \t]*:') { continue }
        $text = $lines[$index].Trim()
        if (-not ($Matches[3] -replace '#.*$', '').Trim()) {
            for ($next = $index + 1; $next -lt $lines.Count -and $lines[$next] -match '^\s*-\s+\S'; $next++) { $text += " $($lines[$next].Trim())" }
        }
        Write-Output "  not changed by -Branch, line $($index + 1): $text"
    }
}

function Invoke-PipelineSource {
    Assert-Argument ($Pipeline -match '^\d+$') 'pipeline-source needs -Pipeline <id> (see pipelines).'
    Assert-Argument ($Repo -gt 0) 'pipeline-source needs -Repo <id of a repository of the same project> (see repos).'
    $target = $RenameTargets.pipeline
    $stored = Get-RenameTarget $target $Pipeline
    Assert-Argument ($null -ne $stored.projectId) "pipeline $Pipeline '$($stored.name)' belongs to no project, so it reads no repository: nothing changed."
    Assert-Argument (-not $stored.externalImportPath) "pipeline $Pipeline '$($stored.name)' is imported read-only from $($stored.externalImportPath) of an external repository: nothing changed."
    $projectId = [int]$stored.projectId
    $repositories = @(Get-RepositoryList $projectId | ForEach-Object { $_ })
    $to = Select-ProjectRepository $repositories $projectId
    $named = $null -ne $stored.sourceRepositoryId
    $from = if ($named) { $repositories | Where-Object { [int]$_.id -eq [int]$stored.sourceRepositoryId } | Select-Object -First 1 } else { Get-PrimaryRepository $repositories }

    Write-Output "Pipeline $($stored.id) '$($stored.name)' of project $projectId '$($stored.projectName)'"
    # Everything the PUT sends: the fields as read, the repository, and with -Branch the branch in the two places that hold it.
    $body = if ($BranchGiven) { New-BranchBody $target $stored $Branch } else { New-RenameBody $target $stored }
    $body.sourceRepositoryId = $Repo
    if ($BranchGiven) { $body.sourceBranch = $Branch }
    $changed = @(@('sourceRepositoryId', 'sourceBranch', 'yamlDefinition') | Where-Object { (ConvertTo-FieldText $body[$_]) -cne (ConvertTo-FieldText $stored.$_) })
    if ($changed.Count -eq 0) {
        Write-Output "  already bound to repository $(Format-RepositoryLabel $to)$(if ($BranchGiven) { " on $Branch" }): nothing to send."
        return
    }
    $fromText = if ($null -eq $from) { 'no repository' } else { Format-RepositoryLabel $from }
    if ($changed -ccontains 'sourceRepositoryId') { Write-Output "  sourceRepositoryId: $(if ($named) { $fromText } else { "null, the project's default: $fromText" }) -> $(Format-RepositoryLabel $to)" }
    else { Write-Output "  sourceRepositoryId: $(Format-RepositoryLabel $to), unchanged" }

    # The definition is read on sourceBranch, else on the repository's default branch; a run takes the definition's own source_branch first.
    Assert-Argument (-not $to.isEmpty) "repository $Repo '$($to.slug)' is empty: push its branches first (repo-push). Nothing changed."
    $branches = @(Get-AllPage "/api/git/repos/$Repo/branches" | ForEach-Object { $_ } | ForEach-Object { [string]$_.name })
    $definitionBranch = if ($body.sourceBranch) { [string]$body.sourceBranch } else { [string]$to.defaultBranch }
    Assert-Argument ($body.sourceBranch -or $null -eq $from -or $from.defaultBranch -ceq $to.defaultBranch) (
        "pipeline $Pipeline names no branch, so it reads the default one: '$($from.defaultBranch)' today, '$($to.defaultBranch)' in repository $Repo. Give the pipeline a branch (-Branch), or both repositories the same default branch, first. Nothing changed.")
    foreach ($wanted in @($definitionBranch, (Get-PipelineSourceBranch ([pscustomobject]$body))) | Where-Object { $_ } | Select-Object -Unique) {
        Assert-Argument ($branches -ccontains $wanted) "repository $Repo '$($to.slug)' has no branch '$wanted', which pipeline $Pipeline $(if ($BranchGiven) { 'would read' } else { 'reads' }) (it has: $($branches -join ', ')): nothing changed."
    }
    if ($changed -ccontains 'sourceBranch') { Write-Output "  sourceBranch: $(if ($stored.sourceBranch) { $stored.sourceBranch } else { "none, the default branch '$($from.defaultBranch)'" }) -> $Branch" }
    else { Write-Output "  branch: $definitionBranch, unchanged" }
    if ($changed -ccontains 'yamlDefinition') { Write-LineDiff ([string]$stored.yamlDefinition) ([string]$body.yamlDefinition) }
    if ($BranchGiven) { Write-OtherBranchLine ([string]$body.yamlDefinition) }

    $before = Invoke-AetheusApi -Path "/api/Pipelines/$Pipeline/source"
    if ($to.isExternalMirror) { Write-Output '  definition: kept in Aetheus only (a mirror is never written to)' }
    else {
        $files = @(Get-DefinitionFile $definitionBranch $(if ($null -ne $before) { [string]$before.path } else { '' }) $stored.name)
        # With -Branch, the definition as it is stored today is accepted too: the save only moves its source_branch.
        $accepted = @($stored.yamlDefinition, $body.yamlDefinition | ForEach-Object { ConvertTo-ComparableYaml ([string]$_) })
        foreach ($file in $files) {
            Assert-Argument ($accepted -ccontains (ConvertTo-ComparableYaml $file.Content)) (
                "$($file.Path) on $definitionBranch of repository $Repo already holds another definition for this pipeline, which the save would adopt or overwrite: make both the same first. Nothing changed.")
        }
        if ($files.Count -gt 0 -and (ConvertTo-ComparableYaml $files[0].Content) -ceq $accepted[1]) { Write-Output "  definition: $($files[0].Path) on $definitionBranch is already the same, no commit" }
        else { Write-Output "  definition: Aetheus commits $(if ($null -ne $before) { $before.path } else { 'its file under .pipeline' }) on $definitionBranch of repository $Repo (pull it afterwards)" }
    }
    $formerBranch = if ($stored.sourceBranch) { [string]$stored.sourceBranch } elseif ($null -ne $from) { [string]$from.defaultBranch } else { '' }
    if ($null -ne $from -and -not $from.isExternalMirror -and ([int]$from.id -ne $Repo -or $formerBranch -cne $definitionBranch)) {
        Write-Output "  definition: Aetheus removes $($before.path) from $formerBranch of repository $($from.id), in one commit"
    }
    $workspace = Get-PipelineWorkspaceSource $stored
    if ($null -ne $workspace) { Write-Output "  its workspace still comes from '$($workspace.Repository)', named by its source: block: this command does not change that" }
    $backBranch = if ($changed -ccontains 'sourceBranch' -or $changed -ccontains 'yamlDefinition') { " -Branch $(Get-PipelineSourceBranch $stored)" } else { '' }
    if ($backBranch -eq ' -Branch ') { $backBranch = " -Branch $formerBranch" }
    if ($null -ne $from) { Write-Output "Way back: pipeline-source -Pipeline $Pipeline -Repo $($from.id)$backBranch$(if (-not $named) { ' (the repository it reads today, named instead of taken by default)' })" }

    $unfinished = Get-UnfinishedRun $projectId ([int]$stored.id)
    Assert-Argument ($unfinished.Runs.Count -eq 0) "pipeline $Pipeline has unfinished run(s): $(Format-RunList $unfinished.Runs). Wait for the end or cancel. Nothing changed."
    if ($unfinished.Unknown) { Write-Output "NOT CHECKED: whether a run of this pipeline is in progress or waits for an approval ($($unfinished.Unknown))." }
    else { Write-Output '  no run in progress or waiting' }

    Save-Rename $target $stored $body $changed
    if ($WhatIf) { return }
    $after = Invoke-AetheusApi -Path "/api/Pipelines/$Pipeline/source"
    Write-Output "Reads now: repository $($after.repositoryId), $($after.path) on $($after.branch), commit $($after.commitHash)"
    if ([int]$after.repositoryId -ne $Repo -or $after.branch -cne $definitionBranch -or ($null -ne $before -and $after.path -cne $before.path)) {
        throw [AetheusApiException]::new("pipeline $Pipeline was saved, but it does not read the repository, file and branch announced above.", 0, $false)
    }
}

# The full commit id at the head of a branch, null when the API serves none (the branch list only gives short ids).
function Get-BranchHead([int]$RepositoryId, [string]$Name) {
    $page = Invoke-AetheusApi -Path "/api/git/repos/$RepositoryId/commits?ref=$(Get-BranchReference $Name)&page=1&pageSize=1"
    return @($page.items) | Select-Object -First 1 | ForEach-Object { [string]$_.sha }
}

# Whether the history of a branch contains a commit: its log is read page by page until the commit or the end.
function Test-BranchContain([int]$RepositoryId, [string]$Name, [string]$Sha) {
    $page = 1
    do {
        $items = @((Invoke-AetheusApi -Path "/api/git/repos/$RepositoryId/commits?ref=$(Get-BranchReference $Name)&page=$page&pageSize=200").items)
        if (@($items | Where-Object { $_.sha -ceq $Sha }).Count -gt 0) { return $true }
        $page++
    } while ($items.Count -ge 200)
    return $false
}

# One line per branch of the mirror; Missing says what the hosted repository lacks, null when it holds everything.
function Compare-MirrorBranch([int]$MirrorId, [int]$KeptId) {
    $kept = @(Get-AllPage "/api/git/repos/$KeptId/branches" | ForEach-Object { $_ } | ForEach-Object { [string]$_.name })
    foreach ($name in @(Get-AllPage "/api/git/repos/$MirrorId/branches" | ForEach-Object { $_ } | ForEach-Object { [string]$_.name })) {
        $wanted = Get-BranchHead $MirrorId $name
        $text = "$name $wanted"
        $missing = $null
        if (-not $wanted) { $missing = "branch '$name': the API serves no commit of the mirror, so nothing can be compared" }
        elseif ($kept -cnotcontains $name) { $missing = "branch '$name' ($wanted) is not in repository $KeptId" }
        else {
            $head = Get-BranchHead $KeptId $name
            if ($head -ceq $wanted) { $text += ': same commit' }
            elseif (Test-BranchContain $KeptId $name $wanted) { $text += ": contained, repository $KeptId is ahead at $head" }
            else { $missing = "branch '$name': repository $KeptId is at $head, whose history does not contain $wanted" }
        }
        [pscustomobject]@{ Text = $text; Missing = $missing }
    }
}

# The tags of the mirror the kept repository lacks, or has on another object.
function Compare-MirrorTag([int]$MirrorId, [int]$KeptId) {
    $kept = [System.Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
    foreach ($tag in @(Get-AllPage "/api/git/repos/$KeptId/tags" | ForEach-Object { $_ })) { $kept[[string]$tag.name] = [string]$tag.sha }
    foreach ($tag in @(Get-AllPage "/api/git/repos/$MirrorId/tags" | ForEach-Object { $_ })) {
        $name, $sha = [string]$tag.name, [string]$tag.sha
        if (-not $kept.ContainsKey($name)) { "$name ($sha, not in repository $KeptId)"; continue }
        # Short ids, whose length depends on the repository: the same object when one starts with the other.
        $other = $kept[$name]
        if (-not $sha -or -not $other -or -not ($other.StartsWith($sha, [StringComparison]::Ordinal) -or $sha.StartsWith($other, [StringComparison]::Ordinal))) {
            "$name ($sha, repository $KeptId has it at $other)"
        }
    }
}

# What the API counts, or why it does not: a count that could not be read is never shown as zero.
function Get-LossText([string]$Path, [scriptblock]$Count) {
    try { $answer = Invoke-AetheusApi -Path $Path }
    catch [AetheusApiException] {
        if ($_.Exception.StatusCode -notin 403, 404) { throw }
        return "count not given by the API (HTTP $($_.Exception.StatusCode))"
    }
    return & $Count $answer
}

function Write-DetachLoss($External, $Mirror, $Kept, [int]$ProjectId, [string[]]$LostTags) {
    $connection = "/api/git/connections/$($External.gitConnectionId)"
    Write-Output 'LOST FOR GOOD with the mirror:'
    Write-Output "  repository $(Format-RepositoryLabel $Mirror), its copy on the server's disk, its connection to $(Get-ExternalAddress $External) and the stored credential"
    Write-Output "  pull requests: $(Get-LossText "$connection/pull-requests?page=1&pageSize=1" { param($answer) $answer.totalCount })"
    Write-Output "  branch policies: $(Get-LossText "$connection/branch-policies" { param($answer) @($answer | ForEach-Object { $_ }).Count })"
    Write-Output "  branch protection rules: $(Get-LossText "/api/git/repos/$($Mirror.id)/branch-protection?page=1&pageSize=1" { param($answer) $answer.totalCount })"
    Write-Output "  automatic dependency updates: $(Get-LossText "/api/projects/$ProjectId/dependency-updates" { param($answer)
        "$(@($answer.items).Count) listed for the project (50 at most); the API does not say of which repository, only those of the mirror go" })"
    Write-Output "  package inventory: $(Get-LossText "/api/analysis/cve-watch/projects/$ProjectId" { param($answer)
        $read = @($answer.inventories | Where-Object { $_.repositoryName -ceq $Mirror.name })
        $same = if ($Kept.name -ceq $Mirror.name) { ' (both repositories have this name: counted together)' } else { '' }
        $packages = 0
        foreach ($inventory in $read) { $packages += [int]$inventory.itemCount }
        "$($read.Count) inventory(ies), $packages package(s)$same" })"
    Write-Output "  tags that repository $($Kept.id) lacks or has elsewhere: $(if ($LostTags.Count -gt 0) { $LostTags -join ', ' } else { 'none' })"
    Write-Output '  NOT COMPARED: the references of the mirror that are neither a branch nor a tag (pull requests of the forge, notes): the API lists none of them, and they go with it'
}

# The deletion, $Repo becoming the project's source; returns what the server says of a folder it could not delete, null without one. Without an answer, or after a server error, the project is read again and only that read says it is done.
function Invoke-MirrorDeletion([int]$ProjectId) {
    try {
        $removal = Invoke-AetheusApi -Method DELETE -Path "/api/external-repos/project/${ProjectId}?sourceRepositoryId=$Repo" -TimeoutSec $DetachTimeoutSec
        return $(if ($null -ne $removal -and $removal.warning) { [string]$removal.warning } else { $null })
    }
    catch [AetheusApiException] {
        if ($_.Exception.StatusCode -ne 0 -and $_.Exception.StatusCode -lt 500) { throw }
        $failure = $_.Exception.Message
    }
    try { $left = Invoke-AetheusApi -Path "/api/external-repos/project/$ProjectId" }
    catch [AetheusApiException] {
        throw [AetheusApiException]::new("$failure. The project could not be read again either ($($_.Exception.Message)): whether the mirror is detached is unknown. Run the same command with -WhatIf to see.", 0, $false)
    }
    if ($null -ne $left) {
        throw [AetheusApiException]::new("$failure. Read again: project $ProjectId still has the external repository '$($left.slug)' (the project's own source: $($left.isProjectSource)). The server deletes everything or nothing, and may still be working on it: wait, run the same command with -WhatIf to see, then again without it.", 0, $false)
    }
    Write-Host "No proper answer to the detachment ($failure). Read again: project $ProjectId has no external repository any more. Whether its folder is still on the server's disk is not known (audit line 'FolderLeftOnDisk')."
}

function Invoke-RepositoryDetach {
    Assert-Argument ($Project -match '^\d+$') 'repo-detach needs -Project <id> (see projects).'
    Assert-Argument ($Repo -gt 0) 'repo-detach needs -Repo <id of the hosted repository to keep> (see repos).'
    $stored = Get-RenameTarget $RenameTargets.project $Project
    $projectId = [int]$stored.id
    Assert-Argument (-not $ConfirmName -or $ConfirmName -ceq $stored.name) "-ConfirmName '$ConfirmName' is not the name of project $projectId, '$($stored.name)': nothing sent."
    $external = Invoke-AetheusApi -Path "/api/external-repos/project/$projectId"
    Assert-Argument ($null -ne $external) "project $projectId '$($stored.name)' has no external repository to detach: nothing sent."
    $repositories = @(Get-RepositoryList $projectId | ForEach-Object { $_ })
    $mirror = @($repositories | Where-Object { $_.slug -ceq $external.slug -and $_.isExternalMirror })
    Assert-Argument ($mirror.Count -eq 1) "the mirror '$($external.slug)' of project $projectId was not found among its repositories: nothing sent."
    $mirror = $mirror[0]
    $kept = Select-ProjectRepository $repositories $projectId
    Assert-Argument (-not $kept.isExternalMirror) "repository $Repo '$($kept.slug)' is the mirror of an external repository, not a hosted one: name the repository to keep. Nothing sent."
    Assert-Argument ($null -ne $kept.PSObject.Properties['isChosenSource']) "this server is too old to keep a chosen repository as the project's source: its oldest repository would become it. Nothing sent."

    Write-Output "Project $projectId '$($stored.name)': detach the mirror $(Format-RepositoryLabel $mirror) of $(Get-ExternalAddress $external), last fetched $(Format-Time $external.lastFetchedAt)"
    Write-Output "  kept: repository $(Format-RepositoryLabel $kept), $($kept.cloneUrl)"
    if ($WhatIf -or -not $ConfirmName) { Write-Output '  the mirror was NOT synchronized (nothing is sent without -ConfirmName): what follows is what it held at that last fetch' }
    else {
        $external = Invoke-AetheusApi -Method POST -Path "/api/external-repos/project/$projectId/sync" -TimeoutSec $MirrorSyncTimeoutSec
        Assert-Argument ($null -ne $external) "the synchronization of the mirror returned nothing. Nothing deleted."
        Write-Output "  mirror synchronized: $($external.mirrorStatus), fetched $(Format-Time $external.lastFetchedAt)"
    }
    $refusals = [System.Collections.Generic.List[string]]::new()
    if ([string]$external.mirrorStatus -cne 'Ready' -or $external.lastFetchError) {
        $refusals.Add("the mirror is not up to date (status $($external.mirrorStatus), last error: $($external.lastFetchError ?? 'none')), so what its address holds today is unknown")
    }

    $pipelines = @(Get-AllPage "/api/Pipelines?projectId=$projectId" | ForEach-Object { $_ } | ForEach-Object { Get-RenameTarget $RenameTargets.pipeline $_.id })
    foreach ($item in $pipelines) {
        $label = "pipeline $($item.id) '$($item.name)'"
        $workspace = Get-PipelineWorkspaceSource $item
        if ($null -eq $item.sourceRepositoryId) { $refusals.Add("$label names no repository: bind it first (pipeline-source -Pipeline $($item.id) -Repo $Repo)") }
        elseif ([int]$item.sourceRepositoryId -eq [int]$mirror.id) { $refusals.Add("$label is bound to the mirror: bind it first (pipeline-source -Pipeline $($item.id) -Repo $Repo)") }
        else { Write-Output "  $label reads repository $($item.sourceRepositoryId)" }
        if ($null -ne $workspace -and $workspace.Repository -eq $mirror.slug) { $refusals.Add("$label takes its workspace from the mirror by name (source: repository: $($workspace.Repository)): change its definition first") }
    }

    $compared = @(Compare-MirrorBranch ([int]$mirror.id) $Repo)
    if ($compared.Count -eq 0) { $refusals.Add("the API lists no branch of the mirror, so what repository $Repo holds cannot be compared") }
    foreach ($item in $compared) {
        if ($item.Missing) { $refusals.Add($item.Missing) } else { Write-Output "  branch $($item.Text)" }
    }

    Write-Output "  the project's source becomes $(Format-RepositoryLabel $kept), before any older repository of the project"
    if ($stored.defaultBranch -cne $kept.defaultBranch) { Write-Output "  WARNING: the project keeps its default branch '$($stored.defaultBranch)', while that repository's is '$($kept.defaultBranch)'" }
    $lostTags = @(Compare-MirrorTag ([int]$mirror.id) $Repo)
    if ($lostTags.Count -gt 0 -and -not $AcceptMissingTags) {
        $refusals.Add("$($lostTags.Count) tag(s) of the mirror would be lost: $($lostTags -join ', '): push them to repository $Repo, or accept their loss with -AcceptMissingTags")
    }
    Write-DetachLoss $external $mirror $kept $projectId $lostTags

    $unfinished = Get-UnfinishedRun $projectId
    if ($unfinished.Runs.Count -gt 0) { $refusals.Add("unfinished run(s): $(Format-RunList $unfinished.Runs)") }
    elseif ($unfinished.Unknown) { $refusals.Add("whether a run of the project is in progress is unknown ($($unfinished.Unknown))") }
    else { Write-Output 'No run of the project is in progress or waiting.' }
    foreach ($reason in $refusals) { Write-Output "REFUSED: $reason" }
    Assert-Argument ($refusals.Count -eq 0) "$($refusals.Count) reason(s) above stop the detachment: $($refusals -join '; '). Nothing deleted."
    if ($WhatIf) {
        Write-Output "WhatIf: DELETE /api/external-repos/project/${projectId}?sourceRepositoryId=$Repo not sent."
        return
    }
    Assert-Argument ([bool]$ConfirmName) "nothing sent. There is no way back: once the losses above are accepted, run it again with -ConfirmName '$($stored.name)'."

    $warning = Invoke-MirrorDeletion $projectId
    if ($warning) { Write-Output "WARNING: $warning" }
    $left = @(Get-RepositoryList $projectId | ForEach-Object { $_ })
    $wrong = [System.Collections.Generic.List[string]]::new()
    if ($null -ne (Invoke-AetheusApi -Path "/api/external-repos/project/$projectId")) { $wrong.Add('the project still has an external repository') }
    if (@($left | Where-Object { [int]$_.id -eq [int]$mirror.id }).Count -gt 0) { $wrong.Add("repository $($mirror.id) is still there") }
    if (@($left | Where-Object { [int]$_.id -eq $Repo }).Count -ne 1) { $wrong.Add("repository $Repo is no longer listed") }
    Write-Output "Read back: project $projectId has $($left.Count) repository(ies): $(@($left | ForEach-Object { Format-RepositoryLabel $_ }) -join ', ')"
    $now = Get-RenameTarget $RenameTargets.project $Project
    if ([int]$now.internalRepositoryId -ne $Repo) { $wrong.Add("the project's source is repository $($now.internalRepositoryId), not $Repo") }
    foreach ($item in @(Compare-RenameRead $stored $now (@('repositoryUrl', 'internalRepositoryId') + $RenameVolatileFields + $RenameActivityFields))) {
        $wrong.Add("project field $($item.Field): $(Format-FieldText $item.Before) -> $(Format-FieldText $item.After)")
    }
    foreach ($item in $pipelines) {
        $read = Get-RenameTarget $RenameTargets.pipeline $item.id
        foreach ($difference in @(Compare-RenameRead $item $read ($RenameVolatileFields + $RenameActivityFields))) {
            $wrong.Add("pipeline $($item.id) field $($difference.Field): $(Format-FieldText $difference.Before) -> $(Format-FieldText $difference.After)")
        }
    }
    foreach ($text in $wrong) { Write-Output "  differs: $text" }
    if ($wrong.Count -gt 0) { throw [AetheusApiException]::new("the detachment was sent, but what is read back is not what was announced: $($wrong -join '; ').", 0, $false) }
    Write-Output "Detached: the $($pipelines.Count) pipeline(s) and the project's other fields are unchanged; address of the project: $($now.repositoryUrl ?? 'none, it reads its own repository')."
}
