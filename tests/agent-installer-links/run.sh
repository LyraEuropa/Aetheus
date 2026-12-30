#!/bin/sh
# SPDX-License-Identifier: EUPL-1.2
# Proof that nothing the Linux agent installer and its update supervisor do as root follows a link, or a path, that the
# agent account controls. The real installer, templates and supervisor run on a disposable host, while the agent account
# acts between two commands of root. The files at stake are zz- witnesses that belong to root in the container.
#
# Usage: tests/agent-installer-links/run.sh [git-ref]
#   without argument: the working tree; with a git ref: the installer and templates of that commit.
# EXPLORE=0 leaves out the last part, where the agent acts at every place in turn (long); EXPLORE="in-place upgrade", or
# another of its titles, runs that one only.
# SCENARIO=extraction runs extraction.sh instead: the temporary folder an installation is started from.
# The container is NOT privileged, has no network, and is limited to 1 CPU and 512 MB. Exit code 0 only when every
# check passed. NAME_PREFIX names what the run creates (container, image, temporary folder). KEEP_CONTAINER=1 leaves the container running for inspection (docker rm -f it afterwards).
set -eu

here="$(cd "$(dirname "$0")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
prefix="${NAME_PREFIX:-zz-aetheus}"
work="$(mktemp -d "${TMPDIR:-/tmp}/$prefix-installer-links.XXXXXX")"
tag="$prefix-installer-links:ubuntu-24.04"
name="$prefix-installer-links-$$"

cleanup() {
  rm -rf "${work:?}"
  if [ "${KEEP_CONTAINER:-0}" = 1 ]; then echo "container kept: $name"; return; fi
  if docker inspect "$name" >/dev/null 2>&1; then docker rm -f "$name" >/dev/null; fi
}
trap cleanup EXIT

mkdir -p "$work/src"
wizard=src/Aetheus.Front/Components/Servers/AgentWizard/AgentInstallCommands.cs
if [ -n "${1:-}" ]; then
  git -C "$repo" archive "$1" deploy/agent-installer deploy/agent-host-config | tar -x -C "$work/src" --strip-components=1
  git -C "$repo" show "$1:launch-linux.sh" > "$work/src/launch-linux.sh"
  if git -C "$repo" cat-file -e "$1:$wizard" 2>/dev/null; then git -C "$repo" show "$1:$wizard" > "$work/src/AgentInstallCommands.cs"; fi
else
  cp -r "$repo/deploy/agent-installer" "$repo/deploy/agent-host-config" "$work/src/"
  cp "$repo/launch-linux.sh" "$work/src/"
  if [ -f "$repo/$wizard" ]; then cp "$repo/$wizard" "$work/src/"; fi
fi
cp "$here/scenario.sh" "$here/extraction.sh" "$here/agent-acts.sh" "$here/stand-in.sh" "$work/src/"
# A Windows checkout (core.autocrlf) and git archive there end the lines with CR LF; the host under test reads LF.
find "$work/src" -type f -exec sed -i 's/\r$//' {} +

# Git Bash on Windows: stop MSYS from rewriting container paths and hand Docker native host paths.
export MSYS_NO_PATHCONV=1
hostpath() { if command -v cygpath >/dev/null 2>&1; then cygpath -m "$1"; else printf "%s" "$1"; fi; }
docker build -q -t "$tag" "$(hostpath "$here")" >/dev/null
# /zz-small is a file system of its own, small enough to fill for the full disk tests.
docker run -d --name "$name" --user 0:0 --cpus 1 --memory 512m --network none --tmpfs /zz-small:size=16m,exec "$tag" >/dev/null
docker cp "$(hostpath "$work/src")" "$name:/zz-src" >/dev/null
docker exec -e EXPLORE="${EXPLORE:-1}" "$name" sh "/zz-src/${SCENARIO:-scenario}.sh"
