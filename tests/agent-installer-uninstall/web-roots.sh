# SPDX-License-Identifier: EUPL-1.2
# Sourced by scenario.sh on a host without the agent. The certificates of a server whose ACME web root is not the default one, with
# the block of the released installer in every state it has been found in: whatever is run, and in whatever order, they renew.
OWN=/var/www/zz-own
KEEP_1='# zz: the administrator wrote this'
KEEP_2='work-dir = /var/lib/letsencrypt'
cp -p "$CLI" /tmp/zz-cli
cp -p "$RENEWAL/site.zz.test.conf" /tmp/zz-site.conf
admin_lines() { printf '%s\n' "$KEEP_1" "$(cat /tmp/zz-cli)" "$KEEP_2"; }
kept_lines() { tr -d '\r' < "$CLI" | grep -vE 'aetheus|Aetheus|^(authenticator|webroot-path) ='; }
both_renew() { dry_run; }
if [ "$WEB" = nginx ]; then
    printf 'server { listen 80; server_name own.zz.test;\n  location /.well-known/acme-challenge/ { root %s; } }\n' "$OWN" > /etc/nginx/conf.d/zz-own.conf
else
    printf '<VirtualHost *:80>\n    ServerName own.zz.test\n    DocumentRoot /var/www/html\n</VirtualHost>\n' > /etc/apache2/sites-available/own.conf
    a2ensite -q own >/dev/null
fi
systemctl reload "$WEB"

# damage <state>: the block the released installer has just written, as it is then found.
damage() {
    case "$1" in
        intact) ;;
        absent) sed -i '/^# BEGIN aetheus-managed$/,/^# END aetheus-managed$/d' "$CLI" ;;
        no-end) sed -i '/^# END aetheus-managed$/d' "$CLI" ;;
        end-before-begin) sed -i '/^# END aetheus-managed$/d' "$CLI"; sed -i "1i # END aetheus-managed" "$CLI" ;;
        two-begins) sed -i "1i # BEGIN aetheus-managed" "$CLI" ;;
        glued) awk '{ printf "%s%s", $0, ($0 == last ? "" : "\n") }' last="$KEEP_2" "$CLI" > /tmp/zz-new; cat /tmp/zz-new > "$CLI" ;;
        crlf) sed -i 's/$/\r/' "$CLI" ;;
        link) mv "$CLI" /etc/letsencrypt/zz-real.ini; ln -s zz-real.ini "$CLI" ;;
    esac
}
released_server() { # released_server <state>: as the released installer left it, with a certificate of the agent
    rm -f "$CLI" /etc/letsencrypt/zz-real.ini
    admin_lines > "$CLI"
    install_with old $OPTIONS --acme-webroot "$OWN" || { ko "$1: the released installer installs" "$(tail -n 20 /tmp/zz-log)"; return; }
    # On a server with the Apache setting, that installer moved every certificate to its web root: here, one that kept its own method.
    cp -p /tmp/zz-site.conf "$RENEWAL/site.zz.test.conf"
    if [ ! -e "$RENEWAL/own.zz.test.conf" ]; then
        if [ "$WEB" = nginx ]; then
            mkdir -p "$OWN"
            yes "a certificate is issued through $OWN" certbot certonly --webroot --webroot-path "$OWN" -d own.zz.test --non-interactive --agree-tos
        else
            yes "a certificate is issued by the agent's helper through $OWN" /usr/local/lib/aetheus/aetheus-certbot-issue own.zz.test
        fi
    fi
    damage "$1"
}
renewed_and_kept() { # renewed_and_kept <label>
    yes "$1: both certificates renew" both_renew
    is "$1: the methods are their own" "$PLUGIN webroot" "$(authenticator site.zz.test) $(authenticator own.zz.test)"
    is "$1: the administrator's lines stay" "$(admin_lines)" "$(kept_lines)"
    no "$1: nothing of the block is left" grep -Eq 'aetheus|Aetheus|^(authenticator|webroot-path)' "$CLI"
}

# Without the block nor an Apache setting, nothing on the server tells this certificate from one of the administrator's: it is
# left alone like theirs, and not named.
names_it() { if [ "$WEB/$1" = nginx/absent ]; then unsaid "$2" own.zz.test; else said "$2" "$3"; fi; }

for state in intact absent no-end end-before-begin two-begins glued crlf link; do
    echo "== web root $OWN, block of the released installer: $state"
    released_server "$state"
    yes "$state: the update succeeds" installer current --upgrade -y
    renewed_and_kept "$state, update"
    names_it "$state" "$state, update: it names the certificate and its web root" "renew through $OWN: own.zz.test."
    yes "$state: the update that gives certificate management up succeeds" installer current --upgrade -y --disable-certbot-manage
    renewed_and_kept "$state, update, given up"
    yes "$state: the uninstall succeeds" installer current --purge -y
    renewed_and_kept "$state, update, given up, uninstall"
    names_it "$state" "$state: the uninstall names what it keeps" "Kept, because these certificates renew through it: $OWN (own.zz.test)"
    [ "$state" != link ] || is "link: cli.ini is still the administrator's link" "zz-real.ini" "$(readlink "$CLI")"

    # The other orders, for the states that differ by what is left to learn the web root from.
    case "$state" in intact|absent|glued) ;; *) continue ;; esac
    released_server "$state"
    yes "$state: certificate management given up at once" installer current --upgrade -y --disable-certbot-manage
    yes "$state: then the uninstall" installer current --purge -y
    renewed_and_kept "$state, given up at once, uninstall"
    names_it "$state" "$state, given up at once: the uninstall names what it keeps" "Kept, because these certificates renew through it: $OWN (own.zz.test)"

    released_server "$state"
    yes "$state: the uninstall without an update" installer current --purge -y
    renewed_and_kept "$state, uninstall without an update"
done

echo "== a block that cannot be told from the administrator's lines"
released_server intact
{ admin_lines; printf '# BEGIN aetheus-managed\nauthenticator = webroot\nemail = zz@zz.test\n# END aetheus-managed\n'; } > "$CLI"
cp "$CLI" /tmp/zz-mixed
yes "the update succeeds" installer current --upgrade -y
yes "the file is left as it is" cmp /tmp/zz-mixed "$CLI"
said "the output says so" "$CLI still holds lines of an older Aetheus installer"
said "and what applies to every certificate" "whatever its own: authenticator = webroot"
yes "the certificate of the agent renews" dry_run own.zz.test
yes "the uninstall succeeds" installer current --purge -y
yes "the file is left as it is by the uninstall" cmp /tmp/zz-mixed "$CLI"
said "the uninstall says so" "$CLI still holds lines of an older Aetheus installer"
yes "after it, the certificate of the agent renews" dry_run own.zz.test
rm -f "$CLI"; admin_lines > "$CLI"

echo "== updates in a row, and one cut short"
released_server intact
yes "a first update" installer current --upgrade -y
yes "a second one" installer current --upgrade -y
renewed_and_kept "two updates"
yes "sudo accepts its rules" visudo -c
for seconds in 1 2 3 5 8; do
    released_server intact
    sh /zz-un/current/install-agent-linux.sh --upgrade -y > /tmp/zz-log 2>&1 &
    _cut=$!; sleep "$seconds"
    kill -9 "$_cut" 2>/dev/null || echo "(the update was over before second $seconds)"
    wait "$_cut" 2>/dev/null
    yes "cut after $seconds s: the next update succeeds" installer current --upgrade -y
    renewed_and_kept "cut after $seconds s, updated again"
done
is "no working file is left beside cli.ini" "" "$(ls /etc/letsencrypt | grep aetheus)"

if [ "$WEB" = apache2 ]; then
    echo "== the web root is moved on purpose"
    grep -v 'own.zz.test' /etc/hosts > /tmp/zz-hosts; cp /etc/hosts /tmp/zz-hosts-before; cat /tmp/zz-hosts > /etc/hosts
    sleep 6 # Pebble keeps the names it has read for 5 seconds.
    yes "a move the authority refuses: the update succeeds" installer current --upgrade -y --acme-webroot /var/www/zz-new
    cat /tmp/zz-hosts-before > /etc/hosts
    sleep 6
    said "it says that the web root stays" "The ACME web root stays $OWN"
    renewed_and_kept "refused move"
    yes "refused move: the next certificate uses the web root that stays" grep -qx "ACME_WEBROOT='$OWN'" /usr/local/lib/aetheus/aetheus-certbot-issue
    yes "a move the authority accepts" installer current --upgrade -y --acme-webroot /var/www/zz-new
    said "it names the new web root" "renew through /var/www/zz-new: own.zz.test."
    renewed_and_kept "move"
    yes "the next update keeps it" installer current --upgrade -y
    renewed_and_kept "move, then an update"
    is "the certificate is on the new web root" /var/www/zz-new "$(sed -n 's/^webroot_path = \(.*\),$/\1/p' "$RENEWAL/own.zz.test.conf")"
fi

# own_through <folder>: the certificate renews through it, and the web server of the administrator serves it.
own_through() {
    mkdir -p "$1"
    sed -i "s|^webroot_path = .*|webroot_path = $1,|; s|^own\.zz\.test = .*|own.zz.test = $1|" "$RENEWAL/own.zz.test.conf"
    if [ "$WEB" = nginx ]; then sed -i "s|root [^;]*;|root $1;|" /etc/nginx/conf.d/zz-own.conf; else sed -i "s|/var/www/[^/]*/\.well-known|$1/.well-known|" "$CONF"; fi
    systemctl reload "$WEB"
}
root_of_own() { sed -n 's/^webroot_path = \(.*\),$/\1/p' "$RENEWAL/own.zz.test.conf"; }
helpers_use() { grep -qx "ACME_WEBROOT='$1'" /usr/local/lib/aetheus/aetheus-certbot-issue && grep -qx "ACME_WEBROOT='$1'" /usr/local/lib/aetheus/aetheus-certbot-manage; }
# On Apache the certificates of the agent follow the new web root; on nginx Aetheus moves none, and this one stays where it is.
followed() { if [ "$WEB" = nginx ]; then echo "$1"; else echo "$ROOT"; fi; }

echo "== a web root that holds a command"
command_root='/var/www/zz$(touch${IFS}zz-pwn)'
released_server absent
own_through "$OWN"
mkdir -p /var/lib/aetheus-certbot
printf '%s\n' "$command_root" "$OWN" > /var/lib/aetheus-certbot/acme-webroot
if [ "$WEB" = apache2 ]; then command_root="$command_root" awk '/^Alias / { print "Alias /.well-known/acme-challenge/ " ENVIRON["command_root"] "/.well-known/acme-challenge/"; next } { print }' "$CONF" > /tmp/zz-new; cat /tmp/zz-new > "$CONF"; fi
yes "command: the update succeeds" installer current --upgrade -y
is "command: it was not executed" "" "$(find / -xdev -name zz-pwn 2>/dev/null)"
said "command: the output says that it is refused" "The ACME web root is now $ROOT: the one this server used is refused, $command_root ("
yes "command: the helpers hold the default web root, quoted" helpers_use "$ROOT"
renewed_and_kept "command"
is "command: the web root of the certificate" "$(followed "$OWN")" "$(root_of_own)"
yes "command: the next update succeeds" installer current --upgrade -y
unsaid "command: the next update has nothing left to refuse" "is refused"
find / -xdev -name zz-pwn -delete 2>/dev/null

echo "== a web root that worked, with a character refused now"
refused_root='/var/www/zz+own'
plus_server() {
    released_server absent
    own_through "$refused_root"
    printf '%s\n' "$refused_root" > /var/lib/aetheus-certbot/acme-webroot
    yes "refused character: the certificate renewed before" dry_run own.zz.test
}
no "the option refuses it" installer current --upgrade -y --acme-webroot "$refused_root"
said "and says why" "accepts only the characters A-Z a-z 0-9 . _ -"
if [ "$WEB" = apache2 ]; then
    plus_server
    cp /etc/hosts /tmp/zz-hosts-before; grep -v 'own.zz.test' /tmp/zz-hosts-before > /tmp/zz-hosts; cat /tmp/zz-hosts > /etc/hosts
    sleep 6
    yes "refused character, a move the authority refuses: the update succeeds" installer current --upgrade -y
    cat /tmp/zz-hosts-before > /etc/hosts
    sleep 6
    said "refused character: it says what Apache still serves" "Apache still serves $refused_root"
    renewed_and_kept "refused character, move refused"
    is "refused character, move refused: the certificate stays" "$refused_root" "$(root_of_own)"
else
    plus_server
fi
yes "refused character: the update succeeds" installer current --upgrade -y
said "refused character: the output says so" "The ACME web root is now $ROOT: the one this server used is refused, $refused_root ("
renewed_and_kept "refused character"
is "refused character: the web root of the certificate" "$(followed "$refused_root")" "$(root_of_own)"
yes "refused character: the uninstall succeeds" installer current --purge -y
renewed_and_kept "refused character, uninstall"

if [ "$WEB" = apache2 ]; then
    echo "== an alias the administrator pointed elsewhere"
    for elsewhere in /etc/zz-acme /var/www/zz-deep/acme; do
        # What is left to learn a web root from is then the record.
        released_server absent
        own_through "$elsewhere"
        printf '%s\n' "$OWN" > /var/lib/aetheus-certbot/acme-webroot
        yes "$elsewhere: the certificate renewed before" dry_run own.zz.test
        yes "$elsewhere: the update succeeds" installer current --upgrade -y
        said "$elsewhere: the output says that it is left" "The ACME web root is now $OWN: the one this server used is refused, $elsewhere ($CONF)"
        is "$elsewhere: in one line" 1 "$(grep -c 'is refused' /tmp/zz-log)"
        renewed_and_kept "$elsewhere"
        is "$elsewhere: the certificate moved" "$OWN" "$(root_of_own)"
    done
    rm -r /etc/zz-acme /var/www/zz-deep
else
    echo "== nginx, with the /etc/apache2 folder the unit of the agent needs"
    yes "the agent is installed for the certificates alone" install_with current $STRICT --acme-webroot "$OWN"
    own_through "$OWN"
    yes "the folder is there, without Apache" test -d /etc/apache2 -a ! -e /usr/sbin/apache2ctl
    yes "the update succeeds" installer current --upgrade -y
    said "the output speaks of the sites of the server" "renew through $OWN: own.zz.test. Apache is not installed here"
    unsaid "and not of an Apache setting" "the Aetheus setting of Apache"
    renewed_and_kept "nginx, folder of Apache"
    yes "the uninstall succeeds" installer current --purge -y
fi
released_server intact
own_through "$OWN"
yes "the server is updated again" installer current --upgrade -y

echo "== folders an uninstall may not remove"
mkdir -p /srv/zz-outside
printf 'folder /srv/zz-outside\nfolder /var/www/zz-mount\n' >> /etc/aetheus-agent-install-record
yes "the uninstall succeeds, a mount point among the recorded folders" installer current --purge -y
said "it names the mount point" "Kept: /var/www/zz-mount, empty but not removable"
said "it names the folder that is not one of its own" "Kept: /srv/zz-outside, recorded"
yes "that folder stays" test -d /srv/zz-outside
renewed_and_kept "last uninstall"
rmdir /srv/zz-outside
yes "the certificate is deleted" certbot delete --cert-name own.zz.test --non-interactive
if [ "$WEB" = apache2 ]; then a2dissite -q own >/dev/null; rm -f /etc/apache2/sites-available/own.conf; else rm -f /etc/nginx/conf.d/zz-own.conf; fi
systemctl reload "$WEB"
cat /tmp/zz-cli > "$CLI"
