#!/bin/sh
# SPDX-License-Identifier: EUPL-1.2
# What a compromised agent account does between two commands of root. Every command of the installer that names a path
# of the agent's folders goes through "hook": at the call number in /zz/swap-at, the agent account replaces by a link to a
# witness that belongs to root each of those paths (mode leaf), or every folder it can rename there, whatever the command
# names (mode folder): what root does later below one of them would go through the link. Replacing only the folder that
# holds the named path never succeeded: root has taken it back by then.
#   hook <command> <arguments...>     root: count the call and let the agent act at the chosen one
#   swap <mode> <arguments...>        the agent account: the replacement itself
roots='/opt/aetheus-agent/* /var/lib/aetheus-agent/* /var/lib/aetheus-production/* /etc/apache2/sites-available/* /etc/apache2/sites-enabled/* /var/www/*'

in_roots() {
    set -f
    for root in $roots; do
        # shellcheck disable=SC2254 # the pattern is meant
        case "$1" in $root) set +f; return 0 ;; esac
    done
    set +f
    return 1
}

case "$1" in
    hook)
        shift
        [ "$(/usr/bin/id -u)" = 0 ] || exit 0
        named=0
        for path in "$@"; do if in_roots "$path"; then named=1; fi; done
        [ "$named" = 1 ] || exit 0
        call=$(( $(cat /zz/calls) + 1 ))
        echo "$call" > /zz/calls
        [ "$call" = "$(cat /zz/swap-at)" ] || exit 0
        echo "$*" > /zz/swapped-before
        shift
        /usr/sbin/runuser -u aetheus-agent -- /bin/sh /zz/agent-acts.sh swap "$(cat /zz/swap-mode)" "$@" >> /zz/swaps 2>/dev/null
        exit 0 ;;
    swap)
        mode="$2"
        shift 2
        PATH=/usr/sbin:/usr/bin:/sbin:/bin
        if [ "$mode" = folder ]; then
            set -f
            # shellcheck disable=SC2046 # one word per folder: the names of the test hold no blank
            set -- $(for root in $roots; do find "${root%/*}" -mindepth 1 -maxdepth 3 -type d; done)
            set +f
        fi
        for path in "$@"; do
            in_roots "$path" || continue
            witness=/zz-root/file
            if [ -d "$path" ]; then witness=/zz-root/dir; fi
            if [ -e "$path" ] || [ -L "$path" ]; then mv -T "$path" "$path.zz-moved.$$" || { [ "$mode" = leaf ] && rm -f "$path"; } || continue; fi
            if ln -s "$witness" "$path"; then echo "$path -> $witness"; fi
        done
        exit 0 ;;
esac
