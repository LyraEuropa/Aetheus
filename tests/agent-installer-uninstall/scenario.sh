#!/bin/sh
# SPDX-License-Identifier: EUPL-1.2
# Runs inside the container of run.sh, as root.
set -u
export LC_ALL=C
CLI=/etc/letsencrypt/cli.ini
RENEWAL=/etc/letsencrypt/renewal
ROOT=/var/www/aetheus-acme
HOOK=/etc/letsencrypt/renewal-hooks/deploy/aetheus-apache
CONF=/etc/apache2/conf-available/aetheus-acme-webroot.conf
passed=0
failed=0
ok() { passed=$((passed + 1)); echo "ok   $1"; }
ko() { failed=$((failed + 1)); echo "FAIL $1"; [ -z "${2:-}" ] || printf '%s\n' "$2" | head -n 40 | sed 's/^/     | /'; }
is() { if [ "$2" = "$3" ]; then ok "$1"; else ko "$1" "expected: $2
got:      $3"; fi; }
yes() { _label="$1"; shift; if "$@" > /tmp/zz-yes 2>&1; then ok "$_label"; else ko "$_label" "$(tail -n 15 /tmp/zz-yes)"; fi; }
no() { _label="$1"; shift; if "$@" > /tmp/zz-yes 2>&1; then ko "$_label" "$(tail -n 15 /tmp/zz-yes)"; else ok "$_label"; fi; }
said() { if grep -qF -- "$2" /tmp/zz-log; then ok "$1"; else ko "$1" "not said: $2
$(tail -n 25 /tmp/zz-log)"; fi; }
unsaid() { if grep -qF -- "$2" /tmp/zz-log; then ko "$1" "$(grep -F -- "$2" /tmp/zz-log)"; else ok "$1"; fi; }

# The container has none of the capabilities systemd needs to load the seccomp filters of the agent's unit, which would then not
# start. In /run: nothing the installer reads or removes.
mkdir -p /run/systemd/system/aetheus-agent.service.d
printf '[Service]\nRestrictNamespaces=no\nRestrictSUIDSGID=no\nRestrictRealtime=no\nRestrictAddressFamilies=\nLockPersonality=no\nMemoryDenyWriteExecute=no\nSystemCallFilter=\nSystemCallArchitectures=\nProtectKernelTunables=no\nProtectKernelModules=no\nProtectKernelLogs=no\nProtectClock=no\nProtectHostname=no\nPrivateDevices=no\n' > /run/systemd/system/aetheus-agent.service.d/zz.conf
systemctl daemon-reload

# --- The disposable host: a certificate authority, the API stand-in, a site and its certificate --------------------------
cat > /etc/pebble.json <<'JSON'
{"pebble":{"listenAddress":"127.0.0.1:14000","managementListenAddress":"127.0.0.1:15000","certificate":"/test/certs/localhost/cert.pem",
"privateKey":"/test/certs/localhost/key.pem","httpPort":80,"tlsPort":443,"ocspResponderURL":"","externalAccountBindingRequired":false}}
JSON
# No authorization is reused: each renewal, dry run included, has to pass its own challenge.
systemd-run -q --unit=zz-pebble -E PEBBLE_VA_NOSLEEP=1 -E PEBBLE_WFE_NONCEREJECT=0 -E PEBBLE_AUTHZREUSE=0 /usr/local/bin/pebble -config /etc/pebble.json
systemd-run -q --unit=zz-server python3 /zz-un/stand-in-server.py
# The administrator's own setting, which must outlive the agent.
printf 'server = https://localhost:14000/dir\n' >> "$CLI"
mkdir -p /var/www/html
# SSH files the agent account may not read: it gets an ACL on them.
mkdir -p /etc/ssh/sshd_config.d
printf 'PasswordAuthentication no\n' > /etc/ssh/sshd_config.d/50-zz.conf
chmod 600 /etc/ssh/sshd_config.d/50-zz.conf
mkdir -p /root/.ssh && chmod 700 /root/.ssh
( umask 077; echo 'ssh-ed25519 AAAA zz' > /root/.ssh/authorized_keys )
if [ "$WEB" = nginx ]; then
    printf 'server { listen 80; server_name site.zz.test; root /var/www/html; }\nserver { listen 80; server_name agent.zz.test;\n  location /.well-known/acme-challenge/ { root %s; } }\n' "$ROOT" > /etc/nginx/conf.d/zz.conf
else
    printf '<VirtualHost *:80>\n    ServerName site.zz.test\n    DocumentRoot /var/www/html\n    RewriteEngine on\n    RewriteRule ^/app/(.*)$ http://127.0.0.1:9/$1 [P]\n</VirtualHost>\n' > /etc/apache2/sites-available/site.conf
    printf '<VirtualHost *:80>\n    ServerName agent.zz.test\n    DocumentRoot /var/www/html\n</VirtualHost>\n' > /etc/apache2/sites-available/agent.conf
    a2enmod -q rewrite ssl proxy proxy_http >/dev/null
    a2ensite -q site agent >/dev/null
fi
systemctl restart "$WEB"
i=0; until curl -sf -o /dev/null https://localhost:14000/dir && curl -sf -o /dev/null http://localhost:18080/health/live; do i=$((i + 1)); [ "$i" -lt 30 ] || { echo "FAIL: the test servers did not start"; exit 1; }; sleep 1; done

# certbot waits up to eight minutes before a renewal nobody watches: not here.
dry_run() { certbot renew --no-random-sleep-on-renew --dry-run ${1:+--cert-name "$1"}; }
renew() { certbot renew --no-random-sleep-on-renew --force-renewal --cert-name "$1"; }
authenticator() { sed -n 's/^authenticator = //p' "$RENEWAL/$1.conf"; }
install_with() { # install_with <package> <options...>
    _package="$1"; shift
    sh "/zz-un/$_package/install-agent-linux.sh" -y --server-url http://localhost:18080 --token zz-token-0123456789 "$@" > /tmp/zz-log 2>&1
}
installer() { _package="$1"; shift; sh "/zz-un/$_package/install-agent-linux.sh" "$@" > /tmp/zz-log 2>&1; }
# Every right the installer knows, then certificates alone, with the strict sandbox: it prepares other folders.
STRICT="--no-pipeline-runner --enable-certbot-manage"
OPTIONS="--enable-certbot-manage --module server-management --module deployment --enable-host-reboot --enable-host-system-update --enable-firewall-manage --enable-patch-manage"

yes "a certificate is issued through the $PLUGIN plugin" certbot "--$PLUGIN" -d site.zz.test --non-interactive --agree-tos --register-unsafely-without-email
yes "before the agent: it renews" dry_run site.zz.test

if [ "${ONLY:-}" = web-roots ]; then
    . /zz-un/web-roots.sh
    echo "== $passed passed, $failed failed"
    [ "$failed" -eq 0 ]
    exit
fi

# Every file, folder, link, owner, mode, content and ACL of the host, but what the running system rewrites by itself.
tree() {
    find / -xdev \( -path /proc -o -path /sys -o -path /dev -o -path /run -o -path /tmp -o -path /zz-un -o -path /var/log -o -path /var/cache \
        -o -path /var/lib/systemd/random-seed -o -path /var/lib/apt -o -path /var/lib/private -o -path /root/.cache \) -prune -o -print0 > /tmp/zz-list
    xargs -0 stat -c '%n %F %a %U:%G' < /tmp/zz-list
    xargs -0 -I{} find {} -maxdepth 0 -type l -printf '%p -> %l\n' < /tmp/zz-list
    find / -xdev \( -path /proc -o -path /sys -o -path /dev -o -path /run -o -path /tmp -o -path /zz-un -o -path /var/log -o -path /var/cache -o -path /usr \
        -o -path /var/lib/systemd/random-seed -o -path /var/lib/apt \) -prune -o -type f -exec sha256sum {} + | awk '{ print $2, $1 }'
    getfacl -Rps /etc /var/www /var/lib /var/log /usr/local /opt /root /home 2>/dev/null | awk '/^# file: / { f = substr($0, 9); next } /^#|^$/ { next } { print f, "acl", $0 }'
}
# The files of the certificates are certbot's: their number and content follow each renewal.
snapshot() { tree | grep -vE '^/etc/letsencrypt/(live|archive|renewal|csr|keys)/' | sort > "/tmp/zz-tree-$1"; }
same_tree() { # same_tree <label>: what an uninstall leaves behind, but the differences explained here
    snapshot after
    # systemd creates its timers folder for the first persistent timer of the server. The backup the account commands (useradd, userdel) keep of their own files.
    diff /tmp/zz-tree-before /tmp/zz-tree-after | grep '^[<>]' | grep -vE -e '^[<>] /etc/(passwd|group|shadow|gshadow)- ' -e '^> /var/lib/systemd/timers directory 755 root:root$' > /tmp/zz-diff
    if grep -q "^> /etc/apache2/mods-enabled/" /tmp/zz-diff; then
        # The Apache modules the installer enabled stay, with the note Debian keeps of it, and the output says so.
        said "$1: the Apache modules it leaves are named" "Kept: the Apache modules this installer enabled"
        grep -vE '^> /(etc/apache2/mods-enabled/(headers|proxy_wstunnel)\.(load|conf)|var/lib/apache2/module/enabled_by_admin/(headers|proxy_wstunnel))( |$)' /tmp/zz-diff > /tmp/zz-diff.new; mv /tmp/zz-diff.new /tmp/zz-diff
    fi
    if [ -s /tmp/zz-diff ]; then ko "$1: the file tree is the one of before" "$(cat /tmp/zz-diff)"; else ok "$1: the file tree is the one of before ($(wc -l < /tmp/zz-tree-before) lines compared)"; fi
}
snapshot before
is "before the agent: no ACL on this host's /etc" "" "$(getfacl -Rps /etc 2>/dev/null | grep -v '^$')"

echo "== install, then uninstall"
yes "the agent is installed with certificate management" install_with current $OPTIONS || cat /tmp/zz-log
unsaid "without Docker, no Docker plugin is tried" "docker-buildx unavailable"
is "with the agent: the certificate keeps its method" "$PLUGIN" "$(authenticator site.zz.test)"
no "with the agent: no authenticator is imposed on the server" grep -Eq '^(authenticator|webroot-path)' "$CLI"
yes "with the agent: the certificate renews" dry_run site.zz.test
yes "with the agent: it renews for good" renew site.zz.test
is "with the agent: the method is still its own" "$PLUGIN" "$(authenticator site.zz.test)"
yes "the agent is uninstalled" installer current --purge -y
yes "after the uninstall: the certificate renews" dry_run site.zz.test
same_tree "uninstall"
is "uninstall: no ACL is left on the certificates" "" "$(getfacl -Rps /etc/letsencrypt | grep -v '^$')"
is "uninstall: the administrator's line of cli.ini stays" "server = https://localhost:14000/dir" "$(grep '^server' "$CLI")"

echo "== a server installed by the released installer"
yes "the released installer installs" install_with old $OPTIONS
yes "it wrote its block in cli.ini" grep -qx 'authenticator = webroot' "$CLI"
if [ "$WEB" = nginx ]; then no "the defect: the certificate of the plugin no longer renews" dry_run site.zz.test; fi
yes "the update succeeds" installer current --upgrade -y
no "the update takes the block out" grep -Eq '^(authenticator|webroot-path)|aetheus-managed' "$CLI"
is "after the update: the certificate keeps its method" "$PLUGIN" "$(authenticator site.zz.test)"
yes "after the update: it renews" dry_run site.zz.test
yes "the agent is uninstalled" installer current --purge -y
said "the output says that the released installer kept no record" "kept no record"
yes "after the uninstall: the certificate renews" dry_run site.zz.test

echo "== the released installer, uninstalled without an update"
yes "the released installer installs" install_with old $OPTIONS
yes "the new installer uninstalls it" installer current --purge -y
no "no block is left in cli.ini" grep -q 'aetheus-managed' "$CLI"
yes "the certificate renews" dry_run site.zz.test
is "nothing of the helpers is left" "" "$(ls -d /usr/local/lib/aetheus /var/lib/aetheus-certbot "$HOOK" 2>/dev/null)"

# The folders the released installer created stay: it kept no record of them. So does the mask its SSH grant left. The next
# uninstall is compared with the state without that mask.
setfacl -Rb /etc/ssh /root/.ssh
snapshot before

echo "== an address the updates cannot use"
yes "the agent is installed" install_with current $OPTIONS
_pid="$(systemctl show -p MainPID --value aetheus-agent)"
no "a reinstall with a plain HTTP address is refused" sh /zz-un/current/install-agent-linux.sh -y --server-url http://api.zz.test:18080 --token zz-token-0123456789 $OPTIONS
is "the agent runs as before, the same process" "active $_pid" "$(systemctl is-active aetheus-agent) $(systemctl show -p MainPID --value aetheus-agent)"

echo "== a certificate issued through the web root of the agent"
if [ "$WEB" = nginx ]; then
    mkdir -p "$ROOT"
    yes "it is issued" certbot certonly --webroot --webroot-path "$ROOT" -d agent.zz.test --non-interactive --agree-tos
else
    yes "it is issued by the agent's helper" /usr/local/lib/aetheus/aetheus-certbot-issue agent.zz.test
fi
yes "with the agent: both certificates renew" dry_run
yes "an update keeps both methods" installer current --upgrade -y
is "their methods" "$PLUGIN webroot" "$(authenticator site.zz.test) $(authenticator agent.zz.test)"
[ "$WEB" = nginx ] || yes "the update kept the challenge out of the proxying rule of the site" grep -q 'aetheus-acme-webroot' /etc/apache2/sites-available/site.conf
echo zz > /usr/local/lib/aetheus/zz-other
yes "the agent is uninstalled" installer current --purge -y
said "it names the certificate and the web root it keeps" "Kept, because these certificates renew through it: $ROOT (agent.zz.test)"
said "it names the file somebody else left with the helpers" "Kept: /usr/local/lib/aetheus, which still holds: zz-other"
rm -r /usr/local/lib/aetheus
yes "after the uninstall: both certificates renew" dry_run
yes "after the uninstall: the one of the agent renews for good" renew agent.zz.test
if [ "$WEB" = apache2 ]; then
    said "it names the Apache setting it keeps" "Kept, for the same certificates: $CONF"
    said "it names the reload it keeps" "Kept, for the same certificates: $HOOK"
fi
yes "the certificate is deleted" certbot delete --cert-name agent.zz.test --non-interactive
yes "the agent comes back, for the certificates alone" install_with current $STRICT
yes "and leaves" installer current --purge -y
is "nothing is kept any more" "" "$(ls -d "$ROOT" "$HOOK" "$CONF" /etc/apache2/conf-enabled/aetheus-acme-webroot.conf /var/lib/aetheus-certbot 2>/dev/null; grep -rl aetheus /etc 2>/dev/null | grep -vE -e "-$" -e /etc/nginx/conf.d/zz.conf)"
same_tree "second uninstall"
yes "the certificate of the plugin renews" dry_run site.zz.test

echo "== a package the installer adds"
dpkg --purge sshpass > /dev/null 2>&1
yes "the agent is installed" install_with current
yes "the installer added sshpass" dpkg -s sshpass
yes "the agent is uninstalled" installer current --purge -y
said "the output names it, and only it" "Kept: the packages this installer added, which something else may use now: sshpass"
yes "it stays" dpkg -s sshpass

. /zz-un/web-roots.sh
echo "== $passed passed, $failed failed"
[ "$failed" -eq 0 ]
