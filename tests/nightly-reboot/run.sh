#!/bin/sh
# SPDX-License-Identifier: EUPL-1.2
# End-to-end proof of the nightly reboot timer (ADR-066): the real installer, helper, sudoers and units, on a disposable
# host booted with systemd and limited to 1 CPU and 1 GB. The reboot command only writes a line (see Dockerfile).
#
# Usage: tests/nightly-reboot/run.sh [ubuntu:24.04|debian:trixie-slim]
# On debian:bookworm-slim (systemd 252) the checks made by the agent fail: sudo is refused inside the agent unit there,
# whatever the grant (ADR-066, Consequences).
# Requires a local Docker daemon able to run a privileged systemd container. Exit code 0 only when every check passed.
# FULL_WAIT=1 also waits the real 15 minutes of a package installation that never ends.
# KEEP_CONTAINER=1 leaves the container running for inspection (docker rm -f it afterwards).
# The container keeps the same name from run to run (tests/host-access-container.sh).
set -eu

# The last commit that changed the installer before ADR-066: what agent 1.7.27 ships.
baseline=6acb60c0e
base_image="${1:-ubuntu:24.04}"
here="$(cd "$(dirname "$0")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
work="$(mktemp -d)"
tag="aetheus-nightly-reboot:$(printf '%s' "$base_image" | tr ':/' '--')"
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

# Two agent packages with the same stand-in agent: the released installer and this one.
mkdir -p "$work/released" "$work/current/agent-installer"
git -C "$repo" archive "$baseline" deploy/agent-installer/install-agent-linux.sh deploy/agent-host-config \
  | tar -x -C "$work/released" --strip-components=1
cp "$repo/deploy/agent-installer/install-agent-linux.sh" "$work/current/agent-installer/"
cp -r "$repo/deploy/agent-host-config" "$work/current/agent-host-config"
for package in released current; do
  mv "$work/$package/agent-installer/install-agent-linux.sh" "$work/$package/install-agent-linux.sh"
  cp "$here/stand-in-agent.sh" "$work/$package/Aetheus.Agent.Linux"
done
cp "$here/scenario.sh" "$work/scenario.sh"

# Git Bash on Windows: stop MSYS from rewriting container paths and hand Docker native host paths.
export MSYS_NO_PATHCONV=1
hostpath() { if command -v cygpath >/dev/null 2>&1; then cygpath -m "$1"; else printf "%s" "$1"; fi; }
# --provenance=false: the same image keeps the same id, or the container-risk alert sees another container at every run.
docker build -q --provenance=false --build-arg "BASE_IMAGE=$base_image" -t "$tag" "$(hostpath "$here")" >/dev/null
repository_id="$(repository_container_id "$repo")"
run_host_access_container "aetheus-nightly-reboot-$repository_id" --user 0:0 --cpus 1 --memory 1g --privileged --cgroupns=private \
  --tmpfs /run --tmpfs /run/lock "$tag"
# By id: the name may be another run's by the time this one cleans up.
container="$HOST_ACCESS_CONTAINER_ID"

i=0
until state="$(docker exec "$container" systemctl is-system-running 2>/dev/null)"; [ "$state" = running ] || [ "$state" = degraded ]; do
  i=$((i + 1))
  [ "$i" -lt 60 ] || { echo "FAIL: systemd did not boot (state=$state)" >&2; exit 1; }
  sleep 1
done

docker exec "$container" mkdir -p /root/packages
docker cp "$(hostpath "$work/released")" "$container:/root/packages/released"
docker cp "$(hostpath "$work/current")" "$container:/root/packages/current"
docker cp "$(hostpath "$work/scenario.sh")" "$container:/root/scenario.sh"
docker exec "$container" sh -c 'chown -R root:root /root/packages && chmod -R go-w /root/packages && chmod 755 /root/packages/*/Aetheus.Agent.Linux'
docker exec -e "FULL_WAIT=${FULL_WAIT:-0}" "$container" sh /root/scenario.sh
