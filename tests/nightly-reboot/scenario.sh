#!/bin/sh
# SPDX-License-Identifier: EUPL-1.2
# Runs inside the container of run.sh, as root.
set -u
HELPER=/usr/local/lib/aetheus/reboot-timer
CHECK=/usr/local/lib/aetheus/nightly-reboot-check
UNITS=/etc/systemd/system
TIMER=aetheus-nightly-reboot.timer
SERVICE=aetheus-nightly-reboot.service
STATE=/var/lib/aetheus-nightly-reboot
GRANT=/etc/sudoers.d/aetheus-reboot-timer
WORK=/var/lib/aetheus-agent
REBOOTS=/var/log/zz-reboots
passed=0
failed=0

ok() { passed=$((passed + 1)); echo "ok   $1"; }
ko() { failed=$((failed + 1)); echo "FAIL $1"; [ -z "${2:-}" ] || printf '%s\n' "$2" | sed 's/^/     | /'; }
is() { if [ "$2" = "$3" ]; then ok "$1"; else ko "$1" "expected: $2
got:      $3"; fi; }
has() { case "$3" in *"$2"*) ok "$1" ;; *) ko "$1" "expected to contain: $2
got: $3" ;; esac; }
yes() { _label="$1"; shift; if "$@"; then ok "$_label"; else ko "$_label" "$*"; fi; }
none() { _label="$1"; shift; for _path in "$@"; do if [ -e "$_path" ] || [ -L "$_path" ]; then ko "$_label" "$_path exists"; return; fi; done; ok "$_label"; }

# Runs a shell line as the agent, in the sandbox of its unit; its output, then "exit=<code>".
agent() {
    rm -f /var/lib/aetheus-agent/answer
    printf '%s\n' "$1" >"$WORK/ask.new"
    chmod 644 "$WORK/ask.new"
    mv "$WORK/ask.new" "$WORK/ask"
    _i=0
    while [ ! -f "$WORK/answer" ]; do _i=$((_i + 1)); [ "$_i" -lt 400 ] || { echo "no answer"; return; }; sleep 0.2; done
    cat "$WORK/answer"
}
installer() { _package="$1"; shift; sh "/root/packages/$_package/install-agent-linux.sh" "$@" --yes >/root/installer.log 2>&1; _rc=$?; [ "$_rc" -eq 0 ] || tail -n 30 /root/installer.log; return "$_rc"; }
reboots() { if [ -f "$REBOOTS" ]; then wc -l <"$REBOOTS"; else echo 0; fi; }
new_night() { rm -f /var/log/zz-reboots /var/lib/aetheus-nightly-reboot/last; }
fingerprint() { stat -c '%i %Y %a %U' "$UNITS/$TIMER" "$UNITS/$SERVICE"; cat "$UNITS/$TIMER" "$UNITS/$SERVICE"; }
wait_until() { while [ "$(date +%s)" -lt "$1" ]; do sleep 1; done; }

echo "== $(. /etc/os-release; echo "$PRETTY_NAME"), $(systemctl --version | head -n 1), $(sudo --version | head -n 1)"
mkdir -p /root/www/health && echo ok >/root/www/health/live
python3 -m http.server 8080 --bind 127.0.0.1 --directory /root/www >/dev/null 2>&1 &
sleep 1

echo "== released installer, then upgrades"
yes "the released installer installs an agent without the reboot right" installer released --server-url http://127.0.0.1:8080 --token zz-token --enable-cron-manage
yes "upgrade of a host without the reboot right" installer current --upgrade
none "it gets nothing" "$HELPER" "$CHECK" "$STATE" "$GRANT" /etc/sudoers.d/aetheus-reboot "$UNITS/$TIMER" "$UNITS/$SERVICE"
is "and its sandbox does not open the unit directory" 0 "$(grep -c '^ReadWritePaths=.*/etc/systemd/system' $UNITS/aetheus-agent.service)"
yes "the released installer gives the reboot right" installer released --upgrade --enable-host-reboot --enable-host-system-update
none "the released installer knows no timer helper" "$HELPER" "$CHECK" "$GRANT"
yes "upgrade from the released installer, no flag" installer current --upgrade
is "the helper and its check are root's, 755" "755 root:root|755 root:root|" "$(stat -c '%a %U:%G' "$HELPER" "$CHECK" | tr '\n' '|')"
is "the grant is root's" "root:root" "$(stat -c '%U:%G' "$GRANT")"
yes "sudo accepts every drop-in" visudo -cq
none "the upgrade creates no timer" "$UNITS/$TIMER" "$UNITS/$SERVICE"
is "the agent is still under ProtectSystem=strict" strict "$(systemctl show -p ProtectSystem --value aetheus-agent.service)"
has "with the unit directory writable" /etc/systemd/system "$(systemctl show -p ReadWritePaths --value aetheus-agent.service)"

echo "== apply, change, remove, by the agent in its sandbox"
out="$(agent "sudo -n $HELPER apply 02:00 Europe/Paris")"
expected="$(TZ=Europe/Paris date -d 'today 02:00' +%s)"
[ "$expected" -gt "$(date +%s)" ] || expected="$(TZ=Europe/Paris date -d 'tomorrow 02:00' +%s)"
is "apply" "reboot-timer: applied 02:00 Europe/Paris next=$expected
exit=0" "$out"
is "the hour is written with its zone" "OnCalendar=*-*-* 02:00:00 Europe/Paris" "$(grep -m1 '^OnCalendar=' "$UNITS/$TIMER")"
is "the reboot command is direct" "ExecStart=/bin/systemctl reboot" "$(grep '^ExecStart=' "$UNITS/$SERVICE")"
is "both units are root's, 644" "644 root:root|644 root:root|" "$(stat -c '%a %U:%G' "$UNITS/$TIMER" "$UNITS/$SERVICE" | tr '\n' '|')"
is "the timer is enabled and active" "enabled active" "$(systemctl is-enabled $TIMER) $(systemctl is-active $TIMER)"
is "systemd will elapse at that very instant" "$expected" "$(date -d "$(TZ=UTC systemctl show -p NextElapseUSecRealtime --value $TIMER)" +%s)"
is "systemd finds nothing to say about the units" "" "$(systemd-analyze verify "$UNITS/$TIMER" "$UNITS/$SERVICE" 2>&1)"
before="$(fingerprint)"
is "apply again changes nothing" "reboot-timer: unchanged 02:00 Europe/Paris next=$expected
exit=0" "$(agent "sudo -n $HELPER apply 02:00 Europe/Paris")"
is "not even the inode" "$before" "$(fingerprint)"
is "the agent reads the next reboot without any right" "$expected
exit=0" "$(agent "$CHECK next")"
yes "an upgrade" installer current --upgrade
is "never touches an existing timer" "$before" "$(fingerprint)"
is "which stays armed" "enabled active" "$(systemctl is-enabled $TIMER) $(systemctl is-active $TIMER)"
has "change of hour and zone" "reboot-timer: applied 23:45 America/New_York next=" "$(agent "sudo -n $HELPER apply 23:45 America/New_York")"
is "the change replaced the hour" "OnCalendar=*-*-* 23:45:00 America/New_York|OnCalendar=*-*-* 00:00:01 America/New_York|" "$(grep '^OnCalendar=' "$UNITS/$TIMER" | tr '\n' '|')"
is "no copy is left behind" "" "$(find $UNITS -maxdepth 1 -name '.*aetheus*')"
is "remove" "reboot-timer: removed
exit=0" "$(agent "sudo -n $HELPER remove")"
none "remove leaves no unit and no link" "$UNITS/$TIMER" "$UNITS/$SERVICE" "$UNITS/timers.target.wants/$TIMER"
is "systemd forgot the timer" "not-found inactive" "$(systemctl show -p LoadState --value $TIMER) $(systemctl is-active $TIMER)"
is "remove again" "reboot-timer: absent
exit=0" "$(agent "sudo -n $HELPER remove")"
is "no next reboot any more" "exit=1" "$(agent "$CHECK next")"

echo "== refused arguments"
refuses() { # label, code, arguments as the agent's shell reads them
    _out="$(agent "sudo -n $HELPER $3")"
    case "$_out" in *"exit=$2") ;; *) ko "refused: $1" "$_out"; return ;; esac
    if [ -e "$UNITS/$TIMER" ] || [ -e "$UNITS/$SERVICE" ]; then ko "refused: $1" "a unit was written"; return; fi
    ok "refused: $1 (exit $2)"
}
NL='
'
echo "not a zone" >/usr/share/zoneinfo/Etc/zz_note
refuses "no argument" 64 ""
refuses "an unknown verb" 64 "write 02:00 Europe/Paris"
refuses "a missing zone" 64 "apply 02:00"
refuses "a third value" 64 "apply 02:00 Europe/Paris OnCalendar=hourly"
refuses "remove with a value" 64 "remove aetheus-agent.service"
refuses "24:00" 65 "apply 24:00 Europe/Paris"
refuses "2:00" 65 "apply 2:00 Europe/Paris"
refuses "an hour with seconds" 65 "apply 02:00:00 Europe/Paris"
refuses "an hour list" 65 "apply '*:00' Europe/Paris"
refuses "an hour with a new line" 65 "apply '02:00${NL}OnBootSec=1' Europe/Paris"
refuses "a new line before the hour" 65 "apply '${NL}02:00' Europe/Paris"
refuses "a carriage return" 65 "apply \"\$(printf '02:00\\r')\" Europe/Paris"
refuses "an empty zone" 65 "apply 02:00 ''"
refuses "a zone with a new line" 65 "apply 02:00 'Europe/Paris${NL}Unit=evil.service'"
refuses "a zone followed by text" 65 "apply 02:00 'Europe/Paris Unit=x'"
refuses "a zone that climbs" 65 "apply 02:00 ../../../etc/shadow"
refuses "an absolute zone" 65 "apply 02:00 /etc/passwd"
refuses "a command in the zone" 65 "apply 02:00 '\$(id)'"
refuses "a specifier" 65 "apply 02:00 %n"
refuses "an option as zone" 65 "apply 02:00 --version"
refuses "an unknown zone" 65 "apply 02:00 Europe/Atlantis"
refuses "a file that is not a zone" 65 "apply 02:00 Etc/zz_note"
refuses "a directory" 65 "apply 02:00 Europe"
refuses "a leap second zone" 65 "apply 02:00 right/Europe/Paris"
refuses "a zone of 65 characters" 65 "apply 02:00 $(printf 'A%.0s' $(seq 65))"

echo "== what the agent account cannot do"
denied() { case "$(agent "$2")" in *"exit=0") ko "denied: $1" "$2 succeeded" ;; *) ok "denied: $1" ;; esac; }
sudo_refuses() { _out="$(agent "$2")"; case "$_out" in *"exit=1") ;; *) ko "sudo refuses: $1" "$_out"; return ;; esac; case "$_out" in *"password is required"*|*"not allowed"*) ok "sudo refuses: $1" ;; *) ko "sudo refuses: $1" "$_out" ;; esac; }
denied "write the helper" "echo x >> $HELPER"
denied "write the check" "echo x >> $CHECK"
denied "replace the helper" "mv -f /etc/hostname $HELPER"
denied "write a unit in the directory its sandbox opens" "echo x > $UNITS/zz.service"
denied "plant a link where the helper writes" "ln -s /etc/shadow $UNITS/$TIMER"
denied "write the state" "echo x > $STATE/last"
denied "open the lock, so it cannot hold it" ": < $STATE/lock"
sudo_refuses "the check, as root" "sudo -n $CHECK due"
sudo_refuses "a reload of systemd" "sudo -n /bin/systemctl daemon-reload"
sudo_refuses "a start of the reboot unit" "sudo -n /bin/systemctl start $SERVICE"
sudo_refuses "to keep the caller's environment (-E)" "SYSTEMD_UNIT_PATH=/tmp sudo -n -E $HELPER remove"
sudo_refuses "a variable for the helper" "sudo -n SYSTEMD_UNIT_PATH=/tmp $HELPER remove"

mv "$HELPER" "$HELPER.zz"
printf '#!/bin/sh\nenv\n' >"$HELPER"
chmod 755 "$HELPER"
dump="$(agent "env LD_PRELOAD=/tmp/zz.so LD_LIBRARY_PATH=/tmp SYSTEMD_UNIT_PATH=/tmp SYSTEMD_PAGER=/tmp/zz SYSTEMD_OFFLINE=1 DBUS_SYSTEM_BUS_ADDRESS=unix:path=/tmp/zz BASH_ENV=/tmp/zz ENV=/tmp/zz IFS=0 TZ=/etc/shadow TZDIR=/tmp TMPDIR=/tmp/zz PATH=/tmp:\$PATH sudo -n $HELPER" | grep =)"
mv -f "$HELPER.zz" "$HELPER"
is "sudo drops every dangerous variable" "" "$(printf '%s\n' "$dump" | grep -E '^(LD_|SYSTEMD_|DBUS_|BASH_|ENV=|IFS=|TZ|TMPDIR)|/tmp')"
has "and sets its own PATH" "PATH=/usr/sbin:/usr/bin:/sbin:/bin" "$dump"
echo "     environment left by sudo: $(printf '%s\n' "$dump" | grep -v '^exit=' | cut -d= -f1 | sort | tr '\n' ' ')"

echo "== files not as root left them"
cp /etc/shadow /root/shadow.before
ln -s /etc/shadow "$UNITS/$TIMER"
has "a link in place of the timer is refused" "exit=73" "$(agent "sudo -n $HELPER apply 02:00 Europe/Paris")"
has "by remove too" "exit=73" "$(agent "sudo -n $HELPER remove")"
yes "and its target is untouched" cmp -s /etc/shadow /root/shadow.before
rm -f /etc/systemd/system/aetheus-nightly-reboot.timer
systemctl mask --quiet "$TIMER"
has "a timer masked by the administrator stays masked" "exit=73" "$(agent "sudo -n $HELPER apply 02:00 Europe/Paris")"
systemctl unmask --quiet "$TIMER"
chmod g+w "$UNITS"
has "a unit directory others can change is refused" "exit=73" "$(agent "sudo -n $HELPER apply 02:00 Europe/Paris")"
chmod 755 "$UNITS"
flock "$STATE/lock" sleep 34 &
sleep 1
has "two calls at once: the second gives up after 30 s" "exit=75" "$(agent "sudo -n $HELPER apply 02:00 Europe/Paris")"
wait $!
none "nothing was written by any of them" "$UNITS/$TIMER" "$UNITS/$SERVICE"

echo "== both clock changes, simulated dates (Europe/Paris)"
at() { # instant (UTC), verb: prints the exit code and the message
    _said="$(NO_FAKE_STAT=1 faketime -f "$1" "$CHECK" "$2" 2>&1)"; echo "$? $_said"
}
"$HELPER" apply 02:00 Europe/Paris >/dev/null
touch -d '2026-01-01' "$UNITS/$TIMER"
is "an ordinary night, at the hour" "0 nightly-reboot-check: nightly reboot of 2027-02-10 at 02:00 (Europe/Paris)" "$(at '2027-02-10 01:00:00' due)"
is "the same night, at the second line of the timer" "1 nightly-reboot-check: no reboot now: it is not 02:00 (Europe/Paris)" "$(at '2027-02-10 02:00:01' due)"
is "in the day" "1 nightly-reboot-check: no reboot now: it is not 02:00 (Europe/Paris)" "$(at '2027-02-10 14:00:00' due)"
is "started 10 minutes late" "0 nightly-reboot-check: nightly reboot of 2027-02-11 at 02:00 (Europe/Paris)" "$(at '2027-02-11 01:10:00' due)"
is "twice the same day" "1 nightly-reboot-check: no reboot now: the reboot of 2027-02-11 already took place" "$(at '2027-02-11 01:20:00' due)"
is "spring: systemd alone would skip the night" "Mon 2027-03-29 00:00:00 UTC" "$(TZ=UTC systemd-analyze calendar --base-time='2027-03-27 12:00:00 UTC' '*-*-* 02:00:00 Europe/Paris' | sed -n 's/.*Next elapse: //p')"
is "spring: the second line elapses when 02:00 becomes 03:00" "Sun 2027-03-28 01:00:01 UTC" "$(TZ=UTC systemd-analyze calendar --base-time='2027-03-27 12:00:00 UTC' "$(sed -n 's/^OnCalendar=//p' "$UNITS/$TIMER" | tail -n 1)" | sed -n 's/.*Next elapse: //p')"
is "spring: the reboot takes place then" "0 nightly-reboot-check: nightly reboot of 2027-03-28 at 02:00 (Europe/Paris)" "$(at '2027-03-28 01:00:01' due)"
is "autumn: the first 02:00" "0 nightly-reboot-check: nightly reboot of 2027-10-31 at 02:00 (Europe/Paris)" "$(at '2027-10-31 00:00:00' due)"
is "autumn: not the second one" "1 nightly-reboot-check: no reboot now: the reboot of 2027-10-31 already took place" "$(at '2027-10-31 01:00:00' due)"
is "autumn: nor the second line" "1 nightly-reboot-check: no reboot now: it is not 02:00 (Europe/Paris)" "$(at '2027-10-31 02:00:01' due)"
is "the day after" "0 nightly-reboot-check: nightly reboot of 2027-11-01 at 02:00 (Europe/Paris)" "$(at '2027-11-01 01:00:00' due)"
instant() { date -u -d "$1" +%s; }
is "next, the evening before the spring change" "0 $(instant '2027-03-28 01:00:00')" "$(at '2027-03-27 20:00:00' next)"
is "next, the evening before the autumn change" "0 $(instant '2027-10-31 00:00:00')" "$(at '2027-10-30 20:00:00' next)"

echo "== both clock changes, live: zones whose clocks change in a moment, real systemd, real elapse"
# Zone Zz/$4, $2 minutes from UTC: at the start of the minute $1 (epoch), its clocks go forward by $3 minutes, or back when
# $3 is negative.
zone() {
    if [ "$3" -gt 0 ]; then _shown=$(( $1 + $2 * 60 )); else _shown=$(( $1 + $2 * 60 - $3 * 60 )); fi
    _rule="Rule zz $(date -u -d "@$_shown" +%Y) only - $(LC_ALL=C date -u -d "@$_shown" '+%b %-d %-H:%M')"
    if [ "$3" -gt 0 ]; then
        printf 'Rule zz 1990 only - Jan 1 0:00 0 -\n%s %d:%02d S\n' "$_rule" "$(( $3 / 60 ))" "$(( $3 % 60 ))"
    else
        printf 'Rule zz 1990 only - Jan 1 0:00 0:%02d S\n%s 0 -\n' "$(( - $3 ))" "$_rule"
    fi >"/root/$4.zone"
    printf 'Zone Zz/%s 0:%02d zz ZZT%%s\n' "$4" "$2" >>"/root/$4.zone"
    zic -d /usr/share/zoneinfo "/root/$4.zone" || ko "zone Zz/$4 is written"
}
new_night
change=$(( ($(date +%s) / 60 + 3) * 60 ))
minutes=$(( (60 - change / 60 % 60) % 60 ))
zone "$change" "$minutes" 60 Spring
gone="$(date -u -d "@$(( change + minutes * 60 ))" +%H:%M)"
is "spring, live: $gone does not exist, next is the instant it is jumped over" "reboot-timer: applied $gone Zz/Spring next=$change" "$("$HELPER" apply "$gone" Zz/Spring)"
echo "     around the change: $(TZ=Zz/Spring date -d "@$(( change - 1 ))" +%T) then $(TZ=Zz/Spring date -d "@$change" +%T)"
wait_until $(( change - 2 ))
is "spring, live: nothing before" 0 "$(reboots)"
wait_until $(( change + 8 ))
is "spring, live: one reboot" 1 "$(reboots)"
has "spring, live: by the direct command, within seconds" "systemctl reboot" "$(awk -v c="$change" '$1 >= c && $1 <= c + 5' "$REBOOTS" 2>&1)"
"$HELPER" remove >/dev/null

# The clocks go back 2 minutes at $change, so the 2 minutes before it are shown twice.
new_night
change=$(( ($(date +%s) / 60 + 5) * 60 ))
zone "$change" 0 -2 Autumn
twice="$(TZ=Zz/Autumn date -d "@$change" +%H:%M)"
first=$(( change - 120 ))
is "autumn, live: $twice comes twice" "$twice $twice" "$(TZ=Zz/Autumn date -d "@$first" +%H:%M) $(TZ=Zz/Autumn date -d "@$change" +%H:%M)"
is "autumn, live: next is the first one" "reboot-timer: applied $twice Zz/Autumn next=$first" "$("$HELPER" apply "$twice" Zz/Autumn)"
wait_until $(( first + 8 ))
is "autumn, live: a reboot at the first" 1 "$(reboots)"
# What a restarted server does: the timer is armed anew, between the two.
systemctl restart "$TIMER"
wait_until $(( change + 8 ))
systemctl start "$SERVICE"
is "autumn, live: none at the second, even when the unit is started" 1 "$(reboots)"
is "a refused start is not a failure of the unit" "inactive" "$(systemctl is-active "$SERVICE")"
"$HELPER" remove >/dev/null

echo "== packages being installed at the hour"
hold_dpkg() { python3 -c "import fcntl,time; f=open('/var/lib/dpkg/lock-frontend','w'); fcntl.lockf(f,fcntl.LOCK_EX); time.sleep($1)" & holder=$!; }
soon() { new_night; hour=$(( ($(date +%s) / 60 + 1) * 60 )); [ $(( hour - $(date +%s) )) -gt 5 ] || hour=$(( hour + 60 )); "$HELPER" apply "$(date -u -d "@$hour" +%H:%M)" Etc/UTC >/dev/null; }
soon
hold_dpkg $(( hour - $(date +%s) + 25 ))
wait_until $(( hour + 15 ))
is "no reboot while dpkg installs" 0 "$(reboots)"
is "next says now while it waits" yes "$(n=$("$CHECK" next); if [ $(( $(date +%s) - n )) -le 2 ]; then echo yes; fi)"
wait_until $(( hour + 36 ))
is "one reboot once it is done" 1 "$(reboots)"
wait "$holder"
soon
hold_dpkg $(( hour - $(date +%s) + 40 ))
wait_until $(( hour + 8 ))
is "remove calls off a reboot that waits" "reboot-timer: removed" "$("$HELPER" remove)"
wait "$holder"
sleep 7
is "and none follows" 0 "$(reboots)"
hold_dpkg 60
sleep 1
sed 's/^        sleep 5$/        :/' "$CHECK" >/root/check-no-sleep
has "an installation that never ends: the wait gives up after 180 tries of 5 s" "rebooting anyway" "$(sh /root/check-no-sleep wait-packages)"
kill "$holder"
if [ "${FULL_WAIT:-0}" = 1 ]; then
    soon
    hold_dpkg 1200
    wait_until $(( hour + 890 ))
    is "14 min 50 s: still waiting" 0 "$(reboots)"
    wait_until $(( hour + 940 ))
    is "15 minutes: rebooted anyway" 1 "$(reboots)"
    echo "     rebooted $(( $(cut -d ' ' -f 1 "$REBOOTS") - hour )) s after the hour"
    kill "$holder"
fi

echo "== system updates close to the reboot (O-36)"
mv /usr/bin/apt-get /usr/bin/apt-get.zz
printf '#!/bin/sh\necho "zz-apt $*"\n' >/usr/bin/apt-get
chmod 755 /usr/bin/apt-get
update() { systemctl start aetheus-system-update.service 2>/dev/null; cat /var/lib/aetheus-system-update/last-run.log; }
in_minutes() { "$HELPER" apply "$(date -u -d "@$(( $(date +%s) + $1 * 60 ))" +%H:%M)" Etc/UTC >/dev/null; }
new_night
in_minutes 9
out="$(update)"
has "9 minutes before: the install step does not start" "aetheus-system-update: apt-get upgrade (install) not started: the nightly reboot of this server comes within 10 minutes
aetheus-system-update: exit 75" "$out"
is "nothing was installed" "" "$(printf '%s\n' "$out" | grep -e '--no-download')"
is "the exit code is the one the agent reads" 75 "$(systemctl show -p ExecMainStatus --value aetheus-system-update.service)"
in_minutes 12
has "12 minutes before: it installs" "aetheus-system-update: done
aetheus-system-update: exit 0" "$(update)"
"$HELPER" remove >/dev/null
has "without a timer: it installs" "aetheus-system-update: exit 0" "$(update)"
mv -f /usr/bin/apt-get.zz /usr/bin/apt-get

echo "== disable and purge"
"$HELPER" apply 02:00 Europe/Paris >/dev/null
yes "--disable-host-reboot" installer current --upgrade --disable-host-reboot
none "takes the timer, the rights and the helper back" "$UNITS/$TIMER" "$UNITS/$SERVICE" "$UNITS/timers.target.wants/$TIMER" "$HELPER" "$CHECK" "$GRANT" /etc/sudoers.d/aetheus-reboot "$STATE"
is "systemd forgot it" "not-found inactive" "$(systemctl show -p LoadState --value $TIMER) $(systemctl is-active $TIMER)"
yes "the other rights stay" test -f /etc/sudoers.d/aetheus-system-update
yes "given again" installer current --upgrade --enable-host-reboot
"$HELPER" apply 02:00 Europe/Paris >/dev/null
yes "--purge" installer current --purge
none "leaves nothing" "$UNITS/$TIMER" "$UNITS/$SERVICE" "$UNITS/timers.target.wants/$TIMER" "$GRANT" "$STATE" /usr/local/lib/aetheus /opt/aetheus-agent
is "systemd forgot it" "not-found inactive" "$(systemctl show -p LoadState --value $TIMER) $(systemctl is-active $TIMER)"

echo "== $passed passed, $failed failed"
[ "$failed" -eq 0 ]
