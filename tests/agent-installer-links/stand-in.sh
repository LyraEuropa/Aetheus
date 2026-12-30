#!/bin/sh
# SPDX-License-Identifier: EUPL-1.2
# Stand-ins of the host commands the container has not: systemd, the journal, the network and the package manager.
# Installed under each of those names by scenario.sh. They keep just enough state for the installer to go on.
state=/zz/state
case "${0##*/}" in
    systemctl)
        [ ! -x /zz/on-systemctl ] || /zz/on-systemctl "$@"
        case "$*" in
            list-unit-files*) for unit in /etc/systemd/system/*.service; do [ -f "$unit" ] && echo "${unit##*/} enabled"; done; exit 0 ;;
            "is-active --quiet aetheus-agent") [ -f "$state/active" ] ;;
            "is-enabled --quiet aetheus-agent") [ -f "$state/enabled" ] ;;
            is-failed*) exit 1 ;;
            "start aetheus-agent") : > "$state/active" ;;
            "stop aetheus-agent") rm -f "$state/active" ;;
            "enable aetheus-agent") : > "$state/enabled" ;;
            "disable aetheus-agent") rm -f "$state/enabled" ;;
            *) exit 0 ;;
        esac ;;
    journalctl)
        if [ -f "$state/new-agent-is-broken" ]; then echo "Enrollment failed: zz"; exit 0; fi
        echo "Agent is enrolled and ready. Server ID zz-1"; echo "Initial heartbeat sent; agent contract is ready" ;;
    curl)
        # The server accepts every registration token.
        case "$*" in */api/auth/registration-token-check) cat > /dev/null; printf '\n204'; exit 0 ;; esac
        out=""
        while [ $# -gt 0 ]; do [ "$1" != -o ] || out="$2"; shift; done
        if [ -n "$out" ] && [ "$out" != /dev/null ]; then cat /zz/release.tar.gz > "$out"; else printf 200; fi ;;
    *) exit 0 ;;
esac
