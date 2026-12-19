# SPDX-License-Identifier: EUPL-1.2
# SPDX-FileCopyrightText: 2026 Aetheus contributors
<#
.SYNOPSIS
    The template-versions and pipeline-pin commands of scripts/aetheus-prod.ps1: which version of a pipeline template
    is published, and moving one STORED pipeline definition onto it.
.DESCRIPTION
    Dot-sourced by scripts/aetheus-prod.ps1, never run on its own: its functions read that script's parameters
    ($Name, $Template, $Version, $Contains, $Pipeline, $PlanOnly) and call its Resolve-PipelineId, Get-AllPage and
    Invoke-AetheusApi, so the PAT stays in that script's variable.
    Routes (src/Aetheus.Back/Components/Pipelines: PipelineTemplatesController, PipelinesController, PipelineFleetController):
      GET  api/pipelines/templates                          -> [ { id, name, version (latest), organizationId, isShared, updatedAt } ]
      GET  api/pipelines/templates/{id}/versions            -> paged [ { version, changelogEntry, createdAt, createdByUsername } ]
      GET  api/pipelines/templates/{id}/versions/{version}  -> { version, yamlContent, ... }
      GET  api/Pipelines/{id}                               -> the stored definition (yamlDefinition) and its settings
      GET  api/Pipelines/{id}/fleet-item                    -> the template the pipeline resolves (id, pinned and latest version)
      GET  api/Pipelines/{id}/repository-definition        -> { exists }: a definition file in the repository (Git is then authoritative)
      GET  api/Pipelines/{id}/source                        -> the repository a save would write to (204 when none)
      POST api/pipelines/{id}/fleet-update/preview          -> orphan overrides of the move (a preview, nothing is written)
      PUT  api/Pipelines/{id}                               -> the save, validated server side like the editor's save
    pipeline-pin only rewrites the definition STORED in Aetheus (external-source projects, no .pipeline folder): it
    refuses a pipeline imported read-only from an external repository, one whose definition file lives in a repository,
    and one whose save would commit a new file to a repository of the project (a mirror is never written to).
#>

# The extends line of a definition that pins -Template: group 1 the key and its opening quote, group 2 the old version,
# group 3 the closing quote and what follows on the line (a comment).
function Get-ExtendsPinPattern([string]$TemplateName) {
    return '(?m)^([ \t]*extends[ \t]*:[ \t]*["'']?' + [regex]::Escape($TemplateName) + '@)(\d+)(["'']?[ \t]*(?:#[^\r\n]*)?)\r?$'
}

function Get-PublishedTemplate([string]$TemplateName) {
    $all = @(Invoke-AetheusApi -Path '/api/pipelines/templates' | ForEach-Object { $_ })
    return , @($all | Where-Object { [string]::Equals($_.name, $TemplateName, [StringComparison]::OrdinalIgnoreCase) })
}

# The lines of a template version that contain -Contains (ordinal, case sensitive), as "line N: text".
function Find-TemplateLine([string]$Yaml, [string]$Needle) {
    $lines = ($Yaml -replace "`r`n", "`n") -split "`n"
    $found = [System.Collections.Generic.List[string]]::new()
    for ($index = 0; $index -lt $lines.Count; $index++) {
        if ($lines[$index].Contains($Needle, [StringComparison]::Ordinal)) { $found.Add(('line {0}: {1}' -f ($index + 1), $lines[$index].Trim())) }
    }
    return , $found.ToArray()
}

# Read only: every template of that name the caller may read (the organization's own and the shared delivery one), its
# latest version, and its versions with their changelog. -Version N and -Contains <text> print which lines of that
# version (the latest without -Version) hold the text.
function Show-TemplateVersion {
    Assert-Argument (-not [string]::IsNullOrWhiteSpace($Name)) 'template-versions needs -Name <template name>.'
    $templates = Get-PublishedTemplate $Name
    Assert-Argument ($templates.Count -gt 0) "No readable pipeline template is named '$Name'."
    foreach ($template in $templates) {
        $scope = if ($template.isShared) { 'shared delivery template' } else { "organization $($template.organizationId)" }
        Write-Output "Template $($template.id) '$($template.name)' ($scope): latest version $($template.version), updated $(Format-Time $template.updatedAt)"
        $versions = Get-AllPage "/api/pipelines/templates/$($template.id)/versions"
        $versions = @($versions | Sort-Object -Property version -Descending)
        # The ten newest: what a pin decision needs.
        foreach ($item in @($versions | Select-Object -First 10)) {
            Write-Output ('  v{0,-4} {1}  {2}  {3}' -f $item.version, (Format-Time $item.createdAt), $item.createdByUsername, ($item.changelogEntry -replace '\s+', ' '))
        }
        if ($versions.Count -gt 10) { Write-Output ("  ... {0} older version(s)" -f ($versions.Count - 10)) }
        if ($Contains) {
            $wanted = if ($Version -gt 0) { $Version } else { [int]$template.version }
            $body = Invoke-AetheusApi -Path "/api/pipelines/templates/$($template.id)/versions/$wanted"
            $hits = Find-TemplateLine ([string]$body.yamlContent) $Contains
            Write-Output "  v$wanted contains '$Contains': $($hits.Count) line(s)"
            foreach ($hit in $hits) { Write-Output "    $hit" }
        }
    }
}

# The lines of -Before and -After that differ, one "- " and one "+ " line each (the pin changes one line only).
function Write-LineDiff([string]$Before, [string]$After) {
    $old = ($Before -replace "`r`n", "`n") -split "`n"
    $new = ($After -replace "`r`n", "`n") -split "`n"
    Assert-Argument ($old.Count -eq $new.Count) 'internal error: the rewrite changed the number of lines.'
    for ($index = 0; $index -lt $old.Count; $index++) {
        if ($old[$index] -ceq $new[$index]) { continue }
        Write-Output ('  line {0}' -f ($index + 1))
        Write-Output "  - $($old[$index])"
        Write-Output "  + $($new[$index])"
    }
}

# Why a save of this pipeline would not stay a stored-only change; $null when it would.
function Get-PinRefusal($Stored, [int]$PipelineId) {
    if ($Stored.externalImportPath) {
        return "pipeline $PipelineId is imported read-only from $($Stored.externalImportPath) of an external repository: its definition is never edited here."
    }
    $repositoryDefinition = Invoke-AetheusApi -Path "/api/Pipelines/$PipelineId/repository-definition$(if ($Stored.sourceBranch) { '?sourceBranch=' + [uri]::EscapeDataString([string]$Stored.sourceBranch) })"
    if ($null -ne $repositoryDefinition -and $repositoryDefinition.exists) {
        return "pipeline $PipelineId is repo-backed: its definition file is in a repository (Git is authoritative). Change that file and push it."
    }
    if ($null -eq $Stored.projectId) { return $null }
    $source = Invoke-AetheusApi -Path "/api/Pipelines/$PipelineId/source"
    if ($null -eq $source) { return $null }
    $repositories = Get-RepositoryList ([int]$Stored.projectId)
    $repository = @($repositories | Where-Object { [int]$_.id -eq [int]$source.repositoryId })
    if ($repository.Count -eq 1 -and $repository[0].isExternalMirror) { return $null }
    return "pipeline $PipelineId is not stored only: saving it would commit its definition to repository $($source.repositoryId) of the project."
}

# The pin of one stored pipeline moved from the version it extends to -Version, only that '@N' of that template.
# -PlanOnly (or any refusal) writes nothing.
function Invoke-PipelinePin {
    Assert-Argument (-not [string]::IsNullOrWhiteSpace($Pipeline)) 'pipeline-pin needs -Pipeline <id|name>.'
    Assert-Argument (-not [string]::IsNullOrWhiteSpace($Template)) 'pipeline-pin needs -Template <template name>.'
    Assert-Argument ($Version -gt 0) 'pipeline-pin needs -Version <N> (the version to pin).'
    $pipelineId = Resolve-PipelineId $Pipeline
    $stored = Invoke-AetheusApi -Path "/api/Pipelines/$pipelineId"
    $yaml = [string]$stored.yamlDefinition
    $pattern = Get-ExtendsPinPattern $Template
    $pins = [regex]::Matches($yaml, $pattern)
    if ($pins.Count -ne 1) {
        throw [System.ArgumentException]::new("pipeline $pipelineId '$($stored.name)' has $($pins.Count) 'extends: $Template@N' line(s), expected exactly 1: nothing changed.")
    }
    $oldVersion = [int]$pins[0].Groups[2].Value
    $refusal = Get-PinRefusal $stored $pipelineId
    if ($refusal) { throw [AetheusApiException]::new("pipeline-pin refused: $refusal", 0, $false) }

    $fleet = Invoke-AetheusApi -Path "/api/Pipelines/$pipelineId/fleet-item"
    if ($null -eq $fleet.templateId -or -not [string]::Equals([string]$fleet.templateName, $Template, [StringComparison]::OrdinalIgnoreCase)) {
        throw [System.ArgumentException]::new("pipeline $pipelineId extends '$($fleet.templateName)', which resolves to no readable template named '$Template': nothing changed.")
    }
    Assert-Argument ($Version -le [int]$fleet.latestVersion) "template '$Template' has no version $Version (latest published: $($fleet.latestVersion))."
    Assert-Argument ($null -ne (Invoke-AetheusApi -Path "/api/pipelines/templates/$($fleet.templateId)/versions/$Version")) "template '$Template' has no version $Version."

    Write-Output "Pipeline $pipelineId '$($stored.name)' (project '$($stored.projectName)', stored definition): extends $Template@$oldVersion, latest published $($fleet.latestVersion), template $($fleet.templateId)."
    if ($oldVersion -eq $Version) {
        Write-Output "Already pinned on ${Template}@${Version}: nothing to change."
        return
    }
    $newYaml = [regex]::Replace($yaml, $pattern, { param($match) $match.Groups[1].Value + $Version + $match.Groups[3].Value }, 'None')
    Write-Output "Change of the stored definition ($Template@$oldVersion -> @$Version):"
    Write-LineDiff $yaml $newYaml

    $preview = Invoke-AetheusApi -Method POST -Path "/api/pipelines/$pipelineId/fleet-update/preview" -Body ([ordered]@{ targetVersion = $Version })
    $orphans = @($preview.orphanOverrides)
    if ($orphans.Count -gt 0) {
        throw [AetheusApiException]::new("pipeline-pin refused: version $Version orphans $($orphans.Count) override(s) of this definition: $($orphans -join ', ').", 0, $false)
    }
    Write-Output "Preview: no override of the definition is orphaned by $Template@$Version."
    if ($PlanOnly) {
        Write-Output 'PlanOnly: nothing written.'
        return
    }
    # The definition may have been saved by someone else since it was read: the write is of what was read and shown.
    $again = Invoke-AetheusApi -Path "/api/Pipelines/$pipelineId"
    if ((ConvertTo-ComparableYaml ([string]$again.yamlDefinition)) -ne (ConvertTo-ComparableYaml $yaml)) {
        throw [AetheusApiException]::new("pipeline $pipelineId changed since it was read: nothing written, rerun the command.", 0, $false)
    }
    $body = [ordered]@{
        name = $stored.name; description = [string]$stored.description; yamlDefinition = $newYaml
        projectId = $stored.projectId; sourceRepositoryId = $stored.sourceRepositoryId; sourceBranch = $stored.sourceBranch
        environmentId = $stored.environmentId; projectServerId = $stored.projectServerId; aiRunnerProfileId = $stored.aiRunnerProfileId
    }
    $saved = Invoke-AetheusApi -Method PUT -Path "/api/Pipelines/$pipelineId" -Body $body
    $reread = [string](Invoke-AetheusApi -Path "/api/Pipelines/$pipelineId").yamlDefinition
    if ((ConvertTo-ComparableYaml $reread) -ne (ConvertTo-ComparableYaml $newYaml)) {
        throw [AetheusApiException]::new("pipeline $pipelineId was saved (HTTP ok, id $($saved.id)) but the stored definition read back is not the one written.", 0, $false)
    }
    Write-Output "Saved: pipeline $pipelineId now extends $Template@$Version (read back from the stored definition)."
}
