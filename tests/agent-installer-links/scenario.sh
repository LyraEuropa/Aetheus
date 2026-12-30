#!/bin/sh
# SPDX-License-Identifier: EUPL-1.2
# Runs inside the container of run.sh, as root.
set -u
A=aetheus-agent
OPT=/opt/aetheus-agent
WORK=/var/lib/aetheus-agent
PROD=/var/lib/aetheus-production
SITES=/etc/apache2/sites-available
WEB=/var/www
SECRET="zz-secret-$(od -An -N8 -tx1 /dev/urandom | tr -d ' \n')"
STATE_PATHS="/opt /var/lib/aetheus-agent /var/lib/aetheus-production /var/www /etc /usr/local/lib/aetheus /zz/state"
passed=0
failed=0
ok() { passed=$((passed + 1)); echo "ok   $1"; }
ko() { failed=$((failed + 1)); echo "FAIL $1"; [ -z "${2:-}" ] || printf '%s\n' "$2" | head -n 25 | sed 's/^/     | /'; }
is() { if [ "$2" = "$3" ]; then ok "$1"; else ko "$1" "expected: $2
got:      $3"; fi; }
yes() { _label="$1"; shift; if "$@"; then ok "$_label"; else ko "$_label" "$(tail -n 12 /zz/log)"; fi; }
agent() { /usr/sbin/runuser -u "$A" -- "$@"; }

# --- The disposable host -------------------------------------------------------------------------------------------
mkdir -p /zz/state /zz/hooked /zz/bin /root/v1 /root/v2 /etc/apache2/sites-enabled "$SITES" "$WEB/site" /etc/sudoers.d
cp /zz-src/agent-acts.sh /zz/agent-acts.sh
for name in systemctl journalctl curl apt-get pg_restore mysql git sshpass docker; do
    cp /zz-src/stand-in.sh "/zz/bin/$name"; chmod 755 "/zz/bin/$name"
done
for name in chmod chown cp mv rm rmdir mkdir install cat head grep stat find setfacl getfacl cmp tar basename dirname mktemp ls cut xargs sort setsid runuser test dd; do
    printf '#!/bin/sh\n/bin/sh /zz/agent-acts.sh hook %s "$@"\nexec %s "$@"\n' "$name" "$(PATH=/usr/sbin:/usr/bin:/sbin:/bin command -v "$name" | grep / || echo "/usr/bin/$name")" > "/zz/hooked/$name"
    chmod 755 "/zz/hooked/$name"
done
chmod 755 /zz /zz/agent-acts.sh
for v in v1 v2; do
    cp -r /zz-src/agent-host-config "/root/$v/"
    cp /zz-src/agent-installer/install-agent-linux.sh "/root/$v/"
    # The agent's own probe of the server notes the session and the folder it runs in.
    printf '#!/bin/sh\n# %s\n[ "${1:-}" != --probe-backend ] || echo "$(cut -d " " -f6 /proc/$$/stat) $(pwd)" > /tmp/zz-probe\n[ ! -e /zz/state/server-is-down ] || exit 1\nexit 0\n' "$v" > "/root/$v/Aetheus.Agent.Linux"
    mkdir -p "/root/$v/aetheus-fn/linux-x64"
    printf '#!/bin/sh\n# %s\nexit 0\n' "$v" > "/root/$v/aetheus-fn/linux-x64/aetheus-fn"
    printf '%s\n' "$v" > "/root/$v/Aetheus.Agent.Linux.dll"
    printf '{ "Aetheus": { "ServerUrl": "", "WorkDirectory": "" } }\n' > "/root/$v/appsettings.json"
done
chmod 644 /root/v2/Aetheus.Agent.Linux /root/v2/aetheus-fn/linux-x64/aetheus-fn
tar -czf /zz/release.tar.gz -C /root/v2 .
echo '<html>zz</html>' > "$WEB/site/index.html"
printf '# Admin site\n' > "$SITES/admin.conf"
printf '# Managed by Aetheus\n<VirtualHost *:80>\n' > "$SITES/app.conf"

# The witnesses: root's, unreadable by the agent. The marker line is the one the installer looks for in a site file.
witness() {
    rm -rf /zz-root
    mkdir -p /zz-root/dir/linux-x64 /zz-root/dir/.agent-host
    for f in file dir/aetheus-fn dir/query-credentials dir/.env-prod dir/index.html dir/linux-x64/aetheus-fn dir/.installed-at dir/app.conf; do
        printf '# Managed by Aetheus\n%s\n' "$SECRET" > "/zz-root/$f"; chmod 600 "/zz-root/$f"
    done
    chmod 755 /zz-root /zz-root/dir /zz-root/dir/linux-x64
}
fingerprint() { find /zz-root -printf '%p %y %m %U:%G %n %s\n' | sort; find /zz-root -type f -exec sha256sum {} + | sort -k2; getfacl -Rpn /zz-root; }

run() { # run <attack 0|1> <script> <arguments...>
    _attack="$1"; shift
    _path="/zz/bin:/usr/sbin:/usr/bin:/sbin:/bin"
    if [ "$_attack" = 1 ]; then _path="/zz/hooked:$_path"; fi
    ( cd /root && env PATH="$_path" sh "$@" ) > /zz/log 2>&1
}
install_v1() {
    run 0 /root/v1/install-agent-linux.sh -y --no-pipeline-runner --server-url https://zz.example.com --token zz-token \
        --enable-apache-manage --enable-teamspeak --module deployment
}
save() { rm -rf /zz/saved; mkdir /zz/saved; for p in $STATE_PATHS; do mkdir -p "/zz/saved$(dirname "$p")"; cp -a "$p" "/zz/saved$p"; done; }
restore() {
    for p in $STATE_PATHS; do
        # /etc holds files Docker mounts: its entries are replaced one by one, those three left alone.
        if [ "$p" = /etc ]; then
            find /etc -mindepth 1 -maxdepth 1 ! -name hosts ! -name hostname ! -name resolv.conf -exec rm -rf {} +
            find /zz/saved/etc -mindepth 1 -maxdepth 1 ! -name hosts ! -name hostname ! -name resolv.conf -exec cp -a {} /etc/ \;
        else rm -rf "$p"; /usr/bin/cp -a "/zz/saved$p" "$p"; fi
    done
    rm -f /zz/on-systemctl /zz/state/new-agent-is-broken /zz/state/server-is-down /zz/state/forged-ran
    witness
    rm -rf /var/tmp/aetheus-* /tmp/aetheus-* /tmp/zz-probe
    rm -rf /zz/bin/cp /zz/bin/mv /zz/bin/chmod /zz/bin/setsid /var/lib/aetheus-agent-previous.*
}
request() {
    _size="$(stat -c %s /zz/release.tar.gz)"; _sha="$(sha256sum /zz/release.tar.gz | cut -d ' ' -f1)"
    printf '9.9.9\taetheus-agent-linux-x64-v9.9.9.tar.gz\t%s\t%s\t%040d\n' "$_size" "$_sha" 1 > /zz/request
    chmod 644 /zz/request
    agent cp /zz/request "$WORK/.agent-posture-upgrade-request"
}
owners() { stat -c '%n %U:%G %a' "$@" 2>&1; }

# The state every successful run must leave.
installed() { # installed <label> <version>
    is "$1: the new files are in place" "$2" "$(cat $OPT/Aetheus.Agent.Linux.dll)"
    is "$1: owners and modes" "$OPT root:$A 1775
$OPT/Aetheus.Agent.Linux $A:$A 755
$OPT/Aetheus.Agent.Linux.dll $A:$A 644
$OPT/aetheus-fn/linux-x64/aetheus-fn $A:$A 755
$OPT/install-agent-linux.sh root:root 755
$OPT/agent-host-config root:root 755
$OPT/appsettings.json $A:$A 600" "$(owners $OPT $OPT/Aetheus.Agent.Linux $OPT/Aetheus.Agent.Linux.dll $OPT/aetheus-fn/linux-x64/aetheus-fn $OPT/install-agent-linux.sh $OPT/agent-host-config $OPT/appsettings.json)"
    is "$1: install date" "$WORK/.installed-at 644" "$(stat -c '%n %a' $WORK/.installed-at)"
    is "$1: nothing temporary is left" "" "$(find /opt $OPT $WORK $PROD /var/tmp -maxdepth 1 \( -name '*.tmp.*' -o -name '.aetheus-agent*' -o -name '.installed-at.*' -o -name 'aetheus-agent-*' \) ! -path $OPT ! -path $WORK)"
}
untouched() { # untouched <label> <fingerprint before>
    _now="$(fingerprint)"
    if [ "$_now" != "$2" ]; then
        printf '%s\n' "$2" > /zz/before; printf '%s\n' "$_now" > /zz/after
        ko "$1: root's witnesses are untouched" "$(diff /zz/before /zz/after)"; return 1
    fi
    id "$A" >/dev/null 2>&1 || return 0
    _leak="$(agent grep -rlsF "$SECRET" $OPT $WORK $PROD /etc/apache2 $WEB /var/tmp /tmp)"
    if [ -n "$_leak" ]; then ko "$1: the agent reads nothing of root's witnesses" "$_leak"; return 1; fi
    return 0
}

witness
echo "== control: a host nobody attacks ($(. /etc/os-release; echo "$PRETTY_NAME"), not privileged)"
yes "a fresh install succeeds" install_v1
is "fresh install: the service is on, now and at the next boot" "0 0" "$(test -f /zz/state/active; echo $?) $(test -f /zz/state/enabled; echo $?)"
installed "fresh install" v1
is "deployment folder" "$WORK/deploy $A:aetheus-deploy 2750" "$(owners $WORK/deploy)"
is "TeamSpeak folder" "$OPT/teamspeak $A:$A 700" "$(owners $OPT/teamspeak)"
is "production folder" "$PROD $A:$A 700" "$(owners $PROD)"
is "the managed site goes to the agent, the other one stays root's" "$SITES/admin.conf root:root 644
$SITES/app.conf $A:$A 644" "$(owners $SITES/admin.conf $SITES/app.conf | sed 's/ 664$/ 644/')"
yes "the agent can create a site" agent sh -c "echo '# zz' > $SITES/zz-new.conf && rm $SITES/zz-new.conf"
yes "the agent can publish in the web root, existing folders included" agent sh -c "echo zz > $WEB/site/index.html && echo zz > $WEB/site/new.html && mkdir $WEB/other"
yes "the agent can write its configuration" agent sh -c "echo >> $OPT/appsettings.json"

agent sh -c "mkdir -p $OPT/data/keys $WORK/deploy/shop && echo key > $OPT/data/keys/agent.key && echo app > $WORK/deploy/shop/app.dll"
agent sh -c "umask 077; echo 'DB=zz-kept' > $PROD/.env-prod; echo pass > $OPT/teamspeak/query-credentials"
echo '{ "Aetheus": { "ServerUrl": "https://zz.example.com", "WorkDirectory": "/var/lib/aetheus-agent" } }' > /zz/config
agent sh -c "cat > $OPT/appsettings.json" < /zz/config
kept() {
    is "$1: configuration, keys, TeamSpeak password and deployed files are kept" "$(cat /zz/config) key pass app" \
        "$(cat $OPT/appsettings.json) $(cat $OPT/data/keys/agent.key) $(cat $OPT/teamspeak/query-credentials) $(cat $WORK/deploy/shop/app.dll)"
    is "$1: they stay the agent's" "$A $A $A $A" "$(stat -c %U $OPT/appsettings.json $OPT/data/keys/agent.key $OPT/teamspeak/query-credentials $WORK/deploy/shop/app.dll | tr '\n' ' ' | sed 's/ $//')"
}
save

yes "an upgrade from an extracted archive succeeds" run 0 /root/v2/install-agent-linux.sh --upgrade
installed "upgrade" v2; kept "upgrade"
is "upgrade: the agent's probe runs in the install folder" "$OPT" "$(cut -d ' ' -f2 /tmp/zz-probe)"
yes "upgrade: it runs in a session of its own, away from the terminal of root" test "$(cut -d ' ' -f1 /tmp/zz-probe)" != "$(cut -d ' ' -f6 /proc/$$/stat)"
restore
yes "an upgrade started in the install folder succeeds" run 0 $OPT/install-agent-linux.sh --upgrade
installed "in-place upgrade" v1; kept "in-place upgrade"
restore
chown -R $A:$A $OPT; chmod 755 $OPT
yes "an older host, whose install folder is the agent's, upgrades with no other command" run 0 /root/v2/install-agent-linux.sh --upgrade
installed "older host" v2; kept "older host"
restore
request
yes "an update asked from the web page succeeds" run 0 /usr/local/lib/aetheus/agent-posture-upgrade
installed "supervised update" v2; kept "supervised update"
is "supervised update: its result" "success 9.9.9 complete" "$(cut -f1,2,5 $WORK/.agent-posture-upgrade-result | tr '\t' ' ')"
yes "supervised update: the agent reads its result" agent test -r $WORK/.agent-posture-upgrade-result
restore
request
break_new_version() {
    cat > /zz/on-systemctl <<'HOOK'
#!/bin/sh
# The new version never reports to the server; the previous one, put back, does.
if [ "$*" = "start aetheus-agent" ]; then
    if grep -q v2 /opt/aetheus-agent/Aetheus.Agent.Linux.dll; then : > /zz/state/new-agent-is-broken; else rm -f /zz/state/new-agent-is-broken; fi
fi
HOOK
    chmod 755 /zz/on-systemctl
}
break_new_version
if run 0 /usr/local/lib/aetheus/agent-posture-upgrade; then ko "a broken new version fails"; else ok "a broken new version fails"; fi
is "rollback: the previous version is back" v1 "$(cat $OPT/Aetheus.Agent.Linux.dll)"
is "rollback: it runs" "0" "$(test -f /zz/state/active; echo $?)"
is "rollback: owners and modes" "$OPT root:$A 1775
$OPT/Aetheus.Agent.Linux $A:$A 755
$OPT/install-agent-linux.sh root:root 755
$OPT/agent-host-config root:root 755" "$(owners $OPT $OPT/Aetheus.Agent.Linux $OPT/install-agent-linux.sh $OPT/agent-host-config)"
is "rollback: its result" "failed 9.9.9 install" "$(cut -f1,2,5 $WORK/.agent-posture-upgrade-result | tr '\t' ' ')"
kept "rollback"
restore
yes "a reinstall succeeds" install_v1
installed "reinstall" v1
is "reinstall: the production secrets are kept, with a dated copy" "DB=zz-kept DB=zz-kept" "$(cat $PROD/.env-prod $PROD/.env-prod-2* | tr '\n' ' ' | sed 's/ $//')"
is "reinstall: they stay the agent's alone" "$A 600" "$(stat -c '%U %a' $PROD/.env-prod $PROD/.env-prod-2* | sort -u)"
is "reinstall: the keys of the former agent are gone from the install folder" "" "$(ls -d $OPT/data/keys 2>/dev/null)"
restore
# Credentials the agent account cannot erase: the keys that may protect them stay with them.
mkdir $WORK/.credentials; echo old > $WORK/.credentials/zz; chmod 755 $WORK/.credentials
yes "a reinstall that cannot erase the former credentials succeeds" install_v1
is "former credentials still there: the keys stay, and the output says so" "key 1" "$(cat $OPT/data/keys/agent.key) $(grep -cF "keeping $OPT/data/keys" /zz/log)"
restore

echo "== what a reinstall erases and what it keeps"
# As the agent and the applications it delivers leave them: a backup policy, the shared folder of a Compose application
# (written by a container under its own account), a Compose stack, two releases, the state of a blue-green deployment,
# a folder nobody knows, and links to a folder of root.
agent sh -c "umask 022; cd $WORK && mkdir -p backups/7 .deployments/shop/shared docker-compose/blog/data deploy/shop/releases/42 \
    projects/shop-production bluegreen-confirm zz-unknown .docker keys outbox/deployment-build-refusals cw/12/s container-state/12 scans/12 ai-temp/0 .agent-update \
    && echo archive > backups/7/2026-12-01.aetheus-backup && echo invoice > .deployments/shop/shared/invoice.pdf \
    && echo services: > docker-compose/blog/compose.yml && echo posts > docker-compose/blog/data/posts.db \
    && echo app > deploy/shop/releases/42/app.dll && echo green > projects/shop-production/live-color \
    && echo watch > bluegreen-confirm/shop.json && echo unknown > zz-unknown/file && echo login > .docker/config.json \
    && ln -s /zz-root/dir zz-link && ln -s /zz-root/dir backups/7/zz-link && ln -s /zz-root/dir cw/12/zz-link && ln -s /zz-root/file .agent-last-exit.json \
    && for f in .credentials .enrollment-state keys/.agent-entropy .agent-running.json .agent-posture-upgrade-request .agent-posture-upgrade-result outbox/deployment-build-refusals/1.json cw/12/s/log; do echo old > \$f; done"
mkdir $WORK/.deployments/shop/shared/pgdata; echo rows > $WORK/.deployments/shop/shared/pgdata/base; chown -R 2999:2999 $WORK/.deployments/shop/shared/pgdata; chmod 700 $WORK/.deployments/shop/shared/pgdata
app_data() { ( cd $WORK && find backups .deployments docker-compose deploy projects bluegreen-confirm zz-unknown .docker zz-link -printf '%p %y %m %U:%G %l %s\n' | sort; find backups .deployments docker-compose deploy projects bluegreen-confirm zz-unknown .docker -type f -exec sha256sum {} + | sort -k2 ) 2>&1; }
_data="$(app_data)"; _before="$(fingerprint)"
yes "a reinstall over delivered applications succeeds" install_v1
cp /zz/log /zz/reinstall.log
is "reinstall: backups, application data, releases, states and unknown folders are intact, owners and modes included" "$_data" "$(app_data)"
is "reinstall: the agent's own states are gone" "" "$(cd $WORK && ls -d .credentials .enrollment-state keys .agent-running.json .agent-last-exit.json .agent-posture-upgrade-request .agent-posture-upgrade-result .agent-update outbox cw container-state scans ai-temp 2>/dev/null)"
untouched "reinstall over delivered applications" "$_before" && ok "reinstall: the folder of root behind the links is untouched"
for name in backups .deployments docker-compose deploy projects; do
    yes "reinstall: its output says $name is kept" grep -qF "Keeping $WORK/$name (" /zz/reinstall.log
done
is "reinstall: the service is on, now and at the next boot" "0 0" "$(test -f /zz/state/active; echo $?) $(test -f /zz/state/enabled; echo $?)"
restore
agent sh -c "umask 077; mkdir $WORK/aetheus-prod && mv $PROD/.env-prod $WORK/aetheus-prod/.env-prod"
yes "a reinstall moves the production secrets out of their former place" install_v1
is "former place: the secrets are in the new one only" "DB=zz-kept gone" "$(cat $PROD/.env-prod) $(test -e $WORK/aetheus-prod/.env-prod || echo gone)"
mkdir -p $WORK/cw/13/pgdata; echo rows > $WORK/cw/13/pgdata/base; chown $A $WORK/cw $WORK/cw/13; chown -R 2999:2999 $WORK/cw/13/pgdata; chmod 700 $WORK/cw/13/pgdata
agent sh -c "echo 'DB=zz-changed' > $PROD/.env-prod"
yes "former place: a later reinstall, the secrets changed since, meets no conflict" install_v1
is "files another account wrote in a run workspace stay, and the output names the folder" "rows 1" "$(cat $WORK/cw/13/pgdata/base) $(grep -cF "Could not remove all of $WORK/cw " /zz/log)"
restore

echo "== a run that fails loses nothing and says so"
SUP=/usr/local/lib/aetheus/agent-posture-upgrade
versions() { for f in Aetheus.Agent.Linux.dll Aetheus.Agent.Linux aetheus-fn/linux-x64/aetheus-fn; do grep -ohE '^(# )?v[12]$' "$OPT/$f" 2>/dev/null || echo "$f missing"; done | tr -d '# ' | tr '\n' ' '; }
fails() { # fails <label> <script> <arguments...>
    _label="$1"; shift
    if run 0 "$@"; then ko "$_label: the run fails" "$(tail -n 5 /zz/log)"; else ok "$_label: the run fails"; fi
    is "$_label: it never says it succeeded" "" "$(grep -F 'Upgrade complete.' /zz/log)"
    is "$_label: the agent runs" 0 "$(test -f /zz/state/active; echo $?)"
    is "$_label: it starts at the next boot" 0 "$(test -f /zz/state/enabled; echo $?)"
}
# What an administrator left in the install folder, for root alone, beside a link.
operator_files() {
    mkdir -m 700 $OPT/zz-operator; echo notes > $OPT/zz-operator/notes; echo key > $OPT/zz-operator.key; chmod 600 $OPT/zz-operator.key $OPT/zz-operator/notes
    ln -s /etc/hostname $OPT/zz-link
}
operator_files_kept() {
    is "$1: the files of an administrator are kept, for root alone" "key notes
$OPT/zz-operator root:root 700
$OPT/zz-operator.key root:root 600
$OPT/zz-operator/notes root:root 600" "$(echo $(cat $OPT/zz-operator.key $OPT/zz-operator/notes 2>&1))
$(owners $OPT/zz-operator $OPT/zz-operator.key $OPT/zz-operator/notes)"
    is "$1: the link beside them too" /etc/hostname "$(readlink $OPT/zz-link)"
}
result_is() { is "$1: its result" "failed 9.9.9 $2" "$(cut -f1,2,5 $WORK/.agent-posture-upgrade-result | tr '\t' ' ')"; }

restore; operator_files; request; break_new_version
fails "broken version, files of an administrator" $SUP
result_is "broken version, files of an administrator" install
is "broken version, files of an administrator: the previous version is whole" "v1 v1 v1 " "$(versions)"
operator_files_kept "broken version, files of an administrator"; kept "broken version, files of an administrator"

# The server does not answer while the agent is updated: the installer stops after it replaced the files, before it starts
# the service. This is what left an agent out of the next boot (the installer disabled the service, the rollback only
# started it).
restore; request; : > /zz/state/server-is-down
fails "server that does not answer" $SUP
result_is "server that does not answer" install
is "server that does not answer: the previous version is whole" "v1 v1 v1 " "$(versions)"
restore; : > /zz/state/server-is-down
if run 0 /root/v2/install-agent-linux.sh --upgrade; then ko "server that does not answer, upgrade by hand: the run fails"; else ok "server that does not answer, upgrade by hand: the run fails"; fi
is "server that does not answer, upgrade by hand: the agent starts at the next boot" 0 "$(test -f /zz/state/enabled; echo $?)"
# A run that fails after it stopped the agent says so, and what to do next; doing it brings the agent back.
RE="/root/v1/install-agent-linux.sh -y --no-pipeline-runner --server-url https://zz.example.com --token zz-token --enable-apache-manage --enable-teamspeak --module deployment"
says_what_to_do() { # says_what_to_do <label> <state of the agent, as said> <active 0|1>
    is "$1: the state of the agent" "$3" "$(test -f /zz/state/active; echo $?)"
    yes "$1: the message says it" grep -qF "$2" /zz/log
    yes "$1: the message says what to do next" grep -qF 'run the installation of the "add an agent" page again' /zz/log
    is "$1: it never says that nothing was changed" "" "$(grep -iE 'nothing (on the host )?was changed' /zz/log)"
    is "$1: nothing temporary is left" "" "$(find -L /opt $OPT /var/tmp -maxdepth 1 -name '.aetheus-agent-*' -o -maxdepth 1 -name 'aetheus-agent-*')"
    rm -f /zz/state/server-is-down /zz/state/new-agent-is-broken /zz/bin/mv
    yes "$1: the installation, run again, succeeds" run 0 $RE
    is "$1: the agent is back, now and at the next boot" "0 0" "$(test -f /zz/state/active; echo $?) $(test -f /zz/state/enabled; echo $?)"
}
for how in "upgrade by hand" "reinstall"; do
    if [ "$how" = reinstall ]; then again="$RE"; else again="/root/v2/install-agent-linux.sh --upgrade"; fi
    restore; : > /zz/state/server-is-down
    if run 0 $again; then ko "server that does not answer, $how: the run fails"; else ok "server that does not answer, $how: the run fails"; fi
    says_what_to_do "server that does not answer, $how" "the agent is stopped now" 1
    restore; printf '#!/bin/sh\ncase "$*" in *" %s/"*) echo "mv: zz: No space left on device" >&2; exit 1 ;; esac\nexec /usr/bin/mv "$@"\n' "$OPT" > /zz/bin/mv; chmod 755 /zz/bin/mv
    if run 0 $again; then ko "a file that cannot be put in place, $how: the run fails"; else ok "a file that cannot be put in place, $how: the run fails"; fi
    says_what_to_do "a file that cannot be put in place, $how" "the agent is stopped now" 1
    restore; : > /zz/state/new-agent-is-broken
    if run 0 $again; then ko "an agent that does not enrol, $how: the run fails"; else ok "an agent that does not enrol, $how: the run fails"; fi
    says_what_to_do "an agent that does not enrol, $how" "nothing confirms that it works" 0
done
# The owner of the folder of the production secrets changes, then its mode is refused.
restore; printf '#!/bin/sh\n[ "$*" != "go-w %s/." ] || { echo "chmod: zz: Read-only file system" >&2; exit 1; }\nexec /usr/bin/chmod "$@"\n' "$PROD" > /zz/bin/chmod; chmod 755 /zz/bin/chmod
if run 0 $RE; then ko "production secrets root cannot take back: the run fails"; else ok "production secrets root cannot take back: the run fails"; fi
is "production secrets root cannot take back: they are the agent's again, and it runs" "$PROD $A:$A 700 0" "$(owners $PROD) $(test -f /zz/state/active; echo $?)"
yes "production secrets root cannot take back: the message says the agent was not touched" grep -qF 'stopped before anything of the installed agent was touched' /zz/log
rm -f /zz/bin/chmod
restore; rm -f /zz/state/enabled; request; : > /zz/state/server-is-down
if run 0 $SUP; then ko "service an administrator disabled: the update fails"; else ok "service an administrator disabled: the update fails"; fi
is "service an administrator disabled: a failed update does not enable it" 1 "$(test -f /zz/state/enabled; echo $?)"

# An update leaves the service enabled or disabled as it found it, whatever its end.
enabled_now() { if [ -f /zz/state/enabled ]; then echo enabled; else echo disabled; fi; }
for before in enabled disabled; do
    set_before() { restore; [ "$before" = enabled ] || rm -f /zz/state/enabled; }
    set_before; request; break_new_version
    if run 0 $SUP; then ko "service $before, update from the web page, broken version: the run fails"; else ok "service $before, update from the web page, broken version: the run fails"; fi
    is "service $before, update from the web page, broken version: as it was found" "$before v1 0" "$(enabled_now) $(cat $OPT/Aetheus.Agent.Linux.dll) $(test -f /zz/state/active; echo $?)"
    set_before; request
    yes "service $before, update from the web page: the run succeeds" run 0 $SUP
    is "service $before, update from the web page: as it was found" "$before v2 0" "$(enabled_now) $(cat $OPT/Aetheus.Agent.Linux.dll) $(test -f /zz/state/active; echo $?)"
    set_before
    yes "service $before, upgrade by hand: the run succeeds" run 0 /root/v2/install-agent-linux.sh --upgrade
    is "service $before, upgrade by hand: as it was found" "$before v2 0" "$(enabled_now) $(cat $OPT/Aetheus.Agent.Linux.dll) $(test -f /zz/state/active; echo $?)"
    # The version asked for may be an older one, whose installer always enables the service.
    set_before; request
    printf '#!/bin/sh\n[ "$*" != "start aetheus-agent" ] || : > /zz/state/enabled\n' > /zz/on-systemctl; chmod 755 /zz/on-systemctl
    yes "service $before, an installer that enables it: the run succeeds" run 0 $SUP
    is "service $before, an installer that enables it: as it was found" "$before" "$(enabled_now)"
done

# The power goes in the middle of an update: neither the installer nor the supervisor runs another command. At the next
# boot systemd starts what is enabled, nothing else.
cut_power_at_next_reload() {
    cat > /zz/on-systemctl <<'HOOK'
#!/bin/sh
[ "$*" = daemon-reload ] && [ ! -f /zz/state/active ] || exit 0
: > /zz/state/power-cut
pid=$PPID; victims=""
while [ "$pid" -gt 1 ]; do
    if tr '\0' ' ' < "/proc/$pid/cmdline" | grep -qE '^sh [^ ]*(agent-posture-upgrade|install-agent-linux.sh)'; then victims="$pid $victims"; fi
    pid="$(cut -d ' ' -f4 "/proc/$pid/stat")"
done
for pid in $victims $PPID; do kill -9 "$pid"; done
HOOK
    chmod 755 /zz/on-systemctl
}
for how in "update from the web page" "upgrade by hand"; do
    restore; rm -f /zz/state/power-cut; cut_power_at_next_reload
    if [ "$how" = "upgrade by hand" ]; then run 0 /root/v2/install-agent-linux.sh --upgrade; else request; run 0 $SUP; fi
    is "reboot during an $how: the run was cut while the agent was stopped" "0 1" "$(test -f /zz/state/power-cut; echo $?) $(test -f /zz/state/active; echo $?)"
    is "reboot during an $how: the agent starts at the boot" 0 "$(test -f /zz/state/enabled; echo $?)"
done

restore; chown -R $A:$A $OPT; chmod 755 $OPT; operator_files; request; break_new_version
fails "older host, a file the agent cannot read" $SUP
result_is "older host, a file the agent cannot read" backup
is "older host, a file the agent cannot read: nothing was replaced" "v1 v1 v1 " "$(versions)"
operator_files_kept "older host, a file the agent cannot read"
is "older host, a file the agent cannot read: the journal names it" 1 "$(grep -c 'zz-operator.key: Cannot open' /zz/log)"

restore; agent chmod 000 $OPT/aetheus-fn/linux-x64
fails "in-place upgrade, a folder that cannot be read" $OPT/install-agent-linux.sh --upgrade
agent chmod 755 $OPT/aetheus-fn/linux-x64
is "in-place upgrade, a folder that cannot be read: nothing was replaced" "v1 v1 v1 " "$(versions)"

# A full disk, as cp reports it: this stand-in copies all but what its pattern names, says so and fails.
full_disk_for() { # full_disk_for <pattern>
    cat > /zz/bin/cp <<CP
#!/bin/sh
failed=0
for a in "\$@"; do
    shift
    case "\$a" in $1) failed=1; echo "cp: error writing '\$a': No space left on device" >&2 ;; *) set -- "\$@" "\$a" ;; esac
done
[ "\$failed" = 0 ] && exec /usr/bin/cp "\$@"
[ \$# -lt 4 ] || /usr/bin/cp "\$@"
exit 1
CP
    chmod 755 /zz/bin/cp
}
for how in "upgrade" "update from the web page"; do
    restore; full_disk_for '*/aetheus-fn'
    if [ "$how" = upgrade ]; then fails "full disk, $how" /root/v2/install-agent-linux.sh --upgrade
    else request; fails "full disk, $how" $SUP; result_is "full disk, $how" install; fi
    is "full disk, $how: nothing was replaced" "v1 v1 v1 " "$(versions)"
    kept "full disk, $how"
    is "full disk, $how: nothing temporary is left" "" "$(find /opt $OPT /var/tmp -maxdepth 1 -name '.aetheus-agent-*' -o -maxdepth 1 -name 'aetheus-agent-*')"
done
# A reinstall prepares every file first: when that fails, the installed agent is as it was, enrolment included, and runs.
RE_IN_PLACE="$OPT/${RE#/root/v1/}"
host_state() { ( find -L $OPT -mindepth 1 -printf '%P %y %m %U:%G %s\n'; find $WORK $PROD /etc /usr/local/lib/aetheus -printf '%p %y %m %U:%G %s\n'; find -L $OPT $WORK $PROD /etc /usr/local/lib/aetheus -type f -exec sha256sum {} + ; ls /zz/state ) 2>&1 | sort; }
reinstall_changes_nothing() { # reinstall_changes_nothing <label> <message> <arguments of run...>
    _rcn="$1"; _message="$2"; shift 2
    agent sh -c "umask 077; echo enrolled > $WORK/.credentials; mkdir -p $WORK/keys; echo key > $WORK/keys/.agent-entropy"
    host_state > /zz/before
    run 0 "$@"; _status=$?
    host_state > /zz/after
    is "$_rcn: the run fails" 1 "$_status"
    is "$_rcn: it never says the agent is installed" "" "$(grep -F 'Aetheus Agent is running!' /zz/log)"
    yes "$_rcn: it says what happened, and that nothing was changed" grep -qE "$_message.*Nothing was changed" /zz/log
    is "$_rcn: it does not say that the agent is stopped" "" "$(grep -F 'the agent is stopped now' /zz/log)"
    if diff /zz/before /zz/after > /zz/changed; then ok "$_rcn: the installed agent is as it was, enabled and running"; else ko "$_rcn: the installed agent is as it was, enabled and running" "$(cat /zz/changed)"; fi
    is "$_rcn: nothing temporary is left" "" "$(find -L /opt $OPT /var/tmp -maxdepth 1 -name '.aetheus-agent-*' -o -maxdepth 1 -name 'aetheus-agent-*')"
}
restore; full_disk_for '*/aetheus-fn'
reinstall_changes_nothing "full disk, reinstall" 'Could not copy all the agent files' $RE
restore; full_disk_for '*/install-agent-linux.sh'
reinstall_changes_nothing "full disk, reinstall from the install folder" 'Could not copy all the agent files' $RE_IN_PLACE
restore; printf '#!/bin/sh\n/usr/bin/cp "$@" || exit 1\nfor a in "$@"; do case "$a" in /opt/.aetheus-agent-payload.*) : > "$a/Aetheus.Agent.Linux.dll" ;; esac; done\n' > /zz/bin/cp; chmod 755 /zz/bin/cp
reinstall_changes_nothing "a copy that is not whole and says it is, reinstall" 'differs from /root/v1' $RE
# A real full disk: /opt is a file system of its own, then filled.
real_full_disk() {
    restore; find /zz-small -mindepth 1 -delete; /usr/bin/cp -a /opt /zz-small/opt; rm -rf /opt; ln -s /zz-small/opt /opt
    dd if=/dev/zero of=/zz-small/zz-filler bs=64K 2>/dev/null
}
real_full_disk; reinstall_changes_nothing "disk really full, reinstall" 'Not enough disk space for /opt' $RE
real_full_disk
fails "disk really full, upgrade" /root/v2/install-agent-linux.sh --upgrade
is "disk really full, upgrade: nothing was replaced" "v1 v1 v1 " "$(versions)"
rm -f /zz-small/zz-filler
yes "a reinstall succeeds once there is room" run 0 $RE
restore; find /zz-small -mindepth 1 -delete
yes "a reinstall started in the install folder succeeds" run 0 $RE_IN_PLACE
installed "reinstall started in the install folder" v1
restore; chown -R $A:$A $OPT; chmod 755 $OPT
reinstall_changes_nothing "reinstall started in an install folder that is the agent's" 'aetheus-agent can change .*/install-agent-linux.sh' $RE_IN_PLACE

restore; operator_files; request; break_new_version; full_disk_for "$OPT/|$OPT/.aetheus-agent-previous/"
fails "full disk during the rollback" $SUP
is "full disk during the rollback: what is installed is whole" "v2 v2 v2 " "$(versions)"
is "full disk during the rollback: the previous files are kept aside" v1 "$(cat /var/lib/aetheus-agent-previous.*/Aetheus.Agent.Linux.dll)"
yes "full disk during the rollback: the journal says where" grep -q 'are kept in /var/lib/aetheus-agent-previous' /zz/log
is "full disk during the rollback: the file of an administrator is there" key "$(cat $OPT/zz-operator.key)"

# The agent account acts just before a command of root that names the file.
acts_before() { # acts_before <command> <path> <agent shell line>
    printf '#!/bin/sh\nfor a in "$@"; do case "$a" in %s) [ -e /zz/state/acted ] || { : > /zz/state/acted; /usr/sbin/runuser -u %s -- sh -c "%s"; } ;; esac; done\nexec /usr/bin/%s "$@"\n' "$2" "$A" "$3" "$1" > "/zz/bin/$1"
    chmod 755 "/zz/bin/$1"
}
ends() { # ends <label> <script> <arguments...>
    _ends="$1"; shift
    ( cd /root && env PATH="/zz/bin:/usr/sbin:/usr/bin:/sbin:/bin" timeout -k 5 60 sh "$@" ) > /zz/log 2>&1; _status=$?
    yes "$_ends: the agent put a pipe there" test -e /zz/state/acted
    case "$_status" in 124|137) ko "$_ends: root does not wait for ever" "$(tail -n 5 /zz/log)" ;; *) ok "$_ends: root does not wait for ever (exit $_status)" ;; esac
}
RUNNING=$WORK/.agent-posture-upgrade-running
restore; request
printf '#!/bin/sh\ncase "$*" in *" mv "*) ;; *%s*) : > /zz/state/acted; /usr/sbin/runuser -u %s -- sh -c "rm -f %s; mkfifo %s" ;; esac\nexec /usr/bin/setsid "$@"\n' "$RUNNING" "$A" "$RUNNING" "$RUNNING" > /zz/bin/setsid; chmod 755 /zz/bin/setsid
ends "a pipe in place of the update request" $SUP
is "a pipe in place of the update request: nothing was replaced" "v1 v1 v1 " "$(versions)"
for how in "upgrade" "in-place upgrade"; do
    restore; acts_before setsid "*$OPT/appsettings.json" "rm -f $OPT/appsettings.json; mkfifo $OPT/appsettings.json"
    if [ "$how" = upgrade ]; then ends "a pipe in place of the configuration, $how" /root/v2/install-agent-linux.sh --upgrade
    else ends "a pipe in place of the configuration, $how" $OPT/install-agent-linux.sh --upgrade; fi
done

restore; chown $A $OPT; request; break_new_version
acts_before cp "$OPT/install-agent-linux.sh" "mv $OPT/install-agent-linux.sh $OPT/zz-moved; echo '# zz-agent' > $OPT/install-agent-linux.sh"
fails "the agent replaces the installer while root saves it" $SUP
if grep -qF '# zz-agent' $OPT/install-agent-linux.sh && [ "$(stat -c %U $OPT/install-agent-linux.sh)" = root ]; then ko "what the agent wrote never becomes root's installer" "$(owners $OPT/install-agent-linux.sh)"
else ok "what the agent wrote never becomes root's installer"; fi
restore

echo "== the process that reads the install folder for root answers with something else"
# It runs under the agent account, which can alter what it sends. This stand-in sends an archive of the agent's making: the
# entries root asks for, and no other ("./" would be refused by itself), but for the one change each case names.
forge() { # forge <shell line run in the folder that is sent> <tar arguments...>
    rm -rf /zz/forged /zz/forged.tar; /usr/bin/cp -a $OPT /zz/forged
    ( cd /zz/forged && rm -rf appsettings.json data plugins teamspeak agent-host-config install-agent-linux.sh .aetheus-server-url && sh -c "$1" ); shift
    ( cd /zz/forged && find . -mindepth 1 -maxdepth 1 -printf './%P\0' ) | tar -C /zz/forged -cf /zz/forged.tar "$@" --null -T - 2>/dev/null; chmod 644 /zz/forged.tar
    printf '#!/bin/sh\ncase " $* " in *" tar "*) : > /zz/state/forged-read; cat > /dev/null; exec cat /zz/forged.tar ;; esac\nexec /usr/bin/setsid "$@"\n' > /zz/bin/setsid; chmod 755 /zz/bin/setsid
}
FORGED="echo 'touch /zz/state/forged-ran; exit 0' > install-agent-linux.sh"
forged_reader() { # forged_reader <label> <why it is refused, as said> <script> <arguments...>
    _fr="$1"; _why="$2"; shift 2
    run 0 "$@"; _status=$?
    yes "$_fr: root read what the agent sent" test -e /zz/state/forged-read
    yes "$_fr: refused for that reason" grep -qF -- "$_why" /zz/log
    is "$_fr: the run fails" 1 "$([ "$_status" -eq 0 ] && echo 0 || echo 1)"
    is "$_fr: root never runs what the agent sent" "" "$(ls /zz/state/forged-ran 2>/dev/null)"
    is "$_fr: nothing was replaced" "v1 v1 v1 root 0" "$(versions)$(stat -c %U $OPT/install-agent-linux.sh) $(grep -c forged-ran $OPT/install-agent-linux.sh)"
    is "$_fr: the agent runs and starts at the next boot" "0 0" "$(test -f /zz/state/active; echo $?) $(test -f /zz/state/enabled; echo $?)"
}
for how in "in-place upgrade" "update from the web page" "reinstall from the install folder"; do
    case "$how" in "in-place upgrade") set -- $OPT/install-agent-linux.sh --upgrade ;; "update from the web page") set -- $SUP ;; *) set -- $RE_IN_PLACE ;; esac
    ready() { restore; [ "$how" != "update from the web page" ] || request; }
    # Without a change the same archive is accepted: what is refused below is the change alone.
    ready; forge ":"; yes "$how, what root asked for: the run succeeds" run 0 "$@"
    yes "$how, what root asked for: root read what the agent sent" test -e /zz/state/forged-read
    not_asked="is not what root asked for: "
    ready; forge "$FORGED"; forged_reader "$how, a name root took itself" "${not_asked}install-agent-linux.sh." "$@"
    ready; forge "echo '{}' > appsettings.json"; forged_reader "$how, a name root left out" "${not_asked}appsettings.json." "$@"
    ready; forge "echo zz > zz-new" -P --transform 's,^\./zz-new$,./../zz-new,'; forged_reader "$how, .. in a path" "./../zz-new: Member name contains '..'" "$@"
    ready; forge ":" -P --transform 's,^\./Aetheus\.Agent\.Linux\.dll$,/Aetheus.Agent.Linux.dll,'; forged_reader "$how, an absolute path" "${not_asked}/Aetheus.Agent.Linux.dll." "$@"
    ready; forge "ln -sf /zz-root/file Aetheus.Agent.Linux.dll"; forged_reader "$how, a link" "${not_asked}./Aetheus.Agent.Linux.dll." "$@"
    # The agent account has a file of that name in the install folder, so root asks for it.
    ready; agent sh -c "echo zz > '$OPT/
zz'"; forge "ln -sf /etc/hostname '
zz'"; forged_reader "$how, a link whose name starts with a line break" "${not_asked}./zz." "$@"
done
restore

echo "== links the agent left before the run"
plant() { # plant <label> <agent shell line> <script> <arguments...>
    _label="$1"; _line="$2"; shift 2
    restore
    # hosts that turned the kernel's own link protections off are covered too, as far as this container's kernel lets it
    agent sh -c "$_line" || { ko "$_label: the agent could not plant its link"; return; }
    _before="$(fingerprint)"
    run 0 "$@"; _status=$?
    if untouched "$_label" "$_before"; then ok "$_label: witnesses untouched, nothing leaked (exit $_status)"; fi
}
UP="/root/v2/install-agent-linux.sh --upgrade"
plant "agent binary" "rm $OPT/Aetheus.Agent.Linux; ln -s /zz-root/file $OPT/Aetheus.Agent.Linux" $UP
plant "agent library" "rm $OPT/Aetheus.Agent.Linux.dll; ln -s /zz-root/file $OPT/Aetheus.Agent.Linux.dll" $UP
plant "a function of another system" "mkdir $OPT/aetheus-fn/zz; ln -s /zz-root/file $OPT/aetheus-fn/zz/aetheus-fn" $UP
plant "function file" "rm $OPT/aetheus-fn/linux-x64/aetheus-fn; ln -s /zz-root/file $OPT/aetheus-fn/linux-x64/aetheus-fn" $UP
plant "functions folder" "mv $OPT/aetheus-fn $OPT/zz; ln -s /zz-root/dir $OPT/aetheus-fn" $UP
plant "functions subfolder" "mv $OPT/aetheus-fn/linux-x64 $OPT/zz; ln -s /zz-root/dir $OPT/aetheus-fn/linux-x64" $UP
plant "install date" "rm $WORK/.installed-at; ln -s /zz-root/file $WORK/.installed-at" $UP
plant "deployment folder" "mv $WORK/deploy $WORK/zz; ln -s /zz-root/dir $WORK/deploy" $UP
plant "TeamSpeak folder" "mv $OPT/teamspeak $OPT/zz; ln -s /zz-root/dir $OPT/teamspeak" $UP
plant "TeamSpeak password" "rm $OPT/teamspeak/query-credentials; ln -s /zz-root/file $OPT/teamspeak/query-credentials" $UP
plant "TeamSpeak folder, access disabled" "mv $OPT/teamspeak $OPT/zz; ln -s /zz-root/dir $OPT/teamspeak" $UP --disable-teamspeak
plant "site file" "ln -s /zz-root/file $SITES/zz.conf" $UP
plant "site file, Apache management disabled" "ln -s /zz-root/file $SITES/zz.conf" $UP --disable-apache-manage
plant "web root" "ln -s /zz-root/dir $WEB/zz; ln -s /zz-root/file $WEB/site/zz.html" $UP
plant "production secrets" "rm $PROD/.env-prod; ln -s /zz-root/file $PROD/.env-prod" $RE
plant "former production secrets" "rm $PROD/.env-prod; mkdir $WORK/aetheus-prod; ln -s /zz-root/file $WORK/aetheus-prod/.env-prod" $RE
plant "former production folder" "rm $PROD/.env-prod; ln -s /zz-root/dir $WORK/aetheus-prod" $RE
plant "another file of the production folder" "ln -s /zz-root/file $PROD/zz; ln -s /zz-root/dir $PROD/zzdir" $RE
plant "update request" "ln -s /zz-root/file $WORK/.agent-posture-upgrade-request" $SUP
plant "failed update request" "ln -s /zz-root/dir $WORK/.agent-posture-upgrade-failed-request; echo zz > $WORK/.agent-posture-upgrade-request" $SUP
plant "update result" "ln -s /zz-root/dir $WORK/.agent-posture-upgrade-result; echo zz > $WORK/.agent-posture-upgrade-request" $SUP

echo "== the agent swaps a path between two commands of root, at every such place in turn"
explore() { # explore <label> <arguments of run...>
    _label="$1"; shift
    [ "$EXPLORE" = 1 ] || [ "$EXPLORE" = "$_label" ] || return 0
    for _mode in leaf folder; do
        _at=0; _swaps=0; _bad=0
        while :; do
            _at=$((_at + 1))
            restore
            [ "$_label" != "update from the web page" ] || request
            [ "$_label" != "failed update from the web page" ] || { request; : > /zz/state/new-agent-is-broken; }
            echo 0 > /zz/calls; echo "$_at" > /zz/swap-at; echo "$_mode" > /zz/swap-mode; : > /zz/swaps; : > /zz/swapped-before
            _before="$(fingerprint)"
            run 1 "$@"
            [ "$(cat /zz/calls)" -ge "$_at" ] || break
            [ ! -s /zz/swaps ] || _swaps=$((_swaps + 1))
            untouched "$_label, $_mode swapped before call $_at ($(cut -c1-150 /zz/swapped-before))" "$_before" || _bad=$((_bad + 1))
        done
        if [ "$_bad" -eq 0 ]; then ok "$_label, $_mode: $((_at - 1)) places, $_swaps with a successful swap, witnesses untouched each time"; fi
        [ "$_swaps" -gt 0 ] || ko "$_label, $_mode: no swap could be made, nothing was tried"
    done
}
if [ "${EXPLORE:=1}" != 0 ]; then
    explore "upgrade" $UP
    explore "in-place upgrade" $OPT/install-agent-linux.sh --upgrade
    explore "upgrade that disables TeamSpeak and Apache management" $UP --disable-teamspeak --disable-apache-manage
    explore "reinstall" $RE
    explore "update from the web page" $SUP
    explore "failed update from the web page" $SUP
    explore "uninstall" /root/v2/install-agent-linux.sh --purge -y
fi

echo "== the production secrets guard, on its own"
yes "verify-production-env-preservation.sh" sh -c "sh /zz-src/agent-installer/verify-production-env-preservation.sh /zz-src/agent-installer/install-agent-linux.sh > /zz/log 2>&1"

echo "== uninstall"
restore
mkdir -m 700 /var/lib/aetheus-agent-previous.zz
agent sh -c "mkdir -p $WORK/backups/7 && echo archive > $WORK/backups/7/a"
printf 'no\n' > /zz/answer
( cd /root && env PATH="/zz/bin:$PATH" sh /root/v2/install-agent-linux.sh --purge < /zz/answer ) > /zz/log 2>&1
yes "an uninstall that is not confirmed erases nothing" test -f $WORK/backups/7/a
yes "the uninstall says before it asks that the backups are erased" sh -c "sed '/to confirm/q' /zz/log | grep -qF 'Erasing $WORK/backups ('"
_before="$(fingerprint)"
yes "the uninstall succeeds" run 0 /root/v2/install-agent-linux.sh --purge -y
yes "uninstall: its output names the backups it erases" grep -qF "Erasing $WORK/backups (" /zz/log
is "uninstall: the production secrets stay, and it says so" "DB=zz-kept 1" "$(cat $PROD/.env-prod) $(grep -cF "Kept: $PROD" /zz/log)"
is "nothing of the agent is left" "" "$(ls -d $OPT $WORK /var/lib/aetheus-agent-previous.* 2>/dev/null; getent passwd $A)"
untouched "uninstall" "$_before" && ok "uninstall: witnesses untouched"

echo "== $passed passed, $failed failed"
[ "$failed" -eq 0 ]
