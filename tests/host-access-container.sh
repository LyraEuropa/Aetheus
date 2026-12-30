# SPDX-License-Identifier: EUPL-1.2
# shellcheck shell=sh
# Names of the containers the shell test harnesses start with access to the host (privileged), the twin of
# scripts/host-access-container.ps1. The container-risk alert of Aetheus remembers an alerted container by its NAME:
# a name that changes at every run (a PID, Docker's random names) alerts at every run. Sourced, never executed.

# "<main checkout folder>-<8 hex of its path>", the same for every worktree of one clone. A folder without .git (an
# exported source tree) is its own repository. A checkout git cannot read is an error: its own path would be another name
# for each worktree, hence one more alert.
repository_container_id() {
  _repository="$1"
  if [ -e "$1/.git" ]; then
    # `cd`, not `git -C`: under MSYS_NO_PATHCONV=1 Git Bash hands git.exe a /c/... path as it is, which it cannot open.
    if ! _common="$(cd "$1" && git rev-parse --path-format=absolute --git-common-dir)"; then
      echo "FAIL: the repository of $1 could not be read, so its test containers have no stable name." >&2
      return 1
    fi
    [ "$(basename "$_common")" != .git ] || _repository="$(dirname "$_common")"
  fi
  _leaf="$(basename "$_repository" | tr '[:upper:]' '[:lower:]' | sed 's/[^a-z0-9_.-]/-/g')"
  _hash="$(printf '%s' "$_repository" | tr '[:upper:]' '[:lower:]' | sha256sum | cut -c1-8)"
  printf '%s-%s\n' "$_leaf" "$_hash"
}

# A container that has just stopped still belongs to its run, which may be reading results from it: it is a leftover
# only after this many seconds.
host_access_container_stale_seconds=300

# Removes the container that holds this name when it is a leftover: by its id, without -f, never a running one. Another
# run may remove the same leftover at the same time: a refusal is said and the caller goes on.
remove_stopped_host_access_container() {
  _found="$(docker container inspect --format '{{.Id}} {{.State.Status}} {{.State.FinishedAt}}' "$1" 2>/dev/null)" || return 0
  _finished="${_found##* }"
  _id="${_found%% *}"
  case "$_found" in
    *" exited "*|*" dead "*) ;;
    *) return 0 ;;
  esac
  if ! _finished_at="$(date -u -d "$_finished" +%s)"; then
    echo "The stopped container '$1' is left in place: its end time '$_finished' could not be read." >&2
    return 0
  fi
  [ $(($(date +%s) - _finished_at)) -gt "$host_access_container_stale_seconds" ] || return 0
  if _answer="$(docker rm "$_id" 2>&1)"; then
    echo "Removed the stopped container '$1' left by an earlier run."
  else
    echo "The stopped container '$1' left by an earlier run was not removed: $_answer" >&2
  fi
}

# run_host_access_container <base name> <docker run arguments...>: `docker run -d` under the first name of the series
# (<base>, <base>-2 ... <base>-9) that no other run holds. Sets HOST_ACCESS_CONTAINER to that name and
# HOST_ACCESS_CONTAINER_ID to the id of the container this call started: the caller acts on it by its id, because the
# name passes from one run to the next.
run_host_access_container() {
  _base="$1"
  shift
  _slot=1
  while [ "$_slot" -le 9 ]; do
    _candidate="$_base"
    [ "$_slot" = 1 ] || _candidate="$_base-$_slot"
    remove_stopped_host_access_container "$_candidate"
    _status=0
    _output="$(docker run -d --name "$_candidate" "$@" 2>&1)" || _status=$?
    # docker prints the id of the container it created, even when it then fails to start it.
    _id="$(printf '%s\n' "$_output" | sed -n '/^[0-9a-f]\{64\}$/p' | tail -n 1)"
    if [ "$_status" = 0 ] && [ -n "$_id" ]; then
      HOST_ACCESS_CONTAINER="$_candidate"
      HOST_ACCESS_CONTAINER_ID="$_id"
      return 0
    fi
    case "$_output" in
      *"is already in use by container"*) _slot=$((_slot + 1)) ;;
      *)
        printf '%s\n' "$_output" >&2
        [ -z "$_id" ] || docker rm "$_id" >/dev/null || echo "The container $_id, created but not started, was not removed." >&2
        return 1
        ;;
    esac
  done
  echo "FAIL: the container names $_base to $_base-9 are all held by other containers: remove the leftovers." >&2
  return 1
}
