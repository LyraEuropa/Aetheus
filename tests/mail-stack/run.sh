#!/bin/sh
# SPDX-License-Identifier: EUPL-1.2
# End-to-end proof of the root-owned mail helpers (mail-setup, mail-manage), templates under
# deploy/agent-host-config. Renders them with the installer's render_host_config, runs them as root in a
# disposable Debian container booted with systemd, and executes tests/mail-stack/scenario.sh, which
# sends real mail through Postfix, Dovecot LMTP, OpenDKIM and rspamd.
#
# Usage: tests/mail-stack/run.sh [debian:bookworm-slim|debian:trixie-slim|ubuntu:24.04]
# Requires a local Docker daemon able to run a privileged systemd container. Exit code 0 only when
# every scenario check passed.
# KEEP_CONTAINER=1 leaves the container running for inspection (docker rm -f it afterwards).
# The container keeps the same name from run to run (tests/host-access-container.sh).
set -eu

base_image="${1:-debian:bookworm-slim}"
here="$(cd "$(dirname "$0")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
installer="$repo/deploy/agent-installer/install-agent-linux.sh"
work="$(mktemp -d)"
tag="aetheus-mailstack:$(printf '%s' "$base_image" | tr ':/' '--')"
container=""
. "$repo/tests/host-access-container.sh"

cleanup() {
  rm -rf "$work"
  # Empty when this run started no container: there is none of its own to remove.
  [ -n "$container" ] || return 0
  [ "${KEEP_CONTAINER:-0}" = 1 ] && { echo "container kept: $HOST_ACCESS_CONTAINER"; return; }
  docker rm -f "$container" >/dev/null
}
trap cleanup EXIT

# Renders host-configuration templates through the installer's render_host_config with the default
# ACME web root.
log_error() { printf '[ERROR] %s\n' "$1" >&2; }
for function in render_host_config host_dir_is_sticky sh_quote; do
  sed -n "/^$function() {\$/,/^}\$/p" "$installer" >> "$work/render.sh"
  grep -q "^$function() {\$" "$work/render.sh" || { echo "FAIL: $function not found in $installer" >&2; exit 1; }
done
# shellcheck disable=SC1091
. "$work/render.sh"
HOST_CONFIG_DIR="$repo/deploy/agent-host-config"
# Read by render_host_config, through the placeholder of the same name.
ACME_WEBROOT_QUOTED="$(sh_quote /var/www/aetheus-acme)"
export ACME_WEBROOT_QUOTED
render_host_config mail/mail-setup "$work/mail-setup"
render_host_config mail/mail-manage "$work/mail-manage"
cp "$here/scenario.sh" "$work/scenario.sh"

# Git Bash on Windows: stop MSYS from rewriting container paths and hand Docker native host paths.
export MSYS_NO_PATHCONV=1
hostpath() { if command -v cygpath >/dev/null 2>&1; then cygpath -m "$1"; else printf "%s" "$1"; fi; }
# --provenance=false: the same image keeps the same id, or the container-risk alert sees another container at every run.
docker build -q --provenance=false --build-arg "BASE_IMAGE=$base_image" -t "$tag" "$(hostpath "$here")" >/dev/null
repository_id="$(repository_container_id "$repo")"
run_host_access_container "aetheus-mailstack-$repository_id" --hostname mail.example.test --user 0:0 --privileged --cgroupns=host \
  -v /sys/fs/cgroup:/sys/fs/cgroup:rw --tmpfs /run --tmpfs /run/lock "$tag"
# By id: the name may be another run's by the time this one cleans up.
container="$HOST_ACCESS_CONTAINER_ID"

i=0
until state="$(docker exec "$container" systemctl is-system-running 2>/dev/null)"; [ "$state" = running ] || [ "$state" = degraded ]; do
  i=$((i + 1))
  [ "$i" -lt 60 ] || { echo "FAIL: systemd did not boot (state=$state)" >&2; exit 1; }
  sleep 1
done

docker exec "$container" mkdir -p /usr/local/lib/aetheus
docker cp "$(hostpath "$work/mail-setup")" "$container:/usr/local/lib/aetheus/mail-setup"
docker cp "$(hostpath "$work/mail-manage")" "$container:/usr/local/lib/aetheus/mail-manage"
docker cp "$(hostpath "$work/scenario.sh")" "$container:/root/scenario.sh"
docker exec "$container" sh -c 'chown root:root /usr/local/lib/aetheus/* && chmod 755 /usr/local/lib/aetheus/*'
docker exec "$container" sh /root/scenario.sh
