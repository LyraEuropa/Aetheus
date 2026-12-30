// SPDX-License-Identifier: EUPL-1.2
// The pre-commit build and pipeline-yaml tasks compiled the whole solution on every commit, a plan
// file included. scripts/pre-commit-build.ps1 now skips them when every staged path is documentation
// and compiles with the workstation garbage collector. The tasks are read from .husky/task-runner.json
// and run for real under PowerShell in a scratch git repository; dotnet is replaced by a PowerShell
// function that records how it was called.
const test = require('node:test');
const assert = require('node:assert/strict');
const { spawnSync } = require('node:child_process');
const { copyFileSync, existsSync, mkdirSync, mkdtempSync, rmSync, symlinkSync, writeFileSync } = require('node:fs');
const { tmpdir } = require('node:os');
const path = require('node:path');

const repository = path.resolve(__dirname, '../..');
const taskRunner = require(path.join(repository, '.husky/task-runner.json'));
const pwsh = spawnSync('pwsh', ['-NoProfile', '-Command', 'exit 0']);
// The public distribution leaves .pipeline out, and the pipeline-yaml task with it (boundary.json, dropTasks).
// Everywhere else the task is required: its tests fail when the runner loses it.
const carriesPipelines = existsSync(path.join(repository, '.pipeline'));
const skip = pwsh.error ? 'PowerShell 7 (pwsh) is not installed' : false;

// The suite may run under a Git hook, which exports the hooking repository to its children.
const cleanEnvironment = Object.fromEntries(
    Object.entries(process.env).filter(([name]) => !name.startsWith('GIT_') && name !== 'DOTNET_gcServer'));

const pipelineChecker = 'deploy/tools/Aetheus.PipelineYamlCheck/Aetheus.PipelineYamlCheck.csproj';

const quote = value => `'${value.replaceAll("'", "''")}'`;

function git(root, ...args) {
    const result = spawnSync('git', ['-c', 'core.hooksPath=no-hooks', '-c', 'user.name=t', '-c', 'user.email=t@t.invalid', ...args],
        { cwd: root, encoding: 'utf8', env: cleanEnvironment });
    assert.equal(result.status, 0, result.stderr);
}

function write(root, name, content) {
    mkdirSync(path.dirname(path.join(root, name)), { recursive: true });
    writeFileSync(path.join(root, name), content);
}

// A repository holding `committed`, on which `stage` then changes the index.
function inRepository({ committed = [], stage = () => { }, script = true }, body) {
    const root = mkdtempSync(path.join(tmpdir(), 'aetheus-commit-build-'));
    try {
        git(root, 'init', '--quiet');
        for (const name of committed) write(root, name, `content of ${name}\n`);
        git(root, 'add', '--all');
        git(root, 'commit', '--quiet', '--allow-empty', '-m', 'base');
        stage(root);
        if (script) {
            mkdirSync(path.join(root, 'scripts'), { recursive: true });
            copyFileSync(path.join(repository, 'scripts/pre-commit-build.ps1'), path.join(root, 'scripts/pre-commit-build.ps1'));
        }
        return body(root);
    } finally {
        rmSync(root, { recursive: true, force: true });
    }
}

const staging = (...names) => root => {
    for (const name of names) write(root, name, `staged ${name}\n`);
    git(root, 'add', '--', ...names);
};

function findTask(name) {
    const task = taskRunner.tasks.find(candidate => candidate.name === name);
    assert.ok(task, `.husky/task-runner.json has no task '${name}'`);
    assert.equal(task.command, 'pwsh');
    assert.equal(task.args.at(-2), '-Command');
    return task;
}

// Runs a task of the runner as Husky does, with a recording `dotnet` in front of the real one.
function runTask(root, name, { gcServer, exitCode = 0 } = {}) {
    const task = findTask(name);
    const command = [
        `function global:dotnet { Write-Host "DOTNET gcServer=[$env:DOTNET_gcServer] args=$args"; $global:LASTEXITCODE = ${exitCode} }`,
        gcServer === undefined ? '' : `$env:DOTNET_gcServer = ${quote(gcServer)}`,
        // The task's own text ends with `exit`: a child script block file keeps this session alive after it.
        `$task = [scriptblock]::Create(${quote(task.args.at(-1).replaceAll('exit $LASTEXITCODE', '$global:taskExit = $LASTEXITCODE'))})`,
        '. $task',
        'Write-Host "AFTER gcServer=[$env:DOTNET_gcServer] set=$(Test-Path Env:DOTNET_gcServer)"',
        'exit $global:taskExit'
    ].filter(Boolean).join('\n');
    return spawnSync('pwsh', ['-NoProfile', '-Command', command], { cwd: root, encoding: 'utf8', env: cleanEnvironment });
}

const skipped = /pre-commit (build|pipeline-yaml): skipped, every staged path is documentation/;

function assertSkipped(result) {
    assert.equal(result.status, 0, result.stdout + result.stderr);
    assert.match(result.stdout, skipped);
    assert.doesNotMatch(result.stdout, /DOTNET /);
}

function assertBuilt(result) {
    assert.equal(result.status, 0, result.stdout + result.stderr);
    assert.match(result.stdout, /DOTNET gcServer=\[0\] args=build -c Release --warnaserror -p:HUSKY=0 -m:1 -v q/);
    assert.doesNotMatch(result.stdout, skipped);
}

const run = (options, name = 'build') => inRepository(options, root => runTask(root, name));

test('documentation only skips the build', { skip }, () => {
    assertSkipped(run({ stage: staging('docs/plans/PLAN-001-recette.md', 'docs/adr/ADR 100 précisé.md', '.claude/decisions.md', '.claude/state.json', 'README.md') }));
});

if (carriesPipelines) {
    test('documentation only skips the pipeline definition check', { skip }, () => {
        assertSkipped(run({ stage: staging('docs/a.md') }, 'pipeline-yaml'));
    });
}

test('deleting documentation only skips the build', { skip }, () => {
    assertSkipped(run({ committed: ['docs/old.md'], stage: root => git(root, 'rm', '--quiet', 'docs/old.md') }));
});

for (const [label, name] of [
    ['a source file', 'src/A.cs'],
    ['a Markdown file under src', 'src/Aetheus.Telemetry/README.md'],
    ['a non-Markdown file under docs', 'docs/tools/build.py'],
    ['a pipeline definition', '.pipeline/aetheus-ci.yaml'],
    ['the Markdown file a package carries', 'docs/cli.md'],
    ['a root file that is not Markdown', 'Directory.Build.props']
]) {
    test(`${label} beside documentation builds`, { skip }, () => {
        assertBuilt(run({ stage: staging('docs/a.md', name) }));
    });
}

test('a rename from src to docs builds', { skip }, () => {
    assertBuilt(run({
        committed: ['src/Notes.md'],
        stage: root => {
            mkdirSync(path.join(root, 'docs'));
            git(root, 'mv', 'src/Notes.md', 'docs/Notes.md');
        }
    }));
});

test('deleting a source file builds', { skip }, () => {
    assertBuilt(run({ committed: ['src/A.cs'], stage: root => git(root, 'rm', '--quiet', 'src/A.cs') }));
});

test('a source file with spaces and accents in its name builds', { skip }, () => {
    assertBuilt(run({ stage: staging('src/Écran des clés.cs') }));
});

test('an empty staged list builds', { skip }, () => {
    assertBuilt(run({}));
});

test('an unreadable staged list builds', { skip }, () => {
    assertBuilt(run({
        stage: root => {
            staging('docs/a.md')(root);
            writeFileSync(path.join(root, '.git/index'), 'not an index');
        }
    }));
});

if (carriesPipelines) {
    test('a source change checks the pipeline definitions', { skip }, () => {
        const result = inRepository({ stage: staging('src/A.cs', pipelineChecker) },
            root => runTask(root, 'pipeline-yaml'));
        assert.equal(result.status, 0, result.stdout + result.stderr);
        assert.match(result.stdout, /DOTNET gcServer=\[0\] args=run --project deploy\/tools\/Aetheus\.PipelineYamlCheck\/Aetheus\.PipelineYamlCheck\.csproj -c Release -v q -- \.pipeline/);
    });
}

test('the garbage collector setting of the caller is restored', { skip }, () => {
    const [unset, set] = inRepository({ stage: staging('src/A.cs') },
        root => [runTask(root, 'build'), runTask(root, 'build', { gcServer: '1' })]);
    assert.match(unset.stdout, /AFTER gcServer=\[\] set=False/);
    assert.match(set.stdout, /DOTNET gcServer=\[0\]/);
    assert.match(set.stdout, /AFTER gcServer=\[1\] set=True/);
});

test('a failed build fails the task', { skip }, () => {
    const result = inRepository({ stage: staging('src/A.cs') }, root => runTask(root, 'build', { exitCode: 3 }));
    assert.equal(result.status, 3, result.stdout + result.stderr);
});

// core.hooksPath shares the runner of the main checkout with worktrees cut before the script existed.
test('a tree without the script still builds', { skip }, () => {
    const result = inRepository({ stage: staging('docs/a.md'), script: false }, root => runTask(root, 'build'));
    assert.equal(result.status, 0, result.stdout + result.stderr);
    assert.match(result.stdout, /DOTNET .*args=build -c Release --warnaserror/);
});

// The failures below end no native command, so $LASTEXITCODE keeps an earlier 0 (or nothing): a task that
// only returns it reports a success and the commit passes with nothing compiled. Each task runs exactly as
// Husky starts it, without the recording dotnet.
const pwshPath = skip ? '' : spawnSync('pwsh', ['-NoProfile', '-Command', '[Environment]::ProcessPath'], { encoding: 'utf8' }).stdout.trim();

// The caller's environment without any dotnet; `links` receives git where it shares a directory with dotnet.
function environmentWithoutDotnet(links) {
    const holds = name => directory => existsSync(path.join(directory, name)) || existsSync(path.join(directory, `${name}.exe`));
    const directories = (process.env.PATH ?? '').split(path.delimiter).filter(Boolean);
    const kept = directories.filter(directory => !holds('dotnet')(directory));
    if (!kept.some(holds('git'))) {
        symlinkSync(path.join(directories.find(holds('git')), 'git'), path.join(links, 'git'));
        kept.push(links);
    }
    const environment = Object.fromEntries(Object.entries(cleanEnvironment).filter(([name]) => name.toUpperCase() !== 'PATH'));
    return { ...environment, PATH: kept.join(path.delimiter) };
}

function runWithoutDotnet(root, args) {
    const links = mkdtempSync(path.join(tmpdir(), 'aetheus-commit-build-path-'));
    try {
        return spawnSync(pwshPath, args, { cwd: root, encoding: 'utf8', env: environmentWithoutDotnet(links) });
    } finally {
        rmSync(links, { recursive: true, force: true });
    }
}

function assertRefused(result, reason) {
    assert.equal(result.error, undefined);
    assert.notEqual(result.status, 0, `the commit passes: ${result.stdout}${result.stderr}`);
    assert.match(result.stdout + result.stderr, reason);
}

// PowerShell words its messages in the language of the machine: only the command name is stable.
const dotnetNotFound = /\bdotnet\b/;
const sourceChange = staging('src/A.cs', pipelineChecker);

for (const name of carriesPipelines ? ['build', 'pipeline-yaml'] : ['build']) {
    for (const [label, content, reason] of [
        ['does not parse', '<<<<<<< HEAD\nexit 0\n', /ParserError/],
        ['throws', "throw 'broken on purpose'\n", /broken on purpose/],
        ['meets an exception', "[int]::Parse('broken on purpose')\n", /broken on purpose/]
    ]) {
        test(`${name}: a script that ${label} refuses the commit`, { skip }, () => {
            assertRefused(inRepository({ stage: sourceChange, script: false }, root => {
                write(root, 'scripts/pre-commit-build.ps1', content);
                return runWithoutDotnet(root, findTask(name).args);
            }), reason);
        });
    }

    test(`${name}: a dotnet that cannot start refuses the commit`, { skip }, () => {
        assertRefused(inRepository({ stage: sourceChange }, root => runWithoutDotnet(root, findTask(name).args)), dotnetNotFound);
    });

    test(`${name}: a dotnet that cannot start refuses the commit in a tree without the script`, { skip }, () => {
        assertRefused(inRepository({ stage: sourceChange, script: false }, root => runWithoutDotnet(root, findTask(name).args)), dotnetNotFound);
    });

    test(`${name}: the script alone fails when dotnet cannot start`, { skip }, () => {
        assertRefused(inRepository({ stage: sourceChange },
            root => runWithoutDotnet(root, ['-NoProfile', '-File', 'scripts/pre-commit-build.ps1', '-Task', name])), dotnetNotFound);
    });
}
