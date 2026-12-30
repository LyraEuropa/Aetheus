# SPDX-License-Identifier: EUPL-1.2
# SPDX-FileCopyrightText: 2026 Aetheus contributors
<#
.SYNOPSIS
    The apps, app-rename, project-rename, pipeline-rename, library-rename and vault-rename commands of scripts/aetheus-prod.ps1: a new name
    for one existing object, everything else kept.
.DESCRIPTION
    Dot-sourced by scripts/aetheus-prod.ps1, never run on its own: its functions read that script's parameters
    ($Project, $Pipeline, $Library, $Vault, $Name, $Rename, $WhatIf) and call its Invoke-AetheusApi, Assert-Argument and
    Get-AllPage, and Get-PinRefusal and Write-LineDiff of aetheus-prod-templates.ps1.
    Routes (the PUT replaces the whole object, so every field it writes is sent back as it was read):
      GET/PUT api/Projects/{id}             UpdateProjectRequest: name, description, repositoryUrl, defaultBranch, status,
                                            tags, artifactRetentionDays, artifactLatestRetentionDays, releaseNumberingPattern
      GET/PUT api/Pipelines/{id}            UpdatePipelineRequest: name, description, yamlDefinition, projectId,
                                            sourceRepositoryId, sourceBranch, environmentId, projectServerId, aiRunnerProfileId
      GET/PUT api/variable-libraries/{id}   name, description, projectId, environmentId, projectServerId, rowVersion
      GET/PUT api/vaults/{id}               same fields; the secrets have their own routes, never called here
      GET/PUT api/AppMonitoring/apps/{id}   a supervised application: name, environmentId, serverId, probeUrl, the probe
                                            settings and enabled; its ingest key and history hang on the id
    The other settings of these objects (schedules and triggers live in the YAML; data retention, migration gate, entries,
    secrets, runs, grades and findings hang on the id) are not in those requests, so the PUT does not touch them.
    Each command: refuses an unknown id, a name already taken and a GET that lacks a field the PUT would overwrite; sends one
    PUT; reads the object again and lists every field that differs besides the name. A difference in a field the PUT writes
    is a failure (exit 1). -WhatIf prints the change and sends nothing.
    What finds these objects BY NAME is listed in docs/runbooks/renommer-projet-pipeline.md.
#>

# Fields that move on their own: the save's own time stamp and version, and what the runs of the moment write.
$RenameVolatileFields = @('updatedAt', 'rowVersion', 'projectName')
$RenameActivityFields = @('pipelines', 'recentRuns', 'lastRunStatus', 'lastRunAt', 'lastGitUpdateAt', 'currentStatus', 'lastStatusChangeAt',
    'lastCheckedAt', 'lastResponseTimeMs', 'uptime24h', 'uptime7d', 'uptime90d', 'lastIngestAt', 'ingestDroppedCount', 'hostingServer')

$RenameTargets = @{
    project  = @{
        Label = 'project'; Path = '/api/Projects'
        Fields = @('name', 'description', 'repositoryUrl', 'defaultBranch', 'status', 'tags', 'artifactRetentionDays',
            'artifactLatestRetentionDays', 'releaseNumberingPattern')
    }
    pipeline = @{
        Label = 'pipeline'; Path = '/api/Pipelines'
        Fields = @('name', 'description', 'yamlDefinition', 'projectId', 'sourceRepositoryId', 'sourceBranch', 'environmentId',
            'projectServerId', 'aiRunnerProfileId')
    }
    library  = @{
        Label = 'library'; Path = '/api/variable-libraries'
        Fields = @('name', 'description', 'projectId', 'environmentId', 'projectServerId', 'rowVersion')
    }
    vault    = @{
        Label = 'vault'; Path = '/api/vaults'
        Fields = @('name', 'description', 'projectId', 'environmentId', 'projectServerId', 'rowVersion')
    }
    app      = @{
        Label = 'supervised application'; Path = '/api/AppMonitoring/apps'
        Fields = @('name', 'environmentId', 'serverId', 'probeUrl', 'probeIntervalSeconds', 'probeTimeoutSeconds', 'expectedStatusCode',
            'failureThreshold', 'recoveryThreshold', 'enabled')
    }
}

function ConvertTo-FieldText($Value) {
    return ConvertTo-Json -InputObject $Value -Depth 30 -Compress
}

function Format-FieldText([string]$Text) {
    if ($Text.Length -gt 160) { return $Text.Substring(0, 160) + "... ($($Text.Length) characters)" }
    return $Text
}

function Get-RenameTarget($Target, [string]$Id) {
    try {
        $found = Invoke-AetheusApi -Path "$($Target.Path)/$Id"
    }
    catch [AetheusApiException] {
        if ($_.Exception.StatusCode -ne 404) { throw }
        $found = $null
    }
    Assert-Argument ($null -ne $found) "No $($Target.Label) has the id ${Id}: nothing changed."
    return $found
}

# The body of the PUT: every field it writes, as the GET returned it. A field the GET does not return would be erased by
# the PUT, so its absence is a refusal, never a guess (a null value is returned as null, and is a value).
function New-RenameBody($Target, $Stored) {
    $present = @($Stored.PSObject.Properties.Name)
    $missing = @($Target.Fields | Where-Object { $_ -cnotin $present })
    if ($missing.Count -gt 0) {
        throw [AetheusApiException]::new("GET $($Target.Path)/$($Stored.id) does not return $($missing -join ', '), which the PUT would overwrite: nothing changed.", 0, $false)
    }
    $body = [ordered]@{}
    foreach ($field in $Target.Fields) { $body[$field] = $Stored.$field }
    return $body
}

# Every top-level field of the two reads that differs, as { Field, Before, After }; the expected ones are left out.
function Compare-RenameRead($Before, $After, [string[]]$Expected) {
    $fields = @(@($Before.PSObject.Properties.Name) + @($After.PSObject.Properties.Name) | Select-Object -Unique)
    $differences = foreach ($field in $fields) {
        if ($field -cin $Expected) { continue }
        $old = if ($field -cin $Before.PSObject.Properties.Name) { ConvertTo-FieldText $Before.$field } else { '(absent)' }
        $new = if ($field -cin $After.PSObject.Properties.Name) { ConvertTo-FieldText $After.$field } else { '(absent)' }
        if ($old -cne $new) { [pscustomobject]@{ Field = $field; Before = $old; After = $new } }
    }
    return $differences
}

function Assert-NewName([string]$NewName, [int]$MaxLength) {
    Assert-Argument (-not [string]::IsNullOrWhiteSpace($NewName)) "$Command needs -Name <new name>."
    Assert-Argument ($NewName -ceq $NewName.Trim() -and $NewName.Length -le $MaxLength) "-Name has no leading or trailing blank and at most $MaxLength characters."
}

function Assert-NameFree($Target, $Others, [int]$Id, [string]$Scope) {
    $taken = @($Others | Where-Object { [int]$_.id -ne $Id -and [string]::Equals([string]$_.name, $Name, [StringComparison]::OrdinalIgnoreCase) })
    Assert-Argument ($taken.Count -eq 0) "A $($Target.Label) named '$Name' already exists$Scope (id $(($taken | ForEach-Object { $_.id }) -join ', ')): nothing changed."
}

# The one PUT, then the proof: the object read again, its old and new name and every other field that differs.
function Save-Rename($Target, $Stored, $Body, [string[]]$Changed) {
    $id = $Stored.id
    if ($WhatIf) {
        Write-Output "WhatIf: PUT $($Target.Path)/$id not sent; fields it would change: $($Changed -join ', '); fields sent back unchanged: $(@($Target.Fields | Where-Object { $_ -cnotin $Changed }) -join ', ')."
        return
    }
    # Someone may have saved the object since it was read: the PUT would put their change back.
    $again = Get-RenameTarget $Target $id
    $moved = @(Compare-RenameRead $Stored $again $RenameActivityFields)
    if ($moved.Count -gt 0) {
        throw [AetheusApiException]::new("$($Target.Label) $id changed since it was read ($(($moved | ForEach-Object { $_.Field }) -join ', ')): nothing sent, rerun the command.", 0, $false)
    }
    [void](Invoke-AetheusApi -Method PUT -Path "$($Target.Path)/$id" -Body $Body)
    $after = Get-RenameTarget $Target $id
    Write-Output "Read back: $($Target.Label) $id, old name '$($Stored.name)', new name '$($after.name)'."
    $differences = @(Compare-RenameRead $Stored $after (@($Changed) + $RenameVolatileFields))
    $lost = @($differences | Where-Object { $_.Field -cnotin $RenameActivityFields })
    foreach ($item in $differences) {
        $note = if ($item.Field -cin $RenameActivityFields) { ' (activity, not a setting)' } else { '' }
        Write-Output "  differs: $($item.Field)${note}: $(Format-FieldText $item.Before) -> $(Format-FieldText $item.After)"
    }
    if ($differences.Count -eq 0) { Write-Output '  no other field differs.' }
    foreach ($field in $Changed) {
        $wanted = ConvertTo-FieldText $Body[$field]
        $got = ConvertTo-FieldText $after.$field
        if ($field -ceq 'yamlDefinition') {
            $wanted = ConvertTo-ComparableYaml ([string]$Body[$field])
            $got = ConvertTo-ComparableYaml ([string]$after.$field)
        }
        if ($wanted -cne $got) {
            throw [AetheusApiException]::new("$($Target.Label) $id was sent but its $field read back is not the one written.", 0, $false)
        }
    }
    if ($lost.Count -gt 0) {
        throw [AetheusApiException]::new("$($Target.Label) $id was saved, but $(($lost | ForEach-Object { $_.Field }) -join ', ') changed with it (values above): put it back.", 0, $false)
    }
}

# ProjectSlugs.Of (src/Aetheus.Shared/Components/Projects/ProjectSlugs.cs): the prefix of the libraries and vaults that a
# template names '${{ project.slug }}.<suffix>'.
function Get-ProjectSlug([string]$ProjectName, [int]$ProjectId) {
    $slug = ($ProjectName.ToLowerInvariant() -creplace '[^a-z0-9]+', '-').Trim('-')
    if ($slug.Length -gt 90) { $slug = $slug.Substring(0, 90).Trim('-') }
    if ($slug.Length -eq 0) { return "project-$ProjectId" }
    return $slug
}

# The libraries and vaults of the project that carry its slug: a run of a template looks them up by the slug of the
# project's name of the moment, so they are renamed right after the project. The analytics vault is the exception: its
# name is stored on the monitored application (AppWebAnalyticsConfigurationService), renaming it would lose the key.
function Write-SlugResource([int]$ProjectId, [string]$OldSlug, [string]$NewSlug) {
    if ($OldSlug -ceq $NewSlug) {
        Write-Output "Slug unchanged ($OldSlug): the libraries and vaults keep their names."
        return
    }
    Write-Output "Slug: $OldSlug -> $NewSlug. A template reads its libraries and vaults by '<slug>.<suffix>'; those of this project:"
    $found = 0
    foreach ($kind in @(@('library', '/api/variable-libraries'), @('vault', '/api/vaults'))) {
        $owned = @(Get-AllPage "$($kind[1])?projectId=$ProjectId" | ForEach-Object { $_ } | Where-Object {
                $null -ne $_.projectId -and [int]$_.projectId -eq $ProjectId })
        foreach ($item in ($owned | Sort-Object -Property name)) {
            if (-not ([string]$item.name).StartsWith("$OldSlug.", [StringComparison]::OrdinalIgnoreCase)) {
                Write-Output "  keep    $($kind[0]) $($item.id) '$($item.name)' (not named after the slug)"
                continue
            }
            $found++
            $suffix = ([string]$item.name).Substring($OldSlug.Length)
            if ($kind[0] -ceq 'vault' -and $suffix -ieq '.analytics') {
                Write-Output "  keep    vault $($item.id) '$($item.name)' (its name is stored on the monitored application)"
                continue
            }
            $parameter = if ($kind[0] -ceq 'vault') { '-Vault' } else { '-Library' }
            Write-Output "  rename  $($kind[0]) $($item.id) '$($item.name)': $($kind[0])-rename $parameter $($item.id) -Name $NewSlug$suffix"
        }
    }
    if ($found -eq 0) { Write-Output '  none is named after the slug.' }
}

function Invoke-ProjectRename {
    Assert-Argument ($Project -match '^\d+$') 'project-rename needs -Project <id> (see projects).'
    Assert-NewName $Name 100
    $target = $RenameTargets.project
    $stored = Get-RenameTarget $target $Project
    if ([string]$stored.name -ceq $Name) {
        Write-Output "Project $($stored.id) is already named '$Name': nothing to change."
        return
    }
    Assert-NameFree $target (Get-ProjectList) ([int]$stored.id) ''
    $body = New-RenameBody $target $stored
    $body.name = $Name
    Write-Output "Project $($stored.id): name '$($stored.name)' -> '$Name'"
    Write-SlugResource ([int]$stored.id) (Get-ProjectSlug $stored.name $stored.id) (Get-ProjectSlug $Name $stored.id)
    Save-Rename $target $stored $body @('name')
}

# -Rename old=new pairs, applied to the definition as whole names (oe-ci never matches inside oe-ci-windows).
function ConvertTo-RenamedYaml([string]$Yaml, $Pairs) {
    $text = $Yaml
    foreach ($old in @($Pairs.Keys | Sort-Object -Property Length -Descending)) {
        $new = [string]$Pairs[$old]
        $text = [regex]::Replace($text, '(?<![A-Za-z0-9_-])' + [regex]::Escape($old) + '(?![A-Za-z0-9_-])', { param($match) $new })
    }
    return $text
}

function Get-YamlName([string]$Yaml) {
    $match = [regex]::Match($Yaml, '(?m)^name:[ \t]*["'']?([^"''\r\n#]+?)["'']?[ \t]*(#.*)?\r?$')
    if ($match.Success) { return $match.Groups[1].Value.Trim() }
    return $null
}

# The lines a person checks: those that still hold the first word of the old name (oe of oe-ci), and those that say where
# the sources come from and what starts the pipeline.
function Write-DefinitionReview([string]$Yaml, [string]$OldName) {
    $word = [regex]::Escape(($OldName -split '-')[0])
    $lines = ($Yaml -replace "`r`n", "`n") -split "`n"
    for ($index = 0; $index -lt $lines.Count; $index++) {
        if ($lines[$index] -match "(?i)(?<![A-Za-z0-9])$word(?![A-Za-z0-9])|OmniEurope|^\s*(extends|trigger|source|source_branch|repository|branch|after|on_success|schedule|project)\s*:") {
            Write-Output ('  {0,4}: {1}' -f ($index + 1), $lines[$index])
        }
    }
}

function Invoke-PipelineRename {
    Assert-Argument ($Pipeline -match '^\d+$') 'pipeline-rename needs -Pipeline <id> (see pipelines).'
    Assert-NewName $Name 100
    $target = $RenameTargets.pipeline
    $stored = Get-RenameTarget $target $Pipeline
    if ($stored.externalImportPath) {
        throw [AetheusApiException]::new("pipeline-rename refused: pipeline $Pipeline is imported read-only from $($stored.externalImportPath) of an external repository.", 0, $false)
    }
    $pairs = ConvertTo-ParameterTable $Rename
    $newYaml = ConvertTo-RenamedYaml ([string]$stored.yamlDefinition) $pairs
    $changed = @()
    if ([string]$stored.name -cne $Name) { $changed += 'name' }
    if ($newYaml -cne [string]$stored.yamlDefinition) { $changed += 'yamlDefinition' }
    if ($changed.Count -eq 0) {
        Write-Output "Pipeline $($stored.id) is already named '$Name' and its definition holds none of the old names: nothing to change."
        return
    }
    # A name is unique within its owner (PipelineConfigurations); the project is the owner of every pipeline renamed here.
    Assert-Argument ($null -ne $stored.projectId) "pipeline $Pipeline belongs to no project: pipeline-rename handles the pipelines of a project."
    Assert-NameFree $target (Get-ProjectOwnedPipelineList $stored.projectId) ([int]$stored.id) " in project $($stored.projectId)"
    $body = New-RenameBody $target $stored
    $body.name = $Name
    $body.yamlDefinition = $newYaml

    Write-Output "Pipeline $($stored.id) (project '$($stored.projectName)'): name '$($stored.name)' -> '$Name'"
    Write-Output "Source: repository $(if ($null -ne $stored.sourceRepositoryId) { $stored.sourceRepositoryId } else { '(the project''s)' }), branch $(if ($stored.sourceBranch) { $stored.sourceBranch } else { '(default)' }); owner $($stored.ownerUsername)"
    if ('yamlDefinition' -cin $changed) {
        Write-Output 'Change of the definition:'
        Write-LineDiff ([string]$stored.yamlDefinition) $newYaml
    }
    Write-Output 'Lines of the resulting definition to check:'
    Write-DefinitionReview $newYaml $stored.name

    $yamlName = Get-YamlName $newYaml
    $repositoryRefusal = Get-PinRefusal $stored ([int]$stored.id)
    if ($repositoryRefusal) {
        # The save commits .pipeline/<new name>.yaml and removes the old file. A file whose name: is not the pipeline's is
        # no longer found for it, and the next push would create the old pipeline again.
        Assert-Argument ($null -eq $yamlName -or $yamlName -ceq $Name) "the definition of pipeline $Pipeline lives in a repository and its 'name:' would stay '$yamlName': add -Rename $yamlName=$Name (nothing changed)."
        Write-Output 'Repository: the definition lives in a repository of the project; the save commits the renamed file there (pull it afterwards).'
    }
    elseif ($null -ne $yamlName -and $yamlName -cne $Name) {
        Write-Output "note: the definition still says 'name: $yamlName' (add -Rename $yamlName=$Name)."
    }
    Save-Rename $target $stored $body $changed
}

function Invoke-ResourceRename([string]$Kind, [string]$Id) {
    Assert-Argument ($Id -match '^\d+$') "$Command needs -$($Kind.Substring(0, 1).ToUpperInvariant() + $Kind.Substring(1)) <id>."
    Assert-NewName $Name 100
    $target = $RenameTargets[$Kind]
    $stored = Get-RenameTarget $target $Id
    if ([string]$stored.name -ceq $Name) {
        Write-Output "$Kind $Id is already named '$Name': nothing to change."
        return
    }
    Assert-Argument (-not ($Kind -ceq 'vault' -and [string]$stored.name -like '*.analytics')) "vault $Id '$($stored.name)' holds the analytics key of a monitored application, which stores this name: it is not renamed."
    Assert-NameFree $target (Get-AllPage $target.Path) ([int]$stored.id) ''
    $body = New-RenameBody $target $stored
    $body.name = $Name
    Write-Output "$Kind $($stored.id) (project '$($stored.projectName)'): name '$($stored.name)' -> '$Name'"
    Save-Rename $target $stored $body @('name')
}

# The supervised applications, one line each: of every readable project, or of -Project. Read only.
function Show-SupervisedApplicationList {
    $projects = if ($Project) { @(Resolve-Project $Project) } else { @(Get-ProjectList | ForEach-Object { $_ } | Sort-Object -Property name) }
    $count = 0
    foreach ($owner in $projects) {
        foreach ($item in (Invoke-AetheusApi -Path "/api/AppMonitoring/projects/$($owner.id)/apps")) {
            $count++
            Write-Output ('app {0,4}  project {1,3} {2,-20} name ''{3}''{4}' -f $item.id, $owner.id, $owner.name, $item.name,
                $(if ($item.enabled) { '' } else { ' (disabled)' }))
        }
    }
    Write-Output "$count supervised application(s)"
}

function Invoke-ApplicationRename {
    Assert-Argument ($App -gt 0) 'app-rename needs -App <id> (see apps).'
    Assert-NewName $Name 150
    $target = $RenameTargets.app
    $stored = Get-RenameTarget $target $App
    if ([string]$stored.name -ceq $Name) {
        Write-Output "Supervised application $($stored.id) is already named '$Name': nothing to change."
        return
    }
    $body = New-RenameBody $target $stored
    $body.name = $Name
    Write-Output "Supervised application $($stored.id) (project '$($stored.projectName)'): name '$($stored.name)' -> '$Name'"
    Write-Output 'Its next deployment sends the new name as OTEL_SERVICE_NAME.'
    Save-Rename $target $stored $body @('name')
}
