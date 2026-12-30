// SPDX-License-Identifier: EUPL-1.2
// tests/host-access-container.sh names the privileged containers of the shell harnesses (mail-stack, nightly-reboot):
// the same name at every run, so that the container-risk alert sees one container and not one per run. The helper is
// sourced for real; only `docker` is a stand-in, a folder of one file per container, so no container is touched.
import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { cpSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import test from "node:test";

const slashes = path => path.replace(/\\/g, "/");
const helper = slashes(resolve("tests/host-access-container.sh"));

// A git hook exports the repository it runs for (GIT_DIR, GIT_COMMON_DIR...), and git then ignores the folder it is given:
// the fixtures below would commit in that repository. No process of this file inherits those variables.
function withoutRepositoryVariables(environment) {
  const listed = spawnSync("git", ["rev-parse", "--local-env-vars"], { encoding: "utf8" });
  assert.equal(listed.status, 0, listed.stderr);
  const names = new Set(listed.stdout.split(/\s+/).filter(Boolean));
  return Object.fromEntries(Object.entries(environment).filter(([name]) => !names.has(name.toUpperCase())));
}
const cleanEnvironment = withoutRepositoryVariables(process.env);

function git(folder, args, environment = cleanEnvironment) {
  const result = spawnSync("git", ["-C", folder, "-c", "user.name=zz", "-c", "user.email=zz@example.invalid", "-c", "commit.gpgsign=false", "-c", "core.autocrlf=false", ...args],
    { encoding: "utf8", env: environment });
  assert.equal(result.status, 0, `git ${args.join(" ")}: ${result.stderr}`);
  return result.stdout.trim();
}

function createRepository(path, environment) {
  mkdirSync(path, { recursive: true });
  git(path, ["init", "-q"], environment);
  git(path, ["add", "-A"], environment);
  git(path, ["commit", "-q", "--allow-empty", "-m", "zz"], environment);
}

function addWorktree(repository, environment) {
  const worktree = join(repository, ".worktrees", "ab12");
  git(repository, ["worktree", "add", "-q", slashes(worktree)], environment);
  return worktree;
}

function inTemporaryFolder(body) {
  const base = mkdtempSync(join(tmpdir(), "zz-host-access-repo-"));
  try { body(base); } finally { rmSync(base, { recursive: true, force: true }); }
}

// One file per container, named after it: "<id> <status> <end of its last run>", what the helper asks docker for.
const stubDocker = `ends() { date -u -d "@$(($(date +%s) - $1))" +%Y-%m-%dT%H:%M:%S.123456789Z; }
container() { echo "$2 $3 \${4:-0001-01-01T00:00:00Z}" > "$STATE/$1"; }
docker() {
  echo "$*" >> "$STATE/calls"
  case "$1" in
    container) for last; do :; done; [ -f "$STATE/$last" ] || return 1; cat "$STATE/$last" ;;
    rm)
      for last; do :; done
      [ ! -f "$STATE/refuse-rm" ] || { echo "Error response from daemon: zz refused" >&2; return 1; }
      held="$(grep -l "^$last " "$STATE"/zz-*)" || { echo "Error response from daemon: No such container: $last" >&2; return 1; }
      rm "$held"; echo "$last" ;;
    run)
      if [ -f "$STATE/$4" ]; then
        echo "docker: Error response from daemon: Conflict. The container name \\"/$4\\" is already in use by container \\"zz\\"." >&2
        return 125
      fi
      if [ "$4" = zz-broken ]; then echo "docker: no such image" >&2; return 125; fi
      id="$(printf '%s' "$4 $(wc -l < "$STATE/calls")" | sha256sum | cut -c1-64)"
      echo "$id"
      if [ "$4" = zz-unstartable ]; then container "$4" "$id" created; echo "docker: failed to start" >&2; return 127; fi
      container "$4" "$id" running ;;
  esac
}`;

function run(script) {
  const state = mkdtempSync(join(tmpdir(), "zz-host-access-"));
  try {
    const result = spawnSync("sh", ["-c", `set -eu\nSTATE="${slashes(state)}"\n. "${helper}"\n${stubDocker}\n: > "$STATE/calls"\n${script}\necho CALLS\ncat "$STATE/calls"`],
      { encoding: "utf8", env: cleanEnvironment });
    const [out, calls = ""] = result.stdout.split("CALLS\n");
    return { status: result.status, out, calls, stderr: result.stderr };
  } finally { rmSync(state, { recursive: true, force: true }); }
}

const removals = result => result.calls.split("\n").filter(line => line.startsWith("rm "));

test("two successive runs take the same name", () => {
  const result = run(`run_host_access_container zz-kernel --privileged img
echo "FIRST=$HOST_ACCESS_CONTAINER"
docker rm -f "$HOST_ACCESS_CONTAINER_ID"
run_host_access_container zz-kernel --privileged img
echo "SECOND=$HOST_ACCESS_CONTAINER"`);
  assert.equal(result.status, 0, result.out + result.stderr);
  assert.match(result.out, /^FIRST=zz-kernel$/m);
  assert.match(result.out, /^SECOND=zz-kernel$/m);
});

test("a name held by a running container is left alone: the second run takes the next one", () => {
  const result = run(`container zz-kernel aaaa running
run_host_access_container zz-kernel img
echo "NAME=$HOST_ACCESS_CONTAINER"`);
  assert.equal(result.status, 0, result.out + result.stderr);
  assert.match(result.out, /^NAME=zz-kernel-2$/m);
  assert.doesNotMatch(result.calls, /^rm /m, "a running container is never removed");
});

test("a stopped leftover is removed by its id, without -f, and the name is reused", () => {
  const result = run(`container zz-kernel aaaa exited "$(ends 3600)"
run_host_access_container zz-kernel img
echo "NAME=$HOST_ACCESS_CONTAINER"`);
  assert.equal(result.status, 0, result.out + result.stderr);
  assert.match(result.out, /^NAME=zz-kernel$/m);
  assert.match(result.out, /Removed the stopped container 'zz-kernel'/);
  assert.deepEqual(removals(result), ["rm aaaa"]);
});

test("a container that has just stopped still belongs to its run: the next run takes the next name", () => {
  const result = run(`container zz-kernel aaaa exited "$(ends 5)"
run_host_access_container zz-kernel img
echo "NAME=$HOST_ACCESS_CONTAINER"`);
  assert.equal(result.status, 0, result.out + result.stderr);
  assert.match(result.out, /^NAME=zz-kernel-2$/m);
  assert.deepEqual(removals(result), []);
});

test("a leftover that docker does not remove is said, never announced as removed, and does not stop the run", () => {
  const result = run(`container zz-kernel aaaa exited "$(ends 3600)"
: > "$STATE/refuse-rm"
run_host_access_container zz-kernel img
echo "NAME=$HOST_ACCESS_CONTAINER"`);
  assert.equal(result.status, 0, result.out + result.stderr);
  assert.match(result.out, /^NAME=zz-kernel-2$/m);
  assert.doesNotMatch(result.out, /Removed/);
  assert.match(result.stderr, /'zz-kernel'.*was not removed.*zz refused/);
});

test("a run is given the id of its own container, whatever holds the name later", () => {
  const result = run(`run_host_access_container zz-kernel img
own="$HOST_ACCESS_CONTAINER_ID"
container zz-kernel bbbb running
docker rm -f "$own" || echo "GONE"
cat "$STATE/zz-kernel"`);
  assert.equal(result.status, 0, result.out + result.stderr);
  assert.match(removals(result)[0], /^rm -f [0-9a-f]{64}$/);
  assert.match(result.out, /^GONE$/m);
  assert.match(result.out, /^bbbb running/m);
});

test("a container created but not started is removed by its id, and the failure is reported", () => {
  const result = run(`if run_host_access_container zz-unstartable img; then echo "STATUS=0"; else echo "STATUS=1"; fi
[ -f "$STATE/zz-unstartable" ] || echo "CLEAN"`);
  assert.equal(result.status, 0, result.out + result.stderr);
  assert.match(result.out, /^STATUS=1$/m);
  assert.match(result.out, /^CLEAN$/m);
  assert.match(result.stderr, /failed to start/);
  assert.match(removals(result).join("\n"), /^rm [0-9a-f]{64}$/);
});

test("a docker failure that is not a name conflict fails at once, without trying other names", () => {
  const result = run(`if run_host_access_container zz-broken img; then echo "STATUS=0"; else echo "STATUS=1"; fi
echo "NAME=\${HOST_ACCESS_CONTAINER:-none}"`);
  assert.equal(result.status, 0, result.out + result.stderr);
  assert.match(result.out, /^STATUS=1$/m);
  assert.match(result.out, /^NAME=none$/m);
  assert.match(result.stderr, /no such image/);
  assert.equal(result.calls.split("\n").filter(line => line.startsWith("run ")).length, 1);
});

test("every worktree of a clone has the same id, another clone of the same folder name has its own", () => {
  inTemporaryFolder(base => {
    const repository = join(base, "one", "Product");
    const other = join(base, "two", "Product");
    for (const path of [repository, other]) createRepository(path);
    const worktree = addWorktree(repository);
    // The harnesses give the path of the shell (/c/... in Git Bash) and export MSYS_NO_PATHCONV, which keeps Git Bash
    // from translating it for git.exe.
    for (const setting of ["unset MSYS_NO_PATHCONV", "export MSYS_NO_PATHCONV=1"]) {
      const result = run(`${setting}
for folder in "${slashes(repository)}" "${slashes(worktree)}" "${slashes(other)}"; do
  repository_container_id "$(cd "$folder" && pwd)"
done`);
      assert.equal(result.status, 0, result.out + result.stderr);
      const [main, linked, clone] = result.out.trim().split("\n");
      assert.match(main, /^product-[0-9a-f]{8}$/, setting);
      assert.equal(linked, main, setting);
      assert.match(clone, /^product-[0-9a-f]{8}$/, setting);
      assert.notEqual(clone, main, setting);
    }
  });
});

test("a checkout git cannot read is an error, a folder without .git is its own repository", () => {
  inTemporaryFolder(base => {
    const broken = join(base, "Broken");
    const exported = join(base, "Exported");
    mkdirSync(broken);
    mkdirSync(exported);
    writeFileSync(join(broken, ".git"), "gitdir: /zz-nowhere/zz\n");
    const result = run(`if id="$(repository_container_id "${slashes(broken)}")"; then echo "STATUS=0"; else echo "STATUS=1"; fi
echo "ID=[$id]"
repository_container_id "${slashes(exported)}"`);
    assert.equal(result.status, 0, result.out + result.stderr);
    assert.match(result.out, /^STATUS=1$/m);
    assert.match(result.out, /^ID=\[\]$/m);
    assert.match(result.stderr, /not a git repository[\s\S]*FAIL: the repository of .*Broken could not be read/);
    assert.match(result.out, /^exported-[0-9a-f]{8}$/m);
  });
});

test("the real harnesses start the same container name from the main checkout and from a worktree", () => {
  inTemporaryFolder(base => {
    const repository = join(base, "Product");
    for (const path of ["tests/mail-stack", "tests/nightly-reboot", "tests/host-access-container.sh",
      "deploy/agent-installer/install-agent-linux.sh", "deploy/agent-host-config"])
      cpSync(resolve(path), join(repository, path), { recursive: true });
    // The released installer that nightly-reboot reads from the history: here, the only commit of the copy.
    const nightly = join(repository, "tests/nightly-reboot/run.sh");
    const source = readFileSync(nightly, "utf8");
    assert.match(source, /^baseline=[0-9a-f]+$/m);
    writeFileSync(nightly, source.replace(/^baseline=[0-9a-f]+$/m, "baseline=HEAD"));
    createRepository(repository);
    const worktree = addWorktree(repository);
    const stub = join(base, "stub");
    mkdirSync(stub);
    // Every container is refused: the harness stops there, once it has asked for its name.
    writeFileSync(join(stub, "docker"), `#!/bin/sh
case "$1" in
  build) echo "$*" >> "${slashes(base)}/builds" ;;
  run) echo "$4" >> "${slashes(base)}/names"; echo "docker: zz stand-in" >&2; exit 125 ;;
  *) exit 1 ;;
esac
`, { mode: 0o755 });
    for (const harness of ["mail-stack", "nightly-reboot"])
      for (const checkout of [repository, worktree]) {
        const result = spawnSync("sh", ["-c", `PATH="$(cd "${slashes(stub)}" && pwd):$PATH"; sh "${slashes(checkout)}/tests/${harness}/run.sh"`],
          { encoding: "utf8", env: cleanEnvironment });
        assert.match(result.stderr, /zz stand-in/, result.stdout + result.stderr);
      }
    const names = readFileSync(join(base, "names"), "utf8").trim().split("\n");
    assert.equal(names.length, 4);
    assert.match(names[0], /^aetheus-mailstack-product-[0-9a-f]{8}$/);
    assert.equal(names[1], names[0]);
    assert.match(names[2], /^aetheus-nightly-reboot-product-[0-9a-f]{8}$/);
    assert.equal(names[3], names[2]);
    // Without it each build gives another image id, even from the cache: another container for the container-risk alert.
    const builds = readFileSync(join(base, "builds"), "utf8").trim().split("\n");
    assert.equal(builds.length, 4);
    for (const build of builds) assert.match(build, / --provenance=false /);
  });
});

test("the fixtures never write in the repository a git hook designates", () => {
  inTemporaryFolder(base => {
    const hooking = join(base, "zz-hooking");
    createRepository(hooking);
    const state = () => [git(hooking, ["rev-list", "--all", "--count"]), git(hooking, ["worktree", "list", "--porcelain"]),
      git(hooking, ["branch", "--list"]), git(hooking, ["config", "--local", "--list"])].join("\n");
    const before = state();
    const environment = withoutRepositoryVariables({ ...process.env, GIT_DIR: join(hooking, ".git"), GIT_WORK_TREE: hooking });
    const repository = join(base, "Product");
    createRepository(repository, environment);
    addWorktree(repository, environment);
    assert.equal(state(), before);
    assert.equal(git(repository, ["rev-list", "--all", "--count"]), "1");
  });
});
