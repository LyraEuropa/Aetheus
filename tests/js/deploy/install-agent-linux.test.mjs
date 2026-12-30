// SPDX-License-Identifier: EUPL-1.2
// install-agent-linux.sh runs as root on every agent host, so it is never run whole here. Its own
// functions and its own argument parser are cut out of the script, the way
// verify-agent-posture-idempotence.sh does it, and run with stand-ins for every system command
// (id, getent, gpasswd, mkdir, the template renderer): what they decide is observed on the code
// that ships, and nothing touches the machine running the tests.
import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import test from "node:test";

// The Windows file system carries neither POSIX file modes nor symbolic and hard links the way the installer needs them:
// those tests skip there with this reason, which ylaunch recognises and runs for real in a privileged Linux container.
const windowsPosixSkip = process.platform === "win32" ? "needs POSIX file modes and links (not available on this file system)" : false;

const installer = readFileSync(resolve("deploy/agent-installer/install-agent-linux.sh"), "utf8").replace(/\r\n/g, "\n");

function extractFunction(name) {
  const start = installer.indexOf(`\n${name}() {\n`);
  assert.ok(start >= 0, `${name}() is defined in the installer`);
  const end = installer.indexOf("\n}\n", start + 1);
  return installer.slice(start + 1, end + 3);
}

// The flag defaults, the argument parser and the module expansion, as the installer runs them.
function extractParser() {
  const start = installer.indexOf("# Elevation posture - all DISABLED by default");
  const end = installer.indexOf("# R-249: the ACME web root");
  assert.ok(start >= 0 && end > start, "the parser block is found");
  return installer.slice(start, end);
}

// The functions the installer works with in the folders the agent account writes to, as they ship. as_agent is replaced
// by a direct run; what the account can really do meanwhile is proved, with a real one, in the container of
// tests/agent-installer-links.
const agentFolderFunctions = (() => {
  const start = installer.indexOf("# --- Work in the folders the agent account writes to ---");
  const end = installer.indexOf("# --- End of the work in the folders the agent account writes to ---");
  assert.ok(start >= 0 && end > start, "the functions for the agent's folders are found");
  return installer.slice(start, end) + `
as_agent() { (cd / && "$@"); }
`;
})();

const stubs = `
log_info() { printf 'INFO %s\\n' "$1"; }
log_warn() { printf 'WARN %s\\n' "$1"; }
log_error() { printf 'ERROR %s\\n' "$1"; }
show_help() { :; }
`;

// The accounts of the machine running the tests are never consulted (the CI runner runs them as aetheus-agent itself):
// the host of a scenario has no agent account unless the scenario says otherwise, by defining its own id() afterwards.
// find -user gets a uid that owns nothing, because the real lookup depends on the name existing and on the test account
// bearing it.
const noAgentAccount = `
id() { case " $* " in *" aetheus-agent "*) return 1 ;; esac; command id "$@"; }
find() {
    _find_left=$#; _find_before=
    while [ "$_find_left" -gt 0 ]; do
        _find_word=$1; shift; _find_left=$((_find_left - 1))
        if [ "$_find_before" = -user ] && [ "$_find_word" = aetheus-agent ]; then set -- "$@" 4242424; else set -- "$@" "$_find_word"; fi
        _find_before=$_find_word
    done
    command find "$@"
}
`;

function run(body) {
  const root = mkdtempSync(join(tmpdir(), "aetheus-installer-")).replace(/\\/g, "/");
  try {
    const script = `${root}/scenario.sh`;
    writeFileSync(script, `ROOT="${root}"\n${noAgentAccount}\n${body}\n`);
    const result = spawnSync("sh", [script], { encoding: "utf8" });
    return { ...result, root };
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
}

const values = output => Object.fromEntries(
  output.split("\n").filter(line => /^[A-Z_]+=/.test(line)).map(line => [line.slice(0, line.indexOf("=")), line.slice(line.indexOf("=") + 1)]));

const capabilities = [
  "SERVICE_CONTROL", "APACHE", "APACHE_MANAGE", "RKHUNTER_MANAGE", "CERTBOT", "CERTBOT_MANAGE", "DOCKER", "TEAMSPEAK",
  "CRON_MANAGE", "PORTSENTRY_MANAGE", "SERVICE_ENABLE", "PACKAGE_MANAGE", "PATCH_MANAGE", "FIREWALL_MANAGE",
  "MAIL_SETUP", "TEAMSPEAK_SETUP", "DEPLOYMENT", "HOST_REBOOT", "HOST_SYSTEM_UPDATE"
];
const witnesses = {
  SUDOERS_FILE: "SERVICE_CONTROL", APACHE_MANAGE_SUDOERS_FILE: "APACHE_MANAGE", CERTBOT_MANAGE_SUDOERS_FILE: "CERTBOT_MANAGE",
  RKHUNTER_MANAGE_SUDOERS_FILE: "RKHUNTER_MANAGE", CRON_MANAGE_SUDOERS_FILE: "CRON_MANAGE",
  PORTSENTRY_MANAGE_SUDOERS_FILE: "PORTSENTRY_MANAGE", SERVICE_ENABLE_SUDOERS_FILE: "SERVICE_ENABLE",
  PACKAGE_MANAGE_SUDOERS_FILE: "PACKAGE_MANAGE", PATCH_MANAGE_SUDOERS_FILE: "PATCH_MANAGE",
  FIREWALL_MANAGE_SUDOERS_FILE: "FIREWALL_MANAGE", MAIL_MANAGE_SUDOERS_FILE: "MAIL_SETUP",
  TEAMSPEAK_SETUP_SUDOERS_FILE: "TEAMSPEAK_SETUP", DEPLOY_MANAGE_SUDOERS_FILE: "DEPLOYMENT",
  REBOOT_MANAGE_SUDOERS_FILE: "HOST_REBOOT", SYSTEM_UPDATE_SUDOERS_FILE: "HOST_SYSTEM_UPDATE"
};

// Change only the capability named by an upgrade flag so the rest of the installed posture remains
// intact. See docs/retrospectives/RET-001-erreurs-pipelines-aetheus.md.

// The host holds the drop-ins of `present`; the upgrade command passes `flags`.
function upgrade(present, flags) {
  const quoted = flags.map(flag => `'${flag}'`).join(" ");
  const body = `${stubs}
${Object.keys(witnesses).map(name => `${name}="$ROOT/${name}"`).join("\n")}
INSTALL_DIR="$ROOT/opt"; AGENT_USER="aetheus-agent"
id() { return 1; }
getfacl() { return 1; }
${present.map(capability => `printf 'x' > "$ROOT/${Object.keys(witnesses).find(name => witnesses[name] === capability)}"`).join("\n")}
set -- --upgrade ${quoted}
${extractParser()}
${extractFunction("preserve")}
${extractFunction("derive_existing_posture")}
derive_existing_posture
${capabilities.map(capability => `echo "${capability}=$ENABLE_${capability}"`).join("\n")}
`;
  const result = run(body);
  assert.equal(result.status, 0, result.stderr);
  return values(result.stdout);
}

const established = ["SERVICE_CONTROL", "APACHE_MANAGE", "CERTBOT_MANAGE", "CRON_MANAGE", "DEPLOYMENT", "PATCH_MANAGE"];

test("an upgrade without flags keeps every capability the host has", () => {
  const posture = upgrade(established, []);
  for (const capability of [...established, "APACHE", "CERTBOT"]) assert.equal(posture[capability], "1", capability);
  assert.equal(posture.FIREWALL_MANAGE, "0");
});

test("one --disable flag revokes that capability and keeps the others", () => {
  const posture = upgrade(established, ["--disable-cron-manage"]);
  assert.equal(posture.CRON_MANAGE, "0");
  for (const capability of ["SERVICE_CONTROL", "APACHE_MANAGE", "APACHE", "CERTBOT_MANAGE", "CERTBOT", "DEPLOYMENT", "PATCH_MANAGE"]) {
    assert.equal(posture[capability], "1", `${capability} survives --disable-cron-manage`);
  }
});

test("one --enable flag adds that capability and keeps the others", () => {
  const posture = upgrade(established, ["--enable-firewall-manage"]);
  assert.equal(posture.FIREWALL_MANAGE, "1");
  for (const capability of established) assert.equal(posture[capability], "1", capability);
  assert.equal(posture.MAIL_SETUP, "0", "nothing the host does not have is added");
});

// O-36 (orchestrator decision 2026-12-13, ADR-004/019: no elevation without an operator --enable-*): the system-update
// right is its own opt-in. --enable-host-reboot never brings it, --enable-host-system-update brings it alone, and an
// upgrade keeps it on a host whose drop-in is in place, like every other right.
test("--enable-host-reboot alone does not grant the system updates", () => {
  const posture = upgrade([], ["--yes", "--enable-host-reboot"]);
  assert.equal(posture.HOST_REBOOT, "1");
  assert.equal(posture.HOST_SYSTEM_UPDATE, "0");
});

test("--enable-host-system-update grants the system updates alone", () => {
  const posture = upgrade([], ["--yes", "--enable-host-system-update"]);
  assert.equal(posture.HOST_SYSTEM_UPDATE, "1");
  for (const other of capabilities.filter(name => name !== "HOST_SYSTEM_UPDATE")) assert.equal(posture[other], "0", other);
});

test("an upgrade keeps the system updates of a host that has them, and --disable-host-system-update takes them back", () => {
  assert.equal(upgrade(["HOST_SYSTEM_UPDATE", "HOST_REBOOT"], []).HOST_SYSTEM_UPDATE, "1");
  const disabled = upgrade(["HOST_SYSTEM_UPDATE", "HOST_REBOOT"], ["--disable-host-system-update"]);
  assert.equal(disabled.HOST_SYSTEM_UPDATE, "0");
  assert.equal(disabled.HOST_REBOOT, "1", "the reboot right is not touched");
});

test("--disable-host-reboot leaves the system updates in place", () => {
  const posture = upgrade(["HOST_SYSTEM_UPDATE", "HOST_REBOOT"], ["--disable-host-reboot"]);
  assert.equal(posture.HOST_REBOOT, "0");
  assert.equal(posture.HOST_SYSTEM_UPDATE, "1");
});

// R3-58 / ADR-051 / ADR-055: the agent update supervisor runs `--upgrade --yes --enable-<component>`, one of the
// eleven grants the UI may add. Each must add that capability (plus what the installer itself implies for
// it) and widen nothing else the host has not got.
const grantFlags = [
  ["patch-manage", "PATCH_MANAGE", []], ["package-manage", "PACKAGE_MANAGE", []], ["service-enable", "SERVICE_ENABLE", []],
  ["cron-manage", "CRON_MANAGE", []], ["rkhunter-manage", "RKHUNTER_MANAGE", []], ["apache-manage", "APACHE_MANAGE", ["APACHE"]],
  ["certbot-manage", "CERTBOT_MANAGE", ["CERTBOT", "APACHE_MANAGE", "APACHE"]], ["portsentry-manage", "PORTSENTRY_MANAGE", []],
  ["firewall-manage", "FIREWALL_MANAGE", []], ["mail-setup", "MAIL_SETUP", []], ["teamspeak-setup", "TEAMSPEAK_SETUP", ["TEAMSPEAK"]]
];
for (const [flag, capability, implied] of grantFlags) {
  test(`--upgrade --enable-${flag} adds ${flag} alone`, () => {
    const posture = upgrade(["SERVICE_CONTROL", "DEPLOYMENT"], ["--yes", `--enable-${flag}`]);
    assert.equal(posture[capability], "1");
    for (const kept of ["SERVICE_CONTROL", "DEPLOYMENT"]) assert.equal(posture[kept], "1", kept);
    for (const other of capabilities.filter(name => ![capability, ...implied, "SERVICE_CONTROL", "DEPLOYMENT"].includes(name))) {
      assert.equal(posture[other], "0", `${other} stays off`);
    }
  });
}

// The supervisor's sixth request field, run as shipped: only the exact whitelisted token maps to the
// installer flag; anything else ends the update with exit 20 before the host is touched, and the value is
// only ever data (the field is passed through the environment, never into the script text).
const supervisor = readFileSync(resolve("deploy/agent-host-config/agent-update/agent-posture-upgrade"), "utf8").replace(/\r\n/g, "\n");

// ADR-055: the ten tokens added to patch-manage, each with the one installer flag the supervisor may append.
const acceptedTokens = [
  "patch-manage", "package-manage", "service-enable", "cron-manage", "rkhunter-manage", "apache-manage",
  "certbot-manage", "portsentry-manage", "firewall-manage", "mail-setup", "teamspeak-setup"
];

function capabilityField(value) {
  const start = supervisor.indexOf("# Optional sixth field");
  const end = supervisor.indexOf("# Let the running agent publish the handoff result");
  assert.ok(start >= 0 && end > start, "the capability block is found in the supervisor");
  const root = mkdtempSync(join(tmpdir(), "aetheus-supervisor-")).replace(/\\/g, "/");
  try {
    const script = `${root}/scenario.sh`;
    // The installer argv block, run as shipped up to (not including) the installer call itself.
    const argvStart = supervisor.indexOf("# Each accepted token adds its one literal installer flag");
    const argvEnd = supervisor.indexOf('sh "$payload/install-agent-linux.sh" "$@"');
    assert.ok(argvStart > end && argvEnd > argvStart, "the installer argv block is found in the supervisor");
    const variables = acceptedTokens.map(token => `enable_${token.replace(/-/g, "_")}=0`).join("\n");
    writeFileSync(script, `set -eu\ncd "${root}"\nphase="claim"\n${variables}\nenable_capabilities="$CAPS"\ntrap 'echo "PHASE=$phase"' EXIT\n${supervisor.slice(start, end)}\n${supervisor.slice(argvStart, argvEnd)}\nfor arg in "$@"; do echo "ARG=$arg"; done\n`);
    const result = spawnSync("sh", [script], { encoding: "utf8", env: { ...process.env, CAPS: value } });
    const argv = result.stdout.split("\n").filter(line => line.startsWith("ARG=")).map(line => line.slice(4));
    return { status: result.status, ...values(result.stdout), argv, sideEffects: readdirSync(root).filter(name => name !== "scenario.sh") };
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
}

for (const token of acceptedTokens) {
  test(`the supervisor maps ${token} to its one installer flag and nothing else`, () => {
    const result = capabilityField(token);
    assert.equal(result.status, 0);
    assert.deepEqual(result.argv, ["--upgrade", "--yes", `--enable-${token}`]);
    assert.deepEqual(result.sideEffects, [], "nothing was executed or created");
  });
}

test("the supervisor appends one flag per token of a multi-token request, in the order of the supervisor", () => {
  const result = capabilityField("mail-setup,patch-manage,cron-manage");
  assert.equal(result.status, 0);
  assert.deepEqual(result.argv, ["--upgrade", "--yes", "--enable-patch-manage", "--enable-cron-manage", "--enable-mail-setup"]);
});

test("the supervisor takes no capability when the field is empty", () => {
  const result = capabilityField("");
  assert.equal(result.status, 0);
  assert.deepEqual(result.argv, ["--upgrade", "--yes"]);
});

for (const hostile of ["docker", "service-control", "deployment", "enable-all", "FIREWALL-MANAGE", "patch-manage,docker", "docker,patch-manage", "firewall-manage,docker", "patch-manage;touch pwned", "$(touch pwned)", "`touch pwned`", "patch-manage touch", "patch-manage,", "--enable-all", "--module", "--disable-patch-manage", "patch-manage --enable-docker"]) {
  test(`the supervisor refuses ${JSON.stringify(hostile)} before touching the host`, () => {
    const result = capabilityField(hostile);
    assert.equal(result.status, 20);
    assert.equal(result.PHASE, "invalid-capabilities");
    assert.deepEqual(result.argv, [], "no installer argument is ever built from a refused request");
    assert.deepEqual(result.sideEffects, [], "nothing was executed or created");
  });
}

test("the server-management module keeps the capabilities outside it", () => {
  const posture = upgrade(["PATCH_MANAGE", "FIREWALL_MANAGE", "DEPLOYMENT", "CERTBOT_MANAGE"], ["--module", "server-management"]);
  for (const capability of ["PATCH_MANAGE", "FIREWALL_MANAGE", "DEPLOYMENT", "CERTBOT_MANAGE", "SERVICE_CONTROL", "CRON_MANAGE"]) {
    assert.equal(posture[capability], "1", capability);
  }
});

test("--disable-all still revokes everything, deployment included", () => {
  const posture = upgrade(Object.values(witnesses), ["--disable-all"]);
  for (const capability of capabilities) assert.equal(posture[capability], "0", capability);
});

test("a later flag on the same command wins over an earlier one", () => {
  const posture = upgrade(established, ["--disable-all", "--enable-cron-manage"]);
  assert.equal(posture.CRON_MANAGE, "1");
  assert.equal(posture.DEPLOYMENT, "0");
  assert.equal(posture.APACHE_MANAGE, "0");
});

// Derive the service sandbox from every installed grant so intended elevation is usable without
// granting unrelated privileges. See docs/retrospectives/RET-001-erreurs-pipelines-aetheus.md.

function unitFor(enabled) {
  const body = `${stubs}
${capabilities.map(capability => `ENABLE_${capability}=${enabled.includes(capability) ? 1 : 0}`).join("\n")}
INSTALL_DIR="$ROOT/opt"; SYSTEMD_UNIT_PATH="$ROOT/unit"; CERTBOT_STATE_DIR="$ROOT/certbot"; ACME_WEBROOT_OVERRIDE=""
mkdir() { :; }
render_host_config() {
    printf 'NNP=%s\\n' "$(printf '%s' "$NNP_BLOCK" | grep -o 'NoNewPrivileges=[a-z]*')"
    printf 'SUID=%s\\n' "$(printf '%s' "$SANDBOX_PRIV_BLOCK" | grep -o 'RestrictSUIDSGID=[a-z]*')"
    printf 'SYSTEM=%s\\n' "$(printf '%s' "$PROTECT_SYSTEM_BLOCK" | grep -o 'ProtectSystem=[a-z]*')"
    printf 'PATHS=%s\\n' "$READ_WRITE_PATHS_BLOCK"
    printf 'FAMILIES=%s\\n' "$ADDRESS_FAMILIES"
}
${extractFunction("sudo_grant_enabled")}
${extractFunction("write_systemd_unit")}
write_systemd_unit
`;
  const result = run(body);
  assert.equal(result.status, 0, result.stderr);
  return values(result.stdout);
}

test("an agent with no grant keeps the full sandbox", () => {
  const unit = unitFor([]);
  assert.equal(unit.NNP, "NoNewPrivileges=true");
  assert.equal(unit.SUID, "RestrictSUIDSGID=true");
  assert.equal(unit.SYSTEM, "ProtectSystem=strict");
});

for (const capability of ["SERVICE_CONTROL", "APACHE_MANAGE", "CERTBOT_MANAGE", "RKHUNTER_MANAGE", "CRON_MANAGE", "PORTSENTRY_MANAGE",
  "SERVICE_ENABLE", "PACKAGE_MANAGE", "PATCH_MANAGE", "FIREWALL_MANAGE", "MAIL_SETUP", "TEAMSPEAK_SETUP", "DEPLOYMENT",
  "HOST_REBOOT", "HOST_SYSTEM_UPDATE"]) {
  test(`the ${capability.toLowerCase()} grant alone lets sudo elevate`, () => {
    const unit = unitFor([capability]);
    assert.equal(unit.NNP, "NoNewPrivileges=false");
    assert.equal(unit.SUID, "RestrictSUIDSGID=false");
  });
}

// The homes rule of the unit as write_systemd_unit renders it, with a systemctl that reports `version`
// (any text, as `systemctl --version` prints it) and a read-grant helper that lists `dirs`.
function homeRuleFor(version, { dirs = ["/root/.ssh", "/home/alice/.ssh"], certbot = false } = {}) {
  const body = `${stubs}
${capabilities.map(capability => `ENABLE_${capability}=${certbot && capability === "CERTBOT_MANAGE" ? 1 : 0}`).join("\n")}
INSTALL_DIR="$ROOT/opt"; SYSTEMD_UNIT_PATH="$ROOT/unit"; CERTBOT_STATE_DIR="$ROOT/certbot"; ACME_WEBROOT_OVERRIDE=""
AGENT_READ_GRANT_HELPER_PATH="$ROOT/helper"; AGENT_READ_GRANT_SERVICE_PATH="$ROOT/grant.service"
printf '#!/bin/sh\\n%s\\n' '${dirs.map(dir => `echo ${dir}`).join("; ")}' > "$ROOT/helper"; chmod +x "$ROOT/helper"
mkdir() { :; }
chown() { :; }
getent() { return 1; }
ensure_helper_dir() { :; }
systemctl() { echo '${version}'; }
render_host_config() {
    case "$1" in agent/aetheus-agent.service) printf 'HOME=%s\\n' "$(printf '%s' "$PROTECT_HOME_BLOCK" | tr '\\n' '|')" ;; esac
}
${extractFunction("sudo_grant_enabled")}
${extractFunction("systemd_major_version")}
${extractFunction("write_systemd_unit")}
write_systemd_unit
`;
  const result = run(body);
  assert.equal(result.status, 0, result.stderr);
  return { home: values(result.stdout).HOME, output: result.stdout };
}

test("systemd 242 and later turn the homes into tmpfs and bind the .ssh directories read-only", () => {
  for (const version of ["systemd 242 (242.0)", "systemd 245 (245.4-4ubuntu3)", "systemd 255 (255.4-1ubuntu8.18)"]) {
    assert.equal(homeRuleFor(version).home, "ProtectHome=tmpfs|BindReadOnlyPaths=-/root/.ssh -/home/alice/.ssh", version);
  }
});

test("an older or unreadable systemd keeps ProtectHome=true and binds nothing", () => {
  // tmpfs is unknown below 242: systemd would ignore the line and leave every home readable.
  for (const version of ["systemd 241 (241)", "systemd 219", "systemd 237 (237)", "garbage", ""]) {
    const rule = homeRuleFor(version);
    assert.equal(rule.home, "ProtectHome=true", `[${version}]`);
    assert.match(rule.output, /WARN systemd older than 242/);
  }
});

test("the certbot homes keep their snap bind and gain the .ssh binds only from systemd 242", () => {
  assert.equal(homeRuleFor("systemd 255", { certbot: true }).home,
    "ProtectHome=tmpfs|BindPaths=-/root/snap|BindReadOnlyPaths=-/root/.ssh -/home/alice/.ssh");
  assert.doesNotMatch(homeRuleFor("systemd 241", { certbot: true }).home, /BindReadOnlyPaths/);
});

test("certbot homes need systemd 242 for the tmpfs and the snap bind", () => {
  const recent = homeRuleFor("systemd 255 (255.4-1ubuntu8.18)", { certbot: true, dirs: [] });
  assert.equal(recent.home, "ProtectHome=tmpfs|BindPaths=-/root/snap");
  for (const version of ["systemd 241 (241)", "garbage", ""]) {
    const old = homeRuleFor(version, { certbot: true });
    assert.equal(old.home, "ProtectHome=true", `[${version}]`);
    assert.match(old.output, /WARN systemd older than 242 .*snap certbot/);
  }
});

test("the grants of apply_sudoers and the sandbox list are the same set", () => {
  const apply = extractFunction("apply_sudoers");
  const granted = new Set([...apply.matchAll(/if \[ "\$ENABLE_([A-Z_]+)" -eq 1 \]/g)].map(match => match[1]));
  const relaxed = new Set([...extractFunction("sudo_grant_enabled").matchAll(/"\$ENABLE_([A-Z_]+)"/g)].map(match => match[1]));
  assert.deepEqual([...relaxed].sort(), [...granted].sort());
});

test("cron and rkhunter keep ProtectSystem=strict with only their own paths writable", () => {
  const cron = unitFor(["CRON_MANAGE"]);
  assert.equal(cron.SYSTEM, "ProtectSystem=strict");
  assert.equal(cron.PATHS.trim(), "/etc/cron.d");
  const rkhunter = unitFor(["RKHUNTER_MANAGE"]);
  assert.equal(rkhunter.SYSTEM, "ProtectSystem=strict");
  assert.equal(rkhunter.PATHS.trim(), "-/var/lib/rkhunter -/var/log");
});

// ADR-066: reboot-timer writes its two units from inside the agent's mount namespace.
test("the reboot right keeps ProtectSystem=strict and opens only the unit directory; without it, that stays closed", () => {
  const reboot = unitFor(["HOST_REBOOT"]);
  assert.equal(reboot.SYSTEM, "ProtectSystem=strict");
  assert.equal(reboot.PATHS.trim(), "/etc/systemd/system");
  assert.doesNotMatch(unitFor(["CRON_MANAGE", "HOST_SYSTEM_UPDATE"]).PATHS, /systemd/);
});

test("the portsentry and TeamSpeak setup helpers get the system writes apt-get needs", () => {
  const portsentry = unitFor(["PORTSENTRY_MANAGE"]);
  assert.equal(portsentry.SYSTEM, "ProtectSystem=false");
  assert.match(portsentry.FAMILIES, /\bAF_NETLINK\b/, "iptables-nft talks netlink");
  assert.equal(unitFor(["TEAMSPEAK_SETUP"]).SYSTEM, "ProtectSystem=false");
  assert.doesNotMatch(unitFor(["CRON_MANAGE"]).FAMILIES, /AF_NETLINK/);
});

// Require a root-owned installer marker before revoking Docker membership on a shared account so
// operator-owned membership remains untouched. See
// docs/retrospectives/RET-001-erreurs-pipelines-aetheus.md.

const sharedAccount = "aetheus-agent:x:1000:1000:Ops:/home/ops:/bin/bash";

function docker({ flags, passwd = "aetheus-agent:x:998:998::/var/lib/aetheus-agent:/bin/false", gpasswdStatus = 0, member = true, marker = null }) {
  const quoted = flags.map(flag => `'${flag}'`).join(" ");
  const body = `${stubs}
AGENT_USER="aetheus-agent"; WORK_DIR="/var/lib/aetheus-agent"
DOCKER_GROUP_MARKER_FILE="$ROOT/docker-group-added"
${marker === null ? "" : `printf '%s\n' '${marker}' > "$DOCKER_GROUP_MARKER_FILE"`}
${member ? "" : ': > "$ROOT/removed"'}
id() { [ -f "$ROOT/removed" ] && echo "aetheus-agent" || echo "aetheus-agent docker"; }
getent() { echo "${passwd}"; }
gpasswd() { echo "CALL gpasswd $*" >> "$ROOT/calls"; [ ${gpasswdStatus} -eq 0 ] && : > "$ROOT/removed"; return ${gpasswdStatus}; }
usermod() { echo "CALL usermod $*" >> "$ROOT/calls"; rm -f "$ROOT/removed"; }
chown() { :; }
docker() { return 0; }
set -- --upgrade ${quoted}
${extractParser()}
${extractFunction("docker_group_added_by_installer")}
${extractFunction("record_docker_group_added")}
${extractFunction("revoke_docker_group")}
${extractFunction("ensure_docker_group")}
ensure_docker_group
echo "STATUS=$?"; cat "$ROOT/calls" 2>/dev/null || true
if [ -f "$DOCKER_GROUP_MARKER_FILE" ]; then echo "MARKER=$(cat "$DOCKER_GROUP_MARKER_FILE")"; else echo "MARKER="; fi
`;
  const result = run(body);
  assert.equal(result.status, 0, result.stderr);
  return result.stdout;
}

for (const flag of ["--disable-all", "--disable-docker"]) {
  test(`${flag} removes the dedicated agent account from the docker group`, () => {
    const output = docker({ flags: [flag] });
    assert.match(output, /CALL gpasswd -d aetheus-agent docker/);
  });
}

test("an account that is not the dedicated agent account keeps a membership the installer did not add", () => {
  const output = docker({ flags: ["--disable-all"], passwd: sharedAccount });
  assert.doesNotMatch(output, /CALL gpasswd/);
  assert.match(output, /WARN .*which this installer did not add.*root-equivalent/);
});

test("a membership the installer recorded is removed even from a shared account, and the marker goes", () => {
  const output = docker({ flags: ["--disable-docker"], passwd: sharedAccount, marker: "aetheus-agent" });
  assert.match(output, /CALL gpasswd -d aetheus-agent docker/);
  assert.equal(values(output).MARKER, "");
});

test("a marker written for another account does not authorize the removal", () => {
  const output = docker({ flags: ["--disable-docker"], passwd: sharedAccount, marker: "someone-else" });
  assert.doesNotMatch(output, /CALL gpasswd/);
});

test("adding the membership records the marker", () => {
  const output = docker({ flags: ["--enable-docker"], member: false });
  assert.match(output, /CALL usermod -aG docker aetheus-agent/);
  assert.equal(values(output).MARKER, "aetheus-agent");
});

test("a membership found in place is never claimed by the installer", () => {
  const output = docker({ flags: ["--enable-docker"], passwd: sharedAccount });
  assert.doesNotMatch(output, /CALL usermod/);
  assert.equal(values(output).MARKER, "");
});

test("an upgrade that does not name docker leaves the membership alone", () => {
  const output = docker({ flags: ["--disable-cron-manage"] });
  assert.doesNotMatch(output, /CALL gpasswd/);
});

test("a failed removal is reported, not hidden, and keeps the marker", () => {
  const output = docker({ flags: ["--disable-all"], gpasswdStatus: 3, marker: "aetheus-agent" });
  assert.match(output, /CALL gpasswd -d aetheus-agent docker/);
  assert.match(output, /ERROR .*Could not remove aetheus-agent from the docker group/);
  assert.equal(values(output).MARKER, "aetheus-agent");
});

test("the purge withdraws only a docker membership the installer recorded", () => {
  const purge = installer.slice(installer.indexOf('if [ "$MODE" = "purge" ]; then'), installer.indexOf("# Mode: UPGRADE"));
  assert.match(purge, /if docker_group_added_by_installer; then\n\s+gpasswd -d "\$AGENT_USER" docker/);
  assert.doesNotMatch(purge.replace(/if docker_group_added_by_installer; then\n\s+gpasswd -d "\$AGENT_USER" docker/, ""), /gpasswd -d "\$AGENT_USER" docker/);
  assert.match(purge, /rm -f "\$DOCKER_GROUP_MARKER_FILE"/);
});

// A reinstall removes a closed list of agent states and keeps everything else in the work dir: that folder is also the
// HOME of the agent account, where backups and the data of delivered applications live.
const agentStates = [
  ".credentials", ".credentials.corrupt-20261201101112", ".enrollment-state", "keys/.agent-entropy", "keys/.agent-salt",
  ".installed-at", ".agent-running.json", ".agent-last-exit.json", ".docker-maintenance-pending",
  ".agent-update/staged", ".agent-update-pending", ".agent-posture-upgrade-request", ".agent-posture-upgrade-running",
  ".agent-posture-upgrade-failed-request", ".agent-posture-upgrade-result",
  "outbox/deployment-build-refusals/1.json", "cw/12/s/build.log", "container-state/12/home/.profile",
  "scans/12-trivy-0/report.json", "ai-temp/0/prompt.txt"
];
const applicationData = {
  "backups/7/2026-12-01.aetheus-backup": "backup archive",
  "backups/restore-rollback/previous": "copy before a restore",
  ".deployments/shop/shared/uploads/invoice.pdf": "runtime data",
  ".deployments/shop/compose.yml": "services:",
  "docker-compose/blog/compose.yml": "services:",
  "docker-compose/blog/data/posts.db": "posts",
  "deploy/shop/releases/42/app.dll": "release 42",
  "deploy/shop/secrets/.env": "DB_PASSWORD='kept'",
  "projects/w9-production/live-color": "green",
  "projects/w9-production/deployment-transaction/state": "committed",
  "bluegreen-confirm/w9.json": "confirmation window",
  "storage-evidence/qa-v2.tsv": "ledger",
  "scanners/opengrep/1.0/opengrep": "binary",
  "acme-webroot/.well-known/acme-challenge/token": "challenge",
  ".docker/config.json": "registry login",
  ".agent-last-reboot.json": "last planned reboot",
  "w/1/s/build.log": "run workspace, swept by the agent when it starts",
  "zz-unknown/file": "nobody knows",
  ".zz-unknown": "nobody knows",
  "keys-of-an-application/key": "not the agent's keys"
};

// Runs the shipped purge on a scratch work dir; prepare (shell) runs before it.
function purgeWorkDir({ files, prepare = "" }) {
  const root = mkdtempSync(join(tmpdir(), "aetheus-workdir-")).replace(/\\/g, "/");
  const work = `${root}/var/lib/aetheus-agent`;
  mkdirSync(work, { recursive: true });
  for (const [path, content] of Object.entries(files)) {
    mkdirSync(join(work, path, ".."), { recursive: true });
    writeFileSync(join(work, path), content);
  }
  const script = `${root}/scenario.sh`;
  writeFileSync(script, `${stubs}${agentFolderFunctions}
ROOT="${root}"; WORK_DIR="${work}"; DEPLOY_BASE_DIR="$WORK_DIR/deploy"
LEGACY_PRODUCTION_ENV_FILE="$WORK_DIR/aetheus-prod/.env-prod"
${prepare}
${["report_application_data", "purge_agent_work_dir"].map(extractFunction).join("")}
purge_agent_work_dir
`);
  const result = spawnSync("sh", [script], { encoding: "utf8" });
  return { ...result, root, work, remove: () => rmSync(root, { recursive: true, force: true }) };
}

test("a reinstall removes the agent's own states and keeps everything else byte for byte", () => {
  const files = { ...applicationData, ...Object.fromEntries(agentStates.map(path => [path, "agent state"])), "aetheus-prod/.env-prod": "migrated", "aetheus-prod/other": "kept" };
  const result = purgeWorkDir({ files });
  try {
    assert.equal(result.status, 0, result.stderr);
    for (const [path, content] of Object.entries({ ...applicationData, "aetheus-prod/other": "kept" })) {
      assert.ok(existsSync(join(result.work, path)), `${path} is kept`);
      assert.equal(readFileSync(join(result.work, path), "utf8"), content, path);
    }
    const expected = [...new Set([...Object.keys(applicationData), "aetheus-prod/other"].map(path => path.split("/")[0]))].sort();
    assert.deepEqual(readdirSync(result.work).sort(), expected, "no agent state is left");
    assert.ok(!existsSync(join(result.work, "aetheus-prod/.env-prod")), "the former place of the production secrets, already copied out, is emptied");
    assert.doesNotMatch(result.stdout, /^WARN/m);
  } finally {
    result.remove();
  }
});

test("the reinstall says which application data it keeps, and only what is there", () => {
  const all = purgeWorkDir({ files: applicationData });
  const none = purgeWorkDir({ files: { ".credentials": "agent state" } });
  try {
    for (const name of ["backups", ".deployments", "docker-compose", "deploy", "projects"])
      assert.ok(all.stdout.includes(`INFO   Keeping ${all.work}/${name} (`), `${name} is named: ${all.stdout}`);
    assert.match(all.stdout, /everything else/);
    assert.doesNotMatch(none.stdout, /Keeping .*\/(backups|\.deployments|docker-compose|deploy|projects) /);
  } finally {
    all.remove();
    none.remove();
  }
});

test("the reinstall purge follows no link", { skip: windowsPosixSkip }, () => {
  const result = purgeWorkDir({
    files: { "backups/7/a": "kept" },
    prepare: `mkdir -p "$ROOT/outside/keys" "$ROOT/outside/prod"
for f in credentials keys/key prod/.env-prod; do printf outside > "$ROOT/outside/$f"; done
ln -s "$ROOT/outside/credentials" "$WORK_DIR/.credentials"
ln -s "$ROOT/outside/keys" "$WORK_DIR/keys"
mkdir "$WORK_DIR/cw"; ln -s "$ROOT/outside" "$WORK_DIR/cw/12"
ln -s "$ROOT/outside/prod" "$WORK_DIR/aetheus-prod"
ln -s "$ROOT/outside" "$WORK_DIR/zz-link"`
  });
  try {
    assert.equal(result.status, 0, result.stderr);
    for (const path of ["credentials", "keys/key", "prod/.env-prod"])
      assert.equal(readFileSync(`${result.root}/outside/${path}`, "utf8"), "outside", path);
    assert.deepEqual(readdirSync(result.work).sort(), ["aetheus-prod", "backups", "zz-link"], "the agent's states go, as links; unknown links stay");
  } finally {
    result.remove();
  }
});

// The key files of the agents from before /var/lib/aetheus-agent/keys: worth something only as long as the credentials are.
function purgeFormerKeys({ credentials = [], dataIsALink = false }) {
  return run(`${stubs}${agentFolderFunctions}
INSTALL_DIR="$ROOT/opt"; WORK_DIR="$ROOT/work"
mkdir -p "$INSTALL_DIR" "$WORK_DIR" "$ROOT/data/keys"
printf key > "$ROOT/data/keys/.agent-entropy"; printf other > "$ROOT/data/other"
${dataIsALink ? 'ln -s "$ROOT/data" "$INSTALL_DIR/data"' : 'mv "$ROOT/data" "$INSTALL_DIR/data"'}
${credentials.map(name => `printf old > "$WORK_DIR/${name}"`).join("\n")}
${extractFunction("purge_former_agent_keys")}
purge_former_agent_keys
echo "LEFT=$(cd "$INSTALL_DIR/data" && find . -type f | LC_ALL=C sort | tr '\\n' ' ')"`);
}

test("a reinstall removes the former agent's keys from the install folder once the credentials are erased", () => {
  const erased = purgeFormerKeys({});
  assert.equal(values(erased.stdout).LEFT, "./other ", erased.stdout + erased.stderr);
  for (const name of [".credentials", ".credentials.corrupt-20261201101112"]) {
    const kept = purgeFormerKeys({ credentials: [name] });
    assert.equal(values(kept.stdout).LEFT, "./keys/.agent-entropy ./other ", kept.stdout + kept.stderr);
    assert.match(kept.stdout, /WARN .*keeping .*\/data\/keys/);
  }
  const cleanup = installer.slice(installer.indexOf("# --- Clean any previous installation ---"));
  assert.match(cleanup, /\npurge_agent_work_dir\npurge_former_agent_keys\n/);
  const upgrade = installer.slice(installer.indexOf("# Mode: UPGRADE"), installer.indexOf("# Mode: INSTALL"));
  assert.doesNotMatch(upgrade, /purge_/, "an update keeps them: the agent takes its keys from there when it starts");
});

test("the removal of the former agent's keys does not go through a link", { skip: windowsPosixSkip }, () => {
  const result = purgeFormerKeys({ dataIsALink: true });
  assert.equal(values(result.stdout).LEFT, "./keys/.agent-entropy ./other ", result.stdout + result.stderr);
});

test("the reinstall calls the purge, not a wipe of the whole work dir", () => {
  const cleanup = installer.slice(installer.indexOf("# --- Clean any previous installation ---"));
  assert.match(cleanup, /\npurge_agent_work_dir\n/);
  assert.doesNotMatch(cleanup, /rm -rf (-- )?"\$(WORK_DIR|\{WORK_DIR:\?\})"/);
  assert.doesNotMatch(extractFunction("purge_agent_work_dir"), /"\$\{?WORK_DIR(:\?)?\}?"\/(\*|\.\[)/, "a closed list, never every entry");
});

test("the uninstall says, before it asks, that backups and application data are erased", () => {
  const purge = installer.slice(installer.indexOf('if [ "$MODE" = "purge" ]; then'), installer.indexOf("# Mode: UPGRADE"));
  const announced = purge.slice(0, purge.indexOf('if [ "$ASSUME_YES" -ne 1 ]'));
  assert.match(announced, /backups/);
  assert.match(announced, /applications/);
  assert.match(announced, /report_application_data log_warn "Erasing"/);
  const help = installer.slice(installer.indexOf("\n  --purge "), installer.indexOf("\nInstall options:"));
  assert.match(help, /backups/);
});

// aetheus-fn (PLAN-002 lot 1.0g) is bind-mounted read-only into a step container that runs as a
// non-root user: each per-C-library binary must end up 755, on install and on upgrade alike.

test("the installer gives every aetheus-fn binary mode 755 and keeps the agent apphost executable", () => {
  const root = mkdtempSync(join(tmpdir(), "aetheus-modes-")).replace(/\\/g, "/");
  try {
    const install = `${root}/opt/aetheus-agent`;
    for (const path of ["Aetheus.Agent.Linux", "aetheus-fn/linux-x64/aetheus-fn", "aetheus-fn/linux-musl-x64/aetheus-fn"]) {
      mkdirSync(join(install, path, ".."), { recursive: true });
      writeFileSync(join(install, path), "binary");
    }
    const body = `${stubs}
chmod() { printf 'CHMOD %s %s\\n' "$1" "$2"; }
INSTALL_DIR="${install}"
${extractFunction("restore_executable_modes")}
restore_executable_modes "$INSTALL_DIR"
`;
    const result = spawnSync("sh", ["-c", body], { encoding: "utf8" });
    assert.equal(result.status, 0, result.stderr);
    const calls = result.stdout.split("\n").filter(line => line.startsWith("CHMOD ")).sort();
    assert.deepEqual(calls, [
      `CHMOD +x ${install}/Aetheus.Agent.Linux`,
      `CHMOD 755 ${install}/aetheus-fn/linux-musl-x64/aetheus-fn`,
      `CHMOD 755 ${install}/aetheus-fn/linux-x64/aetheus-fn`
    ].sort());
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
});

test("an archive without aetheus-fn installs without a chmod on a missing file", () => {
  const root = mkdtempSync(join(tmpdir(), "aetheus-modes-")).replace(/\\/g, "/");
  try {
    const body = `${stubs}
chmod() { printf 'CHMOD %s %s\\n' "$1" "$2"; }
INSTALL_DIR="${root}"
${extractFunction("restore_executable_modes")}
restore_executable_modes "$INSTALL_DIR"
`;
    const result = spawnSync("sh", ["-c", body], { encoding: "utf8" });
    assert.equal(result.status, 0, result.stderr);
    assert.doesNotMatch(result.stdout, /CHMOD/);
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
});

test("both the install and the upgrade path prepare the files, modes included, then put them in place", () => {
  assert.match(extractFunction("stage_payload"), /\n {4}restore_executable_modes "\$PAYLOAD_STAGE"\n/);
  const upgrade = installer.slice(installer.indexOf("# Mode: UPGRADE"), installer.indexOf("# Mode: INSTALL"));
  const install = installer.slice(installer.indexOf("# Mode: INSTALL"), installer.indexOf("# --- Write configuration ---"));
  assert.match(upgrade, /\n {4}stage_payload "\$SCRIPT_DIR"\n[\s\S]*\n {4}stop_service\n[\s\S]*\n {4}place_payload\n[\s\S]*\n\s+own_install_dir\n/);
  assert.match(upgrade, /\n {4}require_room "\$SCRIPT_DIR"\n {4}stage_payload "\$SCRIPT_DIR"\n {4}check_payload_stage\n/);
  // A reinstall touches nothing of the installed agent before the new files are there, whole.
  assert.match(install, /\nrequire_room "\$SCRIPT_DIR"\nstage_payload "\$SCRIPT_DIR"\ncheck_payload_stage\n[\s\S]*\nplace_payload\nown_install_dir\n/);
  const prepared = install.indexOf("\ncheck_payload_stage\n");
  for (const step of ["preserve_production_environment", "stop_and_disable_service", "remove_systemd_unit", "purge_agent_work_dir", "    rm -f "]) {
    const at = install.indexOf(`\n${step}`);
    assert.ok(at > prepared, `${step.trim()} comes after the files are prepared`);
  }
});

// Rollback trap: a failed upgrade restores the previous agent binaries, and the posture version file the
// failed install wrote must go back with them, or the older agent (which expects the old version) would
// refuse every later UI update. The shipped restore_previous_agent runs on a scratch tree with stand-ins
// for the three commands that need root (chown, systemctl, the service itself).
function supervisorEnablement() {
  const start = supervisor.indexOf("restore_service_enablement() {\n");
  assert.ok(start >= 0, "restore_service_enablement() is defined in the supervisor");
  return supervisor.slice(start, supervisor.indexOf("\n}\n", start) + 3);
}

function restoreScenario({ previousPosture, writtenPosture, copyFails = false, wasEnabled = true, nowEnabled = false, refuseInstallDir = false }) {
  const start = supervisor.indexOf("restore_previous_agent() {\n");
  const end = supervisor.indexOf("\n}\n", start) + 3;
  assert.ok(start >= 0 && end > start, "restore_previous_agent() is defined in the supervisor");
  const root = mkdtempSync(join(tmpdir(), "aetheus-rollback-")).replace(/[\\]/g, "/");
  try {
    for (const dir of ["install", "work", "upgrade", "upgrade/rollback"]) mkdirSync(`${root}/${dir}`, { recursive: true });
    writeFileSync(`${root}/install/Aetheus.Agent.Linux`, "new binary");
    writeFileSync(`${root}/upgrade/rollback/Aetheus.Agent.Linux`, "old binary");
    // What the update did not save, and what it added.
    writeFileSync(`${root}/install/zz-not-saved`, "of an administrator");
    mkdirSync(`${root}/upgrade/added`);
    writeFileSync(`${root}/upgrade/added/zz-added`, "");
    writeFileSync(`${root}/install/zz-added`, "of the failed version");
    writeFileSync(`${root}/etc-posture`, writtenPosture);
    if (previousPosture === null) writeFileSync(`${root}/upgrade/posture.absent`, "");
    else writeFileSync(`${root}/upgrade/posture.previous`, previousPosture);
    // A command run by find -exec is the one found on PATH, not a shell function: a stand-in executable takes its place.
    mkdirSync(`${root}/bin`);
    writeFileSync(`${root}/bin/chown`, "#!/bin/sh\nexit 0\n", { mode: 0o755 });
    if (copyFails) writeFileSync(`${root}/bin/cp`, "#!/bin/sh\necho 'cp: No space left on device' >&2\nexit 1\n", { mode: 0o755 });
    const script = `${root}/scenario.sh`;
    writeFileSync(script, `set -eu
# A Windows root path holds a drive colon: PATH gets the shell's own form of it.
PATH="$(cd "${root}/bin" && pwd):$PATH"
chown() { :; }
systemctl() { if [ "$1" = is-enabled ]; then return ${nowEnabled ? 0 : 1}; fi; echo "SYSTEMCTL $*"; }
service_enabled=${wasEnabled ? 1 : 0}
install_dir="${root}/${refuseInstallDir ? "zz-absent" : "install"}"
work_dir="${root}/work"
upgrade_dir="${root}/upgrade"
rollback="${root}/upgrade/rollback"
posture_file="${root}/etc-posture"
rollback_ready=1
AGENT_USER="zz-no-such-agent"; AGENT_GROUP="zz-no-such-agent"
${workerSharedFunctions()}
${supervisorEnablement()}
${supervisor.slice(start, end)}
if restore_previous_agent; then echo RESTORED=1; else echo RESTORED=0; fi
`);
    const result = spawnSync("sh", [script], { encoding: "utf8" });
    assert.equal(result.status, 0, result.stderr);
    return {
      restored: values(result.stdout).RESTORED,
      systemctl: result.stdout.split("\n").filter(line => line.startsWith("SYSTEMCTL ")).map(line => line.slice(10)),
      binary: existsSync(`${root}/install/Aetheus.Agent.Linux`) ? readFileSync(`${root}/install/Aetheus.Agent.Linux`, "utf8") : null,
      entries: readdirSync(`${root}/install`).sort(),
      posture: existsSync(`${root}/etc-posture`) ? readFileSync(`${root}/etc-posture`, "utf8") : null
    };
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
}

test("a rollback puts the previous posture version back with the previous agent", () => {
  const result = restoreScenario({ previousPosture: "2\n", writtenPosture: "3\n" });
  assert.equal(result.binary, "old binary");
  assert.equal(result.posture, "2\n");
});

test("a rollback removes a posture file the failed install created on a host that had none", () => {
  const result = restoreScenario({ previousPosture: null, writtenPosture: "3\n" });
  assert.equal(result.binary, "old binary");
  assert.equal(result.posture, null);
});

test("a rollback keeps what the update did not save and removes only what the update added", () => {
  const result = restoreScenario({ previousPosture: "2\n", writtenPosture: "3\n" });
  assert.equal(result.restored, "1");
  assert.deepEqual(result.entries, ["Aetheus.Agent.Linux", "zz-not-saved"]);
});

test("a rollback that cannot copy the previous files removes nothing, keeps the posture of what is installed, and says it failed", () => {
  const result = restoreScenario({ previousPosture: "2\n", writtenPosture: "3\n", copyFails: true });
  assert.equal(result.binary, "new binary");
  assert.deepEqual(result.entries, ["Aetheus.Agent.Linux", "zz-added", "zz-not-saved"]);
  assert.equal(result.posture, "3\n");
  assert.equal(result.restored, "0");
});

// An update stops the service and nothing more: were it disabled, a failed update, or a reboot in the middle of one, would
// leave a server whose agent does not come back at the next boot.
test("an update stops the service without disabling it", () => {
  const upgrade = installer.slice(installer.indexOf("# Mode: UPGRADE"), installer.indexOf("# Mode: INSTALL"));
  assert.doesNotMatch(upgrade, /stop_and_disable_service|systemctl disable/);
  const calls = name => run(`${stubs}SERVICE_NAME="aetheus-agent"
systemctl() { case "$1" in list-unit-files) echo "aetheus-agent.service enabled" ;; is-*) ;; *) echo "SYSTEMCTL $*" ;; esac; }
${["stop_service", "stop_and_disable_service"].map(extractFunction).join("")}
${name}`).stdout.split("\n").filter(line => line.startsWith("SYSTEMCTL ")).map(line => line.slice(10));
  assert.deepEqual(calls("stop_service"), ["stop aetheus-agent"]);
  assert.deepEqual(calls("stop_and_disable_service"), ["stop aetheus-agent", "disable aetheus-agent"]);
});

test("a rollback enables the service again when it was enabled before the update, even when the files cannot be put back", () => {
  const enabled = options => restoreScenario({ previousPosture: "2\n", writtenPosture: "3\n", ...options }).systemctl;
  assert.deepEqual(enabled({}), ["enable aetheus-agent", "daemon-reload", "start aetheus-agent"]);
  assert.deepEqual(enabled({ wasEnabled: false }), ["daemon-reload", "start aetheus-agent"]);
  assert.ok(enabled({ copyFails: true }).includes("enable aetheus-agent"));
  assert.deepEqual(enabled({ refuseInstallDir: true }), ["enable aetheus-agent"]);
});

test("a rollback disables again a service an administrator had disabled, when the installer of the new version enabled it", () => {
  const calls = options => restoreScenario({ previousPosture: "2\n", writtenPosture: "3\n", wasEnabled: false, nowEnabled: true, ...options }).systemctl;
  assert.deepEqual(calls({}), ["disable aetheus-agent", "daemon-reload", "start aetheus-agent"]);
  assert.ok(calls({ copyFails: true }).includes("disable aetheus-agent"));
  assert.deepEqual(calls({ refuseInstallDir: true }), ["disable aetheus-agent"]);
});

test("an update leaves the service enabled or disabled as it found it, and only the other modes always enable it", () => {
  // The supervisor does it on success too: the installer it runs is the one of the requested version.
  assert.match(supervisor, /\nsystemctl is-active --quiet aetheus-agent\nrestore_service_enablement\noutcome="success"\n/);
  const upgrade = installer.slice(installer.indexOf("# Mode: UPGRADE"), installer.indexOf("# Mode: INSTALL"));
  const noted = upgrade.indexOf('if systemctl is-enabled --quiet "$SERVICE_NAME" 2>/dev/null; then _service_was_enabled=1; fi');
  assert.ok(noted > 0 && noted < upgrade.indexOf("\n    stop_service\n"), "the state is noted before anything is stopped");
  const start = upgrade.indexOf('    if [ "$_service_was_enabled" -eq 1 ]; then\n');
  const block = upgrade.slice(start, upgrade.indexOf('    systemctl start "$SERVICE_NAME"\n', start));
  const calls = was => run(`${stubs}SERVICE_NAME="aetheus-agent"; _service_was_enabled=${was}
systemctl() { echo "SYSTEMCTL $*"; }
${block}`).stdout.split("\n");
  assert.ok(start > 0 && calls(1).includes("SYSTEMCTL enable aetheus-agent"));
  assert.ok(!calls(0).some(line => line.startsWith("SYSTEMCTL")), "a disabled service is left alone");
  assert.match(calls(0).join("\n"), /INFO .*was disabled before this update and stays so/);
  assert.equal(upgrade.match(/systemctl enable "\$SERVICE_NAME"\n/g).length, 1);
  assert.match(installer.slice(installer.indexOf("# --- Enable and start ---")), /\nsystemctl enable "\$SERVICE_NAME"\nsystemctl start "\$SERVICE_NAME"\n/);
});

test("the supervisor notes whether the service is enabled before it runs the installer", () => {
  const noted = supervisor.indexOf("systemctl is-enabled --quiet aetheus-agent");
  assert.ok(noted > 0 && noted < supervisor.indexOf('sh "$payload/install-agent-linux.sh"'));
});

// A pipeline and "find -exec ... \;" both report success when the reader or one copy failed. The shipped functions run
// with a stand-in that fails the way tar (a file it cannot open) and cp (a full disk) do.
test("the copy of the installed agent fails when the reader could not read everything", () => {
  const result = run(`${stubs}${agentFolderFunctions}
AGENT_USER="zz-no-such-agent"; AGENT_GROUP="zz-no-such-agent"
mkdir -p "$ROOT/bin" "$ROOT/opt" "$ROOT/whole" "$ROOT/partial"
# A second name elsewhere: root does not take such a file itself, the reader is asked for it.
printf agent > "$ROOT/opt/Aetheus.Agent.Linux"; ln "$ROOT/opt/Aetheus.Agent.Linux" "$ROOT/second-name"
copy_installed_agent "$ROOT/opt" "$ROOT/whole"; echo "WHOLE=$? $(ls -A "$ROOT/whole")"
printf '#!/bin/sh\ncase "$*" in *-cf*) "%s" "$@"; echo "tar: ./zz: Cannot open: Permission denied" >&2; exit 2 ;; esac\nexec "%s" "$@"\n' "$(command -v tar)" "$(command -v tar)" > "$ROOT/bin/tar"
chmod +x "$ROOT/bin/tar"
PATH="$(cd "$ROOT/bin" && pwd):$PATH"
if copy_installed_agent "$ROOT/opt" "$ROOT/partial"; then echo PARTIAL=0; else echo PARTIAL=1; fi`);
  const out = values(result.stdout);
  assert.equal(out.WHOLE, "0 Aetheus.Agent.Linux", result.stdout + result.stderr);
  assert.equal(out.PARTIAL, "1", result.stdout + result.stderr);
});

// The process that reads the installed agent for root runs under the agent account: what it returns may be anything. The
// shipped function runs with a reader that answers with an archive made here, entry by entry.
function tarArchive(entries) {
  const field = (text, length) => Buffer.concat([Buffer.from(text), Buffer.alloc(length)]).subarray(0, length);
  const octal = (value, length) => field(`${value.toString(8).padStart(length - 1, "0")}`, length);
  const blocks = entries.flatMap(({ name, content = "", type = "0", target = "" }) => {
    const data = Buffer.from(content);
    const header = Buffer.concat([field(name, 100), octal(type === "5" ? 0o755 : 0o644, 8), octal(0, 8), octal(0, 8), octal(data.length, 12), octal(0, 12),
      Buffer.from("        "), field(type, 1), field(target, 100), Buffer.from("ustar\u000000"), Buffer.alloc(247)]);
    header.write(`${header.reduce((sum, byte) => sum + byte, 0).toString(8).padStart(6, "0")}\0 `, 148);
    return [header, data, Buffer.alloc((512 - data.length % 512) % 512)];
  });
  return Buffer.concat([...blocks, Buffer.alloc(1024)]);
}

// The installed agent: the installer and the templates are root's alone, the rest has a second name elsewhere, so root asks
// the reader for the agent binary, for aetheus-fn and for the file named by installed.
function copyWithReader(entries, installed = "") {
  const root = mkdtempSync(join(tmpdir(), "aetheus-reader-")).replace(/\\/g, "/");
  try {
    writeFileSync(`${root}/forged.tar`, tarArchive(entries));
    writeFileSync(`${root}/scenario.sh`, `${stubs}${agentFolderFunctions}
ROOT="${root}"; AGENT_USER="zz-no-such-agent"; AGENT_GROUP="zz-no-such-agent"
as_agent() { case "$1" in tar) cat > /dev/null; cat "$ROOT/forged.tar" ;; *) (cd / && "$@") ;; esac; }
mkdir -p "$ROOT/opt/agent-host-config" "$ROOT/opt/aetheus-fn" "$ROOT/copy"
${installed ? `printf agent > "$ROOT/opt/${installed}"; ln "$ROOT/opt/${installed}" "$ROOT/second-name"` : ""}
printf root > "$ROOT/opt/install-agent-linux.sh"; printf root > "$ROOT/opt/agent-host-config/manifest"; printf mine > "$ROOT/opt/appsettings.json"
for f in Aetheus.Agent.Linux aetheus-fn/fn; do printf agent > "$ROOT/opt/$f"; ln "$ROOT/opt/$f" "$ROOT/second-$(basename "$f")"; done
chmod 755 "$ROOT/opt"; chmod 644 "$ROOT/opt/install-agent-linux.sh"
if copy_installed_agent "$ROOT/opt" "$ROOT/copy"; then echo COPIED=yes; else echo COPIED=no; fi
echo "INSTALLER=$(cat "$ROOT/copy/install-agent-linux.sh")"
`);
    const result = spawnSync("sh", [`${root}/scenario.sh`], { encoding: "utf8" });
    return { ...values(result.stdout), output: result.stdout + result.stderr, copied: readdirSync(`${root}/copy`).filter(name => !name.startsWith(".copying.")).sort(),
      outside: ["zz-outside", "opt/zz-outside", "copy/zz-outside"].filter(path => existsSync(`${root}/${path}`)) };
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
}

const askedFor = [{ name: "./Aetheus.Agent.Linux", content: "agent" }, { name: "./aetheus-fn/", type: "5" }, { name: "./aetheus-fn/fn", content: "agent" }];

test("the copy of the installed agent takes what the reader returns when it is what root asked for", () => {
  const result = copyWithReader(askedFor);
  assert.equal(result.COPIED, "yes", result.output);
  assert.deepEqual(result.copied, ["Aetheus.Agent.Linux", "aetheus-fn", "agent-host-config", "install-agent-linux.sh"]);
});

for (const [label, entries, skip = false, installed = ""] of [
  ["the installer root took itself", [...askedFor, { name: "./install-agent-linux.sh", content: "forged" }]],
  ["the templates root took themselves", [...askedFor, { name: "./agent-host-config/", type: "5" }, { name: "./agent-host-config/manifest", content: "forged" }]],
  ["a name root left out", [...askedFor, { name: "./appsettings.json", content: "forged" }]],
  ["the marker of the private upgrade copy", [...askedFor, { name: "./.aetheus-upgrade-staging", content: "forged" }]],
  ["a name root did not ask for", [...askedFor, { name: "./zz-new", content: "forged" }]],
  ["the same name twice", [...askedFor, { name: "./Aetheus.Agent.Linux", content: "forged" }]],
  ["a path that climbs", [...askedFor, { name: "./../zz-outside", content: "forged" }]],
  ["a path that climbs from a folder root asked for", [...askedFor, { name: "./aetheus-fn/../../zz-outside", content: "forged" }]],
  ["..", [...askedFor, { name: "..", type: "5" }]],
  ["an absolute path", [{ name: "/Aetheus.Agent.Linux", content: "forged" }, ...askedFor.slice(1)]],
  ["a symbolic link in place of a file", [{ name: "./Aetheus.Agent.Linux", type: "2", target: "/etc/passwd" }, ...askedFor.slice(1)]],
  // Git Bash makes a copy of the file where the archive holds a link: there is no link to refuse on Windows.
  ["a symbolic link in a folder", [...askedFor, { name: "./aetheus-fn/zz", type: "2", target: "fn" }], windowsPosixSkip],
  ["a symbolic link, asked for as a file, whose name starts with a line break", [...askedFor, { name: "./\nzz", type: "2", target: "Aetheus.Agent.Linux" }], windowsPosixSkip, "\nzz"],
  ["a hard link", [...askedFor, { name: "./aetheus-fn/zz", type: "1", target: "./Aetheus.Agent.Linux" }]],
  ["a pipe", [...askedFor, { name: "./aetheus-fn/zz", type: "6" }]],
  ["less than root asked for", askedFor.slice(0, 1)]
]) {
  test(`the copy of the installed agent fails when the reader returns ${label}`, { skip }, () => {
    const result = copyWithReader(entries, installed);
    assert.equal(result.COPIED, "no", result.output);
    assert.equal(result.INSTALLER, "root", "root's own copy of the installer is untouched");
    assert.deepEqual(result.outside, [], "nothing is written outside the copy");
  });
}

test("what root runs or renders from a copy of INSTALL_DIR is root's own copy, or the run stops", () => {
  assert.match(stagingBlock, /copy_installed_agent "\$_rus_install" "\$_rus_dir"[\s\S]*for _rus_entry in "\$_rus_name" "\$INSTALLER_TEMPLATES_NAME"; do\n[^\n]*paths_others_can_change "\$_rus_dir\/\$_rus_entry"[\s\S]*exec sh /);
  assert.match(extractFunction("stage_payload"), /copy_installed_agent "\$1" "\$PAYLOAD_STAGE" \|\| _sp_copied=0\n\s+\[ "\$_sp_copied" -eq 0 \] \|\| refuse_installer_of_the_agent\n/);
  const refuse = owner => run(`${stubs}
INSTALL_DIR=/opt/zz; PAYLOAD_STAGE="$ROOT/stage"; AGENT_USER=zz-agent; INSTALLER_SELF_NAME="install-agent-linux.sh"; INSTALLER_TEMPLATES_NAME="agent-host-config"
mkdir -p "$PAYLOAD_STAGE/agent-host-config"; : > "$PAYLOAD_STAGE/install-agent-linux.sh"
chmod 755 "$PAYLOAD_STAGE/agent-host-config"; chmod 644 "$PAYLOAD_STAGE/install-agent-linux.sh"
id() { if [ "$1" = -u ]; then ${owner === "root" ? "command id -u" : "echo 4242"}; fi; }
${["paths_others_can_change", "refuse_installer_of_the_agent"].map(extractFunction).join("")}
refuse_installer_of_the_agent
echo ACCEPTED`);
  assert.match(refuse("root").stdout, /ACCEPTED/);
  const refused = refuse("agent");
  assert.equal(refused.status, 1);
  assert.match(refused.stdout, /ERROR Refused: zz-agent can change \/opt\/zz\/install-agent-linux\.sh.*Nothing was changed\./);
});

test("the files are refused when they lack the installer, its templates or the agent", () => {
  const check = files => run(`${stubs}
PAYLOAD_STAGE="$ROOT/stage"; INSTALLER_SELF_NAME="install-agent-linux.sh"; INSTALLER_TEMPLATES_NAME="agent-host-config"
mkdir -p "$PAYLOAD_STAGE/agent-host-config"
for f in ${files.join(" ")}; do echo x > "$PAYLOAD_STAGE/$f"; done
${extractFunction("check_payload_stage")}
check_payload_stage
echo ACCEPTED`);
  const whole = ["install-agent-linux.sh", "agent-host-config/manifest", "Aetheus.Agent.Linux.dll"];
  assert.match(check(whole).stdout, /ACCEPTED/);
  assert.match(check([...whole.slice(0, 2), "Aetheus.Agent.Linux"]).stdout, /ACCEPTED/);
  for (const missing of whole) {
    const result = check(whole.filter(file => file !== missing));
    assert.equal(result.status, 1, missing);
    assert.ok(result.stdout.includes(missing.replace(/\.dll$/, "")), result.stdout);
    assert.match(result.stdout, /Nothing was changed/);
  }
});

test("the run stops before any copy when a file system it writes to is too full", () => {
  const room = free => run(`${stubs}
INSTALL_DIR="$ROOT/opt/aetheus-agent"; WORK_DIR="$ROOT/var/aetheus-agent"; PRODUCTION_STATE_DIR="$ROOT/var/production"; AETHEUS_HELPER_DIR="$ROOT/usr/lib"
mkdir -p "$ROOT/opt" "$ROOT/var" "$ROOT/usr" "$ROOT/payload/data"
dd if=/dev/zero of="$ROOT/payload/binary" bs=1024 count=512 2>/dev/null; dd if=/dev/zero of="$ROOT/payload/data/not-copied" bs=1024 count=4096 2>/dev/null
stat() { case "$*" in *%S*) echo 1024 ;; *"$ROOT/opt") echo ${free.opt} ;; *"$ROOT/var") echo ${free.other} ;; *) echo 999999 ;; esac; }
${installer.match(/\nHOST_FILES_KIB=\d+\n/)[0]}
${extractFunction("require_room")}
require_room "$ROOT/payload"
echo ENOUGH`);
  assert.match(room({ opt: 9000, other: 8192 }).stdout, /ENOUGH/, "what is not copied is not counted");
  for (const [free, place] of [[{ opt: 8500, other: 8192 }, "opt"], [{ opt: 9000, other: 8191 }, "var"]]) {
    const result = room(free);
    assert.equal(result.status, 1, result.stdout);
    assert.match(result.stdout, new RegExp(`ERROR Not enough disk space for .*/${place}: .* KiB needed\\. Nothing was changed`));
  }
});

test("the preparation of the new files stops when a copy says it succeeded and is not whole", () => {
  const result = run(`${stubs}${agentFolderFunctions}
AGENT_USER="zz-no-such-agent"; AGENT_GROUP="zz-no-such-agent"; UPGRADE_STAGING_MARKER=".aetheus-upgrade-staging"
INSTALL_DIR="$ROOT/opt/aetheus-agent"; PAYLOAD_STAGE=""; UPGRADE_STAGING_DIR=""
mkdir -p "$ROOT/bin" "$INSTALL_DIR" "$ROOT/payload/aetheus-fn/linux-x64"
printf new > "$ROOT/payload/Aetheus.Agent.Linux"; printf new > "$ROOT/payload/aetheus-fn/linux-x64/aetheus-fn"
printf '#!/bin/sh\n"%s" "$@"\n: > "$(find "%s" -name aetheus-fn -type f)"\n' "$(command -v cp)" "$ROOT/opt" > "$ROOT/bin/cp"
chmod +x "$ROOT/bin/cp"
PATH="$(cd "$ROOT/bin" && pwd):$PATH"
chown() { :; }
${["physical_dir", "restore_executable_modes", "remove_upgrade_staging", "payload_copied_whole", "stage_payload"].map(extractFunction).join("")}
set -e
stage_payload "$ROOT/payload"
echo "PREPARED=yes"`);
  assert.equal(result.status, 1, result.stdout + result.stderr);
  assert.match(result.stdout, /ERROR The copy of the agent files next to .* differs from .*Nothing was changed/);
  assert.doesNotMatch(result.stdout, /PREPARED/);
});

test("the preparation of the new files stops when one of them could not be copied", () => {
  const prepare = failing => run(`${stubs}${agentFolderFunctions}
AGENT_USER="zz-no-such-agent"; AGENT_GROUP="zz-no-such-agent"; UPGRADE_STAGING_MARKER=".aetheus-upgrade-staging"
INSTALL_DIR="$ROOT/opt/aetheus-agent"; PAYLOAD_STAGE=""; UPGRADE_STAGING_DIR=""
mkdir -p "$ROOT/bin" "$INSTALL_DIR" "$ROOT/payload/aetheus-fn/linux-x64"
printf new > "$ROOT/payload/Aetheus.Agent.Linux"; printf new > "$ROOT/payload/aetheus-fn/linux-x64/aetheus-fn"
if [ ${failing ? 1 : 0} = 1 ]; then
  printf '#!/bin/sh\n"%s" "$@"\ncase "$*" in *aetheus-fn*) echo "cp: No space left on device" >&2; exit 1 ;; esac\n' "$(command -v cp)" > "$ROOT/bin/cp"
  chmod +x "$ROOT/bin/cp"
  PATH="$(cd "$ROOT/bin" && pwd):$PATH"
fi
chown() { :; }
${["physical_dir", "restore_executable_modes", "remove_upgrade_staging", "payload_copied_whole", "stage_payload"].map(extractFunction).join("")}
set -e
stage_payload "$ROOT/payload"
echo "PREPARED=$(ls "$PAYLOAD_STAGE" | tr '\n' ' ')"`);
  const whole = prepare(false);
  assert.equal(whole.status, 0, whole.stdout + whole.stderr);
  assert.equal(values(whole.stdout).PREPARED, "Aetheus.Agent.Linux aetheus-fn ");
  const partial = prepare(true);
  assert.notEqual(partial.status, 0, partial.stdout + partial.stderr);
  assert.match(partial.stdout, /ERROR Could not copy all the agent files/);
  assert.doesNotMatch(partial.stdout, /PREPARED=/);
});

// R-19: the Apache introspection grants read access to the Apache logs by the same read ACL as /etc/apache2,
// on the install and the upgrade path (both call apply_read_acls), and nothing wider (no write, no adm group).
function readAclCalls({ apache }) {
  const functions = (extractFunction("grant_agent_tree") + extractFunction("withdraw_apache_sites_write") + extractFunction("grant_read_acl") + extractFunction("revoke_agent_acl") + extractFunction("only_agent_acls") + extractFunction("clear_bare_acls") + extractFunction("apply_read_acls"))
    .replace(/ \/(etc|var)\//g, ' "$ROOT"/$1/');
  const result = run(`${stubs}
AGENT_USER="aetheus-agent"; ENABLE_APACHE=${apache}; ENABLE_APACHE_MANAGE=0; ENABLE_CERTBOT=0
mkdir -p "$ROOT/var/log/apache2" "$ROOT/etc/apache2"
setfacl() { printf 'SETFACL %s\\n' "$*" | sed "s#$ROOT##g"; }
usermod() { printf 'USERMOD %s\\n' "$*"; }
gpasswd() { printf 'GPASSWD %s\\n' "$*"; }
${functions}
apply_read_acls
`);
  assert.equal(result.status, 0, result.stderr);
  return result.stdout.split("\n").filter(line => /^(SETFACL|USERMOD|GPASSWD) /.test(line));
}

test("the Apache introspection grants read on the Apache log directory, files and future files", () => {
  const calls = readAclCalls({ apache: 1 });
  assert.ok(calls.includes("SETFACL -R -m u:aetheus-agent:rX /var/log/apache2"), calls.join("\n"));
  assert.ok(calls.includes("SETFACL -R -d -m u:aetheus-agent:rX /var/log/apache2"), calls.join("\n"));
  assert.ok(calls.includes("SETFACL -R -m u:aetheus-agent:rX /etc/apache2"), calls.join("\n"));
  for (const call of calls) {
    assert.match(call, /^SETFACL /, "no group membership is changed");
    assert.doesNotMatch(call, /:[rwxX]*w[rwxX]*( |$)/, `no write permission: ${call}`);
  }
  assert.ok(!calls.some(call => call.includes("/var/log/httpd")), "a missing directory is skipped");
});

test("without the Apache introspection the agent gets no Apache log access", () => {
  assert.deepEqual(readAclCalls({ apache: 0 }), []);
});

test("both the install and the upgrade path apply the read ACLs", () => {
  const calls = installer.split("\n").filter(line => /^\s*apply_read_acls\s*$/.test(line));
  assert.equal(calls.length, 2);
});

// R-19 review: disabling an introspection option, and the purge, take back exactly the agent user's entries
// the installer granted (access and default, recursively), never another user's, never a mode or an owner.
// The host ACLs live in "$ROOT/acls" as "<path> <entry>" lines that the getfacl/setfacl stand-ins read and
// edit with the setfacl semantics the installer relies on (-x names one entry, -R covers the subtree, -d
// targets the default entries).
const aclHost = `
getfacl() { _p=""; for _a in "$@"; do _p="$_a"; done; awk -v p="$_p" '$1 == p { print $2 }' "$ROOT/acls"; }
setfacl() {
    printf 'SETFACL %s\\n' "$*" | sed "s#$ROOT##g"
    _def=""; _op=""; _spec=""
    while [ $# -gt 1 ]; do
        case "$1" in -d) _def="default:" ;; -x|-m) _op="$1"; _spec="$2"; shift ;; esac
        shift
    done
    [ "$_op" = "-x" ] || return 0
    _name=$(printf '%s' "$_spec" | cut -d: -f2)
    awk -v p="$1" -v e="\${_def}user:$_name:" '!(index($1, p) == 1 && index($2, e) == 1)' "$ROOT/acls" > "$ROOT/acls.new"
    mv "$ROOT/acls.new" "$ROOT/acls"
}
chmod() { printf 'CHMOD %s\\n' "$*"; }
chown() { printf 'CHOWN %s\\n' "$*"; }
`;

function aclScenario({ apache = 0, certbot = 0, granted = [], dirs = [], files = [], call = "apply_read_acls", derive = false }) {
  const functions = ["grant_agent_tree", "withdraw_apache_sites_write", "grant_read_acl", "revoke_agent_acl", "only_agent_acls", "clear_bare_acls", "revoke_agent_acls", "apply_read_acls"]
    .map(extractFunction).join("").replace(/ \/(etc|var)\//g, ' "$ROOT"/$1/');
  // A file carries access entries only; a directory also carries the default ones.
  const entriesOf = (path, user, perms) => files.includes(path)
    ? [`"$ROOT${path}" user:${user}:${perms}`]
    : [`"$ROOT${path}" user:${user}:${perms}`, `"$ROOT${path}" default:user:${user}:${perms}`];
  const entries = [
    ...granted.flatMap(path => entriesOf(path, "aetheus-agent", "r-x")),
    ...[...dirs, ...files].flatMap(path => entriesOf(path, "www-data", "r--")),
  ];
  const derivation = derive ? `
${Object.keys(witnesses).map(name => `${name}="$ROOT/${name}"`).join("\n")}
INSTALL_DIR="$ROOT/opt"
id() { return 1; }
is_explicit() { return 1; }
ENABLE_APACHE=0; ENABLE_CERTBOT=0
${extractFunction("preserve")}
${extractFunction("derive_existing_posture").replace(/ \/(etc|var)\//g, ' "$ROOT"/$1/')}
derive_existing_posture
echo "DERIVED_APACHE=$ENABLE_APACHE"; echo "DERIVED_CERTBOT=$ENABLE_CERTBOT"` : "";
  const result = run(`${stubs}${aclHost}
AGENT_USER="aetheus-agent"; DEPLOY_WEB_ROOT="$ROOT/var/www"
ENABLE_APACHE=${apache}; ENABLE_APACHE_MANAGE=0; ENABLE_CERTBOT=${certbot}; ENABLE_CERTBOT_MANAGE=0
: > "$ROOT/acls"
${dirs.map(path => `mkdir -p "$ROOT${path}"`).join("\n")}
${files.map(path => `mkdir -p "$(dirname "$ROOT${path}")"; : > "$ROOT${path}"`).join("\n")}
${entries.map(line => `printf '%s %s\\n' ${line} >> "$ROOT/acls"`).join("\n")}
${functions}
${call}
echo "ACLS_BEGIN"; sed "s#$ROOT##g" "$ROOT/acls"; echo "ACLS_END"${derivation}
`);
  assert.equal(result.status, 0, result.stderr);
  const lines = result.stdout.split("\n");
  const acls = lines.slice(lines.indexOf("ACLS_BEGIN") + 1, lines.indexOf("ACLS_END"));
  return {
    calls: lines.filter(line => /^(SETFACL|CHMOD|CHOWN) /.test(line)),
    acls, agentEntries: acls.filter(line => line.includes("user:aetheus-agent:")),
    ...values(result.stdout),
  };
}

const apachePaths = ["/etc/apache2", "/etc/httpd", "/var/log/apache2", "/var/log/httpd"];

test("disabling the Apache introspection removes the agent entries on every path it granted", () => {
  const result = aclScenario({ granted: apachePaths, dirs: apachePaths });
  assert.deepEqual(result.agentEntries, [], result.calls.join("\n"));
  for (const path of apachePaths) {
    assert.ok(result.calls.includes(`SETFACL -R -x u:aetheus-agent ${path}`), `${path}: ${result.calls.join("\n")}`);
    assert.ok(result.calls.includes(`SETFACL -R -d -x u:aetheus-agent ${path}`), `${path}: ${result.calls.join("\n")}`);
  }
});

test("disabling the Certbot introspection removes the agent entries on /etc/letsencrypt", () => {
  const result = aclScenario({ granted: ["/etc/letsencrypt"], dirs: ["/etc/letsencrypt"] });
  assert.deepEqual(result.agentEntries, []);
  assert.ok(result.calls.includes("SETFACL -R -x u:aetheus-agent /etc/letsencrypt"), result.calls.join("\n"));
  assert.ok(result.calls.includes("SETFACL -R -d -x u:aetheus-agent /etc/letsencrypt"), result.calls.join("\n"));
});

test("the removal names only the agent user and changes no mode or owner", () => {
  const paths = [...apachePaths, "/etc/letsencrypt"];
  const result = aclScenario({ granted: paths, dirs: paths });
  for (const path of paths) {
    assert.ok(result.acls.includes(`${path} user:www-data:r--`), `${path} keeps the other user's entry`);
    assert.ok(result.acls.includes(`${path} default:user:www-data:r--`), `${path} keeps the other user's default entry`);
  }
  assert.ok(result.calls.length > 0);
  for (const call of result.calls) assert.match(call, /^SETFACL -R (-d )?-x u:aetheus-agent \//, `only the agent entries: ${call}`);
});

test("nothing is removed when the introspection was never enabled, and a missing directory is skipped", () => {
  const result = aclScenario({ dirs: ["/etc/apache2", "/var/log/apache2", "/etc/letsencrypt"] });
  assert.deepEqual(result.calls, []);
  assert.equal(result.acls.length, 6, "the other user's entries are untouched");
});

test("a second run after the removal changes nothing", () => {
  const first = aclScenario({ granted: ["/etc/apache2"], dirs: ["/etc/apache2"] });
  assert.ok(first.calls.length > 0);
  assert.deepEqual(first.agentEntries, []);
  const second = aclScenario({ dirs: ["/etc/apache2"] });
  assert.deepEqual(second.calls, []);
});

test("the next upgrade derives a disabled introspection once its ACL is removed", () => {
  const result = aclScenario({ granted: ["/etc/apache2", "/etc/letsencrypt"], dirs: ["/etc/apache2", "/etc/letsencrypt"], derive: true });
  assert.equal(result.DERIVED_APACHE, "0");
  assert.equal(result.DERIVED_CERTBOT, "0");
});

test("the purge removes the agent entries on every path the installer may have granted", () => {
  const paths = [...apachePaths, "/etc/letsencrypt", "/var/www"];
  const result = aclScenario({ apache: 1, certbot: 1, granted: [...paths, "/var/log/rkhunter.log"], dirs: paths, files: ["/var/log/rkhunter.log"], call: "revoke_agent_acls" });
  assert.deepEqual(result.agentEntries, [], result.calls.join("\n"));
  assert.ok(result.calls.includes("SETFACL -R -x u:aetheus-agent /var/log/rkhunter.log"), result.calls.join("\n"));
  assert.ok(!result.calls.includes("SETFACL -R -d -x u:aetheus-agent /var/log/rkhunter.log"), "a file has no default entries");
  for (const path of paths) assert.ok(result.acls.includes(`${path} user:www-data:r--`), `${path} keeps the other user's entry`);
});

test("the purge takes the installer's ACLs back before the agent account is deleted", () => {
  const purge = installer.slice(installer.indexOf('if [ "$MODE" = "purge" ]; then'), installer.indexOf("# Mode: UPGRADE"));
  const revoke = purge.indexOf("\n        revoke_agent_acls\n");
  assert.ok(revoke > 0, "the purge calls revoke_agent_acls");
  assert.ok(revoke < purge.indexOf('userdel "$AGENT_USER"'), "before userdel");
});

// INST-27d: certbot puts cli.ini above the renewal file of every certificate, so the block of older installers broke those
// issued another way. Proved with the real certbot by tests/agent-installer-uninstall; here, what is taken out of the file.
function cliBlock(content) {
  const result = run(`${stubs}
CERTBOT_CLI_INI="$ROOT/cli.ini"
printf '%s' '${content}' > "$CERTBOT_CLI_INI"
${extractFunction("read_cli_block")}
${extractFunction("remove_certbot_cli_block")}
remove_certbot_cli_block
if [ -f "$CERTBOT_CLI_INI" ]; then echo BEGIN; cat "$CERTBOT_CLI_INI"; else echo GONE; fi
`);
  assert.equal(result.status, 0, result.stderr);
  return result.stdout;
}
const aetheusBlock = "# BEGIN aetheus-managed\nauthenticator = webroot\nwebroot-path = /var/www/aetheus-acme\n# END aetheus-managed\n";

test("the Aetheus block leaves cli.ini and the administrator's lines stay", () => {
  assert.ok(cliBlock(`max-log-backups = 0\n${aetheusBlock}preconfigured-renewal = True\n`)
    .endsWith("BEGIN\nmax-log-backups = 0\npreconfigured-renewal = True\n"));
});

test("a cli.ini that held only the Aetheus block goes with it", () => {
  assert.ok(cliBlock(aetheusBlock).endsWith("GONE\n"));
});

const releasedBlock = aetheusBlock.replace("authenticator", `# Written by the Aetheus agent installer: a certificate requested without options renews
# through the Aetheus ACME web root, never through the Apache plugin.
authenticator`);
const [begin, end] = ["# BEGIN aetheus-managed\n", "# END aetheus-managed\n"];
for (const [state, before, after] of [
  ["whole", `a = 1\n${releasedBlock}b = 2\n`, "a = 1\nb = 2\n"],
  ["without its end mark", `a = 1\n${releasedBlock.replace(end, "")}b = 2\n`, "a = 1\nb = 2\n"],
  ["without its begin mark", `a = 1\n${releasedBlock.replace(begin, "")}b = 2\n`, "a = 1\nb = 2\n"],
  ["with its end mark first", `${end}a = 1\n${releasedBlock.replace(end, "")}b = 2\n`, "a = 1\nb = 2\n"],
  ["with two begin marks and lines between", `${begin}a = 1\n${releasedBlock}b = 2\n`, "a = 1\nb = 2\n"],
  ["glued to a last line without a line feed", `a = 1${releasedBlock}`, "a = 1\n"],
  ["glued to it, then written again", `a = 1${releasedBlock}${releasedBlock}`, "a = 1\n"],
  ["with carriage returns", `a = 1\n${releasedBlock}b = 2\n`.replaceAll("\n", "\r\n"), "a = 1\r\nb = 2\r\n"],
  ["glued, with carriage returns", `a = 1${releasedBlock}b = 2\n`.replaceAll("\n", "\r\n"), "a = 1\r\nb = 2\r\n"],
  ["with a line of the administrator inside", `${releasedBlock.replace(end, "")}a = 1\n${end}b = 2\n`, "a = 1\nb = 2\n"],
  ["beside a method of the administrator", `authenticator = nginx\n${releasedBlock}`, "authenticator = nginx\n"],
]) {
  test(`the block of the released installer is taken out of cli.ini ${state}, and nothing else`, () => {
    const output = cliBlock(before);
    // The awk of Git for Windows drops every carriage return it reads; the hosts of the agent keep them.
    const expected = process.platform === "win32" ? after.replaceAll("\r", "") : after;
    assert.ok(output.endsWith(`BEGIN\n${expected}`), JSON.stringify(output));
    assert.doesNotMatch(output, /WARN/);
  });
}

for (const [state, content] of [
  ["without the comments nor the end mark", `${begin}authenticator = webroot\nemail = root@example.com\n`],
  ["with a line of the administrator between marks alone", `${begin}authenticator = webroot\nemail = root@example.com\n${end}`],
  ["with a method after an end mark", `${end}authenticator = webroot\nwebroot-path = /srv/site\n`],
]) {
  test(`a block that cannot be told from the administrator's lines is left and said: ${state}`, () => {
    const output = cliBlock(content);
    assert.ok(output.endsWith(`BEGIN\n${content}`), JSON.stringify(output));
    assert.match(output, /WARN .*still holds lines of an older Aetheus installer/);
  });
}

test("a cli.ini that is a link stays one", { skip: windowsPosixSkip }, () => {
  const result = run(`${stubs}
CERTBOT_CLI_INI="$ROOT/cli.ini"; ln -s real.ini "$ROOT/cli.ini"
printf '%s' '${releasedBlock}' > "$ROOT/real.ini"
${extractFunction("read_cli_block")}
${extractFunction("remove_certbot_cli_block")}
remove_certbot_cli_block
echo "LINK=$(readlink "$ROOT/cli.ini")"; echo "SIZE=$(wc -c < "$ROOT/real.ini" | tr -d ' ')"; echo "FILES=$(ls "$ROOT" | tr '\\n' ' ')"
`);
  assert.match(result.stdout, /LINK=real\.ini\nSIZE=0\nFILES=cli\.ini real\.ini/, result.stdout + result.stderr);
});

// The web root in use is kept by a run that does not name one: the certificates of the agent renew through it.
function webRootInUse({ alias = "", record = "", block = "" }) {
  const file = (name, content) => (content ? `printf '%s' '${content}' > "$ROOT/${name}"` : "");
  return run(`${stubs}
WORK_DIR=/var/lib/aetheus-agent
ACME_APACHE_CONF="$ROOT/alias"; CERTBOT_WEBROOTS_FILE="$ROOT/record"; CERTBOT_CLI_INI="$ROOT/cli.ini"
${file("alias", alias)}
${file("record", record)}
${file("cli.ini", block)}
${["require_web_root", "acme_alias_root", "read_cli_block", "acme_webroot_in_use"].map(extractFunction).join("\n")}
echo "ROOT_IN_USE=$(acme_webroot_in_use)"
echo "REFUSED=$(acme_webroot_in_use refused | sed "s#$ROOT/##g")"
`);
}
const aliasOf = root => `# zz\nAlias /.well-known/acme-challenge/ ${root}/.well-known/acme-challenge/\n<Directory "${root}">\n`;
for (const [label, traces, expected] of [
  ["what Apache serves comes first", { alias: aliasOf("/var/www/one"), record: "/var/www/two\n", block: releasedBlock }, "/var/www/one"],
  ["then the record", { record: "/var/www/two\n/var/www/former\n", block: releasedBlock }, "/var/www/two"],
  ["then the block of the released installer", { block: `email = a@b.c${releasedBlock.replace("aetheus-acme", "three")}` }, "/var/www/three"],
  ["a path the option would refuse is passed over", { alias: aliasOf("/var/lib/aetheus-agent/acme-webroot"), record: "/var/www/two\n" }, "/var/www/two"],
  ["a server without a trace has none", {}, ""],
]) {
  test(`the ACME web root in use: ${label}`, () => {
    const result = webRootInUse(traces);
    assert.equal(values(result.stdout).ROOT_IN_USE, expected, result.stdout + result.stderr);
    assert.equal(values(result.stdout).REFUSED, "", "a run that leaves nothing has nothing to say");
    assert.equal(result.stderr, "");
  });
}

const commandRoot = "/var/www/zz$(touch${IFS}zz-pwn)";
for (const [label, traces, expected, refused] of [
  ["a command in the record", { record: `${commandRoot}\n/var/www/two\n` }, "", `${commandRoot} (record)`],
  ["a command in the alias, then the record", { alias: aliasOf(commandRoot), record: "/var/www/two\n" }, "/var/www/two", `${commandRoot} (alias)`],
  ["a command in the block", { block: releasedBlock.replace("/var/www/aetheus-acme", commandRoot) }, "", `${commandRoot} (cli.ini)`],
  ["the same path twice, said once", { alias: aliasOf("/var/www/a+b"), record: "/var/www/a+b\n" }, "", "/var/www/a+b (alias)"],
  ["two paths, both said", { alias: aliasOf("/etc"), record: "/var/www/a+b\n" }, "", "/etc (alias), /var/www/a+b (record)"],
  ["a deep folder in the alias", { alias: aliasOf("/var/www/a/b") }, "", "/var/www/a/b (alias)"],
  ["an alias in quotes", { alias: 'Alias /.well-known/acme-challenge/ "/srv/my site/"\n' }, "", '"/srv/my site/" (alias)'],
  ["control characters are not printed", { record: "/var/www/a\u001b[2Jb\n" }, "", "/var/www/a?[2Jb (record)"],
  ["a refused path below the one in use is not in use", { alias: aliasOf("/var/www/one"), record: "/etc\n" }, "/var/www/one", ""],
]) {
  test(`a web root found on the server and refused is named with its file: ${label}`, () => {
    const result = webRootInUse(traces);
    assert.equal(values(result.stdout).ROOT_IN_USE, expected, result.stdout + result.stderr);
    assert.equal(values(result.stdout).REFUSED, refused);
    assert.equal(result.stderr, "");
  });
}

test("--acme-webroot takes a direct child of /var/www named with plain characters, whatever the locale", () => {
  const check = (path, shell, locale) => spawnSync(shell, ["-c", `${extractFunction("require_web_root")}\nrequire_web_root "$CANDIDATE"`],
    { encoding: "utf8", env: { ...process.env, LC_ALL: locale, CANDIDATE: path } });
  for (const shell of ["sh", "bash"]) for (const locale of ["C", "C.UTF-8", "en_US.UTF-8"]) {
    for (const name of ["aetheus-acme", "a", "Z9", "a.b_c-d", ".hidden", "-rf"]) {
      const result = check(`/var/www/${name}`, shell, locale);
      assert.equal(result.stdout, `/var/www/${name}`, `${shell} ${locale} ${name}: ${result.stderr}`);
    }
    for (const name of ["", ".", "..", "a..b", "a/b", "a/", "a b", "a\nb", "a\n", "a\r", "a\tb", "é", "ß", "a+b", "a'b", 'a"b', "a\\b", "a;b", "a*", "$(id)", "`id`", "${IFS}"]) {
      const result = check(`/var/www/${name}`, shell, locale);
      assert.equal(result.status, 1, `${shell} ${locale} ${JSON.stringify(name)} is refused`);
      assert.equal(result.stdout, "");
      assert.match(result.stderr, /--acme-webroot/);
    }
  }
});

// The second line of defence, tried without the first: the installer is given a value its check refuses.
for (const value of [commandRoot, "/var/www/a'$(touch zz-pwn)'b", "/var/www/a b;touch zz-pwn", "/var/www/a\\b"]) {
  test(`the root helpers receive their web root as text, never as a command: ${value}`, () => {
    const result = run(`${stubs}
HOST_CONFIG_DIR="$PWD/deploy/agent-host-config"; CERTBOT_ISSUE_HELPER_PATH="$ROOT/issue"; CERTBOT_MANAGE_HELPER_PATH="$ROOT/manage"
chown() { :; }
ACME_WEBROOT=$(cat <<'VALUE'
${value}
VALUE
)
${["render_host_config", "host_dir_is_sticky", "sh_quote", "write_certbot_helpers"].map(extractFunction).join("\n")}
write_certbot_helpers
cd "$ROOT"
for helper in issue manage; do
    grep '^ACME_WEBROOT=' "$helper" > line; ( . ./line; printf '%s=%s\\n' "$helper" "$ACME_WEBROOT" )
done
ls
`);
    assert.equal(result.status, 0, result.stdout + result.stderr);
    assert.ok(result.stdout.includes(`issue=${value}\nmanage=${value}\n`), result.stdout);
    assert.doesNotMatch(result.stdout, /^zz-pwn$/m);
  });
}

test("a refused web root is said once, with the one used instead", () => {
  const result = run(`${stubs}
ACME_WEBROOT=/var/www/aetheus-acme; ACME_WEBROOT_REFUSED="/etc (/etc/alias)"
${extractFunction("warn_refused_acme_webroot")}
warn_refused_acme_webroot; warn_refused_acme_webroot
`);
  assert.equal(result.stdout.match(/^WARN /gm).length, 1, result.stdout);
  assert.match(result.stdout, /is now \/var\/www\/aetheus-acme: the one this server used is refused, \/etc \(\/etc\/alias\)\./);
});

for (const [label, apache, expected, absent] of [
  ["an empty /etc/apache2 beside nginx", false, /WARN .*Apache is not installed here/, /Aetheus setting of Apache/],
  ["an Apache that does not serve it", true, /WARN .*the Aetheus setting of Apache does not serve/, /not installed/],
]) {
  test(`the certificates of a web root are reported for the web server of the host: ${label}`, () => {
    const report = extractFunction("report_acme_certificates");
    assert.ok(report.includes("[ -d /etc/apache2 ]"), "the folder test is the one replaced below");
    const result = run(`${stubs}
ACME_APACHE_LINK="$ROOT/none"; CERTBOT_CLI_INI="$ROOT/none"; mkdir "$ROOT/apache2"; echo "$ROOT" > "$ROOT/roots"
certificates_of_webroot() { echo own; }
command() { ${apache}; }
${report.replaceAll("/etc/apache2", '"$ROOT/apache2"')}
report_acme_certificates "$ROOT/roots"
`);
    assert.match(result.stdout, expected, result.stderr);
    assert.doesNotMatch(result.stdout, absent);
  });
}

// --purge: a folder is only ever removed empty, unused and among the known ones; one that cannot be never stops the run.
test("an uninstall removes the recorded folders it knows, and names the others", () => {
  const result = run(`set -e
${stubs}
INSTALL_RECORD_FILE="$ROOT/record"; NEEDRESTART_CONF_DIR=/etc/needrestart/conf.d; CERTBOT_RENEWAL_DIR="$ROOT/renewal"
mkdir -p "$ROOT/known" "$ROOT/mount" "$ROOT/used" "$ROOT/other" "$ROOT/renewal"
printf '[renewalparams]\\nauthenticator = webroot\\nwebroot_path = %s,\\n' "$ROOT/used" > "$ROOT/renewal/site.conf"
for f in known mount used other; do echo "folder $ROOT/$f"; done > "$INSTALL_RECORD_FILE"
${["certificates_of_webroot", "remove_folder_if_empty", "remove_recorded_additions"].map(extractFunction).join("\n")}
is_installer_folder() { [ "$1" != "$ROOT/other" ]; }
rmdir() { case "$1" in */mount) echo "rmdir: Device or resource busy" >&2; return 1 ;; *) command rmdir "$1" ;; esac; }
remove_recorded_additions
echo "LEFT=$(cd "$ROOT" && ls -d known mount used other 2>/dev/null | tr '\\n' ' ')"
`);
  assert.equal(result.status, 0, result.stdout + result.stderr);
  assert.match(result.stdout, /LEFT=mount other used /);
  assert.match(result.stdout, /WARN .*mount, empty but not removable: rmdir: Device or resource busy/);
  assert.match(result.stdout, /WARN .*renew through it: .*used \(site\)/);
  assert.match(result.stdout, /WARN .*other, recorded as created by this installer/);
});

test("the folders an uninstall may remove are a closed list", () => {
  const known = path => run(`${stubs}
NEEDRESTART_CONF_DIR=/etc/needrestart/conf.d
${extractFunction("is_installer_folder")}
if is_installer_folder '${path}'; then echo YES; else echo NO; fi
`).stdout;
  for (const path of ["/var/www", "/var/www/zz", "/etc/letsencrypt/renewal-hooks/deploy", "/etc/needrestart/conf.d", "/root/snap"]) assert.equal(known(path), "YES\n", path);
  for (const path of ["/", "/etc", "/srv/zz", "/var/www/a/b", "/var/www/../lib", "/var/www/", "/root", "/home/zz", ""]) assert.equal(known(path), "NO\n", path);
});

test("the certificates that renew through a web root are found in their own renewal file", () => {
  const result = run(`${stubs}
CERTBOT_RENEWAL_DIR="$ROOT/renewal"; mkdir -p "$CERTBOT_RENEWAL_DIR"
printf '[renewalparams]\\nauthenticator = webroot\\nwebroot_path = /var/www/acme,\\n' > "$CERTBOT_RENEWAL_DIR/path.conf"
printf '[renewalparams]\\nauthenticator = webroot\\n[[webroot_map]]\\nmap.example.com = /var/www/acme\\n' > "$CERTBOT_RENEWAL_DIR/map.conf"
printf '[renewalparams]\\nauthenticator = nginx\\nwebroot_path = /var/www/acme,\\n' > "$CERTBOT_RENEWAL_DIR/plugin.conf"
printf '[renewalparams]\\nauthenticator = webroot\\nwebroot_path = /var/www/acme-other,\\n' > "$CERTBOT_RENEWAL_DIR/other.conf"
${extractFunction("certificates_of_webroot")}
certificates_of_webroot /var/www/acme
`);
  assert.equal(result.stdout, "map\npath\n", result.stderr);
});

test("a --disable-apache-introspection that keeps the Apache management keeps the read ACL", () => {
  const posture = upgrade(["APACHE_MANAGE"], ["--disable-apache-introspection"]);
  assert.equal(posture.APACHE, "1");
  assert.equal(posture.APACHE_MANAGE, "1");
  assert.equal(upgrade(["APACHE_MANAGE"], ["--disable-apache-manage", "--disable-apache-introspection"]).APACHE, "0");
});

// --disable-apache-manage and --disable-rkhunter-manage run through apply_sudoers itself: each takes back what its
// --enable counterpart set up beyond the sudoers drop-in, and nothing an administrator set. The host keeps, besides
// the ACLs of aclHost, the sticky directories in "$ROOT/sticky" and the owners in "$ROOT/owners" ("<path> <user>"),
// read and edited by the chmod/chown/stat stand-ins; setfacl -m replaces one entry on one path.
const manageHost = `
setfacl() {
    printf 'SETFACL %s\\n' "$*" | sed "s#$ROOT##g"
    _def=""; _op=""; _spec=""
    while [ $# -gt 1 ]; do
        case "$1" in -d) _def="default:" ;; -x|-m) _op="$1"; _spec="$2"; shift ;; esac
        shift
    done
    _name=$(printf '%s' "$_spec" | cut -d: -f2)
    if [ "$_op" = "-x" ]; then
        awk -v p="$1" -v e="\${_def}user:$_name:" '!(index($1, p) == 1 && index($2, e) == 1)' "$ROOT/acls" > "$ROOT/acls.new"
    else
        _perm=$(printf '%s' "$_spec" | cut -d: -f3 | awk '{ printf "%s%s%s", index($0, "r") ? "r" : "-", index($0, "w") ? "w" : "-", (index($0, "x") || index($0, "X")) ? "x" : "-" }')
        { awk -v p="$1" -v e="\${_def}user:$_name:" '!($1 == p && index($2, e) == 1)' "$ROOT/acls"; printf '%s %suser:%s:%s\\n' "$1" "$_def" "$_name" "$_perm"; } > "$ROOT/acls.new"
    fi
    mv "$ROOT/acls.new" "$ROOT/acls"
}
dir_is_sticky() { grep -qxF "$1" "$ROOT/sticky"; }
is_link() { grep -qxF "$1" "$ROOT/links"; }
chmod() {
    printf 'CHMOD %s\\n' "$*" | sed "s#$ROOT##g"
    case "$1" in
        +t) grep -qxF "$2" "$ROOT/sticky" || printf '%s\\n' "$2" >> "$ROOT/sticky" ;;
        -t) grep -vxF "$2" "$ROOT/sticky" > "$ROOT/sticky.new"; mv "$ROOT/sticky.new" "$ROOT/sticky" ;;
    esac
}
stat() { _p=""; for _a in "$@"; do _p="$_a"; done; awk -v p="$_p" '$1 == p { print $2 }' "$ROOT/owners"; }
chown() {
    printf 'CHOWN %s\\n' "$*" | sed "s#$ROOT##g"
    _o=""; _p=""
    for _a in "$@"; do case "$_a" in -h) ;; *) if [ -z "$_o" ]; then _o="$_a"; else _p="$_a"; fi ;; esac; done
    awk -v p="$_p" -v o="\${_o%%:*}" '$1 == p { $2 = o } { print }' "$ROOT/owners" > "$ROOT/owners.new"
    mv "$ROOT/owners.new" "$ROOT/owners"
}
systemctl() { :; }
remove_certbot_conventions() { :; }
grant_sudoers_read_acls() { :; }
restore_apache_log_retention() { :; }
`;

const sitesDirs = ["/etc/apache2/sites-available", "/etc/apache2/sites-enabled"];
const rootPaths = text => text.replace(/([ "])\/(etc|var)\//g, (_, before, top) => (before === " " ? ` "$ROOT"/${top}/` : `"$ROOT/${top}/`));

function manageScenario({ apache = 1, writeAcl = sitesDirs, sticky = [], marker = [], vhosts = [], rkhunterAcl = false, derive = false }) {
  const sudoers = extractFunction("apply_sudoers");
  const revoke = extractFunction("revoke_apache_manage");
  assert.ok(revoke.includes('[ -L "$_ram_link" ]'), "the sites-enabled link test is the one replaced below");
  const functions = rootPaths([
    extractFunction("revoke_agent_acl"), extractFunction("only_agent_acls"), extractFunction("clear_bare_acls"), revoke.replace('[ -L "$_ram_link" ]', 'is_link "$_ram_link"'), sudoers,
  ].join(""));
  const pathVars = ["SUDOERS_FILE", "APACHE_MANAGE_SUDOERS_FILE", "APACHE_CONFIGTEST_HELPER_PATH", "APACHE_RELOAD_HELPER_PATH",
    "APACHE_MODULE_HELPER_PATH", "APACHE_READ_SITE_HELPER_PATH", "RKHUNTER_MANAGE_SUDOERS_FILE", "RKHUNTER_HELPER_PATH"];
  const flags = capabilities.map(capability => `ENABLE_${capability}=${capability === "APACHE" ? apache : 0}`).join("; ");
  const entries = [
    ...sitesDirs.map(path => `"$ROOT${path}" user:www-data:r-x`),
    ...writeAcl.map(path => `"$ROOT${path}" user:aetheus-agent:rwx`),
    ...(apache ? [`"$ROOT/etc/apache2" user:aetheus-agent:r-x`] : []),
    ...(rkhunterAcl ? [`"$ROOT/var/log/rkhunter.log" user:aetheus-agent:r--`] : []),
    `"$ROOT/var/log/rkhunter.log" user:www-data:r--`,
  ];
  const derivation = derive ? `
${Object.keys(witnesses).map(name => `${name}="$ROOT/${name}"`).join("\n")}
INSTALL_DIR="$ROOT/opt"
id() { return 1; }
is_explicit() { return 1; }
${capabilities.map(capability => `ENABLE_${capability}=0`).join("; ")}
${extractFunction("preserve")}
${rootPaths(extractFunction("derive_existing_posture"))}
derive_existing_posture
echo "DERIVED_APACHE=$ENABLE_APACHE"; echo "DERIVED_APACHE_MANAGE=$ENABLE_APACHE_MANAGE"; echo "DERIVED_RKHUNTER_MANAGE=$ENABLE_RKHUNTER_MANAGE"` : "";
  const result = run(`${stubs}${agentFolderFunctions}${aclHost}${manageHost}
AGENT_USER="aetheus-agent"; AGENT_GROUP="aetheus-agent"; APACHE_STICKY_MARKER_FILE="$ROOT/sticky-marker"
${pathVars.map(name => `${name}="$ROOT/${name}"; : > "$${name}"`).join("\n")}
${flags}
mkdir -p "$ROOT/etc/apache2" "$ROOT/var/log"
${sitesDirs.map(path => `mkdir -p "$ROOT${path}"`).join("\n")}
: > "$ROOT/var/log/rkhunter.log"; : > "$ROOT/acls"; : > "$ROOT/sticky"; : > "$ROOT/owners"; : > "$ROOT/links"
${entries.map(line => `printf '%s %s\\n' ${line} >> "$ROOT/acls"`).join("\n")}
${sticky.map(path => `printf '%s\\n' "$ROOT${path}" >> "$ROOT/sticky"`).join("\n")}
${marker.map(path => `printf '%s\\n' "$ROOT${path}" >> "$APACHE_STICKY_MARKER_FILE"`).join("\n")}
${vhosts.map(({ name, marked = true, owner = "aetheus-agent", linkOwner = null }) => `
printf '%s\\n' '${marked ? "# Managed by Aetheus" : "# Admin site"}' '<VirtualHost *:80>' > "$ROOT/etc/apache2/sites-available/${name}"
printf '%s %s\\n' "$ROOT/etc/apache2/sites-available/${name}" '${owner}' >> "$ROOT/owners"
${linkOwner === null ? "" : `: > "$ROOT/etc/apache2/sites-enabled/${name}"; printf '%s\\n' "$ROOT/etc/apache2/sites-enabled/${name}" >> "$ROOT/links"
printf '%s %s\\n' "$ROOT/etc/apache2/sites-enabled/${name}" '${linkOwner}' >> "$ROOT/owners"`}`).join("\n")}
${functions}
apply_sudoers
echo "ACLS_BEGIN"; sed "s#$ROOT##g" "$ROOT/acls"; echo "ACLS_END"
echo "STICKY=$(sed "s#$ROOT##g" "$ROOT/sticky" | tr '\\n' ' ')"
if [ -f "$APACHE_STICKY_MARKER_FILE" ]; then echo "MARKER=$(sed "s#$ROOT##g" "$APACHE_STICKY_MARKER_FILE" | tr '\\n' ' ')"; else echo "MARKER=absent"; fi
echo "OWNERS=$(sed "s#$ROOT##g" "$ROOT/owners" | tr '\\n' ',')"
for _v in ${pathVars.map(name => `"$${name}"`).join(" ")}; do if [ -e "$_v" ]; then echo "LEFT $_v" | sed "s#$ROOT/##"; fi; done${derivation}
`);
  assert.equal(result.status, 0, result.stderr);
  const lines = result.stdout.split("\n");
  const acls = lines.slice(lines.indexOf("ACLS_BEGIN") + 1, lines.indexOf("ACLS_END"));
  return {
    calls: lines.filter(line => /^(SETFACL|CHMOD|CHOWN) /.test(line)),
    warnings: lines.filter(line => line.startsWith("WARN ")),
    left: lines.filter(line => line.startsWith("LEFT ")).map(line => line.slice(5)),
    acls, agentEntries: acls.filter(line => line.includes("user:aetheus-agent:")),
    ...values(result.stdout),
  };
}

test("disabling the Apache management removes its drop-in and every helper it installed, the reload helper included", () => {
  const result = manageScenario({});
  for (const name of ["APACHE_MANAGE_SUDOERS_FILE", "APACHE_CONFIGTEST_HELPER_PATH", "APACHE_RELOAD_HELPER_PATH", "APACHE_MODULE_HELPER_PATH", "APACHE_READ_SITE_HELPER_PATH"]) {
    assert.ok(!result.left.includes(name), `${name} is removed: ${result.left.join(", ")}`);
  }
});

test("disabling the Apache management lowers the agent write ACL to read while the introspection stays", () => {
  const result = manageScenario({ apache: 1 });
  for (const path of sitesDirs) {
    assert.ok(result.acls.includes(`${path} user:aetheus-agent:r-x`), `${path}: ${result.acls.join("\n")}`);
    assert.ok(!result.acls.includes(`${path} user:aetheus-agent:rwx`), `${path} keeps no write entry`);
    assert.ok(result.acls.includes(`${path} user:www-data:r-x`), `${path} keeps the other user's entry`);
  }
  assert.ok(result.acls.includes("/etc/apache2 user:aetheus-agent:r-x"), "the introspection read ACL stays");
});

test("disabling the Apache management with the introspection removes the agent entry on the sites directories", () => {
  const result = manageScenario({ apache: 0 });
  for (const path of sitesDirs) {
    assert.ok(!result.acls.some(line => line.startsWith(`${path} user:aetheus-agent:`)), `${path}: ${result.acls.join("\n")}`);
    assert.ok(result.acls.includes(`${path} user:www-data:r-x`), `${path} keeps the other user's entry`);
  }
});

test("disabling the Apache management clears only the sticky bit the installer recorded", () => {
  const result = manageScenario({ sticky: sitesDirs, marker: ["/etc/apache2/sites-available"] });
  assert.equal(result.STICKY.trim(), "/etc/apache2/sites-enabled", "the unrecorded sticky bit stays");
  assert.ok(result.calls.includes("CHMOD -t /etc/apache2/sites-available"), result.calls.join("\n"));
  assert.ok(!result.calls.includes("CHMOD -t /etc/apache2/sites-enabled"), "no -t on a bit Aetheus did not set");
  assert.ok(result.warnings.some(line => line.includes("Keeping the sticky bit on") && line.includes("/etc/apache2/sites-enabled")), result.warnings.join("\n"));
  assert.equal(result.MARKER, "absent", "the record goes once nothing is left in it");
});

test("enabling the Apache management records the sticky bit only where it sets it", () => {
  const body = extractFunction("dir_is_sticky") + extractFunction("record_apache_sticky");
  const result = run(`${stubs}
APACHE_STICKY_MARKER_FILE="$ROOT/sticky-marker"
chmod() { :; }; chown() { :; }
mkdir -p "$ROOT/found" "$ROOT/set"
${body}
dir_is_sticky() { [ "$1" = "$ROOT/found" ]; }
for d in "$ROOT/found" "$ROOT/set" "$ROOT/set"; do
    if ! dir_is_sticky "$d"; then
        chmod +t "$d"
        record_apache_sticky "$d"
    fi
done
sed "s#$ROOT##g" "$APACHE_STICKY_MARKER_FILE"
`);
  assert.equal(result.status, 0, result.stderr);
  assert.equal(result.stdout, "/set\n", "recorded once, and never the directory found already sticky");
  for (const caller of ["write_apache_manage_sudoers", "apply_read_acls"]) {
    assert.match(extractFunction(caller), /if ! dir_is_sticky "\$d"; then\n\s+chmod \+t "\$d"\n\s+record_apache_sticky "\$d"\n\s+fi/, caller);
  }
});

test("disabling the Apache management gives back to root only the Aetheus vhosts the agent owns", () => {
  const result = manageScenario({ vhosts: [
    { name: "app.conf", linkOwner: "aetheus-agent" },
    { name: "admin.conf", marked: false, linkOwner: "aetheus-agent" },
    { name: "other.conf", owner: "alice", linkOwner: "alice" },
  ] });
  const owners = Object.fromEntries(result.OWNERS.split(",").filter(Boolean).map(line => line.split(" ")));
  assert.equal(owners["/etc/apache2/sites-available/app.conf"], "root");
  assert.equal(owners["/etc/apache2/sites-enabled/app.conf"], "root");
  assert.ok(result.calls.includes("CHOWN -h root:root /etc/apache2/sites-enabled/app.conf"), "the link itself, not its target");
  assert.equal(owners["/etc/apache2/sites-available/admin.conf"], "aetheus-agent", "a vhost without the marker is not touched");
  assert.equal(owners["/etc/apache2/sites-available/other.conf"], "alice", "a vhost someone else owns is not touched");
  assert.equal(owners["/etc/apache2/sites-enabled/other.conf"], "alice");
});

test("a second Apache management removal changes nothing and nothing is done on a host that never had it", () => {
  const first = manageScenario({ sticky: ["/etc/apache2/sites-available"], marker: ["/etc/apache2/sites-available"], vhosts: [{ name: "app.conf", linkOwner: "aetheus-agent" }] });
  assert.ok(first.calls.length > 0);
  const second = manageScenario({ writeAcl: [], vhosts: [{ name: "app.conf", owner: "root", linkOwner: "root" }] });
  assert.deepEqual(second.calls, []);
  assert.deepEqual(second.warnings, []);
  assert.equal(second.MARKER, "absent");
});

test("disabling the RKHunter management removes the agent read ACL on its log and only that entry", () => {
  const result = manageScenario({ rkhunterAcl: true });
  assert.ok(!result.acls.includes("/var/log/rkhunter.log user:aetheus-agent:r--"), result.acls.join("\n"));
  assert.ok(result.acls.includes("/var/log/rkhunter.log user:www-data:r--"), "the other user's entry stays");
  assert.ok(!result.left.includes("RKHUNTER_MANAGE_SUDOERS_FILE") && !result.left.includes("RKHUNTER_HELPER_PATH"));
  assert.ok(!result.calls.includes("SETFACL -R -d -x u:aetheus-agent /var/log/rkhunter.log"), "a file has no default entries");
  const again = manageScenario({});
  assert.ok(!again.calls.some(call => call.includes("rkhunter.log")), "nothing to remove the second time");
});

test("the next upgrade derives the Apache and RKHunter management as disabled and keeps the Apache introspection", () => {
  const result = manageScenario({ apache: 1, rkhunterAcl: true, derive: true });
  assert.equal(result.DERIVED_APACHE_MANAGE, "0");
  assert.equal(result.DERIVED_RKHUNTER_MANAGE, "0");
  assert.equal(result.DERIVED_APACHE, "1", "the read ACL left on /etc/apache2 keeps the introspection");
});

test("the purge undoes the Apache management before the agent account is deleted and drops the sticky record", () => {
  const purge = installer.slice(installer.indexOf('if [ "$MODE" = "purge" ]; then'), installer.indexOf("# Mode: UPGRADE"));
  const revoke = purge.indexOf("\n        revoke_apache_manage\n");
  assert.ok(revoke > 0, "the purge calls revoke_apache_manage");
  assert.ok(revoke < purge.indexOf('userdel "$AGENT_USER"'), "before userdel");
  assert.match(purge, /rm -f "\$DOCKER_GROUP_MARKER_FILE" "\$APACHE_STICKY_MARKER_FILE"/);
});

test("the help of every --disable option names what it removes", () => {
  const help = installer.slice(installer.indexOf("Disable options"), installer.indexOf("  --disable-all "));
  const parsed = [...installer.matchAll(/^\s+(--disable-[a-z-]+)\)/gm)].map(match => match[1]).filter(flag => flag !== "--disable-all");
  for (const flag of parsed) assert.ok(help.includes(`  ${flag} `), `${flag} is documented`);
  assert.match(help, /--disable-rkhunter-manage[\s\S]*read ACL on \/var\/log\/rkhunter\.log/);
  assert.match(help, /--disable-apache-manage[\s\S]*sticky bit only[\s\S]*root:root/);
});

// R-19: --disable-teamspeak takes back only what the installer recorded, and the next upgrade does not
// read the leftovers as a request to enable TeamSpeak again.

function teamspeak({ flags, member = true, dir = true, marker = null, derive = false, gpasswdStatus = 0 }) {
  const quoted = flags.map(flag => `'${flag}'`).join(" ");
  const body = `${stubs}
AGENT_USER="aetheus-agent"; AGENT_GROUP="aetheus-agent"; INSTALL_DIR="$ROOT/opt"
TEAMSPEAK_MARKER_FILE="$ROOT/teamspeak-marker"
${marker === null ? "" : `printf '${marker}' > "$TEAMSPEAK_MARKER_FILE"`}
${member ? ': > "$ROOT/member"' : ""}
${dir ? 'mkdir -p "$ROOT/opt/teamspeak"; printf secret > "$ROOT/opt/teamspeak/query-credentials"' : 'mkdir -p "$ROOT/opt"'}
id() { if [ -f "$ROOT/member" ]; then echo "aetheus-agent teamspeak"; else echo "aetheus-agent"; fi; }
getent() { return 0; }
gpasswd() { echo "CALL gpasswd $*" >> "$ROOT/calls"; [ ${gpasswdStatus} -eq 0 ] && rm -f "$ROOT/member"; return ${gpasswdStatus}; }
usermod() { echo "CALL usermod $*" >> "$ROOT/calls"; : > "$ROOT/member"; }
chown() { :; }
getfacl() { return 1; }
set -- --upgrade ${quoted}
${extractParser()}
${agentFolderFunctions}
${extractFunction("teamspeak_marker_has")}
${extractFunction("write_teamspeak_marker")}
${extractFunction("revoke_teamspeak_access")}
${extractFunction("ensure_teamspeak_access")}
${extractFunction("preserve")}
${extractFunction("derive_existing_posture")}
ensure_teamspeak_access
cat "$ROOT/calls" 2>/dev/null || true
if [ -f "$ROOT/member" ]; then echo "MEMBER=1"; else echo "MEMBER=0"; fi
if [ -d "$ROOT/opt/teamspeak" ]; then echo "DIR=1"; else echo "DIR=0"; fi
if [ -f "$TEAMSPEAK_MARKER_FILE" ]; then echo "MARKER=$(tr '\\n' ',' < "$TEAMSPEAK_MARKER_FILE")"; else echo "MARKER="; fi
${derive ? `EXPLICIT_CAPABILITIES=" "; ENABLE_TEAMSPEAK=0
derive_existing_posture
echo "DERIVED=$ENABLE_TEAMSPEAK"` : ""}
`;
  const result = run(body);
  assert.equal(result.status, 0, result.stderr);
  return result.stdout;
}

const recorded = "user=aetheus-agent\\nstate=enabled\\ngroup-added\\ndir-created\\n";

test("--disable-teamspeak removes the membership and the directory the installer recorded, and lists the files", () => {
  const output = teamspeak({ flags: ["--disable-teamspeak"], marker: recorded });
  assert.match(output, /CALL gpasswd -d aetheus-agent teamspeak/);
  assert.match(output, /deleting .*opt\/teamspeak\/query-credentials/);
  const state = values(output);
  assert.equal(state.MEMBER, "0");
  assert.equal(state.DIR, "0");
  assert.match(state.MARKER, /state=disabled/);
  assert.doesNotMatch(state.MARKER, /group-added|dir-created/);
});

test("--disable-teamspeak keeps a membership and a directory without a record, and says so", () => {
  const output = teamspeak({ flags: ["--disable-teamspeak"] });
  assert.doesNotMatch(output, /CALL gpasswd/);
  assert.match(output, /WARN .*teamspeak group, which this installer did not add/);
  assert.match(output, /WARN .*not created by this installer/);
  const state = values(output);
  assert.equal(state.MEMBER, "1");
  assert.equal(state.DIR, "1");
});

test("a TeamSpeak record written for another account authorizes nothing", () => {
  const output = teamspeak({ flags: ["--disable-teamspeak"], marker: "user=someone-else\\nstate=enabled\\ngroup-added\\ndir-created\\n" });
  assert.doesNotMatch(output, /CALL gpasswd/);
  assert.equal(values(output).DIR, "1");
});

test("a failed TeamSpeak group removal is reported and the record and directory stay", () => {
  const output = teamspeak({ flags: ["--disable-teamspeak"], marker: recorded, gpasswdStatus: 3 });
  assert.match(output, /ERROR .*Could not remove aetheus-agent from the teamspeak group/);
  assert.equal(values(output).DIR, "1");
  assert.match(values(output).MARKER, /state=enabled/);
});

test("the next upgrade does not re-enable TeamSpeak after a disable with a record", () => {
  const output = teamspeak({ flags: ["--disable-teamspeak"], marker: recorded, derive: true });
  assert.equal(values(output).DERIVED, "0");
});

test("the next upgrade does not re-enable TeamSpeak after a disable that kept a membership found in place", () => {
  const output = teamspeak({ flags: ["--disable-teamspeak"], derive: true });
  assert.equal(values(output).MEMBER, "1");
  assert.equal(values(output).DERIVED, "0");
});

test("a host installed before the marker keeps TEAMSPEAK=1 from the membership, and an enabled record keeps it too", () => {
  assert.equal(values(teamspeak({ flags: [], dir: false, derive: true })).DERIVED, "1");
  assert.equal(values(teamspeak({ flags: [], member: false, dir: false, derive: true, marker: "user=aetheus-agent\\nstate=enabled\\n" })).DERIVED, "1");
});

test("enabling TeamSpeak records what it added and only that", () => {
  const added = values(teamspeak({ flags: ["--enable-teamspeak"], member: false, dir: false }));
  assert.match(added.MARKER, /state=enabled,group-added,dir-created,/);
  const found = values(teamspeak({ flags: ["--enable-teamspeak"] }));
  assert.match(found.MARKER, /^user=aetheus-agent,state=enabled,$/);
});

test("an upgrade that does not name TeamSpeak leaves it alone", () => {
  const output = teamspeak({ flags: ["--disable-cron-manage"], marker: recorded });
  assert.doesNotMatch(output, /CALL gpasswd/);
  assert.equal(values(output).DIR, "1");
});

test("the purge removes the TeamSpeak marker", () => {
  const purge = installer.slice(installer.indexOf('if [ "$MODE" = "purge" ]; then'), installer.indexOf("# Mode: UPGRADE"));
  assert.match(purge, /rm -f [^\n]*"\$TEAMSPEAK_MARKER_FILE"/);
});

// The 30-day retention of the Apache logs (--enable-apache-manage): install_apache_log_retention and
// restore_apache_log_retention run as they ship, with the real template renderer and the real template, on a host
// whose /etc and /var are moved under the temporary root. logrotate itself is a stand-in here; the real one reads
// the rendered policy in the Docker proof of docs/contracts/deployment.md.
const hostConfigDir = resolve("deploy/agent-host-config").replace(/\\/g, "/");
const distributionPolicy = "/var/log/apache2/*.log {\n\tdaily\n\trotate 14\n}\n";

function retentionScenario({ apacheLogDir = true, distribution = true, logrotate = "accept", steps = ["install"] }) {
  const functions = [
    extractFunction("render_host_config"), extractFunction("install_apache_log_retention"), extractFunction("restore_apache_log_retention"),
  ].join("");
  const logrotateStub = logrotate === "absent"
    ? ""
    : `logrotate() { echo "LOGROTATE $*" | sed "s#$ROOT##g" >> "$ROOT/logrotate-calls"; return ${logrotate === "accept" ? 0 : 1}; }`;
  const result = run(`${stubs}
HOST_CONFIG_DIR="${hostConfigDir}"
APACHE_LOG_RETENTION_DAYS=30
APACHE_LOGROTATE_FILE="$ROOT/etc/logrotate.d/apache2"
APACHE_LOGROTATE_DISTRIBUTION_COPY="$ROOT/usr/local/lib/aetheus/apache2.logrotate.distribution"
APACHE_LOG_DIR_DEBIAN="$ROOT/var/log/apache2"
chown() { :; }
${logrotateStub}
mkdir -p "$ROOT/etc/logrotate.d"
${apacheLogDir ? 'mkdir -p "$ROOT/var/log/apache2"' : ""}
${distribution ? `printf '${distributionPolicy.replace(/\n/g, "\\n").replace(/\t/g, "\\t")}' > "$APACHE_LOGROTATE_FILE"` : ""}
${functions}
${steps.map(step => `${step}_apache_log_retention`).join("\n")}
echo "POLICY_BEGIN"; cat "$APACHE_LOGROTATE_FILE" 2>/dev/null; echo "POLICY_END"
echo "COPY_BEGIN"; cat "$APACHE_LOGROTATE_DISTRIBUTION_COPY" 2>/dev/null; echo "COPY_END"
ls "$ROOT/usr/local/lib/aetheus" 2>/dev/null | sed 's/^/LEFT /'
if [ -f "$ROOT/logrotate-calls" ]; then cat "$ROOT/logrotate-calls"; fi
`);
  assert.equal(result.status, 0, result.stderr);
  const between = (start, end) => result.stdout.slice(result.stdout.indexOf(`${start}\n`) + start.length + 1, result.stdout.indexOf(`${end}\n`));
  const lines = result.stdout.split("\n");
  return {
    policy: between("POLICY_BEGIN", "POLICY_END"), copy: between("COPY_BEGIN", "COPY_END"),
    left: lines.filter(line => line.startsWith("LEFT ")).map(line => line.slice(5)),
    warnings: lines.filter(line => line.startsWith("WARN ")),
    logrotate: lines.filter(line => line.startsWith("LOGROTATE ")),
  };
}

test("the Apache log retention replaces the distribution's policy with the 30-day one and keeps a copy of it", () => {
  const result = retentionScenario({});
  assert.match(result.policy, /^# Managed by Aetheus/);
  assert.match(result.policy, /^# managed-apache-log-retention-days: 30$/m);
  assert.match(result.policy, /^\/var\/log\/apache2\/\*\.log \{$/m);
  for (const directive of ["daily", "rotate 30", "maxage 30", "compress", "delaycompress", "ifempty", "missingok", "create 640 root adm", "sharedscripts"]) {
    assert.match(result.policy, new RegExp(`^\\t${directive}$`, "m"), directive);
  }
  assert.match(result.policy, /invoke-rc\.d apache2 reload/);
  assert.doesNotMatch(result.policy, /#\{|\r/);
  assert.equal(result.copy, distributionPolicy);
  assert.deepEqual(result.left, ["apache2.logrotate.distribution"], "the rendered policy is moved into place, not left beside the copy");
  assert.equal(result.logrotate.length, 1, "logrotate reads the policy before it replaces the distribution's");
});

test("a second install keeps the distribution's copy rather than copying the Aetheus policy over it", () => {
  const result = retentionScenario({ steps: ["install", "install"] });
  assert.equal(result.copy, distributionPolicy);
  assert.match(result.policy, /^# managed-apache-log-retention-days: 30$/m);
});

test("disabling the Apache management puts the distribution's policy back, and a second restore changes nothing", () => {
  const result = retentionScenario({ steps: ["install", "restore", "restore"] });
  assert.equal(result.policy, distributionPolicy);
  assert.deepEqual(result.left, []);
  assert.deepEqual(result.warnings, []);
});

test("a policy logrotate refuses never replaces the distribution's", () => {
  const result = retentionScenario({ logrotate: "refuse" });
  assert.equal(result.policy, distributionPolicy);
  assert.deepEqual(result.left, ["apache2.logrotate.distribution"]);
  assert.match(result.warnings.join("\n"), /logrotate refused/);
});

test("without the Debian Apache log directory nothing is written, and it is said", () => {
  const result = retentionScenario({ apacheLogDir: false, distribution: false, logrotate: "absent" });
  assert.equal(result.policy, "");
  assert.deepEqual(result.left, []);
  assert.match(result.warnings.join("\n"), /retention is not installed/);
});

test("the Apache management installs the retention, and its removal and the purge restore it", () => {
  const sudoers = extractFunction("apply_sudoers");
  assert.match(sudoers, /write_apache_manage_sudoers\n\s+install_apache_log_retention\n/);
  assert.match(sudoers, /revoke_apache_manage\n\s+restore_apache_log_retention\n/);
  const purge = installer.slice(installer.indexOf('if [ "$MODE" = "purge" ]; then'), installer.indexOf("# Mode: UPGRADE"));
  assert.match(purge, /\n\s+restore_apache_log_retention\n/);
});

// `cd /opt/aetheus-agent && sudo ./install-agent-linux.sh --upgrade` (user, 2026-12-13): the run copies its
// payload to a private temp dir and re-executes from there with the same arguments, because the upgrade
// copies the payload over INSTALL_DIR and must never rewrite the file its shell is reading. The re-execution
// block of the installer runs here as shipped, inside a stand-in installer (it prints what the private copy
// sees and exits 7) placed in a zz- install dir under the test's own temp dir.
const stagingBlock = (() => {
  const start = installer.indexOf("# --- Upgrade run from inside INSTALL_DIR");
  const end = installer.indexOf("# --- End of the in-place upgrade re-execution ---");
  assert.ok(start >= 0 && end > start, "the in-place upgrade re-execution block is found");
  return installer.slice(start, end);
})();

function stagingScenario({ config = '{ "Aetheus": { "WorkDirectory": "/var/lib/aetheus-agent" } }', from = "install", args = ["--upgrade", "--enable-host-reboot", "two words"], env = {}, prepare = () => {}, preamble = "", updateUrl = "https://aetheus-api.example.com\n" } = {}) {
  const root = mkdtempSync(join(tmpdir(), "aetheus-staging-")).replace(/\\/g, "/");
  try {
    const install = `${root}/zz-opt-aetheus-agent`;
    const elsewhere = `${root}/zz-extracted`;
    mkdirSync(`${root}/tmp`);
    // The private copies go to the test's own tmp/ instead of /var/tmp: only that one line is swapped.
    const block = stagingBlock.replace('UPGRADE_STAGING_PARENT="/var/tmp"', `UPGRADE_STAGING_PARENT="${root}/tmp"`);
    const standIn = `INSTALL_DIR="${install}"
AGENT_UPDATE_URL_FILE="${root}/etc-aetheus-agent-update-url"
SCRIPT_DIR_PREVIEW="$(cd "$(dirname "$0")" && pwd)"
AGENT_USER="zz-no-such-agent"; AGENT_GROUP="zz-no-such-agent"
${stubs}
${agentFolderFunctions}
${preamble}
set -e
${block}
echo "CHILD_DIR=$(cd "$SCRIPT_DIR_PREVIEW" && pwd -P)"
echo "STAGED=$UPGRADE_STAGING_DIR"
echo "ENV_LEFT=\${AETHEUS_AGENT_UPGRADE_STAGING:-}"
for a in "$@"; do echo "ARG=$a"; done
for f in "$SCRIPT_DIR_PREVIEW"/* "$SCRIPT_DIR_PREVIEW"/.[!.]*; do [ -e "$f" ] && echo "FILE=\${f##*/}"; done
exit 7
`;
    for (const dir of [install, elsewhere]) {
      mkdirSync(`${dir}/teamspeak`, { recursive: true });
      mkdirSync(`${dir}/agent-host-config`);
      writeFileSync(`${dir}/install-agent-linux.sh`, standIn);
      writeFileSync(`${dir}/Aetheus.Agent.Linux.dll`, "binary");
      writeFileSync(`${dir}/agent-host-config/manifest`, "agent/appsettings.json\n");
      writeFileSync(`${dir}/.aetheus-server-url`, "https://aetheus-api.example.com\n");
    }
    writeFileSync(`${install}/appsettings.json`, config);
    writeFileSync(`${install}/teamspeak/query-credentials`, "secret");
    if (updateUrl !== null) writeFileSync(`${root}/etc-aetheus-agent-update-url`, updateUrl);
    prepare(root);
    const cwd = from === "install" ? install : elsewhere;
    const quoted = args.map(arg => `'${arg}'`).join(" ");
    const result = spawnSync("sh", ["-c", `cd "${cwd}" && sh ./install-agent-linux.sh ${quoted}; echo "STATUS=$?"; echo "TMP_PHYS=$(cd "${root}/tmp" && pwd -P)"; echo "INSTALL_PHYS=$(cd "${install}" && pwd -P)"`],
      { encoding: "utf8", env: { ...process.env, ...(typeof env === "function" ? env(root) : env) } });
    const lines = result.stdout.split("\n");
    const all = prefix => lines.filter(line => line.startsWith(prefix)).map(line => line.slice(prefix.length));
    return {
      ...result,
      root,
      status: Number(all("STATUS=")[0]),
      childDir: all("CHILD_DIR=")[0],
      staged: all("STAGED=")[0],
      envLeft: all("ENV_LEFT=")[0],
      args: all("ARG="),
      files: all("FILE="),
      tmpPhys: all("TMP_PHYS=")[0],
      installPhys: all("INSTALL_PHYS=")[0],
      tmpLeft: readdirSync(`${root}/tmp`),
      installFiles: readdirSync(install).sort(),
      config: readFileSync(`${install}/appsettings.json`, "utf8"),
      credentials: readFileSync(`${install}/teamspeak/query-credentials`, "utf8"),
      exists: path => existsSync(`${root}/${path}`)
    };
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
}

test("an upgrade started in INSTALL_DIR re-runs from a private temp copy with the same arguments and exit code", () => {
  const result = stagingScenario();
  assert.equal(result.status, 7, result.stdout + result.stderr);
  assert.match(result.stdout, /INFO Upgrade started from .*zz-opt-aetheus-agent: copying the payload to /);
  assert.ok(result.childDir.startsWith(`${result.tmpPhys}/aetheus-agent-upgrade.`), `${result.childDir} is a temp copy`);
  assert.notEqual(result.childDir, result.installPhys);
  assert.equal(result.staged, result.childDir, "the copy armed its own cleanup");
  assert.equal(result.envLeft, "", "the marker variable is not passed on to what the copy runs");
  assert.deepEqual(result.args, ["--upgrade", "--enable-host-reboot", "two words"]);
  assert.deepEqual(result.files.sort(), [".aetheus-server-url", ".aetheus-upgrade-staging", "Aetheus.Agent.Linux.dll", "agent-host-config", "install-agent-linux.sh"]);
  assert.deepEqual(result.tmpLeft, [], "the private copy is removed when the run ends");
  assert.deepEqual(result.installFiles, [".aetheus-server-url", "Aetheus.Agent.Linux.dll", "agent-host-config", "appsettings.json", "install-agent-linux.sh", "teamspeak"]);
  assert.equal(result.credentials, "secret");
});

test("an upgrade started elsewhere runs where it is, with no copy", () => {
  const result = stagingScenario({ from: "elsewhere" });
  assert.equal(result.status, 7, result.stdout + result.stderr);
  assert.ok(result.childDir.endsWith("/zz-extracted"), result.childDir);
  assert.equal(result.staged, "");
  assert.doesNotMatch(result.stdout, /copying the payload/);
  assert.deepEqual(result.tmpLeft, []);
});

test("other modes started in INSTALL_DIR run where they are", () => {
  for (const args of [[], ["--purge", "--yes"], ["--bootstrap-update-supervisor"]]) {
    const result = stagingScenario({ args });
    assert.equal(result.status, 7, result.stdout + result.stderr);
    assert.equal(result.childDir, result.installPhys, args.join(" "));
    assert.deepEqual(result.tmpLeft, []);
  }
});

test("an archive extracted into INSTALL_DIR is refused before anything is copied", () => {
  const archiveDefault = '{ "Aetheus": { "ServerUrl": "https://localhost:5301", "WorkDirectory": "", "RegistrationToken": "" } }';
  const result = stagingScenario({ config: archiveDefault });
  assert.equal(result.status, 1, result.stdout + result.stderr);
  assert.match(result.stdout, /ERROR .*appsettings\.json is the archive's default, not the enrolled configuration/);
  assert.equal(result.childDir, undefined, "the stand-in never ran");
  assert.deepEqual(result.tmpLeft, []);
  assert.equal(result.config, archiveDefault);
});

test("a staging variable that does not name the copy being run removes nothing", () => {
  for (const [label, target] of [["INSTALL_DIR", "zz-opt-aetheus-agent"], ["a look-alike temp dir", "tmp/aetheus-agent-upgrade.zz0000"]]) {
    const result = stagingScenario({
      args: [],
      prepare: root => {
        mkdirSync(`${root}/tmp/aetheus-agent-upgrade.zz0000`, { recursive: true });
        writeFileSync(`${root}/tmp/aetheus-agent-upgrade.zz0000/.aetheus-upgrade-staging`, `${root}/${target}\n`);
      },
      env: root => ({ AETHEUS_AGENT_UPGRADE_STAGING: `${root}/${target}` })
    });
    assert.equal(result.status, 7, label);
    assert.match(result.stdout, /WARN Ignoring AETHEUS_AGENT_UPGRADE_STAGING=/, label);
    assert.equal(result.staged, "", label);
    assert.equal(result.childDir, result.installPhys, label);
    assert.deepEqual(result.installFiles.length, 6, label);
    assert.deepEqual(result.tmpLeft, ["aetheus-agent-upgrade.zz0000"], label);
  }
  const forged = (() => {
    const root = mkdtempSync(join(tmpdir(), "aetheus-staging-forged-")).replace(/\\/g, "/");
    try {
      const victim = `${root}/aetheus-agent-upgrade.zz1111`;
      mkdirSync(victim);
      writeFileSync(`${victim}/.aetheus-upgrade-staging`, `${victim}\n`);
      // Through a file: a Windows command line mangles the \" sequences of the block.
      writeFileSync(`${root}/forged.sh`, `INSTALL_DIR="${root}/zz-opt"; SCRIPT_DIR_PREVIEW="${root}"; 
${stubs}
${stagingBlock}
echo "STAGED=$UPGRADE_STAGING_DIR"`);
      const result = spawnSync("sh", [`${root}/forged.sh`], { encoding: "utf8", env: { ...process.env, AETHEUS_AGENT_UPGRADE_STAGING: victim } });
      return { ...result, survived: existsSync(victim) };
    } finally {
      rmSync(root, { recursive: true, force: true });
    }
  })();
  assert.equal(forged.status, 0, forged.stderr);
  assert.match(forged.stdout, /WARN Ignoring AETHEUS_AGENT_UPGRADE_STAGING=.*not the private copy this script runs from/);
  assert.match(forged.stdout, /STAGED=\n/);
  assert.ok(forged.survived, "a directory the script does not run from is never removed");
});

test("the re-execution runs before the argument parser and the upgrade never copies over the directory it runs from", () => {
  assert.ok(installer.indexOf(stagingBlock) < installer.indexOf('while [ "$#" -gt 0 ]; do'), "\"$@\" is still whole when the copy is executed");
  assert.match(stagingBlock, /exec sh "\$_rus_dir\/\$_rus_name" "\$@"/);
  const upgrade = installer.slice(installer.indexOf('if [ "$MODE" = "upgrade" ]; then'));
  assert.match(upgrade, /if \[ "\$\(physical_dir "\$SCRIPT_DIR"\)" = "\$\(physical_dir "\$INSTALL_DIR"\)" \]; then\n\s+log_error[^\n]*\n\s+exit 1/);
  assert.match(extractFunction("stage_payload"), /! -name 'appsettings\.json' [^\n]*\\\n\s+! -name "\$UPGRADE_STAGING_MARKER" \\/);
});

// Verifier finding on c66a0aa73: the in-place upgrade runs as root the installer and the agent-host-config
// templates (root helpers, sudoers, units) found in INSTALL_DIR. They must be root's alone, or a compromised
// agent gets root at the operator's next upgrade. The stand-in `id` below makes every test file look owned by
// another account (uid 4242), as the agent-owned files of a host installed before this check are.
const foreignOwner = `id() { case "$*" in -u) echo 4242 ;; *aetheus-agent*) return 1 ;; *) command id "$@" ;; esac; }`;

test("an in-place upgrade refuses, before any copy, an installer or templates root does not own alone", () => {
  const result = stagingScenario({ preamble: foreignOwner });
  assert.equal(result.status, 1, result.stdout + result.stderr);
  assert.match(result.stdout, /ERROR Upgrade refused: root would run files of .*zz-opt-aetheus-agent that another account can change/);
  assert.match(result.stdout, /ERROR {3}.*zz-opt-aetheus-agent\/install-agent-linux\.sh\n/);
  assert.match(result.stdout, /ERROR {3}.*zz-opt-aetheus-agent\/agent-host-config\/manifest\n/);
  assert.match(result.stdout, /ERROR Nothing was changed\./);
  assert.equal(result.childDir, undefined, "the copy never ran");
  assert.deepEqual(result.tmpLeft, [], "no private copy was made");
  // The update URL file is not root's alone either here, so the command names the URL to fill in.
  assert.match(result.stdout, /curl -fsSL "<server-url>\/downloads\/aetheus-agent-linux-x64\.tar\.gz"/);
  // No URL root pinned to trust: the upgrade it gives pins the operator's own (no trust on first use).
  assert.match(result.stdout, / --server-url <server-url>; s=\$\?/);
  assert.match(result.stdout, /<server-url> is the API URL of your Aetheus/);
});

test("the refusal gives the one command that upgrades from a fresh archive outside INSTALL_DIR", () => {
  // Missing templates are refused the same way; here every file is the test account's, so the
  // root-owned update URL file is trusted and lands in the command, with the operator's options.
  const result = stagingScenario({
    args: ["--upgrade", "--enable-host-reboot", "--yes"],
    prepare: root => rmSync(`${root}/zz-opt-aetheus-agent/agent-host-config`, { recursive: true, force: true })
  });
  assert.equal(result.status, 1, result.stdout + result.stderr);
  assert.match(result.stdout, /ERROR {3}.*zz-opt-aetheus-agent\/agent-host-config \(missing\)/);
  assert.ok(result.stdout.includes(
    `ERROR   sudo sh -c 'd=$(mktemp -d /var/tmp/aetheus-agent-new.XXXXXX) && curl -fsSL "https://aetheus-api.example.com/downloads/aetheus-agent-linux-x64.tar.gz" | tar -xz -C "$d" && sh "$d/install-agent-linux.sh" --upgrade --enable-host-reboot --yes; s=$?; rm -rf "$d"; exit $s'\n`),
    result.stdout);
  assert.deepEqual(result.tmpLeft, []);
});

test("the one command never carries an option it cannot quote safely, nor a URL that is not plain HTTPS", () => {
  const result = stagingScenario({
    args: ["--upgrade", "--name", "zz host;$(id)"],
    updateUrl: "https://evil.example.com/$(id)\n",
    prepare: root => rmSync(`${root}/zz-opt-aetheus-agent/agent-host-config`, { recursive: true, force: true })
  });
  assert.equal(result.status, 1, result.stdout + result.stderr);
  assert.match(result.stdout, /curl -fsSL "<server-url>\/downloads/);
  assert.match(result.stdout, /--upgrade <your other options> --server-url <server-url>; s=\$\?/);
  assert.doesNotMatch(result.stdout, /evil|zz host/);
});

test("--upgrade given as the value of an option is not an upgrade", () => {
  for (const args of [["--name", "--upgrade"], ["--server-url", "--upgrade", "--yes"]]) {
    const result = stagingScenario({ args });
    assert.equal(result.status, 7, result.stdout + result.stderr);
    assert.equal(result.childDir, result.installPhys, args.join(" "));
    assert.deepEqual(result.tmpLeft, []);
  }
  const result = stagingScenario({ args: ["--name", "zz-host", "--upgrade"] });
  assert.equal(result.status, 7, result.stdout + result.stderr);
  assert.ok(result.childDir.startsWith(`${result.tmpPhys}/aetheus-agent-upgrade.`), result.childDir);
});

test("the options that take a value are the same for the parser and the upgrade detection", () => {
  const parser = installer.slice(installer.indexOf('while [ "$#" -gt 0 ]; do'), installer.indexOf("\ndone\n", installer.indexOf('while [ "$#" -gt 0 ]; do')));
  const withValue = [...parser.matchAll(/\n\s+(--[a-z|-]+)\)[^\n]*(?:\n(?!\s+--)[^\n]*)*?shift 2/g)]
    .flatMap(match => match[1].split("|")).sort();
  const detection = extractFunction("upgrade_requested");
  const listedMatch = detection.match(/\n\s+(--[a-z|-]+)\) _ur_skip=1 ;;/);
  const listed = (listedMatch === null ? "" : listedMatch[1]).split("|").sort();
  assert.ok(withValue.length >= 10, withValue.join(" "));
  assert.deepEqual(listed, withValue);
});

test("the private copy is made in /var/tmp, never in TMPDIR or /tmp", () => {
  assert.match(stagingBlock, /\nUPGRADE_STAGING_PARENT="\/var\/tmp"\n/);
  assert.match(stagingBlock, /mktemp -d "\$UPGRADE_STAGING_PARENT\/aetheus-agent-upgrade\.XXXXXX"/);
  assert.doesNotMatch(stagingBlock, /TMPDIR|"\/tmp/);
});

test("the private copy refuses to look for its templates outside itself", () => {
  const root = mkdtempSync(join(tmpdir(), "aetheus-staging-copy-")).replace(/\\/g, "/");
  try {
    const copy = `${root}/aetheus-agent-upgrade.zz2222`;
    mkdirSync(copy);
    mkdirSync(`${root}/agent-host-config`);
    writeFileSync(`${root}/agent-host-config/manifest`, "planted\n");
    writeFileSync(`${copy}/.aetheus-upgrade-staging`, `${copy}\n`);
    writeFileSync(`${root}/copy.sh`, `INSTALL_DIR="${root}/zz-opt"; SCRIPT_DIR_PREVIEW="${copy}"; HOST_CONFIG_DIR="${root}/agent-host-config"
${stubs}
${stagingBlock}
echo "REACHED HOST_CONFIG_DIR=$HOST_CONFIG_DIR"`);
    const result = spawnSync("sh", [`${root}/copy.sh`], { encoding: "utf8", env: { ...process.env, AETHEUS_AGENT_UPGRADE_STAGING: copy } });
    assert.equal(result.status, 1, result.stdout + result.stderr);
    assert.match(result.stdout, /ERROR The private upgrade copy .* has no agent-host-config folder/);
    assert.doesNotMatch(result.stdout, /REACHED/);
    assert.ok(!existsSync(copy), "the private copy is still removed");
    assert.ok(existsSync(`${root}/agent-host-config/manifest`), "the folder next to the copy is left alone");
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
});

test("the private copy renders only its own templates", () => {
  const root = mkdtempSync(join(tmpdir(), "aetheus-staging-copy-")).replace(/\\/g, "/");
  try {
    const copy = `${root}/aetheus-agent-upgrade.zz3333`;
    mkdirSync(`${copy}/agent-host-config`, { recursive: true });
    writeFileSync(`${copy}/.aetheus-upgrade-staging`, `${copy}\n`);
    writeFileSync(`${root}/copy.sh`, `INSTALL_DIR="${root}/zz-opt"; SCRIPT_DIR_PREVIEW="${copy}"; HOST_CONFIG_DIR="elsewhere"
${stubs}
${stagingBlock}
echo "HOST_CONFIG_DIR=$HOST_CONFIG_DIR"`);
    const result = spawnSync("sh", [`${root}/copy.sh`], { encoding: "utf8", env: { ...process.env, AETHEUS_AGENT_UPGRADE_STAGING: copy } });
    assert.equal(result.status, 0, result.stdout + result.stderr);
    assert.match(result.stdout, new RegExp(`HOST_CONFIG_DIR=.*aetheus-agent-upgrade\\.zz3333/agent-host-config\\n`));
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
});

// The install and the upgrade hand INSTALL_DIR to the agent except what root runs on the next upgrade: the
// installer and agent-host-config/ become root's (fresh copies, so no file the agent opened stays writable to
// it), and the folder itself becomes root's, writable by the agent's group but sticky, so the agent can still
// write appsettings.json and data/ but can neither rename nor replace the two root-owned entries.
test("own_install_dir gives the agent everything but the installer and its templates", () => {
  const result = run(`${stubs}
INSTALL_DIR="$ROOT/zz-opt-aetheus-agent"; AGENT_USER="aetheus-agent"; AGENT_GROUP="aetheus-agent"
INSTALLER_SELF_NAME="install-agent-linux.sh"; INSTALLER_TEMPLATES_NAME="agent-host-config"
mkdir -p "$INSTALL_DIR/agent-host-config/agent" "$INSTALL_DIR/data" "$INSTALL_DIR/aetheus-fn"
: > "$INSTALL_DIR/install-agent-linux.sh"; : > "$INSTALL_DIR/appsettings.json"; : > "$INSTALL_DIR/Aetheus.Agent.Linux.dll"
: > "$INSTALL_DIR/agent-host-config/manifest"
# find -exec runs the commands on PATH, so both are PATH stand-ins that print what they are asked. They must be
# executable: Linux skips a PATH entry without the execute bit (Git Bash on Windows does not), and would run the real
# chown and chmod instead. The real chmod sets the bit, before PATH points at the stand-ins.
mkdir -p "$ROOT/bin"
printf '#!/bin/sh\\necho "CHOWN $*"\\n' > "$ROOT/bin/chown"
printf '#!/bin/sh\\necho "CHMOD $*"\\n' > "$ROOT/bin/chmod"
chmod +x "$ROOT/bin/chown" "$ROOT/bin/chmod"
PATH="$(cd "$ROOT/bin" && pwd):$PATH"
${agentFolderFunctions}
give_tree_to_agent() { echo "GIVE $1"; }
${extractFunction("own_install_dir")}
own_install_dir`);
  assert.equal(result.status, 0, result.stderr);
  const calls = result.stdout.trim().split("\n").map(line => line.split(result.root + "/").join(""));
  assert.equal(calls[0], "CHOWN -h root zz-opt-aetheus-agent/.", "root takes the folder back before anything else");
  assert.deepEqual(calls.slice(-2), ["CHOWN root:aetheus-agent zz-opt-aetheus-agent", "CHMOD 1775 zz-opt-aetheus-agent"], "and gives it back last");
  const lines = [...calls].sort();
  const agentOwned = lines.filter(line => line.startsWith("GIVE ")).join(" ");
  for (const entry of ["appsettings.json", "Aetheus.Agent.Linux.dll", "data", "aetheus-fn"]) assert.ok(agentOwned.includes(`zz-opt-aetheus-agent/${entry}`), entry);
  assert.doesNotMatch(agentOwned, /install-agent-linux\.sh|agent-host-config/);
  assert.ok(lines.includes("CHOWN root:aetheus-agent zz-opt-aetheus-agent"), lines.join("\n"));
  assert.ok(lines.includes("CHMOD 1775 zz-opt-aetheus-agent"), lines.join("\n"));
  assert.ok(lines.includes("CHOWN -R root:root zz-opt-aetheus-agent/install-agent-linux.sh"), lines.join("\n"));
  assert.ok(lines.includes("CHOWN -R root:root zz-opt-aetheus-agent/agent-host-config"), lines.join("\n"));
  assert.ok(lines.includes("CHMOD 755 zz-opt-aetheus-agent/install-agent-linux.sh"), lines.join("\n"));
  assert.ok(lines.some(line => line.startsWith("CHMOD go-w ") && line.includes("agent-host-config/manifest")), lines.join("\n"));
});

test("the install and the upgrade replace the two root entries and never chown the whole INSTALL_DIR to the agent", () => {
  assert.doesNotMatch(installer, /chown -R "\$AGENT_USER:\$AGENT_GROUP" "\$INSTALL_DIR"\n/);
  const place = extractFunction("place_payload");
  assert.match(place, /take_dir_back "\$INSTALL_DIR\/\."[\s\S]*rm -rf -- "\$\{INSTALL_DIR:\?\}\/\$\{_pp_entry##\*\/\}"\n\s+mv -T -- "\$_pp_entry"/, "each entry is removed, then the new one is renamed into place");
  assert.doesNotMatch(installer, /cp -[rR]P? \{\} "\$INSTALL_DIR\//, "nothing is copied into INSTALL_DIR");
});

test("a supervisor rollback keeps the installer and its templates root's", () => {
  const restore = supervisor.slice(supervisor.indexOf("restore_previous_agent() {\n"), supervisor.indexOf("\n}\n", supervisor.indexOf("restore_previous_agent() {\n")));
  assert.doesNotMatch(restore, /chown -R aetheus-agent:aetheus-agent "\$install_dir"\n/);
  // The saved copy carries the owners (cp -a); its proof with a real account is in tests/agent-installer-links.
  assert.match(restore, /cp -a "\$rollback"\/\. "\$install_dir"\//);
  assert.doesNotMatch(restore, /chown -hR/);
  assert.match(restore, /chown root:aetheus-agent "\$install_dir"\n\s+chmod 1775 "\$install_dir"/);
});

// O-36: write_system_update and remove_system_update run as they ship, with the real template renderer and the real
// templates, on a host whose /etc and /usr are moved under the temporary root. visudo and systemctl are stand-ins.
function systemUpdateScenario({ visudo = 0, steps = ["write_system_update"] } = {}) {
  const functions = ["render_host_config", "write_system_update", "remove_system_update"].map(extractFunction).join("");
  const result = run(`${stubs}
HOST_CONFIG_DIR="${hostConfigDir}"
AGENT_USER="aetheus-agent"
SYSTEM_UPDATE_HELPER_PATH="$ROOT/usr/local/lib/aetheus/aetheus-system-update"
SYSTEM_UPDATE_UNIT_PATH="$ROOT/etc/systemd/system/aetheus-system-update.service"
SYSTEM_UPDATE_SUDOERS_FILE="$ROOT/etc/sudoers.d/aetheus-system-update"
mkdir -p "$ROOT/usr/local/lib/aetheus" "$ROOT/etc/systemd/system" "$ROOT/etc/sudoers.d"
ensure_helper_dir() { :; }
chown() { echo "CALL chown $*" | sed "s#$ROOT##g"; }
systemctl() { echo "CALL systemctl $*"; }
visudo() { echo "CALL visudo $*" | sed "s#$ROOT##g"; return ${visudo}; }
${functions}
( ${steps.join("; ")} ); echo "STATUS $?"
for f in "$SYSTEM_UPDATE_SUDOERS_FILE" "$SYSTEM_UPDATE_UNIT_PATH" "$SYSTEM_UPDATE_HELPER_PATH"; do
    if [ -f "$f" ]; then echo "LEFT $f" | sed "s#$ROOT##g"; fi
done
echo "SUDOERS_BEGIN"; if [ -f "$SYSTEM_UPDATE_SUDOERS_FILE" ]; then cat "$SYSTEM_UPDATE_SUDOERS_FILE"; fi; echo "SUDOERS_END"
echo "UNIT_BEGIN"; if [ -f "$SYSTEM_UPDATE_UNIT_PATH" ]; then sed "s#$ROOT##g" "$SYSTEM_UPDATE_UNIT_PATH"; fi; echo "UNIT_END"
`);
  assert.equal(result.status, 0, result.stderr);
  const between = (start, end) => result.stdout.slice(result.stdout.indexOf(`${start}\n`) + start.length + 1, result.stdout.indexOf(`${end}\n`));
  const lines = result.stdout.split("\n");
  return {
    status: Number(lines.find(line => line.startsWith("STATUS "))?.slice(7)),
    left: lines.filter(line => line.startsWith("LEFT ")).map(line => line.slice(5)),
    calls: lines.filter(line => line.startsWith("CALL ")).map(line => line.slice(5)),
    sudoers: between("SUDOERS_BEGIN", "SUDOERS_END"),
    unit: between("UNIT_BEGIN", "UNIT_END")
  };
}

test("the system-update right installs the root oneshot unit, its helper and the one exact start grant, checked by visudo", () => {
  const result = systemUpdateScenario();
  assert.equal(result.status, 0);
  assert.deepEqual(result.left.sort(), [
    "/etc/sudoers.d/aetheus-system-update", "/etc/systemd/system/aetheus-system-update.service", "/usr/local/lib/aetheus/aetheus-system-update"
  ]);
  const grants = result.sudoers.split("\n").filter(line => line.trim() && !line.startsWith("#") && !line.startsWith("Defaults"));
  assert.deepEqual(grants, [
    "Cmnd_Alias AETHEUS_SYSTEM_UPDATE = \\",
    "    /bin/systemctl --no-block start aetheus-system-update.service",
    "aetheus-agent ALL=(root) NOPASSWD: AETHEUS_SYSTEM_UPDATE"
  ]);
  assert.doesNotMatch(result.sudoers, /[*?[\]]/, "no sudoers wildcard");
  assert.match(result.unit, /^Type=oneshot$/m);
  assert.match(result.unit, /^ExecStart=\/usr\/local\/lib\/aetheus\/aetheus-system-update$/m);
  assert.match(result.unit, /^TimeoutStartSec=\d+$/m);
  for (const breaksDpkg of ["ProtectSystem", "ProtectKernelModules", "ProtectHome", "ReadOnlyPaths", "NoNewPrivileges"]) {
    assert.doesNotMatch(result.unit, new RegExp(`^${breaksDpkg}=`, "m"), breaksDpkg);
  }
  assert.doesNotMatch(result.unit, /^\[Install\]$/m, "never started on its own");
  assert.ok(result.calls.includes("visudo -cf /etc/sudoers.d/aetheus-system-update"));
  assert.ok(result.calls.includes("systemctl daemon-reload"));
  assert.ok(result.calls.includes("chown root:root /usr/local/lib/aetheus/aetheus-system-update"));
});

test("a system-update grant that visudo refuses leaves nothing behind and fails the install", () => {
  const result = systemUpdateScenario({ visudo: 1 });
  assert.notEqual(result.status, 0);
  assert.deepEqual(result.left, []);
});

test("taking the system-update right back removes the grant, the unit and the helper", () => {
  const result = systemUpdateScenario({ steps: ["write_system_update", "remove_system_update"] });
  assert.equal(result.status, 0);
  assert.deepEqual(result.left, []);
  assert.equal(result.calls.filter(call => call === "systemctl daemon-reload").length, 2);
});

test("the purge takes the system-update right back", () => {
  const purge = installer.slice(installer.indexOf('if [ "$MODE" = "purge" ]; then'), installer.indexOf("# Mode: UPGRADE"));
  assert.match(purge, /\[ -f "\$SYSTEM_UPDATE_SUDOERS_FILE" \]/);
  assert.match(purge, /\n\s+remove_system_update\n/);
});

// ADR-066: write_reboot_timer and remove_host_reboot run as they ship, with the real renderer and templates, on a host whose
// /etc, /usr and /var are moved under the temporary root. `before` prepares that host.
function rebootTimerScenario({ visudo = 0, before = "", steps = ["write_reboot_timer"] } = {}) {
  const functions = ["render_host_config", "host_dir_is_sticky", "write_reboot_timer", "remove_folder_if_empty", "remove_host_reboot"].map(extractFunction).join("");
  const result = run(`${stubs}
HOST_CONFIG_DIR="${hostConfigDir}"
AGENT_USER="aetheus-agent"
AETHEUS_HELPER_DIR="$ROOT/usr/local/lib/aetheus"
REBOOT_MANAGE_SUDOERS_FILE="$ROOT/etc/sudoers.d/aetheus-reboot"
REBOOT_TIMER_SUDOERS_FILE="$ROOT/etc/sudoers.d/aetheus-reboot-timer"
REBOOT_TIMER_HELPER_PATH="$AETHEUS_HELPER_DIR/reboot-timer"
NIGHTLY_REBOOT_CHECK_PATH="$AETHEUS_HELPER_DIR/nightly-reboot-check"
NIGHTLY_REBOOT_UNIT_DIR="$ROOT/etc/systemd/system"
NIGHTLY_REBOOT_STATE_DIR="$ROOT/var/lib/aetheus-nightly-reboot"
mkdir -p "$AETHEUS_HELPER_DIR" "$NIGHTLY_REBOOT_UNIT_DIR" "$ROOT/etc/sudoers.d" "$ROOT/var/lib"
ensure_helper_dir() { :; }
chown() { echo "CALL chown $*" | sed "s#$ROOT##g"; }
systemctl() { echo "CALL systemctl $*"; }
visudo() { echo "CALL visudo $*" | sed "s#$ROOT##g"; return ${visudo}; }
${functions}
${before}
( set -e; ${steps.join("; ")} ); echo "STATUS $?"
(cd "$ROOT" && find etc usr var -type f | sort | sed "s#^#LEFT /#")
echo "SUDOERS_BEGIN"; if [ -f "$REBOOT_TIMER_SUDOERS_FILE" ]; then sed "s#$ROOT##g" "$REBOOT_TIMER_SUDOERS_FILE"; fi; echo "SUDOERS_END"
`);
  assert.equal(result.status, 0, result.stderr);
  const lines = result.stdout.split("\n");
  return {
    status: Number(lines.find(line => line.startsWith("STATUS "))?.slice(7)),
    left: lines.filter(line => line.startsWith("LEFT ")).map(line => line.slice(5)),
    calls: lines.filter(line => line.startsWith("CALL ")).map(line => line.slice(5)),
    sudoers: result.stdout.slice(result.stdout.indexOf("SUDOERS_BEGIN\n") + 14, result.stdout.indexOf("SUDOERS_END\n"))
  };
}
const nightlyTimer = 'printf "timer" > "$NIGHTLY_REBOOT_UNIT_DIR/aetheus-nightly-reboot.timer"; printf "service" > "$NIGHTLY_REBOOT_UNIT_DIR/aetheus-nightly-reboot.service"';
const nightlyUnits = ["/etc/systemd/system/aetheus-nightly-reboot.service", "/etc/systemd/system/aetheus-nightly-reboot.timer"];
const rebootTimerFiles = [
  "/etc/sudoers.d/aetheus-reboot-timer", "/usr/local/lib/aetheus/nightly-reboot-check", "/usr/local/lib/aetheus/reboot-timer",
  "/var/lib/aetheus-nightly-reboot/lock"
];

test("the reboot right installs the timer helper and its path-only grant, and creates no timer", () => {
  const result = rebootTimerScenario();
  assert.equal(result.status, 0);
  assert.deepEqual(result.left, rebootTimerFiles);
  const grants = result.sudoers.split("\n").filter(line => line.trim() && !line.startsWith("#") && !line.startsWith("Defaults"));
  assert.deepEqual(grants, [
    "Cmnd_Alias AETHEUS_REBOOT_TIMER = /usr/local/lib/aetheus/reboot-timer",
    "aetheus-agent ALL=(root) NOPASSWD: AETHEUS_REBOOT_TIMER"
  ]);
  assert.doesNotMatch(result.sudoers, /nightly-reboot-check/, "the check is granted to nobody");
  assert.ok(result.calls.includes("visudo -cf /etc/sudoers.d/aetheus-reboot-timer"));
  assert.ok(result.calls.includes("chown root:root /usr/local/lib/aetheus/reboot-timer.new"), "root's before it takes its place");
});

test("an upgrade leaves an existing nightly reboot timer as it is", () => {
  const result = rebootTimerScenario({ before: nightlyTimer, steps: ["write_reboot_timer", 'grep -qx timer "$NIGHTLY_REBOOT_UNIT_DIR/aetheus-nightly-reboot.timer"'] });
  assert.equal(result.status, 0);
  assert.deepEqual(result.left, [rebootTimerFiles[0], ...nightlyUnits, ...rebootTimerFiles.slice(1)]);
  assert.deepEqual(result.calls.filter(call => call.startsWith("systemctl ")), []);
});

test("a timer grant that visudo refuses is not left behind and fails the install", () => {
  const result = rebootTimerScenario({ visudo: 1 });
  assert.notEqual(result.status, 0);
  assert.ok(!result.left.includes("/etc/sudoers.d/aetheus-reboot-timer"));
});

test("taking the reboot right back disarms and removes the timer, both grants, the helper and its state", () => {
  const result = rebootTimerScenario({
    before: `printf x > "$REBOOT_MANAGE_SUDOERS_FILE"; ${nightlyTimer}`,
    steps: ["write_reboot_timer", 'printf x > "$NIGHTLY_REBOOT_STATE_DIR/last"', "remove_host_reboot"]
  });
  assert.equal(result.status, 0);
  assert.deepEqual(result.left, []);
  assert.deepEqual(result.calls.filter(call => call.startsWith("systemctl ")), [
    "systemctl disable --now aetheus-nightly-reboot.timer", "systemctl stop aetheus-nightly-reboot.service", "systemctl daemon-reload"
  ]);
});

test("a host that never had the reboot right is not touched", () => {
  const result = rebootTimerScenario({ steps: ["remove_host_reboot"] });
  assert.equal(result.status, 0);
  assert.deepEqual(result.left, []);
  assert.deepEqual(result.calls, []);
});

test("the capability and the purge drive the timer helper", () => {
  assert.match(extractFunction("apply_sudoers"),
    /if \[ "\$ENABLE_HOST_REBOOT" -eq 1 \]; then\n\s+write_host_reboot_sudoers\n\s+write_reboot_timer\n\s+else\n\s+remove_host_reboot\n/);
  const purge = installer.slice(installer.indexOf('if [ "$MODE" = "purge" ]; then'), installer.indexOf("# Mode: UPGRADE"));
  assert.match(purge, /\n\s+remove_host_reboot\n/);
});

// The root update supervisor downloads and installs, as root, what it finds at the URL of
// /etc/aetheus-agent-update-url. That URL used to be rewritten on every upgrade from the ServerUrl of
// appsettings.json, a file the agent account writes: a compromised agent could repoint root at its own
// server. An upgrade and a supervisor bootstrap now keep the URL root pinned; only the operator's
// --server-url changes it, and a host where root never pinned one takes the agent's value once.
function updateUrlScenario({ pinned = "https://aetheus-api.example.com\n", agentUrl = "https://zz-attacker.example.net", serverUrl = "", preamble = "", mode = "upgrade" } = {}) {
  const result = run(`${stubs}
${preamble}
MODE='${mode}'
AGENT_UPDATE_URL_FILE="$ROOT/etc-aetheus-agent-update-url"
${pinned === null ? "" : `printf '%s' '${pinned}' > "$AGENT_UPDATE_URL_FILE"`}
SERVER_URL='${serverUrl}'
${extractFunction("paths_others_can_change")}
${extractFunction("update_server_url_valid")}
${extractFunction("pinned_update_server_url")}
${extractFunction("resolve_update_server_url")}
resolve_update_server_url '${agentUrl}'
echo "STATUS=$?"
echo "UPDATE_SERVER_URL=$UPDATE_SERVER_URL"`);
  return { ...result, ...values(result.stdout) };
}

test("an agent-written ServerUrl never changes the update URL root pinned", () => {
  const result = updateUrlScenario();
  assert.equal(result.STATUS, "0", result.stdout + result.stderr);
  assert.equal(result.UPDATE_SERVER_URL, "https://aetheus-api.example.com");
  assert.match(result.stdout, /WARN The agent's ServerUrl \(https:\/\/zz-attacker\.example\.net\) differs from the pinned update URL; keeping https:\/\/aetheus-api\.example\.com\./);
});

test("the operator's --server-url re-pins the update URL, and only a plain HTTPS one", () => {
  const moved = updateUrlScenario({ serverUrl: "https://aetheus-api-new.example.com" });
  assert.equal(moved.STATUS, "0", moved.stdout + moved.stderr);
  assert.equal(moved.UPDATE_SERVER_URL, "https://aetheus-api-new.example.com");
  for (const serverUrl of ["http://zz-remote.example.com", "https://zz.example.com/$(id)", "http://localhost.zz-evil.example.com", "http://127.0.0.1.nip.io"]) {
    const refused = updateUrlScenario({ serverUrl });
    assert.equal(refused.STATUS, "1", serverUrl);
    assert.equal(refused.UPDATE_SERVER_URL, "", serverUrl);
    assert.match(refused.stdout, /ERROR --server-url must be one plain HTTPS URL/);
  }
});

// No trust on first use: on a host where root never pinned an update URL, the agent's ServerUrl (a file
// the agent account writes) is never taken, even once; the operator gives the URL, and the refusal says how.
for (const mode of ["upgrade", "bootstrap-update-supervisor"]) {
  test(`a --${mode} on a host where root never pinned an update URL requires the operator's --server-url`, () => {
    const result = updateUrlScenario({ pinned: null, agentUrl: "https://aetheus-api.example.com", mode });
    assert.equal(result.STATUS, "1", result.stdout + result.stderr);
    assert.equal(result.UPDATE_SERVER_URL, "");
    assert.match(result.stdout, /ERROR No update URL pinned yet \(.*etc-aetheus-agent-update-url\): the agent's ServerUrl is never trusted for it; nothing was changed\./);
    assert.ok(result.stdout.includes(`ERROR   sudo sh install-agent-linux.sh --${mode} --server-url <API URL of your Aetheus server>\n`), result.stdout);
    assert.doesNotMatch(result.stdout, /WARN No update URL pinned yet/);
    const given = updateUrlScenario({ pinned: null, agentUrl: "https://zz-attacker.example.net", serverUrl: "https://aetheus-api.example.com", mode });
    assert.equal(given.STATUS, "0", given.stdout + given.stderr);
    assert.equal(given.UPDATE_SERVER_URL, "https://aetheus-api.example.com");
  });
}

test("an update URL file another account could change, or holding no valid URL, is refused", () => {
  const foreign = updateUrlScenario({ preamble: foreignOwner });
  assert.equal(foreign.STATUS, "1", foreign.stdout + foreign.stderr);
  assert.equal(foreign.UPDATE_SERVER_URL, "");
  assert.match(foreign.stdout, /ERROR .*etc-aetheus-agent-update-url is not root's alone or holds no valid URL; nothing was changed\./);
  const garbage = updateUrlScenario({ pinned: "https://zz.example.com/$(id)\n" });
  assert.equal(garbage.STATUS, "1");
  assert.doesNotMatch(garbage.stdout, /UPDATE_SERVER_URL=https/);
});

test("the upgrade and the bootstrap pin the resolved URL, resolved before anything is stopped", () => {
  const upgrade = installer.slice(installer.indexOf('if [ "$MODE" = "upgrade" ]; then'), installer.indexOf("# Mode: INSTALL"));
  const bootstrap = installer.slice(installer.indexOf('if [ "$MODE" = "bootstrap-update-supervisor" ]; then'), installer.indexOf("# Mode: PURGE"));
  for (const [label, block] of [["upgrade", upgrade], ["bootstrap", bootstrap]]) {
    assert.match(block, /resolve_update_server_url "\$EXISTING_URL" \|\| exit 1\n/, label);
    assert.match(block, /install_agent_update_supervisor "\$UPDATE_SERVER_URL"\n/, label);
    assert.doesNotMatch(block, /install_agent_update_supervisor "\$EXISTING_URL"/, label);
  }
  assert.ok(upgrade.indexOf("resolve_update_server_url") < upgrade.indexOf("\n    stop_service\n"), "a refusal changes nothing");
});

// The root worker itself, run as shipped with its paths moved under the test's own temp dir and every
// system command a stand-in: it must refuse a URL file that is not root's alone before any download.
const worker = readFileSync(resolve("deploy/agent-host-config/agent-update/agent-posture-upgrade"), "utf8").replace(/\r\n/g, "\n");

function workerScenario({ owner = "root", url = "https://aetheus-api.example.com\n", version = "1.9.0", archiveName = null } = {}) {
  const root = mkdtempSync(join(tmpdir(), "aetheus-worker-")).replace(/\\/g, "/");
  try {
    mkdirSync(`${root}/var-lib`);
    mkdirSync(`${root}/opt`);
    mkdirSync(`${root}/tmp`);
    const uid = spawnSync("id", ["-u"], { encoding: "utf8" }).stdout.trim();
    // Only the owner the check trusts is swapped: root on a host, the test account here (trusted) or
    // another account (a file root does not own).
    const shipped = worker
      .replaceAll("/var/lib/aetheus-agent", `${root}/var-lib`)
      .replace('server_url_file="/etc/aetheus-agent-update-url"', `server_url_file="${root}/etc-aetheus-agent-update-url"`)
      .replace('posture_file="/etc/aetheus-agent-posture-version"', `posture_file="${root}/etc-aetheus-agent-posture-version"`)
      .replace('install_dir="/opt/aetheus-agent"', `install_dir="${root}/opt"`)
      .replace("mktemp -d /var/tmp/aetheus-agent-upgrade.XXXXXX", `mktemp -d "${root}/tmp/aetheus-agent-upgrade.XXXXXX"`)
      .replace("! -user 0 ", `! -user ${owner === "root" ? uid : "4242"} `);
    const standIns = `sleep() { :; }
chown() { :; }
systemctl() { echo "CALL=systemctl $*"; }
curl() { echo "CALL=curl $*"; return 22; }
${noAgentAccount}
id() { if [ "$*" = aetheus-agent ]; then return 0; fi; command id "$@"; }
setsid() { [ "$1" = -w ] || return 125; shift; "$@"; }
runuser() {
    [ "$1 $2 $3" = "-u aetheus-agent --" ] || return 125
    shift 3
    printf '%s\\n' "$*" >> "${root}/as-agent"
    "$@"
}
`;
    const body = shipped.replace("set -eu\n", `set -eu\n${standIns}`);
    writeFileSync(`${root}/worker.sh`, body);
    writeFileSync(`${root}/etc-aetheus-agent-update-url`, url);
    const sha = "a".repeat(64);
    const commit = "b".repeat(40);
    const name = archiveName ?? `aetheus-agent-linux-x64-v${version}.tar.gz`;
    writeFileSync(`${root}/var-lib/.agent-posture-upgrade-request`, `${version}\t${name}\t42\t${sha}\t${commit}\n`);
    const result = spawnSync("sh", [`${root}/worker.sh`], { encoding: "utf8" });
    const resultFile = `${root}/var-lib/.agent-posture-upgrade-result`;
    return {
      ...result,
      calls: result.stdout.split("\n").filter(line => line.startsWith("CALL=")).map(line => line.slice(5)),
      result: existsSync(resultFile) ? readFileSync(resultFile, "utf8").split("\t") : [],
      asAgent: existsSync(`${root}/as-agent`) ? readFileSync(`${root}/as-agent`, "utf8").split("\n").filter(Boolean) : []
    };
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
}

test("the root worker downloads only from an update URL file root alone can change", () => {
  const refused = workerScenario({ owner: "another account" });
  assert.equal(refused.status, 21, refused.stdout + refused.stderr);
  assert.equal(refused.result[0], "failed");
  assert.equal(refused.result[4], "untrusted-server-url");
  assert.ok(!refused.calls.some(call => call.startsWith("curl")), "nothing is downloaded");

  const trusted = workerScenario({ owner: "root" });
  assert.equal(trusted.result[4], "download", trusted.stdout + trusted.stderr);
  assert.ok(trusted.asAgent.some(command => command.startsWith("dd if=")), `the request is read with the agent account's rights: ${trusted.asAgent.join(" | ")}`);
  assert.ok(trusted.asAgent.some(command => command.includes("/var-lib/.agent-posture-upgrade-result")), `the result is written with them: ${trusted.asAgent.join(" | ")}`);
  assert.ok(trusted.calls.some(call => call.includes("https://aetheus-api.example.com/downloads/releases/1.9.0/aetheus-agent-linux-x64-v1.9.0.tar.gz")), trusted.calls.join("\n"));
});

// The URL check of the installer and of the root worker is one function, word for word, so the two can
// never disagree on what the supervisor may download from. Run here on both copies.
function workerSharedFunctions() {
  const text = supervisor.replace(/\r\n/g, "\n");
  const end = text.indexOf("# --- End of the functions shared with the installer ---");
  assert.ok(end > 0, "the shared functions of the worker are found");
  return text.slice(text.indexOf("# Runs a command with the rights of the agent account"), end);
}

test("the installer and the root worker share the functions for the agent's folders, word for word", () => {
  const shared = workerSharedFunctions();
  assert.match(shared, /as_agent\(\) \{[\s\S]*write_as_agent\(\) \{[\s\S]*take_dir_back\(\) \{[\s\S]*copy_installed_agent\(\) \{/);
  assert.ok(installer.includes(`${shared}# --- End of the functions shared with the update supervisor ---`), "the two copies differ");
});

const workerFunction = name => {
  const start = worker.indexOf(`\n${name}() {\n`);
  assert.ok(start >= 0, `${name}() is defined in the worker`);
  return worker.slice(start + 1, worker.indexOf("\n}\n", start + 1) + 3);
};

test("the installer and the root worker share the same update URL check, word for word", () => {
  assert.equal(workerFunction("update_server_url_valid"), extractFunction("update_server_url_valid"));
});

const acceptedUpdateUrls = [
  "https://aetheus-api.example.com", "https://aetheus-api.example.com/", "https://aetheus-api.example.com:8443/api",
  "http://localhost", "http://localhost:5000", "http://localhost:5000/api", "http://127.0.0.1", "http://127.0.0.1:8080/x",
  "http://[::1]", "http://[::1]:5000"
];
const refusedUpdateUrls = [
  "http://localhost.zz-evil.example.com", "http://127.0.0.1.nip.io", "http://localhostzz.example.com",
  "http://127.0.0.1zz.example.com", "http://[::1].zz.example.com", "http://localhost:80@zz-evil.example.com",
  "http://localhost:", "http://localhost:80x", "http://localhost:80:81", "http://zz-remote.example.com",
  "http://10.0.0.5", "ftp://zz.example.com", "https://", "https://zz.example.com/$(id)", "https://zz.example.com/a b", ""
];
for (const [label, source] of [["installer", () => extractFunction("update_server_url_valid")], ["worker", () => workerFunction("update_server_url_valid")]]) {
  test(`the ${label} anchors the loopback HTTP exception to the host itself`, () => {
    const cases = [...acceptedUpdateUrls, ...refusedUpdateUrls];
    const result = run(`${source()}
${cases.map((url, i) => `if update_server_url_valid '${url.replace(/'/g, "'\\''")}'; then echo "URL ${i} ok"; else echo "URL ${i} no"; fi`).join("\n")}`);
    const seen = Object.fromEntries(result.stdout.split("\n").filter(line => line.startsWith("URL ")).map(line => line.slice(4).split(" ")));
    cases.forEach((url, i) => assert.equal(seen[i], acceptedUpdateUrls.includes(url) ? "ok" : "no", `${label}: ${url}`));
  });
}

test("the root worker refuses a non-loopback http or look-alike loopback URL before any download", () => {
  for (const url of ["http://localhost.zz-evil.example.com\n", "http://127.0.0.1.nip.io\n", "http://zz-remote.example.com\n"]) {
    const result = workerScenario({ url });
    assert.equal(result.status, 16, url + result.stdout + result.stderr);
    assert.equal(result.result[4], "invalid-server-url", url);
    assert.ok(!result.calls.some(call => call.startsWith("curl")), `${url}: nothing is downloaded`);
  }
});

test("the root worker's download cannot be redirected off HTTPS", () => {
  const https = workerScenario();
  const curl = https.calls.find(call => call.startsWith("curl"));
  assert.ok(curl, https.stdout + https.stderr);
  assert.match(curl, / --proto =https --proto-redir =https /);
  const loopback = workerScenario({ url: "http://127.0.0.1:5000\n" });
  const devCurl = loopback.calls.find(call => call.startsWith("curl"));
  assert.ok(devCurl, loopback.stdout + loopback.stderr);
  assert.match(devCurl, / --proto =http --proto-redir =https /);
  assert.ok(devCurl.includes("http://127.0.0.1:5000/downloads/releases/1.9.0/aetheus-agent-linux-x64-v1.9.0.tar.gz"), devCurl);
});

// The version is part of the download path: anything but MAJOR.MINOR.PATCH with an optional -suffix of
// [0-9A-Za-z.-] (no '/', no '..') is refused, so no ../ can reach another file served by the back.
test("the root worker downloads only a strict release version, with the archive named after it", () => {
  for (const version of ["1.9.0", "1.2.398", "1.2.398-ci.5", "10.0.1-rc-1"]) {
    const result = workerScenario({ version });
    assert.equal(result.result[4], "download", `${version}: ${result.stdout}${result.stderr}`);
  }
  for (const version of ["..", "../../zz", "1.9.0/../..", "1.9", "1.9.0.1", "1.9.0.", ".1.9.0", "1..9.0", "1.9.0-", "1.9.0-a..b", "1.9.0-..", "1.9.0+zz", "v1.9.0", "1.9.0-a/b", "1.9.0_x", "a.b.c"]) {
    const result = workerScenario({ version });
    assert.equal(result.status, 10, `${version}: ${result.stdout}${result.stderr}`);
    assert.equal(result.result[4], "invalid-version", version);
    assert.ok(!result.calls.some(call => call.startsWith("curl")), `${version}: nothing is downloaded`);
  }
  const renamed = workerScenario({ version: "1.9.0", archiveName: "aetheus-agent-linux-x64-v1.8.0.tar.gz" });
  assert.equal(renamed.status, 11, renamed.stdout + renamed.stderr);
  assert.equal(renamed.result[4], "invalid-archive-name");
  assert.ok(!renamed.calls.some(call => call.startsWith("curl")));
});

// Production 2026-12-17 ("install-agent-linux.sh: 336: cannot create /opt/aetheus-agent/appsettings.json:
// Permission denied", fresh install and reinstall alike). The installer copies the payload (which carries
// appsettings.json), own_install_dir hands that file to the agent and makes INSTALL_DIR root:group 1775, and
// only then render_host_config writes appsettings.json as root. With fs.protected_regular=2 the kernel refuses
// root an O_CREAT open of a file another user owns in a sticky, group-writable directory, so `cat >` failed.
// The render now goes through a temp file of the same directory and a rename (install_rendered_by_rename).
// The helpers are taken when the installer defines them, so these tests also run (and fail for the right reason) against
// the installer as it was before they existed: render_host_config alone, writing with `cat >`.
const renderFunctions = () => ["render_host_config", "host_dir_is_sticky", "install_rendered_by_rename", "hand_config_to_agent"]
  .filter(name => installer.includes(`\n${name}() {\n`)).map(extractFunction).join("");
const renderVariables = `HOST_CONFIG_DIR="${hostConfigDir}"
SERVER_URL_J="https://zz-server.example.com"; REG_TOKEN_J="zz-token"; AGENT_NAME_J="zz-agent"; WORK_DIR_J="/var/lib/zz"
ALLOW_INSECURE_JSON=false; DOCKER_STORAGE_DEPLOYMENT_ONLY=false`;

// Independent of the kernel feature: observes the replacement itself (new inode, rendered content, mode kept,
// no owner carried, no leftover) with the directory declared sticky.
test("render_host_config in a sticky directory replaces the file by rename, keeps its mode and leaves nothing behind", () => {
  const result = run(`${stubs}
${renderVariables}
${renderFunctions()}
host_dir_is_sticky() { return 0; }
chown() { echo "CALL chown $*" | sed "s#$ROOT##g"; }
mkdir -p "$ROOT/opt"
printf 'payload copy\\n' > "$ROOT/opt/appsettings.json"
chmod 640 "$ROOT/opt/appsettings.json"
before="$(ls -i "$ROOT/opt/appsettings.json" | awk '{print $1}')"
render_host_config agent/appsettings.json "$ROOT/opt/appsettings.json"
after="$(ls -i "$ROOT/opt/appsettings.json" | awk '{print $1}')"
[ "$before" != "$after" ] && echo "REPLACED=yes" || echo "REPLACED=no"
echo "MODE=$(stat -c %a "$ROOT/opt/appsettings.json")"
grep -c 'zz-server.example.com' "$ROOT/opt/appsettings.json" | sed 's/^/RENDERED=/'
ls -A "$ROOT/opt" | sed 's/^/ENTRY /'
`);
  assert.equal(result.status, 0, result.stdout + result.stderr);
  const out = values(result.stdout);
  assert.equal(out.REPLACED, "yes", "the file is replaced by a rename, never written in place");
  assert.equal(out.RENDERED, "1");
  assert.equal(out.MODE, process.platform === "win32" ? out.MODE : "640", "the mode of the replaced file is kept");
  assert.doesNotMatch(result.stdout, /CALL chown/, "the copy stays root's: the owner of the replaced file is never carried onto it");
  assert.deepEqual(result.stdout.split("\n").filter(line => line.startsWith("ENTRY ")), ["ENTRY appsettings.json"], "no temporary file is left");
});

// D17-IH2: a NEW appsettings.json (registration token) used to be renamed into the world-traversable 1775
// INSTALL_DIR with mode 644 and narrowed to 600 only by hand_config_to_agent a few ms later. The rename is
// the instant the file appears at its final path and it keeps the inode's mode, so the mode of the copy
// when mv runs (and of the destination right after, with nothing in between) is the mode every other
// account can see. Both are recorded around the real mv.
test("a new rendered file already has mode 600 when it appears at its final path, never 644 first", { skip: windowsPosixSkip }, () => {
  const result = run(`${stubs}
${renderVariables}
${renderFunctions()}
host_dir_is_sticky() { return 0; }
chown() { :; }
mv() {
  _mv_src="$2"; _mv_dst="$3"
  echo "MODE_BEFORE_RENAME=$(stat -c %a "$_mv_src")"
  command mv "$@" || return 1
  echo "MODE_AT_FINAL_PATH=$(stat -c %a "$_mv_dst")"
}
mkdir -p "$ROOT/opt"
[ ! -e "$ROOT/opt/appsettings.json" ] && echo "NEW=yes"
render_host_config agent/appsettings.json "$ROOT/opt/appsettings.json"
echo "MODE_AFTER_RENDER=$(stat -c %a "$ROOT/opt/appsettings.json")"
grep -c 'zz-token' "$ROOT/opt/appsettings.json" | sed 's/^/TOKEN_IN_FILE=/'
ls -A "$ROOT/opt" | sed 's/^/ENTRY /'
`);
  assert.equal(result.status, 0, result.stdout + result.stderr);
  const out = values(result.stdout);
  assert.equal(out.NEW, "yes");
  assert.equal(out.TOKEN_IN_FILE, "1", "the registration token is in the rendered file");
  assert.equal(out.MODE_BEFORE_RENAME, "600", "the copy is already private when it is renamed into place");
  assert.equal(out.MODE_AT_FINAL_PATH, "600", "the file is private from the instant it appears at its final path");
  assert.equal(out.MODE_AFTER_RENDER, "600");
  assert.deepEqual(result.stdout.split("\n").filter(line => line.startsWith("ENTRY ")), ["ENTRY appsettings.json"], "no temporary file is left");
});

test("render_host_config keeps writing in place outside a sticky directory", () => {
  const result = run(`${stubs}
${renderVariables}
${renderFunctions()}
host_dir_is_sticky() { return 1; }
mkdir -p "$ROOT/etc"
printf 'old\\n' > "$ROOT/etc/appsettings.json"
before="$(ls -i "$ROOT/etc/appsettings.json" | awk '{print $1}')"
render_host_config agent/appsettings.json "$ROOT/etc/appsettings.json"
after="$(ls -i "$ROOT/etc/appsettings.json" | awk '{print $1}')"
[ "$before" = "$after" ] && echo "INPLACE=yes" || echo "INPLACE=no"
`);
  assert.equal(result.status, 0, result.stdout + result.stderr);
  assert.equal(values(result.stdout).INPLACE, "yes");
});

test("render_host_config in a sticky directory never writes through a symbolic link planted at the destination", { skip: windowsPosixSkip }, () => {
  const result = run(`${stubs}
${renderVariables}
${renderFunctions()}
host_dir_is_sticky() { return 0; }
chown() { :; }
mkdir -p "$ROOT/opt"
printf 'victim\\n' > "$ROOT/victim"
ln -s "$ROOT/victim" "$ROOT/opt/appsettings.json"
render_host_config agent/appsettings.json "$ROOT/opt/appsettings.json"
[ -L "$ROOT/opt/appsettings.json" ] && echo "LINK=still" || echo "LINK=replaced"
echo "VICTIM=$(cat "$ROOT/victim")"
`);
  assert.equal(result.status, 0, result.stdout + result.stderr);
  const out = values(result.stdout);
  assert.equal(out.LINK, "replaced");
  assert.equal(out.VICTIM, "victim");
});

test("a render that fails to rename leaves no temporary file and stops the installation", () => {
  const result = run(`${stubs}
${renderVariables}
${renderFunctions()}
host_dir_is_sticky() { return 0; }
chown() { :; }
mv() { return 1; }
mkdir -p "$ROOT/opt"
printf 'keep\\n' > "$ROOT/opt/appsettings.json"
( render_host_config agent/appsettings.json "$ROOT/opt/appsettings.json" ); echo "STATUS=$?"
echo "CONTENT=$(cat "$ROOT/opt/appsettings.json")"
ls -A "$ROOT/opt" | sed 's/^/ENTRY /'
`);
  const out = values(result.stdout);
  assert.equal(out.STATUS, "1");
  assert.equal(out.CONTENT, "keep");
  assert.match(result.stdout, /ERROR Cannot replace .*appsettings\.json/);
  assert.deepEqual(result.stdout.split("\n").filter(line => line.startsWith("ENTRY ")), ["ENTRY appsettings.json"]);
});

// The real kernel behaviour, run for real as root with fs.protected_regular=2 (the sysctl is restored at the end):
// payload copy -> own_install_dir -> render_host_config -> chown/chmod, as the default install runs them, plus the
// copy an --upgrade makes over the files the agent already owns. Only a Linux root session able to write the sysctl
// (a privileged container) can run it; elsewhere it is skipped with that reason, never silently.
const protectedRegular = "/proc/sys/fs/protected_regular";
const canSetProtectedRegular = () => {
  if (process.platform !== "linux" || process.getuid?.() !== 0) return false;
  try { writeFileSync(protectedRegular, readFileSync(protectedRegular, "utf8")); return true; } catch { return false; }
};
const kernelSkip = canSetProtectedRegular() ? false : "needs a Linux root session allowed to write /proc/sys/fs/protected_regular (a privileged container)";

function withProtectedRegular(body) {
  const original = readFileSync(protectedRegular, "utf8").trim();
  writeFileSync(protectedRegular, "2");
  try { return body(); } finally { writeFileSync(protectedRegular, original); }
}

// The payload copy of the default install, as the installer runs it: prepared aside, then put in place.
const freshCopy = `UPGRADE_STAGING_MARKER=".aetheus-upgrade-staging"
${["physical_dir", "restore_executable_modes", "payload_copied_whole", "stage_payload", "place_payload"].map(extractFunction).join("")}
remove_upgrade_staging() { [ -z "$PAYLOAD_STAGE" ] || rm -rf "$PAYLOAD_STAGE"; }
stage_payload "$SCRIPT_DIR"
place_payload`;

// copy "installer" runs the installer's own copy block; "payload" also copies the default appsettings.json, the way the
// installer did before the fix, to prove the render alone survives an agent-owned file in the sticky directory.
const kernelScenario = (copy, steps) => `${stubs}
${renderVariables}
INSTALL_DIR="$ROOT/opt"; AGENT_USER=12345; AGENT_GROUP=12345; SCRIPT_DIR="$ROOT/payload"
INSTALLER_SELF_NAME="install-agent-linux.sh"; INSTALLER_TEMPLATES_NAME="agent-host-config"
${renderFunctions()}
${agentFolderFunctions}
${extractFunction("own_install_dir")}
mkdir -p "$ROOT/payload/agent-host-config" "$INSTALL_DIR"
printf '{"payload":true}\\n' > "$ROOT/payload/appsettings.json"
printf 'binary\\n' > "$ROOT/payload/Aetheus.Agent.Linux.dll"
printf '#!/bin/sh\\n' > "$ROOT/payload/install-agent-linux.sh"
${copy === "installer" ? freshCopy : 'cp -r "$ROOT/payload/"* "$INSTALL_DIR/"'}
own_install_dir
echo "PAYLOAD_FILE=$([ -e "$INSTALL_DIR/appsettings.json" ] && echo present || echo absent)"
${steps}
echo "OWNER=$(stat -c %u:%g "$INSTALL_DIR/appsettings.json")"
echo "MODE=$(stat -c %a "$INSTALL_DIR/appsettings.json")"
echo "DIR=$(stat -c %a "$INSTALL_DIR")"
grep -c 'zz-server.example.com' "$INSTALL_DIR/appsettings.json" | sed 's/^/RENDERED=/'
`;

// The render and the hand-over to the agent, cut out of the installer as the default install runs them.
const installRender = (() => {
  const start = installer.indexOf('render_host_config agent/appsettings.json "$INSTALL_DIR/appsettings.json"\n');
  const end = installer.indexOf("\nensure_optional_packages\n", start);
  assert.ok(start >= 0 && end > start, "the appsettings.json render of the default install is found");
  return installer.slice(start, end + 1);
})();
// The re-own of the --upgrade path, cut out of the installer (from own_install_dir to the else of the user check).
const upgradeReown = (() => {
  const start = installer.indexOf('    if id "$AGENT_USER" >/dev/null 2>&1; then\n        own_install_dir\n');
  const end = installer.indexOf("    else\n", start);
  assert.ok(start >= 0 && end > start, "the re-own of the upgrade path is found");
  return installer.slice(installer.indexOf("own_install_dir\n", start), end);
})();
const installSteps = installRender;

test("the default install copies the payload without its own appsettings.json", () => {
  assert.match(extractFunction("stage_payload"), /find "\$1" -maxdepth 1 -mindepth 1 \\\n\s+! -name 'appsettings\.json' /);
  assert.doesNotMatch(freshCopy, /cp -r "\$SCRIPT_DIR\/"\*/);
});

for (const [name, copy, payloadFile] of [
  ["a fresh install (the installer's own payload copy)", "installer", "absent"],
  ["a reinstall whose payload copy left an agent-owned appsettings.json in the sticky directory", "payload", "present"],
]) {
  test(`${name} writes appsettings.json as root after own_install_dir with fs.protected_regular=2`, { skip: kernelSkip }, () => {
    const result = withProtectedRegular(() => run(kernelScenario(copy, installSteps)));
    assert.equal(result.status, 0, result.stdout + result.stderr);
    const out = values(result.stdout);
    assert.equal(out.PAYLOAD_FILE, payloadFile);
    assert.equal(out.RENDERED, "1");
    assert.equal(out.OWNER, "12345:12345");
    assert.equal(out.MODE, "600");
    assert.equal(out.DIR, "1775", "INSTALL_DIR stays root:group 1775");
  });
}

test("the kernel protection is really active in the scenarios above: root cannot write over an agent-owned file there", { skip: kernelSkip }, () => {
  const probe = `if ( echo x > "$INSTALL_DIR/appsettings.json" ) 2>/dev/null; then echo "PROBE=allowed"; else echo "PROBE=refused"; fi
chown 12345:12345 "$INSTALL_DIR/appsettings.json"`;
  const result = withProtectedRegular(() => run(kernelScenario("payload", probe)));
  assert.equal(values(result.stdout).PROBE, "refused", result.stdout + result.stderr);
});

test("an --upgrade copy over files the agent owns still works with fs.protected_regular=2", { skip: kernelSkip }, () => {
  const upgrade = `printf '{"new":true}\\n' > "$ROOT/payload/Aetheus.Agent.Linux.dll"
${freshCopy}
${upgradeReown}
echo "DLL=$(cat "$INSTALL_DIR/Aetheus.Agent.Linux.dll")"`;
  const result = withProtectedRegular(() => run(kernelScenario("payload", upgrade)));
  assert.equal(result.status, 0, result.stdout + result.stderr);
  const out = values(result.stdout);
  assert.equal(out.DLL, '{"new":true}', result.stdout + result.stderr);
  assert.equal(out.OWNER, "12345:12345");
});

// A normal install prints no WARN (zero-warning rule): the memory limits are information, a MemoryMax under 1 GiB is not.
function memoryNotice({ memTotalKib, memoryMax = "" }) {
  const result = run(`${stubs}
MEMINFO_PATH="$ROOT/meminfo"; AGENT_MEMORY_LIMITS_FILE="$ROOT/memory.conf"
MEMORY_HIGH_OPTION=""; MEMORY_MAX_OPTION="${memoryMax}"; MEMORY_SWAP_MAX_OPTION=""
printf 'MemTotal:       ${memTotalKib} kB\\n' > "$MEMINFO_PATH"
${["memory_limit_valid", "memory_limit_mib", "compute_agent_memory_limits"].map(extractFunction).join("")}
compute_agent_memory_limits
`);
  assert.equal(result.status, 0, result.stdout + result.stderr);
  return result.stdout.split("\n").filter(line => /Agent memory limits/.test(line)).map(line => line.split(" ")[0]);
}

test("the default agent memory limits are an INFO line, not a warning", () => {
  assert.deepEqual(memoryNotice({ memTotalKib: 16 * 1024 * 1024 }), ["INFO"]);
  assert.deepEqual(memoryNotice({ memTotalKib: 16 * 1024 * 1024, memoryMax: "infinity" }), ["INFO"]);
});

test("a MemoryMax under 1 GiB is still a warning", () => {
  assert.deepEqual(memoryNotice({ memTotalKib: 16 * 1024 * 1024, memoryMax: "512M" }), ["WARN"]);
});

// The missing TeamSpeak credential is a warning only when TeamSpeak was asked for by name.
function teamspeakNotice(named) {
  const result = run(`${stubs}
INSTALL_DIR="$ROOT/opt"; AGENT_USER=zz; AGENT_GROUP=zz; ENABLE_TEAMSPEAK=1; TEAMSPEAK_NAMED=${named}
getent() { return 1; }
chown() { :; }
write_teamspeak_marker() { :; }
teamspeak_marker_has() { return 1; }
${agentFolderFunctions}
${extractFunction("ensure_teamspeak_access")}
mkdir -p "$ROOT/opt"
ensure_teamspeak_access
`);
  assert.equal(result.status, 0, result.stdout + result.stderr);
  return result.stdout.split("\n").filter(line => /credential/.test(line)).map(line => line.split(" ")[0]);
}

test("a missing TeamSpeak credential is a warning only when --enable-teamspeak named it", () => {
  assert.equal(teamspeakNotice(1)[0], "WARN");
  assert.deepEqual(teamspeakNotice(0), ["INFO"]);
});

// R2: a directory planted at the destination (the agent may mkdir in the group-writable INSTALL_DIR) must stop the
// installation. A plain `mv -f` would move the rendered file into that directory and report success.
test("render_host_config in a sticky directory stops when a directory sits at the destination", () => {
  const result = run(`${stubs}
${renderVariables}
${renderFunctions()}
host_dir_is_sticky() { return 0; }
chown() { :; }
mkdir -p "$ROOT/opt/appsettings.json"
( render_host_config agent/appsettings.json "$ROOT/opt/appsettings.json" ); echo "STATUS=$?"
ls -A "$ROOT/opt/appsettings.json" | sed 's/^/INSIDE /'
ls -A "$ROOT/opt" | sed 's/^/ENTRY /'
`);
  const out = values(result.stdout);
  assert.equal(out.STATUS, "1", result.stdout + result.stderr);
  assert.match(result.stdout, /ERROR Cannot replace .*appsettings\.json/);
  assert.deepEqual(result.stdout.split("\n").filter(line => line.startsWith("INSIDE ")), [], "nothing is written into the planted directory");
  assert.deepEqual(result.stdout.split("\n").filter(line => line.startsWith("ENTRY ")), ["ENTRY appsettings.json"], "no temporary file is left");
});

// R1, without the kernel: the hand-over to the agent never chowns or chmods through a symbolic link or a hard link.
for (const [kind, plant] of [
  ["a symbolic link", 'ln -s "$ROOT/victim" "$ROOT/opt/appsettings.json"'],
  ["a hard link to another file", 'ln "$ROOT/victim" "$ROOT/opt/appsettings.json"'],
  ["a directory", 'mkdir "$ROOT/opt/appsettings.json"'],
]) {
  test(`the hand-over of appsettings.json to the agent refuses ${kind}`, { skip: windowsPosixSkip }, () => {
    const result = run(`${stubs}
AGENT_USER=zz-agent; AGENT_GROUP=zz-agent
chown() { echo "CALL chown $*" | sed "s#$ROOT##g"; }
chmod() { echo "CALL chmod $*" | sed "s#$ROOT##g"; }
${["hand_config_to_agent"].filter(name => installer.includes(`\n${name}() {\n`)).map(extractFunction).join("")}
mkdir -p "$ROOT/opt"
printf 'victim\\n' > "$ROOT/victim"
${plant}
( ${installer.includes("\nhand_config_to_agent() {\n") ? 'hand_config_to_agent "$ROOT/opt/appsettings.json"' : 'chown "$AGENT_USER:$AGENT_GROUP" "$ROOT/opt/appsettings.json"; chmod 600 "$ROOT/opt/appsettings.json"'} ); echo "STATUS=$?"
`);
    assert.equal(values(result.stdout).STATUS, "1", result.stdout + result.stderr);
    assert.match(result.stdout, /ERROR Refusing to hand .*appsettings\.json/);
    assert.doesNotMatch(result.stdout, /CALL chmod|CALL chown zz-agent/, "nothing is given to the agent");
  });
}

// R1 with the kernel: the agent (uid 12345, member of the INSTALL_DIR group) really acts in the sticky directory with
// fs.protected_regular=2, through setpriv, against a root-owned victim outside the installation.
const agentScenario = attack => kernelScenario("installer", `chmod 755 "$ROOT"
as_agent() { setpriv --reuid=12345 --regid=12345 --clear-groups "$@"; }
printf 'victim\\n' > "$ROOT/victim"; chmod 644 "$ROOT/victim"
mkdir "$ROOT/victimdir"; chmod 755 "$ROOT/victimdir"
${attack}
echo "VICTIM_FILE=$(stat -c %u:%a "$ROOT/victim") $(cat "$ROOT/victim")"
echo "VICTIM_DIR=$(stat -c %u:%a "$ROOT/victimdir") $(ls -A "$ROOT/victimdir" | wc -l)"`);

const kernelAttacks = [
  ["an --upgrade whose appsettings.json the agent replaced by a link to a root file", `printf '{"old":true}\\n' > "$INSTALL_DIR/appsettings.json"; chown 12345:12345 "$INSTALL_DIR/appsettings.json"
as_agent sh -c 'rm -f "$1/appsettings.json" && ln -s "$2" "$1/appsettings.json"' _ "$INSTALL_DIR" "$ROOT/victim" || echo "PLANT=failed"
( ${upgradeReown} ); echo "STATUS=$?"`, "1"],
  ["an install whose appsettings.json the agent replaced by a link to a root directory", `printf '{"old":true}\\n' > "$INSTALL_DIR/appsettings.json"; chown 12345:12345 "$INSTALL_DIR/appsettings.json"
as_agent sh -c 'rm -f "$1/appsettings.json" && ln -s "$2" "$1/appsettings.json"' _ "$INSTALL_DIR" "$ROOT/victimdir" || echo "PLANT=failed"
( ${installRender} ); echo "STATUS=$?"`, "0"],
  ["an install during which the agent swaps the rendered copy for a link before the rename", `printf '{"old":true}\\n' > "$INSTALL_DIR/appsettings.json"; chown 12345:12345 "$INSTALL_DIR/appsettings.json"
mv() {
  for _t in "$INSTALL_DIR"/.appsettings.json.*; do
    as_agent sh -c 'rm -f "$1" && ln -s "$2" "$1"' _ "$_t" "$ROOT/victim" 2>/dev/null && echo "SWAP=done" || echo "SWAP=refused"
  done
  command mv "$@"
}
( ${installRender} ); echo "STATUS=$?"`, "0"],
];

for (const [name, attack, status] of kernelAttacks) {
  test(`${name} never hands a file outside the installation to the agent (fs.protected_regular=2)`, { skip: kernelSkip }, () => {
    const result = withProtectedRegular(() => run(agentScenario(attack)));
    const out = values(result.stdout);
    assert.notEqual(out.PLANT, "failed", "the agent could plant its link: " + result.stdout + result.stderr);
    assert.equal(out.STATUS, status, result.stdout + result.stderr);
    assert.equal(out.VICTIM_FILE, "0:644 victim", "the root file outside the installation is untouched: " + result.stdout + result.stderr);
    assert.equal(out.VICTIM_DIR, "0:755 0", "the root directory outside the installation is untouched and empty: " + result.stdout + result.stderr);
    if (status === "0") {
      assert.equal(out.OWNER, "12345:12345");
      assert.equal(out.MODE, "600");
      assert.equal(out.RENDERED, "1");
    }
  });
}

test("the agent can no longer touch the rendered copy before it is in place (fs.protected_regular=2)", { skip: kernelSkip }, () => {
  const result = withProtectedRegular(() => run(agentScenario(kernelAttacks[2][1])));
  assert.match(result.stdout, /SWAP=refused/, result.stdout + result.stderr);
  assert.doesNotMatch(result.stdout, /SWAP=done/);
});

// INST-27: the token is checked with the server before the previous agent is touched. curl is replaced by a stand-in that
// keeps what it received; the real curl against a real server is proved in the container of the installation.
function tokenCheck({ status = "204", body = "", hash = "ab12", curl = true }) {
  const curlStandIn = curl
    ? `curl() { printf '%s ' "$@" > "$ROOT/args"; cat > "$ROOT/stdin"; printf '%s\\n%s' '${body}' '${status}'; }`
    : `command() { [ "$2" != curl ] || return 1; }`;
  const result = run(`${stubs}
${extractFunction("json_escape")}
${extractFunction("check_registration_token")}
machine_id_hash() { printf '%s' '${hash}'; }
${curlStandIn}
SERVER_URL="https://api.example.test/"; REG_TOKEN="s3cret+/tok=="; AGENT_NAME='host "one"'
if check_registration_token; then echo "RC=0"; else echo "RC=1"; fi
if [ -f "$ROOT/args" ]; then printf 'ARGS=%s\\n' "$(cat "$ROOT/args")"; printf 'STDIN=%s\\n' "$(cat "$ROOT/stdin")"; fi
`);
  return { ...values(result.stdout), said: result.stdout.split("\n").filter(line => /^(INFO|WARN|ERROR) /.test(line)).join("\n") };
}

test("an accepted token lets the installation go on, and only the request body carries it", () => {
  const { RC, ARGS, STDIN, said } = tokenCheck({});
  assert.equal(RC, "0");
  assert.deepEqual(JSON.parse(STDIN), { registrationToken: "s3cret+/tok==", hostname: 'host "one"', machineIdHash: "ab12" });
  assert.match(ARGS, /https:\/\/api\.example\.test\/api\/auth\/registration-token-check/);
  assert.ok(!ARGS.includes("s3cret") && !said.includes("s3cret"));
});

for (const [code, reason] of [
  ["RegistrationTokenUsed", /already used/],
  ["RegistrationTokenExpired", /has expired/],
  ["RegistrationTokenUnknown", /does not know/],
  ["ServerActiveInAnotherOrganization", /active server of another organization/]
]) {
  test(`the installation stops before any change on ${code}, with its reason and what to do`, () => {
    const { RC, said } = tokenCheck({ status: "400", body: JSON.stringify({ message: "x", detail: null, code }) });
    assert.equal(RC, "1");
    assert.match(said, reason);
    assert.match(said, /Nothing was changed/);
    assert.ok(!said.includes("s3cret"));
  });
}

test("a server without the check still installs, and one that does not answer stops the run", () => {
  assert.equal(tokenCheck({ status: "404" }).RC, "0");
  assert.equal(tokenCheck({ status: "405" }).RC, "0");
  assert.equal(tokenCheck({ curl: false }).RC, "0");
  for (const status of ["000", "200", "400", "500", "503"]) assert.equal(tokenCheck({ status }).RC, "1", status);
  assert.match(tokenCheck({ status: "429" }).said, /wait one minute/);
});

test("without a machine identity only the token is asked about", () => {
  assert.deepEqual(JSON.parse(tokenCheck({ hash: "" }).STDIN), { registrationToken: "s3cret+/tok==" });
});

test("the token is checked before the previous agent is read, stopped or removed", () => {
  const install = installer.slice(installer.indexOf("# Mode: INSTALL (default)"));
  const check = install.indexOf("\ncheck_registration_token || exit 1\n");
  assert.ok(check > 0);
  for (const step of ["\nderive_existing_posture\n", "\nstage_payload ", "\nstop_and_disable_service\n", "\nremove_systemd_unit\n", "\npurge_agent_work_dir\n", "rm -f"])
    assert.ok(install.indexOf(step) > check, step);
});
