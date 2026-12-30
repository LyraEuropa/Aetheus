# SPDX-License-Identifier: EUPL-1.2
# Pre-commit tasks "build" and "pipeline-yaml": both compile, so both are skipped when EVERY staged path
# is documentation (relaxation decided by the orchestrator, 2026-12-24):
#   - a Markdown file under docs/, except docs/cli.md: Aetheus.Cli.csproj packs it as its package readme;
#   - any file under .claude/;
#   - a Markdown file at the root.
# Anything else, an empty list or a list git cannot give runs the task. The compilation uses the
# workstation garbage collector: with the server one, the shared compiler held up to 10 GB.
# Limit: git does not tell the hook that a commit is an amend, and the staged list only holds what changes
# since HEAD. A documentation-only --amend of a commit made without this hook (clean merge, cherry-pick,
# rebase, --no-verify) therefore does not compile that commit: build it by hand.
param(
    [Parameter(Mandatory)]
    [ValidateSet('build', 'pipeline-yaml')]
    [string]$Task
)
# A dotnet that cannot start leaves $LASTEXITCODE at the 0 of git: without Stop the task would succeed.
$ErrorActionPreference = 'Stop'

function Test-DocumentationPath([string]$Path) {
    if ($Path -ieq 'docs/cli.md') { return $false }
    return $Path -cmatch '^docs/.+\.[mM][dD]$' -or $Path -cmatch '^\.claude/.' -or $Path -cmatch '^[^/]+\.[mM][dD]$'
}

# --no-renames lists a rename as its two sides; -z gives the names unquoted, spaces and accents included.
$encoding = [Console]::OutputEncoding
try {
    [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
    $listing = git diff --cached --name-only --no-renames --no-relative --ignore-submodules=none -z
    $listed = $LASTEXITCODE -eq 0
}
finally {
    [Console]::OutputEncoding = $encoding
}
$staged = @(($listing -join "`n").Split([char]0, [StringSplitOptions]::RemoveEmptyEntries))

if ($listed -and $staged.Count -gt 0 -and @($staged | Where-Object { -not (Test-DocumentationPath $_) }).Count -eq 0) {
    Write-Host "pre-commit ${Task}: skipped, every staged path is documentation ($($staged.Count) file(s))."
    exit 0
}

$project = 'deploy/tools/Aetheus.PipelineYamlCheck/Aetheus.PipelineYamlCheck.csproj'
if ($Task -eq 'pipeline-yaml' -and -not (Test-Path $project)) {
    Write-Host 'pipeline-yaml: this tree predates the checker (core.hooksPath shares this runner with older worktrees), nothing to run.'
    exit 0
}

$previous = $env:DOTNET_gcServer
try {
    $env:DOTNET_gcServer = '0'
    # Splatted: written inline, PowerShell would parse "-p:HUSKY=0" and "--" itself for a non-native command.
    $arguments = if ($Task -eq 'build') { 'build', '-c', 'Release', '--warnaserror', '-p:HUSKY=0', '-m:1', '-v', 'q' }
    else { 'run', '--project', $project, '-c', 'Release', '-v', 'q', '--', '.pipeline' }
    dotnet @arguments
}
finally {
    # A null value removes the variable, so one that was not set is not left empty.
    $env:DOTNET_gcServer = $previous
}
exit $LASTEXITCODE
