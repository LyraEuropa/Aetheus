#!/bin/sh
# SPDX-License-Identifier: EUPL-1.2
# Proof that the Linux agent leaves a server as it found it, and never breaks the renewal of a certificate: the real installer
# and helpers on a disposable host booted with systemd, a real web server, the real certbot and a local ACME server (Pebble).
# The agent and the Aetheus API are stand-ins.
#
# Usage: tests/agent-installer-uninstall/run.sh [nginx|apache2] [git-ref]
#   with a git ref: the installer and templates of that commit.
# OLD_REF is the released installer whose settings an update repairs (default: the last commit before INST-27d).
# Requires a local Docker daemon with cgroup v2 and the writable-cgroups option (2 CPU, 2 GB): systemd boots without --privileged,
# without an added capability and without a host mount. It then ignores the sandbox of the units (ProtectSystem and the like),
# which this suite does not prove. The container has no network, so nothing here
# can reach a real certificate authority. Exit code 0 only when every check passed. NAME_PREFIX replaces the names of what the run creates. KEEP_CONTAINER=1 leaves the container for inspection.
# ONLY=web-roots runs web-roots.sh alone: the certificates of a web root of one's own, whatever the state of the old cli.ini block.
set -eu

web="${1:-nginx}"
case "$web" in nginx) plugin=nginx ;; apache2) plugin=apache ;; *) echo "usage: run.sh [nginx|apache2] [git-ref]" >&2; exit 2 ;; esac
old_ref="${OLD_REF:-3d82d18ea}"
here="$(cd "$(dirname "$0")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
work="$(mktemp -d)"
prefix="${NAME_PREFIX:-aetheus}"
tag="$prefix-installer-uninstall:$web"
container=""
. "$repo/tests/host-access-container.sh"

cleanup() {
  rm -rf "${work:?}"
  # Empty when this run started no container: there is none of its own to remove.
  [ -n "$container" ] || return 0
  if [ "${KEEP_CONTAINER:-0}" = 1 ]; then echo "container kept: $HOST_ACCESS_CONTAINER"; return; fi
  if docker inspect "$container" >/dev/null 2>&1; then docker rm -f "$container" >/dev/null; fi
}
trap cleanup EXIT

package() { # package <folder> [git-ref]
  mkdir -p "$work/$1"
  if [ -n "${2:-}" ]; then
    git -C "$repo" archive "$2" deploy/agent-installer/install-agent-linux.sh deploy/agent-host-config | tar -x -C "$work/$1" --strip-components=1
    mv "$work/$1/agent-installer/install-agent-linux.sh" "$work/$1/"
    rmdir "$work/$1/agent-installer"
  else
    cp "$repo/deploy/agent-installer/install-agent-linux.sh" "$work/$1/"
    cp -r "$repo/deploy/agent-host-config" "$work/$1/agent-host-config"
  fi
  cp "$here/stand-in-agent.sh" "$work/$1/Aetheus.Agent.Linux"
}
package old "$old_ref"
package current "${2:-}"
cp "$here/scenario.sh" "$here/web-roots.sh" "$here/stand-in-server.py" "$work/"
# A Windows checkout (core.autocrlf) and git archive there end the lines with CR LF; the host under test reads LF.
find "$work" -type f -exec sed -i 's/\r$//' {} +

# Git Bash on Windows: stop MSYS from rewriting container paths and hand Docker native host paths.
export MSYS_NO_PATHCONV=1
hostpath() { if command -v cygpath >/dev/null 2>&1; then cygpath -m "$1"; else printf "%s" "$1"; fi; }
# --provenance=false: the same image keeps the same id.
# The package is apache2, its certbot plugin python3-certbot-apache.
docker build -q --provenance=false --build-arg "WEB=$web" --build-arg "PLUGIN=$plugin" -t "$tag" "$(hostpath "$here")" >/dev/null
repository_id="$(repository_container_id "$repo")"
run_host_access_container "$prefix-installer-uninstall-$repository_id" --user 0:0 --cpus 2 --memory 2g --security-opt writable-cgroups=true --cgroupns=private --network none \
  --tmpfs /run --tmpfs /run/lock --tmpfs /var/www/zz-mount --add-host site.zz.test:127.0.0.1 --add-host agent.zz.test:127.0.0.1 --add-host own.zz.test:127.0.0.1 --add-host api.zz.test:127.0.0.1 "$tag"
# By id: the name may be another run's by the time this one cleans up.
container="$HOST_ACCESS_CONTAINER_ID"

i=0
until state="$(docker exec "$container" systemctl is-system-running 2>/dev/null)"; [ "$state" = running ] || [ "$state" = degraded ]; do
  i=$((i + 1))
  [ "$i" -lt 60 ] || { echo "FAIL: systemd did not boot (state=$state)" >&2; exit 1; }
  sleep 1
done

docker cp "$(hostpath "$work")/." "$container:/zz-un"
docker exec "$container" sh -c 'chown -R root:root /zz-un && chmod -R go-w /zz-un && chmod 755 /zz-un /zz-un/*/Aetheus.Agent.Linux'
docker exec -e "PLUGIN=$plugin" -e "WEB=$web" -e "ONLY=${ONLY:-}" "$container" sh /zz-un/scenario.sh
