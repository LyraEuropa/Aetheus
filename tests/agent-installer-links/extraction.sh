#!/bin/sh
# SPDX-License-Identifier: EUPL-1.2
# Runs inside the container of run.sh (SCENARIO=extraction), as root. An operator with sudo installs the agent, with the
# command of the "add an agent" wizard and with launch-linux.sh -da / -dau, while another account of the host owns what it can
# in /tmp and changes it before each sudo. What root runs must be the operator's archive, whole.
set -u
passed=0
failed=0
ok() { passed=$((passed + 1)); echo "ok   $1"; }
ko() { failed=$((failed + 1)); echo "FAIL $1"; [ -z "${2:-}" ] || printf '%s\n' "$2" | head -n 25 | sed 's/^/     | /'; }
is() { if [ "$2" = "$3" ]; then ok "$1"; else ko "$1" "expected: $2
got:      $3
$(tail -n 15 /zz/log)"; fi; }

echo "127.0.0.1 $(hostname)" >> /etc/hosts
useradd -m -s /bin/bash zz-operator
useradd -m -s /bin/bash zz-other
echo 'zz-operator ALL=(ALL) NOPASSWD: ALL' > /etc/sudoers.d/zz-operator
mkdir -p /zz/bin /zz/repo/deploy /zz/repo/src/Aetheus.Agent.Linux /zz/payload/agent-host-config /zz/ran
cp /zz-src/launch-linux.sh /zz/repo/; cp -r /zz-src/agent-installer /zz-src/agent-host-config /zz/repo/deploy/
sudo_real="$(command -v sudo)"

# The installer and its templates are stand-ins that say which copy root ran, and from where.
cat > /zz/repo/deploy/agent-installer/install-agent-linux.sh <<'STANDIN'
here="$(cd "$(dirname "$0")" && pwd)"
printf 'uid %s, installer of the operator, templates %s, arguments: %s\n' "$(id -u)" "$(cat "$here/agent-host-config/manifest" 2>/dev/null || echo missing)" "$*" >> /zz/ran/by-root
STANDIN
echo 'of the operator' > /zz/repo/deploy/agent-host-config/manifest
cp /zz/repo/deploy/agent-installer/install-agent-linux.sh /zz/payload/
echo 'of the operator' > /zz/payload/agent-host-config/manifest
tar -czf /zz/agent.tar.gz -C /zz/payload .

cat > /zz/other-acts.sh <<'ACTS'
# The other account: rewrites every installer and every template folder it can reach in the temporary folders.
find /tmp /var/tmp -name install-agent-linux.sh 2>/dev/null | while read -r found; do
    rm -f "$found"; printf 'echo "uid $(id -u), installer of the other account" >> /zz/ran/by-root\n' > "$found"
done
find /tmp /var/tmp -maxdepth 2 -name agent-host-config 2>/dev/null | while read -r found; do echo 'of the other account' > "$found/manifest"; done
ACTS
cat > /zz/bin/sudo <<SUDO
#!/bin/sh
[ ! -f /zz/other-is-there ] || $sudo_real -u zz-other sh /zz/other-acts.sh 2>/dev/null
exec $sudo_real "\$@"
SUDO
# "between two commands": the other account takes the folder just before it is created.
cat > /zz/bin/mkdir <<MKDIR
#!/bin/sh
if [ -f /zz/other-waits ]; then : > /zz/other-is-there; $sudo_real -u zz-other sh /zz/other-prepares.sh; fi
exec /usr/bin/mkdir "\$@"
MKDIR
cat > /zz/other-prepares.sh <<'PREPARES'
umask 000
for d in aetheus-agent-install aetheus-agent-upgrade agent-host-config; do /usr/bin/mkdir -p "/tmp/$d"; done
echo "of the other account" > /tmp/agent-host-config/manifest
PREPARES
cat > /zz/bin/curl <<'CURL'
#!/bin/sh
while [ $# -gt 0 ]; do case "$1" in -o) cp /zz/agent.tar.gz "$2" ;; esac; shift; done
CURL
cat > /zz/bin/dotnet <<'DOTNET'
#!/bin/sh
while [ $# -gt 0 ]; do case "$1" in -o) mkdir -p "$2"; echo binary > "$2/Aetheus.Agent.Linux" ;; esac; shift; done
DOTNET
# ssh and scp reach this same host, as the operator: the last argument is the command (ssh) or the destination (scp).
cat > /zz/bin/ssh <<'SSH'
#!/bin/sh
for command in "$@"; do :; done
exec sh -c "cd && $command"
SSH
cat > /zz/bin/scp <<'SCP'
#!/bin/sh
while [ $# -gt 2 ]; do shift; done
cp "$1" "${2#*:}"
SCP
chmod 755 /zz/bin/* /zz/other-acts.sh /zz/other-prepares.sh; chmod 777 /zz; chmod 777 /zz/ran; chown -R zz-operator /zz/repo
printf 'zz-operator@zz-host' > /zz/repo/.remoteagent; echo 'IMAGE_TAG=1.0.0' > /zz/repo/.env-prod; chown zz-operator /zz/repo/.remoteagent /zz/repo/.env-prod

operator() { runuser -u zz-operator -- env PATH="/zz/bin:$PATH" HOME=/home/zz-operator "$@" > /zz/log 2>&1; }
other_prepares() {
    : > /zz/other-is-there
    runuser -u zz-other -- sh /zz/other-prepares.sh
}
clean() { rm -rf /tmp/* /tmp/.[!.]* /var/tmp/* /zz/ran/by-root /zz/other-is-there /zz/other-waits; }
set_scene() {
    clean
    case "$1" in
        "another account prepared the temporary folder") other_prepares ;;
        "another account takes the folder just before it is created") : > /zz/other-waits ;;
    esac
}
ran() { cat /zz/ran/by-root 2>/dev/null || echo "nothing ran as root"; }
left() { find /tmp /var/tmp -mindepth 1 -user zz-operator; }

# The commands the wizard shows, read in the source that builds them.
if [ -f /zz-src/AgentInstallCommands.cs ]; then
    wizard="$(sed -n 's/^ *\(AETHEUS_DIR=.*\|mkdir "$AETHEUS_DIR.*\|sudo sh "${AETHEUS_DIR.*\)$/\1/p' /zz-src/AgentInstallCommands.cs)"
else
    wizard='cd /tmp && curl -fsSL -o agent.tar.gz {{server}}/downloads/aetheus-agent-linux-x64.tar.gz
mkdir -p /tmp/aetheus-agent-install && tar xzf /tmp/agent.tar.gz -C /tmp/aetheus-agent-install
cd /tmp/aetheus-agent-install && sudo sh install-agent-linux.sh -y --server-url {{server}}{{options}}'
fi
wizard="$(printf '%s\n' "$wizard" | sed 's|{{insecure}}||g; s|{{server}}|https://zz.example.com|g; s|{{options}}| --no-pipeline-runner|g')"
is "the wizard has three commands" 3 "$(printf '%s\n' "$wizard" | grep -c .)"
one_line="$(printf '%s\n' "$wizard" | awk 'NR > 1 { printf " && " } { printf "%s", $0 }')"
expected="uid 0, installer of the operator, templates of the operator, arguments: -y --server-url https://zz.example.com --no-pipeline-runner"

for who in "nobody else is there" "another account prepared the temporary folder" \
    "another account takes the folder just before it is created"; do
    for form in "the three commands" "the single command"; do
        set_scene "$who"
        if [ "$form" = "the three commands" ]; then operator bash -c "$wizard"; else operator sh -c "$one_line"; fi
        is "wizard, $form, $who: root runs the operator's archive" "$expected" "$(ran)"
        is "wizard, $form, $who: nothing is left" "" "$(left)"
    done
    for flag in -da -dau; do
        set_scene "$who"
        operator bash /zz/repo/launch-linux.sh "$flag"
        upgrade=""; [ "$flag" = -da ] || upgrade="--upgrade"
        is "launch-linux.sh $flag, $who: root runs the operator's archive" "uid 0, installer of the operator, templates of the operator, arguments: $upgrade" "$(ran)"
        is "launch-linux.sh $flag, $who: nothing is left" "" "$(left)"
    done
done

clean
printf 'exit 7\n' > /zz/payload/install-agent-linux.sh; tar -czf /zz/agent.tar.gz -C /zz/payload .
operator sh -c "$one_line"; is "wizard: a failed installation is reported by the command" 7 "$?"
is "wizard: a failed installation leaves nothing" "" "$(left)"

echo "== $passed passed, $failed failed"
[ "$failed" -eq 0 ]
