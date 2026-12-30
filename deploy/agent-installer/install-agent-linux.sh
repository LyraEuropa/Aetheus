#!/bin/sh
# SPDX-License-Identifier: EUPL-1.2
# SPDX-FileCopyrightText: 2026 Aetheus contributors
set -e

# =============================================================================
# install-agent-linux.sh - Aetheus Agent Installation Script
# =============================================================================
# Run this script from the folder the agent archive was extracted in: a new one, outside
# /opt/aetheus-agent, where it installs the agent.
#
# Modes (mutually exclusive):
#   (default)   Clean install: prompts for URL/token/name, prepares and checks the new
#               files (a full disk stops it there, nothing changed), removes the previous
#               agent's own states (enrolment, keys, configuration, unfinished work), writes
#               fresh config + service, enables and starts it, health-checks. Running it again
#               over an existing agent stops that agent, and the steps it is running, then:
#               - the elevation posture already on the box is re-derived and re-applied,
#                 and privileged state dirs are re-provisioned, without repeating any
#                 --enable-*;
#               - everything in the work dir but that closed list of agent states is kept
#                 (purge_agent_work_dir): backups, deployed applications and their data.
#   --upgrade   Full integration refresh: binaries, systemd posture and root-owned helpers;
#               Same posture preservation as the default mode, but additionally
#               preserves appsettings.json, work dir and production secret-zero, and leaves
#               the service enabled or disabled at boot as it found it.
#               Runs from anywhere: from the extracted new tarball, or from
#               INSTALL_DIR itself (re-upgrade in place: posture and helpers are
#               refreshed, binaries unchanged). From INSTALL_DIR the script first
#               copies its payload (never appsettings.json nor teamspeak/) to a
#               private root-only temp dir in /var/tmp, re-executes itself from there
#               with the same arguments, and that copy removes the temp dir when it
#               exits. It refuses (nothing changed) unless root alone can change
#               INSTALL_DIR, this script and agent-host-config/ (own_install_dir), and
#               then prints the one command upgrading from a fresh archive instead.
#   --purge     Full uninstall: stop service, remove unit, sudoers, install and
#               work dirs, delete the system user. The work dir goes whole, with the
#               backups and the data of the applications deployed there: the run names
#               what it finds, then prompts for confirmation unless --yes is given.
#
# Usage:
#   sudo sh install-agent-linux.sh
#   sudo sh install-agent-linux.sh --server-url URL --token TOKEN [--name NAME]
#   sudo sh install-agent-linux.sh --upgrade
#   sudo sh /opt/aetheus-agent/install-agent-linux.sh --upgrade [--enable-...]
#   sudo sh install-agent-linux.sh --bootstrap-update-supervisor [--server-url URL]
#   (--server-url is required by --upgrade and --bootstrap-update-supervisor on a host where root never
#    pinned /etc/aetheus-agent-update-url: the agent's own ServerUrl is never trusted for it)
#   sudo sh install-agent-linux.sh --purge [--yes]
# =============================================================================

AGENT_USER="aetheus-agent"
AGENT_GROUP="aetheus-agent"
INSTALL_DIR="/opt/aetheus-agent"
WORK_DIR="/var/lib/aetheus-agent"
# These are the host layout, which the deployment pipelines read from their Variable Libraries.
# They are defaults here rather than constants so a host that names them differently can say so at
# install time (--production-state-dir, --acme-webroot) instead of needing an edited copy of this
# script. Nothing else changes: the installer still owns creating them, because
# the deployment runs as the agent user and cannot create a directory under /var/lib.
PRODUCTION_STATE_DIR="${AETHEUS_PRODUCTION_STATE_DIR:-/var/lib/aetheus-production}"
PRODUCTION_ENV_FILE="$PRODUCTION_STATE_DIR/.env-prod"
LEGACY_PRODUCTION_ENV_FILE="$WORK_DIR/aetheus-prod/.env-prod"
# Only production Aetheus has a state directory on the host (user decision, 2026-10-02). The demo
# and the nightly QA keep theirs in the run's workspace, which the agent owns, so nothing is created
# for them here any more. A directory an older installer created (/var/lib/aetheus-demo,
# /var/lib/aetheus-nightly) is left as it is: removing data is the operator's call.
SERVICE_NAME="aetheus-agent"
AGENT_POSTURE_VERSION="4"
AGENT_POSTURE_VERSION_FILE="/etc/aetheus-agent-posture-version"
# Root-owned record that THIS installer added the agent account to the docker group (decision D12).
DOCKER_GROUP_MARKER_FILE="/etc/aetheus-agent-docker-group-added"
# Root-owned record of the TeamSpeak access state (R-19). Lines: "user=<agent>", "state=enabled|disabled",
# "group-added" (this installer added the agent to the teamspeak group), "dir-created" (this installer
# created INSTALL_DIR/teamspeak). --disable-teamspeak undoes only what is recorded and leaves state=disabled,
# which is what stops derive_existing_posture from re-enabling TeamSpeak on the next --upgrade.
TEAMSPEAK_MARKER_FILE="/etc/aetheus-agent-teamspeak"
# Root-owned record of the memory limits an operator chose with --memory-high, --memory-max or
# --memory-swap-max (lines "MemoryHigh=<value>", "MemoryMax=<value>", "MemorySwapMax=<value>"). Read
# back on every --upgrade, the one an agent update from the UI runs included, so the choice outlives
# the update; the value "auto" removes it and the default derived from MemTotal applies again.
AGENT_MEMORY_LIMITS_FILE="/etc/aetheus-agent-memory-limits"
# Root-owned record of what THIS installer added to the host outside its own files, so --purge can take it back or name it:
# "folder <path>" (a folder it had to create), "package <name>", "apache-module <name>", and "complete" when the record was
# opened by a first installation (without it, what an older installer added is not known).
INSTALL_RECORD_FILE="/etc/aetheus-agent-install-record"
# Where MemTotal is read for the default memory limits.
MEMINFO_PATH="/proc/meminfo"
# Root-owned record of the Apache sites directories on which THIS installer set the sticky bit (one path per
# line), so --disable-apache-manage clears only a bit Aetheus set and never one an administrator set before.
APACHE_STICKY_MARKER_FILE="/etc/aetheus-agent-apache-sticky-set"
AGENT_UPDATE_URL_FILE="/etc/aetheus-agent-update-url"
AGENT_UPDATE_REQUEST_FILE="$WORK_DIR/.agent-posture-upgrade-request"
AGENT_UPDATE_WORKER_PATH="/usr/local/lib/aetheus/agent-posture-upgrade"
AGENT_UPDATE_SERVICE_PATH="/etc/systemd/system/aetheus-agent-upgrade.service"
AGENT_UPDATE_PATH_PATH="/etc/systemd/system/aetheus-agent-upgrade.path"
SUDOERS_FILE="/etc/sudoers.d/aetheus-agent"
# needrestart (apt, unattended-upgrades) restarts services that use upgraded libraries; this drop-in
# excludes the agent so an OS patch run never kills a running pipeline.
NEEDRESTART_CONF_DIR="/etc/needrestart/conf.d"
NEEDRESTART_CONF_FILE="$NEEDRESTART_CONF_DIR/aetheus-agent.conf"
# Item #6 - controlled sudo escalation for Apache management. Separate file so the broader
# service-control sudoers can stay untouched on a routine flag change.
APACHE_MANAGE_SUDOERS_FILE="/etc/sudoers.d/aetheus-apache"
APACHE_CONFIGTEST_HELPER_PATH="/usr/local/lib/aetheus/aetheus-apache-configtest"
APACHE_RELOAD_HELPER_PATH="/usr/local/lib/aetheus/aetheus-apache-reload"
APACHE_MODULE_HELPER_PATH="/usr/local/lib/aetheus/aetheus-apache-module"
APACHE_READ_SITE_HELPER_PATH="/usr/local/lib/aetheus/aetheus-apache-read-site"
# The retention Aetheus imposes on the Apache logs of a host whose Apache it manages, in days: the only place
# the number is written. --enable-apache-manage installs it as the logrotate policy of /var/log/apache2
# (template apache/logrotate.d/apache2, which records it on its "managed-apache-log-retention-days" line), and
# the generic production deployment reads it back from there into SERVER_LOG_RETENTION_DAYS,
# the retention every site's privacy notice states. The policy replaces the distribution's file in place (one
# policy per log); the distribution's file is kept beside the helpers and put back by --disable-apache-manage.
APACHE_LOG_RETENTION_DAYS=30
APACHE_LOGROTATE_FILE="/etc/logrotate.d/apache2"
APACHE_LOGROTATE_DISTRIBUTION_COPY="/usr/local/lib/aetheus/apache2.logrotate.distribution"
APACHE_LOG_DIR_DEBIAN="/var/log/apache2"
CERTBOT_MANAGE_SUDOERS_FILE="/etc/sudoers.d/aetheus-certbot"
# Items #10.2/#10.3 - same recipe as Apache for RKHunter scan/update/propupd.
RKHUNTER_MANAGE_SUDOERS_FILE="/etc/sudoers.d/aetheus-rkhunter"
# Root-owned helper the RKHunter grant names (ADR-019): rkhunter must exec its tools, so no noexec.
RKHUNTER_HELPER_PATH="/usr/local/lib/aetheus/aetheus-rkhunter"
# Phase 3 - cron management (sudo helper), portsentry IP unblock (sudo helper), and the
# fixed-unit service-enable allow-list. The two helpers are root-owned, agent-non-writable,
# input-validating binaries the agent invokes via NOPASSWD sudoers (the helper is the boundary).
CRON_MANAGE_SUDOERS_FILE="/etc/sudoers.d/aetheus-cron"
PORTSENTRY_MANAGE_SUDOERS_FILE="/etc/sudoers.d/aetheus-portsentry"
SERVICE_ENABLE_SUDOERS_FILE="/etc/sudoers.d/aetheus-service-enable"
# S-FEAT-W8KN - argv-exact apt-get install/purge allow-list (managed-package install/uninstall).
PACKAGE_MANAGE_SUDOERS_FILE="/etc/sudoers.d/aetheus-package"
# ADR-024 4.1 - argv-exact apt-get upgrade grant (fleet OS patching / patch-manage capability).
PATCH_MANAGE_SUDOERS_FILE="/etc/sudoers.d/aetheus-patch"
# Recette R-8 - argv-exact systemctl reboot grant (host-reboot capability): the reboots Aetheus schedules.
REBOOT_MANAGE_SUDOERS_FILE="/etc/sudoers.d/aetheus-reboot"
# ADR-066 - same capability: the nightly reboot timer of the host itself. reboot-timer is the granted root helper, the only
# writer of the two units; nightly-reboot-check decides for them and is granted to nobody. The units are written by the
# helper at the hour set in Aetheus, never by this installer, which only removes them with the capability.
REBOOT_TIMER_SUDOERS_FILE="/etc/sudoers.d/aetheus-reboot-timer"
REBOOT_TIMER_HELPER_PATH="/usr/local/lib/aetheus/reboot-timer"
NIGHTLY_REBOOT_CHECK_PATH="/usr/local/lib/aetheus/nightly-reboot-check"
NIGHTLY_REBOOT_UNIT_DIR="/etc/systemd/system"
NIGHTLY_REBOOT_STATE_DIR="/var/lib/aetheus-nightly-reboot"
# O-36 - host-system-update capability, its own opt-in (--enable-host-system-update, never implied by another right): the
# root oneshot unit that applies the system updates a little before the reboots Aetheus schedules, its root-owned helper,
# and the exact grant that lets the agent start that unit (systemctl --no-block start, argv-exact).
SYSTEM_UPDATE_SUDOERS_FILE="/etc/sudoers.d/aetheus-system-update"
SYSTEM_UPDATE_HELPER_PATH="/usr/local/lib/aetheus/aetheus-system-update"
SYSTEM_UPDATE_UNIT_PATH="/etc/systemd/system/aetheus-system-update.service"
# ADR-024 4.2 - path-only grant for the root-owned firewall (ufw) helper (firewall-manage capability).
FIREWALL_MANAGE_SUDOERS_FILE="/etc/sudoers.d/aetheus-firewall"
FIREWALL_HELPER_PATH="/usr/local/lib/aetheus/aetheus-firewall"
# S-FEAT-W8KN - argv-exact grant for the root-owned mail-setup helper (full postfix/dovecot/opendkim
# install+configure). Same root-owned-helper-boundary recipe as cron.
MAIL_MANAGE_SUDOERS_FILE="/etc/sudoers.d/aetheus-mail"
AETHEUS_HELPER_DIR="/usr/local/lib/aetheus"
# Root-owned helper that aetheus-agent-read-grant.service (a oneshot unit of its own) runs before every agent start: it
# gives the agent account READ-only ACLs on the SSH configuration it monitors. No sudo, no capability.
AGENT_READ_GRANT_HELPER_PATH="$AETHEUS_HELPER_DIR/aetheus-agent-read-grant"
CRON_HELPER_PATH="$AETHEUS_HELPER_DIR/cron-apply"
UNBLOCK_HELPER_PATH="$AETHEUS_HELPER_DIR/unblock-ip"
# Root-owned helper for the typed PortsentrySetup op (apt-install portsentry + write mode/port lists into
# the config + enable the service). Same root-owned-helper-boundary recipe as unblock-ip; granted in the
# SAME aetheus-portsentry sudoers file via its own Cmnd_Alias.
PORTSENTRY_SETUP_HELPER_PATH="$AETHEUS_HELPER_DIR/portsentry-setup"
MAIL_SETUP_HELPER_PATH="$AETHEUS_HELPER_DIR/mail-setup"
# S-FEAT-W8KN (incremental) - root-owned helper for add-domain / add-account / add-alias / dkim-rotate
# on an already-provisioned mail stack. Same boundary recipe as mail-setup; granted in the SAME
# aetheus-mail sudoers file via its own Cmnd_Alias.
MAIL_MANAGE_HELPER_PATH="$AETHEUS_HELPER_DIR/mail-manage"
# argv-exact grant for the root-owned teamspeak-setup helper (full TS3 server install: user, tarball,
# systemd unit, credential extraction). Same root-owned-helper-boundary recipe as mail-setup.
TEAMSPEAK_SETUP_SUDOERS_FILE="/etc/sudoers.d/aetheus-teamspeak"
TEAMSPEAK_SETUP_HELPER_PATH="$AETHEUS_HELPER_DIR/teamspeak-setup"
# Cross-agent deployment module. Same root-owned-helper-boundary recipe as cron: the deploy-restart
# helper re-validates <app> and can ONLY restart aetheus-app@<app>.service. The unit TEMPLATE is
# posed at install (never generated from a pipeline YAML - anti-injection), and the per-app deploy
# tree lives under $WORK_DIR/deploy/<app>/{releases,current} owned by the agent (it flips 'current').
DEPLOY_MANAGE_SUDOERS_FILE="/etc/sudoers.d/aetheus-deploy"
DEPLOY_RESTART_HELPER_PATH="$AETHEUS_HELPER_DIR/deploy-restart"
# Certbot management. certbot is a GTFOBins root primitive with domain-variable argv, so it can't be
# argv-exact granted: instead a root-owned helper re-validates the domain and performs real webroot
# ACME issuance. ACME failure is fatal; it never manufactures a self-signed success.
CERTBOT_ISSUE_HELPER_PATH="$AETHEUS_HELPER_DIR/aetheus-certbot-issue"
# Certbot lifecycle management (renew/delete/revoke a named lineage). Same boundary model as the issue
# helper: root-owned, re-validates the cert name, runs a fixed certbot verb (no free-form argv).
CERTBOT_MANAGE_HELPER_PATH="$AETHEUS_HELPER_DIR/aetheus-certbot-manage"
# The certificates the agent issues renew through its ACME web root, the method certbot wrote in their own renewal file. The
# installer imposes it on no other certificate: certbot puts cli.ini above every renewal file, so the block older installers
# wrote there broke the renewal of the certificates issued another way (INST-27d), and it is now only removed. The hook reloads
# Apache after a renewal and the weekly check leaves evidence for the agent collector.
CERTBOT_CLI_INI="/etc/letsencrypt/cli.ini"
CERTBOT_APACHE_DEPLOY_HOOK="/etc/letsencrypt/renewal-hooks/deploy/aetheus-apache"
CERTBOT_RENEWAL_DIR="/etc/letsencrypt/renewal"
CERTBOT_STATE_DIR="/var/lib/aetheus-certbot"
# The ACME web roots of this server, one per line: the one in use, which the agent compares each certificate with, then the
# former ones, whose certificates the next install or update moves to the one in use.
CERTBOT_WEBROOTS_FILE="$CERTBOT_STATE_DIR/acme-webroot"
CERTBOT_RENEWAL_CHECK_UNIT="aetheus-certbot-renewal-check"
# The Apache setting the certificate helpers write to serve the challenges.
ACME_APACHE_CONF="/etc/apache2/conf-available/aetheus-acme-webroot.conf"
ACME_APACHE_LINK="/etc/apache2/conf-enabled/aetheus-acme-webroot.conf"
DEPLOY_UNIT_TEMPLATE_PATH="/etc/systemd/system/aetheus-app@.service"
DEPLOY_BASE_DIR="$WORK_DIR/deploy"
# Static web root the deployment module makes agent-writable (via ACL) so a pipeline can publish a
# static site (e.g. the vitrine) into it, served by Apache. Default /var/www; override with --web-root.
DEPLOY_WEB_ROOT="/var/www"
# S-FEAT-DPU2: dedicated read-only group that owns the deploy trees. The transient per-app DynamicUser
# joins it (SupplementaryGroups) to read its secret-bearing payload (mode 0750, never world) without
# joining the agent's own group - so a deployed app shares no surface with the agent.
DEPLOY_READ_GROUP="aetheus-deploy"
SYSTEMD_UNIT_PATH="/etc/systemd/system/${SERVICE_NAME}.service"
# The oneshot unit that runs the read-grant helper before every start of the agent.
AGENT_READ_GRANT_SERVICE_PATH="/etc/systemd/system/aetheus-agent-read-grant.service"
DEFAULT_SERVER_URL="https://aetheus.example.com"

# If the wizard command created a source URL marker, use it as prompt default.
SCRIPT_DIR_PREVIEW="$(cd "$(dirname "$0")" && pwd)"
# In INSTALL_DIR only when it is root's alone: the update supervisor downloads from this URL, the agent must not choose it.
URL_MARKER_PATH="$SCRIPT_DIR_PREVIEW/.aetheus-server-url"
if [ -f "$URL_MARKER_PATH" ] && { [ "$(cd "$SCRIPT_DIR_PREVIEW" && pwd -P)" != "$(cd "$INSTALL_DIR" 2>/dev/null && pwd -P)" ] \
    || [ -z "$(find "$URL_MARKER_PATH" \( ! -user "$(id -u)" -o -perm -g+w -o -perm -o+w -o -type l \) -print)" ]; }; then
    URL_FROM_MARKER="$(head -n 1 "$URL_MARKER_PATH" | tr -d '\r')"
    if [ -n "$URL_FROM_MARKER" ]; then
        DEFAULT_SERVER_URL="$URL_FROM_MARKER"
    fi
fi

RED='\033[0;31m'
GREEN='\033[0;32m'
YELLOW='\033[1;33m'
NC='\033[0m'

log_info()  { printf "${GREEN}[INFO]${NC} %s\n" "$1"; }
log_warn()  { printf "${YELLOW}[WARN]${NC} %s\n" "$1"; }
log_error() { printf "${RED}[ERROR]${NC} %s\n" "$1"; }

# Render host configuration from the versioned agent-host-config templates so installed units,
# helpers and settings share an explicit placeholder contract. See
# docs/retrospectives/RET-001-erreurs-pipelines-aetheus.md.
# The archive holds them beside this script. Only in the sources (deploy/agent-installer) are they in the folder above: anywhere
# else that folder can be /tmp, where any account may have put its own.
HOST_CONFIG_DIR="$SCRIPT_DIR_PREVIEW/agent-host-config"
if [ ! -d "$HOST_CONFIG_DIR" ] && [ "${SCRIPT_DIR_PREVIEW##*/}" = agent-installer ]; then
    HOST_CONFIG_DIR="$(cd "$SCRIPT_DIR_PREVIEW/.." && pwd)/agent-host-config"
fi

# Fails before anything on the host is touched when the templates are missing or incomplete: an
# installer extracted without its agent-host-config folder must stop, not half-configure a host.
require_host_config() {
    if [ ! -f "$HOST_CONFIG_DIR/manifest" ]; then
        log_error "Host configuration templates not found: $HOST_CONFIG_DIR/manifest"
        log_error "Extract the whole agent archive and run install-agent-linux.sh from the extracted folder."
        exit 1
    fi
    _rqc_missing="$(awk '/^[[:space:]]*(#|$)/ { next } { print $1 }' "$HOST_CONFIG_DIR/manifest" \
        | while IFS= read -r _rqc_rel; do [ -f "$HOST_CONFIG_DIR/$_rqc_rel" ] || printf '%s ' "$_rqc_rel"; done)"
    if [ -n "$_rqc_missing" ]; then
        log_error "Host configuration templates missing from $HOST_CONFIG_DIR: $_rqc_missing"
        exit 1
    fi
}

# Renders the template $1 (relative to HOST_CONFIG_DIR) into the file $2. Each #{NAME}# the manifest
# declares for the template becomes the value of the installer variable NAME, inserted literally
# (never re-read as shell or as another placeholder). A line that is exactly #{include:<path>}# is
# replaced by that template verbatim. The installation stops, with $2 left untouched, when the
# template is not in the manifest, a declared placeholder has no value or is not used, the template
# holds an undeclared or unterminated placeholder, or a carriage return. The destination is written
# with `cat >`, exactly as the heredoc each template replaces did (same inode, mode and owner).
render_host_config() {
    _rhc_rel="$1"
    _rhc_dest="$2"
    case "$_rhc_rel" in
        ''|/*|*..*) log_error "Invalid host configuration template name: $_rhc_rel"; exit 1 ;;
    esac
    if [ ! -f "$HOST_CONFIG_DIR/$_rhc_rel" ]; then
        log_error "Host configuration template missing: $HOST_CONFIG_DIR/$_rhc_rel"
        exit 1
    fi
    if ! _rhc_names="$(awk -v rel="$_rhc_rel" '
        $1 == rel { found = 1; for (i = 2; i <= NF; i++) printf "%s ", $i }
        END { exit found ? 0 : 1 }' "$HOST_CONFIG_DIR/manifest")"; then
        log_error "Host configuration template $_rhc_rel is not declared in $HOST_CONFIG_DIR/manifest"
        exit 1
    fi
    # A carriage return means a CRLF checkout slipped into the archive: it would end up in sudoers,
    # units and helpers. Counted with tr, which sees it on every platform.
    for _rhc_file in "$_rhc_rel" $(sed -n 's/^#{include:\(.*\)}#$/\1/p' "$HOST_CONFIG_DIR/$_rhc_rel"); do
        [ -f "$HOST_CONFIG_DIR/$_rhc_file" ] || continue
        if [ "$(LC_ALL=C tr -cd '\r' < "$HOST_CONFIG_DIR/$_rhc_file" | wc -c)" -ne 0 ]; then
            log_error "Refusing to install $_rhc_dest: template $_rhc_file has carriage returns (CRLF line endings)."
            exit 1
        fi
    done
    _rhc_tmp="$(mktemp "${TMPDIR:-/tmp}/aetheus-host-config.XXXXXX")"
    if ! (
        for _rhc_name in $_rhc_names; do
            case "$_rhc_name" in
                [A-Z_]*) ;;
                *) echo "render_host_config: invalid placeholder name '$_rhc_name' for $_rhc_rel" >&2; exit 1 ;;
            esac
            case "$_rhc_name" in
                *[!A-Z0-9_]*) echo "render_host_config: invalid placeholder name '$_rhc_name' for $_rhc_rel" >&2; exit 1 ;;
            esac
            eval "_rhc_isset=\${$_rhc_name+set}"
            if [ "$_rhc_isset" != set ]; then
                echo "render_host_config: #{$_rhc_name}# has no value for $_rhc_rel" >&2
                exit 1
            fi
            eval "AHC_VALUE_$_rhc_name=\$$_rhc_name"
            export "AHC_VALUE_$_rhc_name"
        done
        AHC_NAMES="$_rhc_names" AHC_DIR="$HOST_CONFIG_DIR" AHC_REL="$_rhc_rel" LC_ALL=C awk '
            function fail(msg) {
                printf "render_host_config: %s (%s line %d)\n", msg, ENVIRON["AHC_REL"], FNR > "/dev/stderr"
                failed = 1
                exit 1
            }
            BEGIN {
                n = split(ENVIRON["AHC_NAMES"], names, " ")
                for (i = 1; i <= n; i++) if (names[i] != "") used[names[i]] = 0
            }
            index($0, "\r") > 0 { fail("carriage return in template") }
            substr($0, 1, 10) == "#{include:" && substr($0, length($0) - 1) == "}#" {
                inc = substr($0, 11, length($0) - 12)
                if (inc == "" || index(inc, "..") > 0 || substr(inc, 1, 1) == "/") fail("invalid include " inc)
                path = ENVIRON["AHC_DIR"] "/" inc
                while ((r = (getline l < path)) > 0) {
                    if (index(l, "\r") > 0 || index(l, "#{") > 0) fail("included template " inc " holds a carriage return or a placeholder")
                    printf "%s\n", l
                }
                if (r < 0) fail("cannot read included template " inc)
                close(path)
                next
            }
            {
                line = $0
                out = ""
                while ((p = index(line, "#{")) > 0) {
                    out = out substr(line, 1, p - 1)
                    rest = substr(line, p + 2)
                    q = index(rest, "}#")
                    if (q == 0) fail("unterminated placeholder")
                    name = substr(rest, 1, q - 1)
                    if (!(name in used)) fail("undeclared placeholder #{" name "}#")
                    out = out ENVIRON["AHC_VALUE_" name]
                    used[name] = 1
                    line = substr(rest, q + 2)
                }
                printf "%s\n", out line
            }
            END {
                if (failed) exit 1
                for (name in used) if (!used[name]) {
                    printf "render_host_config: declared placeholder #{%s}# unused in %s\n", name, ENVIRON["AHC_REL"] > "/dev/stderr"
                    exit 1
                }
            }' "$HOST_CONFIG_DIR/$_rhc_rel"
    ) > "$_rhc_tmp"; then
        rm -f "$_rhc_tmp"
        log_error "Refusing to install $_rhc_dest: template $_rhc_rel did not render (see above)."
        exit 1
    fi
    if host_dir_is_sticky "$(dirname "$_rhc_dest")"; then
        install_rendered_by_rename "$_rhc_tmp" "$_rhc_dest"
    else
        cat "$_rhc_tmp" > "$_rhc_dest"
    fi
    rm -f "$_rhc_tmp"
}

# True when the directory $1 has the sticky bit (INSTALL_DIR after own_install_dir: root:group 1775).
host_dir_is_sticky() {
    [ -k "$1" ]
}

# Puts the rendered file $1 at $2 inside a sticky directory by rename. Production 2026-12-17: with
# fs.protected_regular=2 the kernel refuses root an O_CREAT open (what `cat >` does) of a file that
# another user owns when it sits in a sticky, group-writable directory (own_install_dir chowns
# appsettings.json to the agent and makes INSTALL_DIR root:group 1775 before the render), so the
# redirection ends in "Permission denied". A rename is not an open: it replaces the entry, which the
# sticky bit allows root (CAP_FOWNER), and it never follows a symbolic link planted at $2.
# The copy is written in the same directory (same filesystem, so the rename is atomic) under a
# private name from mktemp (root, 600). It stays root's until it is in place: in a sticky directory
# only the owner of an entry (or root) may unlink or rename it, so the other members of the group
# (the agent) can neither swap the copy for a symbolic link before the rename nor the result after
# it. The owner of the file it replaces is never carried over (a caller that must hand the file to
# another account does it afterwards, see hand_config_to_agent); its mode is, without group or
# other write. A NEW file stays mode 600, the mode mktemp gave the copy: what is rendered into a
# sticky directory holds secrets (appsettings.json carries the registration token) and that directory
# is world-traversable (1775), so the copy must already be unreadable by others at the instant the
# rename puts it in place, never widened to 644 first and narrowed afterwards. `mv -T` treats $2 as a
# plain entry: a directory planted there makes the rename fail instead of receiving the file, a link
# to a directory is replaced.
install_rendered_by_rename() {
    _irr_dest="$2"
    _irr_dir="$(dirname "$_irr_dest")"
    _irr_mode=600
    if [ -f "$_irr_dest" ] && [ ! -L "$_irr_dest" ]; then
        _irr_mode="$(printf '%o' "$(( 0$(stat -c '%a' "$_irr_dest") & 0755 ))")"
    fi
    if ! _irr_new="$(mktemp "$_irr_dir/.$(basename "$_irr_dest").XXXXXX")"; then
        log_error "Cannot create a temporary file in $_irr_dir to replace $_irr_dest."
        exit 1
    fi
    if ! { cat "$1" > "$_irr_new" \
        && chmod "$_irr_mode" "$_irr_new" \
        && mv -fT "$_irr_new" "$_irr_dest"; }; then
        rm -f "$_irr_new"
        log_error "Cannot replace $_irr_dest (rendered copy kept in $1)."
        exit 1
    fi
}

# Gives the agent configuration file $1 to the agent account, mode 600, inside the sticky INSTALL_DIR
# where the agent (group member) may already have replaced its own entry by anything. chown and chmod
# follow a symbolic link, so a plain `chown agent $1` would hand any file of the host to the agent.
# The entry is first taken back by root without following a link (chown -h): from then on the agent
# can no longer unlink or rename it (sticky bit), so the checks that follow cannot be raced. Anything
# but a regular file with a single name (a symbolic link, a directory, a hard link to another file)
# stops the installation. Only then chmod and chown -h give it to the agent.
hand_config_to_agent() {
    _hca_file="$1"
    if [ -L "$_hca_file" ] || [ ! -f "$_hca_file" ] || [ "$(stat -c %h "$_hca_file")" != 1 ]; then
        log_error "Refusing to hand $_hca_file to $AGENT_USER: it is not a regular file with a single name (symbolic link, directory or hard link planted there?)."
        exit 1
    fi
    if ! chown -h root:root "$_hca_file"; then
        log_error "Cannot take $_hca_file back for root before handing it to $AGENT_USER."
        exit 1
    fi
    if [ -L "$_hca_file" ] || [ ! -f "$_hca_file" ] || [ "$(stat -c %h "$_hca_file")" != 1 ]; then
        log_error "Refusing to hand $_hca_file to $AGENT_USER: it was replaced while the installer took it back."
        exit 1
    fi
    if ! { chmod 600 "$_hca_file" && chown -h "$AGENT_USER:$AGENT_GROUP" "$_hca_file"; }; then
        log_error "Cannot give $_hca_file to $AGENT_USER (mode 600)."
        exit 1
    fi
}

# --- Work in the folders the agent account writes to ---
# WORK_DIR, PRODUCTION_STATE_DIR, the Apache sites and almost everything in INSTALL_DIR can be changed by the agent account
# at any moment, between two commands of this script too: a name checked a moment ago may be a link to a file of the host.
# So root never reads, writes, copies or changes the owner, mode or ACL of such a path directly. Either the agent account
# does it (as_agent), which gives it nothing it did not have, or root first takes the folder back (take_dir_back), works on
# names that can no longer change, and hands the folder over last. Removing (rm -rf) and renaming never follow a link.
# The functions up to the next marker are also in agent-posture-upgrade, word for word (test-enforced).
# Runs a command with the rights of the agent account, away from the terminal of root. The account may be missing (a first
# install, a host half removed): nobody can then act in its folders, and the command runs as it is.
as_agent() {
    if id "$AGENT_USER" >/dev/null 2>&1; then
        (cd / && setsid -w runuser -u "$AGENT_USER" -- "$@")
    else
        (cd / && "$@")
    fi
}

# Writes stdin at $1 with mode $2, as the agent account, through a new file renamed over whatever is there.
write_as_agent() {
    # shellcheck disable=SC2016 # expanded by the inner shell
    as_agent sh -c 'new="$(mktemp "$1.XXXXXX")" && { cat > "$new" && chmod "$2" "$new" && mv -fT -- "$new" "$1" || { rm -f -- "$new"; exit 1; }; }' _ "$1" "$2"
}

# Takes the folder $1 back for root, so that the agent account can no longer add, replace or remove an entry of it, not
# even from a process that has it open. Refuses anything but a real folder. The folder holding $1 must already be out of
# the agent's reach, or sticky; for a folder of the host write "$1/.", which follows a link an administrator made.
take_dir_back() {
    if [ -L "$1" ] || [ ! -d "$1" ]; then return 1; fi
    chown -h root "$1" || return 1
    if [ -L "$1" ] || [ ! -d "$1" ]; then return 1; fi
    chmod go-w "$1"
}

# Prints the start of the file $1, a name the agent account writes, read with its rights: $2 blocks of 64 KiB, or all of it
# without $2. The file is opened without waiting: a pipe left under that name reads as empty or fails, root never hangs.
read_as_agent() {
    as_agent dd if="$1" bs=64K ${2:+count="$2"} iflag=nonblock,fullblock status=none
}

# Copies the installed agent from $1 into $2, an empty folder only root can enter: folders and regular files with their
# modes, without what the agent writes for itself. Links are left out. A copy that succeeds is whole.
# When $1 is root's and no account can rename or replace its entries, root takes those that are root's alone itself, with
# their owner: the installer, its templates, a file an administrator put there. The agent account can change the rest while
# it is read, so its own rights read it, and the copy is the agent's.
# The process that reads for root belongs to the agent account, which can alter what it sends. Root therefore names each
# entry it asks for and accepts those names alone, once each, as folders and regular files: a name root took itself, one it
# left out, any other, a path that leaves the folder or a link makes the whole copy fail. Nothing read that way is ever
# root's: whoever runs or trusts a file of the copy as root must first check that root owns it (paths_others_can_change).
copy_installed_agent() {
    _cia_from="$1"
    _cia_to="$2"
    _cia_work="$(mktemp -d "$_cia_to/.copying.XXXXXX")" || return 1
    mkdir "$_cia_work/asked" "$_cia_work/read" || return 1
    _cia_rooted=0
    if [ -z "$(find "$_cia_from" -maxdepth 0 \( ! -user "$(id -u)" -o -perm -o+w -o -perm -g+w ! -perm -1000 \) -print)" ]; then
        _cia_rooted=1
    fi
    set --
    for _cia_entry in "$_cia_from"/* "$_cia_from"/.[!.]* "$_cia_from"/..?*; do
        if [ -L "$_cia_entry" ] || { [ ! -d "$_cia_entry" ] && [ ! -f "$_cia_entry" ]; }; then continue; fi
        _cia_name="${_cia_entry##*/}"
        case "$_cia_name" in
            appsettings.json|data|plugins|teamspeak|.aetheus-upgrade-staging) continue ;;
        esac
        if [ "$_cia_rooted" -eq 1 ] && _cia_others="$(find "$_cia_entry" \( ! -user "$(id -u)" -o -perm -g+w -o -perm -o+w \
            -o ! -type d ! -type f -o -type f ! -links 1 \) -print)" && [ -z "$_cia_others" ]; then
            cp -a -- "$_cia_entry" "$_cia_to/$_cia_name" || return 1
            continue
        fi
        # A server URL the agent account can write is never kept.
        [ "$_cia_name" != .aetheus-server-url ] || continue
        : > "$_cia_work/asked/$_cia_name" || return 1
        set -- "$@" "./$_cia_name"
    done
    if [ "$#" -gt 0 ]; then
        # Both commands run even when the first one failed: together they name everything that cannot be read.
        _cia_listed=1
        # shellcheck disable=SC2016 # expanded by the inner shell
        as_agent sh -c 'cd "$1" && shift && exec find "$@" \( -type d -o -type f \) -print0' _ "$_cia_from" "$@" > "$_cia_work/list" \
            || _cia_listed=0
        # A pipeline only reports its last command: the reader says on its own that it read everything.
        { as_agent tar -C "$_cia_from" --no-recursion --hard-dereference --null -cf - -T - < "$_cia_work/list" \
            && : > "$_cia_work/all-read"; } \
            | LC_ALL=C tar -C "$_cia_work/read" --no-same-owner --same-permissions -xvf - > "$_cia_work/received" || return 1
        if [ "$_cia_listed" -eq 0 ] || [ ! -e "$_cia_work/all-read" ]; then
            printf '%s\n' "$AGENT_USER cannot read everything in $_cia_from (see above): the copy would not be whole." >&2
            return 1
        fi
        accept_what_was_read || return 1
        chmod -R u+rwX,go-w,ug-s,-t "$_cia_work/read" || return 1
        if id "$AGENT_USER" >/dev/null 2>&1; then
            chown -hR "$AGENT_USER:$AGENT_GROUP" "$_cia_work/read" || return 1
        fi
        for _cia_entry in "$@"; do
            mv -T -- "$_cia_work/read/${_cia_entry#./}" "$_cia_to/${_cia_entry#./}" || return 1
        done
    fi
    rm -rf -- "$_cia_work"
}

# Whether what copy_installed_agent received is what it asked for. tar prints one line per entry, a line break in a name
# escaped: each starts with "./", names something, never climbs and comes once.
accept_what_was_read() {
    _awr_refused="$(sed 's|/$||' "$_cia_work/received" | LC_ALL=C sort | uniq -d | head -n 1)"
    [ -n "$_awr_refused" ] || _awr_refused="$(grep -vE '^\./[^/]' "$_cia_work/received" | head -n 1)"
    [ -n "$_awr_refused" ] || _awr_refused="$(grep -E '/\.\.(/|$)' "$_cia_work/received" | head -n 1)"
    # The whole path of the first one, after "./": never empty, even when the name starts with a line break.
    [ -n "$_awr_refused" ] || _awr_refused="$(find "$_cia_work/read" -mindepth 1 \( ! -type d ! -type f -o -type f ! -links 1 \) \
        -printf './%P' -quit)"
    if [ -z "$_awr_refused" ]; then
        for _awr_entry in "$_cia_work/read"/* "$_cia_work/read"/.[!.]* "$_cia_work/read"/..?*; do
            [ -e "$_awr_entry" ] || continue
            if [ ! -e "$_cia_work/asked/${_awr_entry##*/}" ] || [ -e "$_cia_to/${_awr_entry##*/}" ]; then _awr_refused="${_awr_entry##*/}"; fi
        done
        for _awr_entry in "$_cia_work/asked"/* "$_cia_work/asked"/.[!.]* "$_cia_work/asked"/..?*; do
            [ -e "$_awr_entry" ] || continue
            [ -e "$_cia_work/read/${_awr_entry##*/}" ] || _awr_refused="${_awr_entry##*/} (missing)"
        done
    fi
    [ -n "$_awr_refused" ] || return 0
    # The agent account chose that name: no control character reaches the terminal or the journal.
    _awr_refused="$(printf '%s' "$_awr_refused" | LC_ALL=C tr -d '\000-\037\177')"
    printf '%s\n' "What the process of $AGENT_USER returned from $_cia_from is not what root asked for: $_awr_refused. Copy refused." >&2
    return 1
}
# --- End of the functions shared with the update supervisor ---

# True when $1 is a regular file with a single name: neither a link nor another name of a file that lives elsewhere.
is_plain_file() {
    [ -n "$(find "$1" -maxdepth 0 -type f -links 1 -print 2>/dev/null)" ]
}

# Gives $1 and what it holds to the agent account. The folder holding $1 must be out of the agent's reach. A folder is
# given after its content, and one the agent account can already write to is left as it is, content included: root never
# works below a folder the agent could change meanwhile. Links and files with several names are left alone.
give_tree_to_agent() {
    _gta_list="$(mktemp)" || return 1
    _gta_status=0
    # One step at a time: a pipeline would hide a list that is not whole.
    { find "$1" -type d \( -user "$AGENT_USER" -o -perm -g+w -o -perm -o+w \) -prune \
        -o \( -type d -o -type f -links 1 \) ! -user "$AGENT_USER" -print0 > "$_gta_list" \
        && LC_ALL=C sort -rz -o "$_gta_list" "$_gta_list" \
        && xargs -0r chown -h "$AGENT_USER:$AGENT_GROUP" -- < "$_gta_list"; } || _gta_status=1
    rm -f -- "$_gta_list"
    return "$_gta_status"
}

# Prints the ServerUrl of the installed configuration, a file the agent account writes.
installed_server_url() {
    read_as_agent "$INSTALL_DIR/appsettings.json" 16 | tr -d '\000-\010\013-\037\177' \
        | grep -oE '"ServerUrl"[[:space:]]*:[[:space:]]*"[^"]+"' \
        | sed -E 's/.*"ServerUrl"[[:space:]]*:[[:space:]]*"([^"]+)".*/\1/' | head -1
}
# --- End of the work in the folders the agent account writes to ---

# Hands PRODUCTION_STATE_DIR and what it holds to the agent account, for itself alone.
own_production_state_dir() {
    take_dir_back "$PRODUCTION_STATE_DIR/." && chmod 700 "$PRODUCTION_STATE_DIR/." && give_tree_to_agent "$PRODUCTION_STATE_DIR/."
}

# PRODUCTION_STATE_DIR stays root's while its secrets are read and copied; it goes back to the agent account in every case.
preserve_production_environment() {
    if [ -L "$PRODUCTION_ENV_FILE" ] || [ -L "$LEGACY_PRODUCTION_ENV_FILE" ]; then
        log_error "Refusing to preserve a production environment through a symbolic link."
        exit 1
    fi

    install -d -m 700 "$PRODUCTION_STATE_DIR"
    _ppe_owner="$(stat -c %u "$PRODUCTION_STATE_DIR/.")"
    if ! take_dir_back "$PRODUCTION_STATE_DIR/."; then
        log_error "Cannot take $PRODUCTION_STATE_DIR back to preserve the production environment (see above): stopped before anything of the installed agent was touched."
        # It may have failed after it changed the owner.
        chown -h "$_ppe_owner" "$PRODUCTION_STATE_DIR/." || log_error "$PRODUCTION_STATE_DIR could not be given back to its owner (user $_ppe_owner): the deployments of this server cannot read it."
        exit 1
    fi
    _ppe_status=0
    copy_production_environment || _ppe_status=1
    if id "$AGENT_USER" >/dev/null 2>&1; then
        own_production_state_dir
    fi
    if [ "$_ppe_status" -ne 0 ]; then
        log_error "The production secrets could not be saved (see above): stopped before anything of the installed agent was touched."
        exit 1
    fi
}

# Brings the secrets of the former place into PRODUCTION_STATE_DIR, then keeps a dated copy. PRODUCTION_STATE_DIR is
# root's here; the former place is the agent's, so the agent account reads it.
copy_production_environment() {
    if { [ -e "$PRODUCTION_ENV_FILE" ] || [ -L "$PRODUCTION_ENV_FILE" ]; } && ! is_plain_file "$PRODUCTION_ENV_FILE"; then
        log_error "Refusing to preserve $PRODUCTION_ENV_FILE: it is not a regular file with a single name."
        return 1
    fi
    if [ -f "$LEGACY_PRODUCTION_ENV_FILE" ]; then
        _cpe_former="$(mktemp "$PRODUCTION_ENV_FILE.XXXXXX")" || return 1
        if ! read_as_agent "$LEGACY_PRODUCTION_ENV_FILE" > "$_cpe_former"; then
            rm -f "$_cpe_former"
            log_error "$AGENT_USER cannot read $LEGACY_PRODUCTION_ENV_FILE: installation stopped before cleanup, so it is not lost."
            return 1
        fi
        if [ ! -f "$PRODUCTION_ENV_FILE" ]; then
            log_info "Migrating production secrets outside the agent work directory..."
            mv -T "$_cpe_former" "$PRODUCTION_ENV_FILE" || return 1
        elif cmp -s "$PRODUCTION_ENV_FILE" "$_cpe_former"; then
            rm -f "$_cpe_former"
        else
            rm -f "$_cpe_former"
            log_error "Production environment conflict: canonical and legacy .env-prod files differ."
            log_error "Installation stopped before cleanup; reconcile the files explicitly."
            return 1
        fi
    fi
    [ -f "$PRODUCTION_ENV_FILE" ] || return 0

    INSTALLATION_DATE="$(date -u +"%Y%m%dT%H%M%SZ")"
    PRODUCTION_ENV_BACKUP="$PRODUCTION_STATE_DIR/.env-prod-$INSTALLATION_DATE"
    log_info "Backing up production secrets to $PRODUCTION_ENV_BACKUP..."
    _cpe_copy="$(mktemp "$PRODUCTION_ENV_FILE.XXXXXX")" || return 1
    { cat "$PRODUCTION_ENV_FILE" > "$_cpe_copy" && mv -fT "$_cpe_copy" "$PRODUCTION_ENV_BACKUP"; } || { rm -f "$_cpe_copy"; return 1; }
}

show_help() {
    cat <<EOF
Usage: sudo sh install-agent-linux.sh [OPTIONS]

Modes (mutually exclusive):
  (none)                    Clean install (default). Over an existing agent: replaces it and its
                            enrolment, keeps the backups and the deployed applications
  --upgrade                 Replace binaries, service posture and helpers; preserve config/data.
                            Works from anywhere, /opt/aetheus-agent included (the script then
                            re-runs itself from a private temp copy of its payload)
  --bootstrap-update-supervisor
                            Install only the root-owned self-update supervisor for an
                            existing pre-supervisor agent; never replace or stop the agent
  --purge                   Full uninstall (service, files, user). Erases the whole work dir, the
                            backups and the data of the deployed applications included

Install options:
  --server-url URL          Backend API URL (e.g. https://aetheus-api.example.com); with --upgrade or
                            --bootstrap-update-supervisor, re-pins the root update supervisor's URL
                            (required there when root never pinned one)
  --token TOKEN             One-time registration token from the web UI
  --name NAME               Display name for this agent (default: hostname)

Capability modules:
  --module pipeline-runner  (DEFAULT ON) Install Git, sshpass, acl, libatomic and optional
                            Buildx support. Application SDKs run in locked OCI
                            images instead of being installed on the agent.
  --no-pipeline-runner      Skip the pipeline-runner toolchain install.
  --module server-management
                            Opt-in. Enable all server-administration capabilities
                            (service-control, Apache, Certbot, RKHunter, Docker,
                            TeamSpeak, cron-manage, portsentry-manage, service-enable)
                            - shorthand for the matching --enable-* flags below.
  --module deployment       Opt-in (independent of the two above). Make this host a
                            cross-agent deploy target: installs the aetheus-app@.service
                            unit template, the root-owned deploy-restart helper + its
                            argv-exact sudoers grant, and the agent-owned deploy tree.
                            Requires a sudo grant, so forces NoNewPrivileges=false.
  --web-root PATH           (deployment module) Static web root made agent-writable
                            (ACL) so a pipeline can publish a static site there for
                            Apache to serve. Default: /var/www.

Elevation options (ALL DISABLED BY DEFAULT - opt in with --enable-* or --module server-management):
  --enable-service-control  Allow the agent to start/stop/restart a fixed set of
                            managed services via a narrow NOPASSWD sudoers rule.
                            This is the ONLY option that requires sudo and forces
                            NoNewPrivileges=false (weaker systemd sandbox).
  --enable-apache-introspection
                            Grant the agent READ access (ACL, no sudo) to
                            /etc/apache2 + /etc/httpd so it can enumerate vhosts,
                            and to /var/log/apache2 + /var/log/httpd so it can
                            show the Apache logs.
  --enable-certbot-introspection
                            Grant the agent READ access (ACL, no sudo) to
                            /etc/letsencrypt so it can read certificate expiry.
  --enable-apache-manage    Item #6: WRITE access on Apache sites-available + a
                            tight NOPASSWD sudoers rule for apache2ctl
                            configtest / graceful / systemctl reload apache2.
                            Strict allow-list (no wildcards), noexec, no sudo
                            timeout caching, env_reset, secure_path. Required
                            for the "Test config" / "Edit config" / "Reload"
                            buttons on the Apache section to work. Also keeps
                            the Apache logs ${APACHE_LOG_RETENTION_DAYS} days (/etc/logrotate.d/apache2
                            replaced, the distribution's file restored on
                            --disable-apache-manage).
  --enable-certbot-manage   Provision HTTPS issuance: a root-owned certbot-issue
                            helper (real ACME via a non-disruptive webroot;
                            issuance failure stays a hard failure) plus a
                            root-owned certbot-manage helper
                            (renew/delete/revoke a named lineage) + a NOPASSWD
                            sudoers rule scoped to both. Implies
                            --enable-apache-manage. Required for the pipeline
                            'type: certbot' step and the Certbot section's
                            create/renew/delete/revoke buttons.
  --enable-rkhunter-manage  Items #10.2/#10.3: tight NOPASSWD sudoers rule for
                            rkhunter --check / --update / --propupd (no other
                            flags allowed). Same hardened recipe as
                            apache-manage. Required for the "Run Scan" button
                            on the RKHunter section to work.
  --enable-docker           Add the agent to the 'docker' group for container
                            collection (no sudo). Note: docker group ~= root.
  --enable-teamspeak        Provision TeamSpeak ServerQuery access: add the agent
                            to the 'teamspeak' group (read ts3server.ini for a
                            non-default query port; no sudo) and scaffold the
                            credentials dir. Detection itself works without this
                            (pidof + default port 10011); enable to manage TS via
                            the dashboard. Drop the serveradmin ServerQuery
                            password into INSTALL_DIR/teamspeak/query-credentials.
  --enable-cron-manage      Phase 3: deploy the root-owned cron-apply helper + a
                            NOPASSWD sudoers grant for it. Lets the agent write cron
                            jobs (the helper writes /etc/cron.d/aetheus-<id> only;
                            it re-validates every field). Required for the Cron
                            section's save/delete buttons to work.
  --enable-portsentry-manage
                            Phase 3: deploy the root-owned unblock-ip + portsentry-setup
                            helpers + a NOPASSWD sudoers grant for them. Lets the agent
                            unblock an IP (removes it from iptables/ip6tables +
                            /etc/hosts.deny) and install/configure portsentry. Required
                            for the Portsentry "Unblock" and "Setup" actions to work.
  --enable-service-enable   Phase 3: tight NOPASSWD sudoers rule for
                            'systemctl enable --now <unit>' over a FIXED list of
                            pre-existing units (no wildcards). Required for the server
                            Configuration YAML deploy to enable services on boot.
  --enable-package-manage   S-FEAT-W8KN: tight NOPASSWD sudoers rule for
                            'apt-get install|purge -y <pkg>' over a FIXED package list
                            (no wildcards). Required to install/uninstall managed server
                            components (docker/apache/mail/...) from Aetheus.
  --enable-patch-manage     ADR-024 4.1: tight NOPASSWD sudoers rule for
                            'apt-get upgrade --with-new-pkgs -y' (argv-exact, no wildcards). Lets the fleet
                            APPLY pending OS updates; the agent runs a dry-run first and
                            aborts on any critical package. Pending-update visibility does
                            not need this grant (the dry-run probe is unprivileged).
  --enable-host-reboot      Recette R-8: tight NOPASSWD sudoers rule for 'systemctl reboot'
                            (argv-exact). Lets Aetheus run the daily reboot it schedules for
                            this server; the agent reboots only for a confirmed order of an
                            enabled schedule, never while a task runs. Also installs the
                            root-owned reboot-timer helper + a path-only grant for it, with
                            which Aetheus sets the hour of the server's own nightly reboot
                            timer (no timer is created by the installer). Not part of
                            --module server-management: request it explicitly.
  --enable-host-system-update
                            O-36: installs the root oneshot unit aetheus-system-update.service,
                            its root-owned helper (apt-get update, then a non-interactive
                            apt-get upgrade keeping the local configuration files) and a tight
                            NOPASSWD sudoers rule for 'systemctl --no-block start
                            aetheus-system-update.service' (argv-exact). A little before each
                            reboot Aetheus schedules, the agent starts it when the server is
                            idle. Never implied by --enable-host-reboot nor by a module:
                            request it explicitly.
  --enable-firewall-manage  ADR-024 4.2: deploy the root-owned aetheus-firewall helper +
                            a path-only NOPASSWD sudoers grant for it. Lets the agent control
                            ufw (open/close ports, enable/disable); the helper re-validates
                            every argument and enforces anti-lockout (never closes the SSH
                            port; auto-allows it before enabling). ufw status needs root, so
                            firewall visibility also depends on this grant.
  --enable-mail-setup       S-FEAT-W8KN: deploy the root-owned mail-setup helper + a
                            NOPASSWD sudoers grant for it. Lets the agent run the full
                            mail-stack setup (install + configure postfix/dovecot/opendkim
                            + enable services); the helper re-validates every argument.
                            Required for the Mail section's "Setup" action to work.
  --enable-teamspeak-setup  Deploy the root-owned teamspeak-setup helper + a NOPASSWD
                            sudoers grant for it. Lets the agent install a full TeamSpeak 3
                            server (system user, tarball, systemd unit, ports); the helper
                            re-validates every argument. Required for the TeamSpeak section's
                            "Install" action (also implies --enable-teamspeak).
  --enable-all              Enable everything (maximal capabilities).

Disable options (use on --upgrade to revoke previously-enabled capabilities):
  --disable-service-control       Remove the service start/stop/restart sudoers rule.
  --disable-apache-introspection  Remove the agent ACL entries on /etc/apache2, /etc/httpd,
                                  /var/log/apache2, /var/log/httpd (kept while Apache
                                  management stays enabled).
  --disable-apache-manage         Remove the Apache sudoers rule and its configtest, reload,
                                  module and read-site helpers; lower the agent write ACL on
                                  sites-available/sites-enabled to read (removed if the
                                  introspection is disabled too); clear the sticky bit only
                                  where Aetheus recorded setting it; give the agent-owned
                                  "Managed by Aetheus" vhosts back to root:root. Vhosts and
                                  enabled Apache modules stay.
  --disable-rkhunter-manage       Remove the rkhunter sudoers rule and helper, and the agent
                                  read ACL on /var/log/rkhunter.log.
  --disable-certbot-introspection Remove the agent ACL entries on /etc/letsencrypt (kept
                                  while Certbot management stays enabled).
  --disable-certbot-manage        Remove the certbot sudoers rule, the issue/manage helpers
                                  and the renewal-check timer; the ACME web root and the
                                  Apache deploy hook stay, the certificates the agent issued
                                  renew through them.
  --disable-docker                Remove the agent from the docker group when this installer
                                  added it (recorded) or the account is the dedicated one.
  --disable-teamspeak             Remove the agent from the 'teamspeak' group and delete the
                                  INSTALL_DIR/teamspeak credentials directory, each only when
                                  this installer added it (recorded in /etc/aetheus-agent-teamspeak).
                                  A membership or directory found in place stays, with a warning.
                                  The 'teamspeak' group, the TeamSpeak server and its data stay;
                                  later upgrades no longer re-enable the access.
  --disable-cron-manage           Remove the cron-apply helper + sudoers (cron jobs already
                                  written in /etc/cron.d stay).
  --disable-portsentry-manage     Remove the unblock-ip and portsentry-setup helpers + sudoers.
  --disable-service-enable        Remove the fixed-unit service-enable sudoers.
  --disable-package-manage        Remove the fixed-package apt-get sudoers.
  --disable-patch-manage          Remove the apt-get upgrade sudoers.
  --disable-host-reboot           Remove the systemctl reboot sudoers, the reboot-timer helper +
                                  sudoers, and the nightly reboot timer it wrote.
  --disable-host-system-update    Remove the system-update unit, helper and sudoers.
  --disable-firewall-manage       Remove the firewall helper + sudoers (ufw rules stay).
  --disable-mail-setup            Remove the mail-setup and mail-manage helpers + sudoers.
  --disable-teamspeak-setup       Remove the teamspeak-setup helper + sudoers.
  --disable-all                   Disable everything (fully sandboxed - the default).

  By default NO elevation is enabled (secure-by-default, per ADR-004).
  No flags => no sudoers, NoNewPrivileges=true.
  On --upgrade the previously-configured elevation posture is preserved automatically.

Memory limits of the agent's cgroup (the agent and every step it runs):
  --memory-high SIZE        Reclaim threshold of each step's own cgroup, never the agent's (default: 40 %
                            of MemTotal).
  --memory-max SIZE         Hard limit, the cgroup's OOM killer acts there (default: 50 % of MemTotal,
                            all but 2 GiB on a host of 8 GiB or less).
  --memory-swap-max SIZE    Swap the cgroup may use (default: 2G).
                            SIZE is 6G, 6144M (1T at most), 50%, infinity, or auto (back to the
                            default); --memory-high may not exceed --memory-max. A value
                            given once is kept by every later --upgrade, the UI agent update included.

Other:
  --allow-insecure-certs    DEV ONLY: skip TLS certificate validation (backend API
                            + pipeline git clones). Auto-enabled when the server
                            URL is localhost. Never use in production.
  -y, --yes                 Skip confirmation prompts: auto-install missing dependencies
                            (git/sshpass/acl) without asking, and skip the --purge prompt.
  -h, --help                Show this help

The default and --upgrade modes run a one-shot runtime probe ("can the agent
itself reach the backend over the .NET HTTP stack?") right before starting
the service. This catches TLS / DNS / proxy issues invisible to curl that
would otherwise eat the 120 s systemd start timeout.
EOF
}

# Handle --help / -h before anything else so it works without root.
for _arg in "$@"; do
    case "$_arg" in
        -h|--help) show_help; exit 0 ;;
    esac
done

# --- Check root ---
if [ "$(id -u)" -ne 0 ]; then
    log_error "This script must be run as root (sudo)"
    exit 1
fi

# --- Upgrade run from inside INSTALL_DIR: re-execute from a private copy of the payload ---
# `sudo sh /opt/aetheus-agent/install-agent-linux.sh --upgrade` must work: an --upgrade copies the
# payload over INSTALL_DIR, and a shell reading this very file while cp rewrites it would run
# garbage. So the script copies its payload (never appsettings.json, which holds the enrolment, nor
# teamspeak/, which holds credentials) to a fresh root-only temp dir, then execs that copy with the
# same arguments: this process is replaced, its exit code is the copy's. The copy removes the temp
# dir when it exits (EXIT trap), never the directory it was started from, and never INSTALL_DIR.
#
# Root runs the installer and renders the agent-host-config templates (root helpers, sudoers, units)
# it finds in INSTALL_DIR, a folder the agent account writes to. So the run refuses, before any copy,
# unless only root can change them: INSTALL_DIR itself owned by root and not writable by others
# (group-writable only with the sticky bit, which the install sets), install-agent-linux.sh and every
# entry of agent-host-config/ owned by root, not writable by group or others, and no symbolic link.
# The install and the upgrade make them so (own_install_dir); a host installed before has them
# agent-owned and upgrades once from a fresh release archive instead (the refusal prints the command).
UPGRADE_STAGING_MARKER=".aetheus-upgrade-staging"
UPGRADE_STAGING_DIR=""
# Root-only folder holding the new files until they are in place (stage_payload).
PAYLOAD_STAGE=""
# On disk, like the update supervisor: /tmp is often a tmpfs held in memory on a small VPS.
UPGRADE_STAGING_PARENT="/var/tmp"
# The two entries of INSTALL_DIR that root runs or renders: never the agent's (own_install_dir).
INSTALLER_SELF_NAME="install-agent-linux.sh"
INSTALLER_TEMPLATES_NAME="agent-host-config"

# Physical path of a directory (symlinks resolved), empty when it does not exist.
physical_dir() {
    (cd "$1" 2>/dev/null && pwd -P)
}

# True when the arguments ask for --upgrade, never when "--upgrade" is the value of an option
# (`--name --upgrade`): the options below take a value, exactly as in the argument parser.
upgrade_requested() {
    _ur_skip=0
    for _ur_arg in "$@"; do
        if [ "$_ur_skip" -eq 1 ]; then
            _ur_skip=0
            continue
        fi
        case "$_ur_arg" in
            --upgrade) return 0 ;;
            --server-url|--token|--name|--production-state-dir|--demo-state-dir|--nightly-state-dir|--acme-webroot|--memory-high|--memory-max|--memory-swap-max|--module|--web-root) _ur_skip=1 ;;
        esac
    done
    return 1
}

running_from_install_dir() {
    _rfid_install="$(physical_dir "$INSTALL_DIR")"
    [ -n "$_rfid_install" ] && [ "$(physical_dir "$SCRIPT_DIR_PREVIEW")" = "$_rfid_install" ]
}

# Prints every path under $1 ($1 included) that an account other than the one running this script
# (root: checked above) could change: owned by another account, writable by group or others, or a
# symbolic link. Empty output: only root can change it.
paths_others_can_change() {
    find "$1" \( ! -user "$(id -u)" -o -perm -g+w -o -perm -o+w -o -type l \) -print
}

# Prints INSTALL_DIR when an account other than root could rename or replace its entries.
install_dir_others_can_change() {
    find "$1" -maxdepth 0 \( ! -user "$(id -u)" -o -perm -o+w -o \( -perm -g+w ! -perm -1000 \) \) -print
}

# Refuses the in-place upgrade: lists what is not root's alone, then gives the one command that
# upgrades from a fresh release archive extracted outside INSTALL_DIR (the archive the enrolment
# command downloads, from the server URL root keeps in $AGENT_UPDATE_URL_FILE). That upgrade
# makes INSTALL_DIR, the installer and its templates root's, and later in-place upgrades pass.
refuse_unsafe_in_place_upgrade() {
    _ruu_list="$1"
    shift
    log_error "Upgrade refused: root would run files of $INSTALL_DIR that another account can change"
    log_error "(not owned by root, writable by group or others, a symbolic link, or missing):"
    printf '%s\n' "$_ruu_list" | head -n 20 | while IFS= read -r _ruu_path; do
        [ -n "$_ruu_path" ] && log_error "  $_ruu_path"
    done
    log_error "Nothing was changed. A compromised agent could have rewritten them, so they are not run."
    _ruu_url="<server-url>"
    if [ -f "$AGENT_UPDATE_URL_FILE" ] && [ -z "$(paths_others_can_change "$AGENT_UPDATE_URL_FILE" 2>/dev/null)" ]; then
        _ruu_candidate="$(head -n 1 "$AGENT_UPDATE_URL_FILE" | tr -d '\r')"
        case "$_ruu_candidate" in
            https://*[!A-Za-z0-9.:/_-]*) ;;
            https://?*) _ruu_url="${_ruu_candidate%/}" ;;
        esac
    fi
    _ruu_options=""
    for _ruu_arg in "$@"; do
        [ "$_ruu_arg" = "--upgrade" ] && continue
        case "$_ruu_arg" in
            ''|*[!A-Za-z0-9._=:/@+-]*) _ruu_options=" <your other options>"; break ;;
        esac
        _ruu_options="$_ruu_options $_ruu_arg"
    done
    # No URL root pinned to trust: that upgrade must pin the operator's own (resolve_update_server_url).
    case "$_ruu_url $_ruu_options " in
        "<server-url> "*" --server-url "*) ;;
        "<server-url> "*) _ruu_options="$_ruu_options --server-url <server-url>" ;;
    esac
    log_error "Upgrade once from a fresh copy of the release archive, outside $INSTALL_DIR (one command):"
    log_error "  sudo sh -c 'd=\$(mktemp -d /var/tmp/aetheus-agent-new.XXXXXX) && curl -fsSL \"$_ruu_url/downloads/aetheus-agent-linux-x64.tar.gz\" | tar -xz -C \"\$d\" && sh \"\$d/$INSTALLER_SELF_NAME\" --upgrade$_ruu_options; s=\$?; rm -rf \"\$d\"; exit \$s'"
    if [ "$_ruu_url" = "<server-url>" ]; then
        log_error "<server-url> is the API URL of your Aetheus server (the one in the enrolment command)."
    fi
    log_error "That upgrade makes $INSTALL_DIR/$INSTALLER_SELF_NAME and $INSTALLER_TEMPLATES_NAME/ root's alone;"
    log_error "later upgrades started from $INSTALL_DIR are then accepted."
    exit 1
}

# 1 from just before the run stops the agent until the health check has passed.
AGENT_STOPPED=0

# In which state a run that failed after it stopped the agent leaves it, and what to do next.
say_agent_state_and_next_step() {
    if systemctl is-active --quiet "$SERVICE_NAME" 2>/dev/null; then
        log_error "This run failed: the agent is started, but nothing confirms that it works (see the error above)."
    else
        log_error "This run failed after it had stopped the agent, and the agent is stopped now (see the error above)."
    fi
    if [ "$MODE" = upgrade ]; then
        log_error "An update asked from the web page now puts the previous version back by itself. After an upgrade started by hand:"
    fi
    log_error "Fix the cause, then run the installation of the \"add an agent\" page again, with the rights this server needs."
    log_error "It brings the agent back and keeps the backups and the applications of this server."
}

# EXIT trap: removes the temp dir the private copy runs from and the prepared files (stage_payload), says what to do when the
# run failed after it stopped the agent, keeps the exit code. Each step is tried even when the one before failed.
remove_upgrade_staging() {
    _rus_status=$?
    set +e
    cd /
    if [ -n "$UPGRADE_STAGING_DIR" ]; then
        rm -rf "$UPGRADE_STAGING_DIR"
    fi
    if [ -n "$PAYLOAD_STAGE" ]; then
        rm -rf "$PAYLOAD_STAGE"
    fi
    if [ "$_rus_status" -ne 0 ] && [ "${AGENT_STOPPED:-0}" -eq 1 ]; then
        say_agent_state_and_next_step
    fi
    exit "$_rus_status"
}

# In the private copy: arms the cleanup only when the directory this script runs from is exactly the
# one its parent created (same path as the environment claims, marker file naming it, mktemp name,
# not INSTALL_DIR). Anything else leaves every directory alone. Returns 1 when nothing was armed.
# The copy then renders only its own agent-host-config: never the fallback next to its folder,
# which would be $UPGRADE_STAGING_PARENT/agent-host-config, a place any account can create.
arm_upgrade_staging_cleanup() {
    _ausc_claimed="${AETHEUS_AGENT_UPGRADE_STAGING:-}"
    unset AETHEUS_AGENT_UPGRADE_STAGING
    [ -n "$_ausc_claimed" ] || return 1
    _ausc_here="$(physical_dir "$SCRIPT_DIR_PREVIEW")"
    case "${_ausc_here##*/}" in
        aetheus-agent-upgrade.*) ;;
        *) _ausc_here="" ;;
    esac
    if [ -n "$_ausc_here" ] && [ "$_ausc_here" != "/" ] \
        && [ "$_ausc_here" = "$(physical_dir "$_ausc_claimed")" ] \
        && [ "$_ausc_here" != "$(physical_dir "$INSTALL_DIR")" ] \
        && [ -f "$_ausc_here/$UPGRADE_STAGING_MARKER" ] \
        && [ "$(cat "$_ausc_here/$UPGRADE_STAGING_MARKER")" = "$_ausc_claimed" ]; then
        UPGRADE_STAGING_DIR="$_ausc_here"
        trap remove_upgrade_staging EXIT
        trap 'exit 129' HUP
        trap 'exit 130' INT
        trap 'exit 143' TERM
        log_info "Running from the private upgrade copy $UPGRADE_STAGING_DIR (removed when this run ends)."
        if [ ! -d "$UPGRADE_STAGING_DIR/$INSTALLER_TEMPLATES_NAME" ] || [ -L "$UPGRADE_STAGING_DIR/$INSTALLER_TEMPLATES_NAME" ]; then
            log_error "The private upgrade copy $UPGRADE_STAGING_DIR has no $INSTALLER_TEMPLATES_NAME folder; stopping before any change."
            exit 1
        fi
        HOST_CONFIG_DIR="$UPGRADE_STAGING_DIR/$INSTALLER_TEMPLATES_NAME"
        return 0
    fi
    log_warn "Ignoring AETHEUS_AGENT_UPGRADE_STAGING=$_ausc_claimed: not the private copy this script runs from."
    return 1
}

# In INSTALL_DIR: checks that only root can change what the copy will run, copies the payload to a
# fresh private temp dir and execs the copy with "$@".
reexec_upgrade_from_staging() {
    # The guard the old "run from outside" refusal stood for: a tarball extracted INTO INSTALL_DIR
    # has replaced the enrolled appsettings.json by the archive's default, whose WorkDirectory is
    # empty (the installer always writes it). Upgrading would keep a config that cannot enrol.
    _rus_config=""
    if [ -f "$INSTALL_DIR/appsettings.json" ] && ! _rus_config="$(read_as_agent "$INSTALL_DIR/appsettings.json" 16)"; then
        log_error "$AGENT_USER cannot read $INSTALL_DIR/appsettings.json. Nothing was changed."
        exit 1
    fi
    if printf '%s' "$_rus_config" | grep -qE '"WorkDirectory"[[:space:]]*:[[:space:]]*""'; then
        log_error "$INSTALL_DIR/appsettings.json is the archive's default, not the enrolled configuration"
        log_error "(a new tarball was probably extracted into $INSTALL_DIR). Nothing was changed."
        log_error "Re-enrol the agent: generate a token in the web UI and run the default install mode."
        exit 1
    fi
    _rus_install="$(physical_dir "$INSTALL_DIR")"
    _rus_unsafe="$(install_dir_others_can_change "$_rus_install")"
    for _rus_entry in "$_rus_install/$INSTALLER_SELF_NAME" "$_rus_install/$INSTALLER_TEMPLATES_NAME"; do
        if [ -e "$_rus_entry" ] || [ -L "$_rus_entry" ]; then
            _rus_found="$(paths_others_can_change "$_rus_entry")"
        else
            _rus_found="$_rus_entry (missing)"
        fi
        [ -n "$_rus_found" ] && _rus_unsafe="${_rus_unsafe:+$_rus_unsafe
}$_rus_found"
    done
    if [ -n "$_rus_unsafe" ]; then
        refuse_unsafe_in_place_upgrade "$_rus_unsafe" "$@"
    fi
    _rus_name="$(basename "$0")"
    _rus_dir="$(mktemp -d "$UPGRADE_STAGING_PARENT/aetheus-agent-upgrade.XXXXXX")" || {
        log_error "Could not create a private temp dir in $UPGRADE_STAGING_PARENT to run the upgrade from."
        exit 1
    }
    chmod 700 "$_rus_dir"
    log_info "Upgrade started from $INSTALL_DIR: copying the payload to $_rus_dir and re-running from there."
    if ! copy_installed_agent "$_rus_install" "$_rus_dir"; then
        rm -rf "$_rus_dir"
        log_error "Could not copy $INSTALL_DIR to $_rus_dir (disk full, or a file $AGENT_USER cannot read: see above). Nothing on the host was changed."
        exit 1
    fi
    # Root's own copy, not what the agent account's process returned: that is what root runs and renders next.
    for _rus_entry in "$_rus_name" "$INSTALLER_TEMPLATES_NAME"; do
        if [ ! -e "$_rus_dir/$_rus_entry" ] || [ -n "$(paths_others_can_change "$_rus_dir/$_rus_entry")" ]; then
            rm -rf "$_rus_dir"
            log_error "$_rus_entry is missing from root's own copy in $_rus_dir. Nothing on the host was changed."
            exit 1
        fi
    done
    printf '%s\n' "$_rus_dir" > "$_rus_dir/$UPGRADE_STAGING_MARKER"
    AETHEUS_AGENT_UPGRADE_STAGING="$_rus_dir"
    export AETHEUS_AGENT_UPGRADE_STAGING
    exec sh "$_rus_dir/$_rus_name" "$@"
}

if ! arm_upgrade_staging_cleanup && upgrade_requested "$@" && running_from_install_dir; then
    reexec_upgrade_from_staging "$@"
fi
# --- End of the in-place upgrade re-execution ---

# --- Parse arguments ---
MODE="install"
SERVER_URL=""
REG_TOKEN=""
AGENT_NAME=""
ASSUME_YES=0
ALLOW_INSECURE_CERTS=0     # dev only: TLS bypass for backend API + pipeline git clones

# Elevation posture - all DISABLED by default (secure-by-default per ADR-004).
# Use --enable-* flags to opt in. On --upgrade these are re-derived from the existing install.
ENABLE_SERVICE_CONTROL=0   # opt-in: sudo for service start/stop/restart
ENABLE_APACHE=0            # opt-in: read ACL on /etc/apache2 and the Apache logs
ENABLE_APACHE_MANAGE=0     # opt-in: write ACL on sites-available + tight Apache sudoers
ENABLE_RKHUNTER_MANAGE=0   # opt-in: tight rkhunter sudoers (scan/update/propupd)
ENABLE_CERTBOT=0           # opt-in: read ACL on /etc/letsencrypt
ENABLE_CERTBOT_MANAGE=0    # opt-in: root-owned webroot ACME helper + NOPASSWD sudoers
ENABLE_DOCKER=0            # opt-in: docker-group membership (~root)
ENABLE_TEAMSPEAK=0         # opt-in: teamspeak-group membership + credential dir (no sudo)
TEAMSPEAK_NAMED=0          # 1 when --enable-teamspeak or --enable-teamspeak-setup named it (a module or --enable-all alone does not)
ENABLE_CRON_MANAGE=0       # opt-in: cron-apply sudo helper (writes /etc/cron.d/aetheus-<id>)
ENABLE_PORTSENTRY_MANAGE=0 # opt-in: unblock-ip sudo helper (iptables/ip6tables + hosts.deny)
ENABLE_SERVICE_ENABLE=0    # opt-in: systemctl enable --now on a FIXED unit list (argv-exact)
ENABLE_PACKAGE_MANAGE=0    # opt-in: apt-get install/purge -y on a FIXED package list (argv-exact)
ENABLE_PATCH_MANAGE=0      # opt-in: apt-get upgrade --with-new-pkgs -y (fleet OS patching, argv-exact) - ADR-024 4.1
ENABLE_HOST_REBOOT=0       # opt-in: systemctl reboot (scheduled reboots, argv-exact) - recette R-8
ENABLE_HOST_SYSTEM_UPDATE=0 # opt-in: start of the root system-update unit before scheduled reboots (argv-exact) - O-36
ENABLE_FIREWALL_MANAGE=0   # opt-in: ufw control via root-owned helper (firewall) - ADR-024 4.2
ENABLE_MAIL_SETUP=0        # opt-in: root-owned mail-setup helper (full postfix/dovecot/opendkim setup)
ENABLE_TEAMSPEAK_SETUP=0   # opt-in: root-owned teamspeak-setup helper (full TS3 server install)
POSTURE_EXPLICIT=0         # set if any --enable-*/--disable-* flag or module was passed explicitly
# Track explicit capability flags independently so an upgrade changes only named capabilities and
# preserves the host's remaining posture. See
# docs/retrospectives/RET-001-erreurs-pipelines-aetheus.md.
EXPLICIT_CAPABILITIES=" "
mark_explicit() {
    POSTURE_EXPLICIT=1
    for _capability in "$@"; do
        EXPLICIT_CAPABILITIES="$EXPLICIT_CAPABILITIES$_capability "
    done
}
is_explicit() {
    case "$EXPLICIT_CAPABILITIES" in *" $1 "*) return 0 ;; esac
    return 1
}

# Capability modules (higher-level than the granular --enable-* flags below).
#   pipeline-runner    : ON by default. Installs Git, sshpass, libatomic and optional Buildx
#                        support. Application SDKs stay in locked OCI images.
#   server-management  : opt-in. Turns on the server-administration capabilities
#                        (service-control, Apache, Certbot, RKHunter, Docker,
#                        TeamSpeak) by expanding to the matching --enable-* flags below.
# The zero-elevation-by-default invariant (ADR-004) is preserved: pipeline-runner
# grants no sudoers/group/root, and server-management must be requested explicitly.
MODULE_PIPELINE_RUNNER=1
MODULE_SERVER_MANAGEMENT=0
#   deployment         : opt-in, independent of the two above. Makes this host a cross-agent deploy
#                        target - installs the aetheus-app@.service unit template, the root-owned
#                        deploy-restart helper + its argv-exact sudoers grant, and the agent-owned
#                        $WORK_DIR/deploy tree. A sudo grant is in play, so it relaxes NoNewPrivileges
#                        (like service-control/package-manage/mail-setup).
MODULE_DEPLOYMENT=0
ENABLE_DEPLOYMENT=0        # derived from MODULE_DEPLOYMENT (and preserved on --upgrade)
DOTNET_CHANNEL="11.0"
DOTNET_RUNTIME_VERSION="11.0.1"
DOTNET_INSTALLER_URL="https://raw.githubusercontent.com/dotnet/install-scripts/da3ce11ba63f3dbb0fb835d41bda2665d5c48e84/src/dotnet-install.sh"
DOTNET_INSTALLER_SHA256="082f7685e156738a1b2e2ed8381a621870d4ce8e8c59278034556f05c186eb2e"

ACME_WEBROOT_OVERRIDE=""

# The host layout options below are paths this installer creates and chowns, so they are bounded
# before anything is done with them: a direct child of /var/lib (or /var/www), no traversal, no
# trailing slash. A typo must fail here rather than create a directory somewhere unexpected.
require_state_dir() {
    _candidate="$1"
    _label="$2"
    case "$_candidate" in
        *..*|*/) echo "Invalid --${_label}-state-dir: $_candidate" >&2; exit 1 ;;
        /var/lib/*/*) echo "--${_label}-state-dir must be a direct child of /var/lib: $_candidate" >&2; exit 1 ;;
        /var/lib/?*) printf '%s' "$_candidate" ;;
        *) echo "--${_label}-state-dir must live under /var/lib: $_candidate" >&2; exit 1 ;;
    esac
}

# The name is also written in helpers that run as root: only these characters, listed one by one because a range such as A-Z
# follows the locale in some shells. A leading dash is harmless, the path is always given whole.
require_web_root() {
    _candidate="$1"
    case "$_candidate" in
        *..*|*/) echo "Invalid --acme-webroot: $_candidate" >&2; exit 1 ;;
        /var/www/*/*) echo "--acme-webroot must be a direct child of /var/www: $_candidate" >&2; exit 1 ;;
        /var/www/?*) ;;
        *) echo "--acme-webroot must live under /var/www: $_candidate" >&2; exit 1 ;;
    esac
    case "${_candidate#/var/www/}" in
        .|*[!ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789._-]*)
            echo "--acme-webroot accepts only the characters A-Z a-z 0-9 . _ - in the name under /var/www: $_candidate" >&2; exit 1 ;;
    esac
    printf '%s' "$_candidate"
}

# The memory limit options are written verbatim into the unit and into a root-owned file, so only the
# shapes systemd reads are accepted: a size with an optional K, M, G or T suffix, a percentage of the
# physical memory, "infinity", or "auto" (forget a previous choice, use the default from MemTotal).
MEMORY_HIGH_OPTION=""
MEMORY_MAX_OPTION=""
MEMORY_SWAP_MAX_OPTION=""
# True for a limit systemd reads: "infinity", a percentage of 1 to 100, or a size of at most 1T (a byte
# count, or K, M, G or T). The size is compared per suffix, before any arithmetic, so no value overflows.
memory_limit_valid() {
    case "$1" in
        infinity) return 0 ;;
        ''|*[!0-9KMGT%]*) return 1 ;;
    esac
    printf '%s' "$1" | grep -Eq '^[1-9][0-9]{0,12}[KMGT]?$|^([1-9]|[1-9][0-9]|100)%$' || return 1
    case "$1" in
        *%) return 0 ;;
        *T) [ "${1%T}" -le 1 ] ;;
        *G) [ "${1%G}" -le 1024 ] ;;
        *M) [ "${1%M}" -le 1048576 ] ;;
        *K) [ "${1%K}" -le 1073741824 ] ;;
        *) [ "$1" -le 1099511627776 ] ;;
    esac
}

# The MiB a valid size stands for (6G is 6144, a byte or K count rounded up); nothing for a percentage or
# infinity, whose size depends on the host.
memory_limit_mib() {
    case "$1" in
        *%|infinity|'') ;;
        *T) printf '%s' "$(( ${1%T} * 1048576 ))" ;;
        *G) printf '%s' "$(( ${1%G} * 1024 ))" ;;
        *M) printf '%s' "${1%M}" ;;
        *K) printf '%s' "$(( (${1%K} + 1023) / 1024 ))" ;;
        *) printf '%s' "$(( ($1 + 1048575) / 1048576 ))" ;;
    esac
}

require_memory_limit() {
    _candidate="$1"
    _label="$2"
    if [ "$_candidate" = "auto" ] || memory_limit_valid "$_candidate"; then
        printf '%s' "$_candidate"
        return 0
    fi
    echo "Invalid --$_label: $_candidate (expected a size of at most 1T such as 6G or 6144M, a percentage such as 50%, infinity or auto)" >&2
    exit 1
}

while [ "$#" -gt 0 ]; do
    case "$1" in
        --upgrade)    MODE="upgrade"; shift ;;
        --bootstrap-update-supervisor) MODE="bootstrap-update-supervisor"; shift ;;
        --purge)      MODE="purge"; shift ;;
        --server-url) SERVER_URL="$2"; shift 2 ;;
        --token)      REG_TOKEN="$2"; shift 2 ;;
        --name)       AGENT_NAME="$2"; shift 2 ;;
        # Host layout. Optional, and the defaults are what every current host uses; they exist so a
        # host that names these differently can say so here rather than needing an edited installer.
        --production-state-dir)
            PRODUCTION_STATE_DIR="$(require_state_dir "$2" production)"
            PRODUCTION_ENV_FILE="$PRODUCTION_STATE_DIR/.env-prod"
            shift 2 ;;
        # Obsolete since 2026-10-02 (the demo and the QA keep their state in the run workspace).
        # Still accepted so an existing install command does not break, and said to do nothing.
        --demo-state-dir|--nightly-state-dir)
            echo "Ignoring $1: the demo and the nightly QA no longer have a state directory on the host." >&2
            shift 2 ;;
        --acme-webroot)
            ACME_WEBROOT_OVERRIDE="$(require_web_root "$2")"
            shift 2 ;;
        --memory-high)     MEMORY_HIGH_OPTION="$(require_memory_limit "${2:-}" memory-high)"; shift 2 ;;
        --memory-max)      MEMORY_MAX_OPTION="$(require_memory_limit "${2:-}" memory-max)"; shift 2 ;;
        --memory-swap-max) MEMORY_SWAP_MAX_OPTION="$(require_memory_limit "${2:-}" memory-swap-max)"; shift 2 ;;
        --enable-service-control)       ENABLE_SERVICE_CONTROL=1; mark_explicit SERVICE_CONTROL; shift ;;
        --enable-apache-introspection)  ENABLE_APACHE=1; mark_explicit APACHE; shift ;;
        --enable-apache-manage)         ENABLE_APACHE_MANAGE=1; ENABLE_APACHE=1; mark_explicit APACHE_MANAGE APACHE; shift ;;
        --enable-rkhunter-manage)       ENABLE_RKHUNTER_MANAGE=1; mark_explicit RKHUNTER_MANAGE; shift ;;
        --enable-certbot-introspection) ENABLE_CERTBOT=1; mark_explicit CERTBOT; shift ;;
        --enable-certbot-manage)        ENABLE_CERTBOT_MANAGE=1; ENABLE_CERTBOT=1; ENABLE_APACHE_MANAGE=1; ENABLE_APACHE=1; mark_explicit CERTBOT_MANAGE CERTBOT APACHE_MANAGE APACHE; shift ;;
        --enable-docker)                ENABLE_DOCKER=1; mark_explicit DOCKER; shift ;;
        --enable-teamspeak)             ENABLE_TEAMSPEAK=1; TEAMSPEAK_NAMED=1; mark_explicit TEAMSPEAK; shift ;;
        --enable-cron-manage)           ENABLE_CRON_MANAGE=1; mark_explicit CRON_MANAGE; shift ;;
        --enable-portsentry-manage)     ENABLE_PORTSENTRY_MANAGE=1; mark_explicit PORTSENTRY_MANAGE; shift ;;
        --enable-service-enable)        ENABLE_SERVICE_ENABLE=1; mark_explicit SERVICE_ENABLE; shift ;;
        --enable-package-manage)        ENABLE_PACKAGE_MANAGE=1; mark_explicit PACKAGE_MANAGE; shift ;;
        --enable-patch-manage)          ENABLE_PATCH_MANAGE=1; mark_explicit PATCH_MANAGE; shift ;;
        --enable-host-reboot)           ENABLE_HOST_REBOOT=1; mark_explicit HOST_REBOOT; shift ;;
        --enable-host-system-update)    ENABLE_HOST_SYSTEM_UPDATE=1; mark_explicit HOST_SYSTEM_UPDATE; shift ;;
        --enable-firewall-manage)       ENABLE_FIREWALL_MANAGE=1; mark_explicit FIREWALL_MANAGE; shift ;;
        --enable-mail-setup)            ENABLE_MAIL_SETUP=1; mark_explicit MAIL_SETUP; shift ;;
        --enable-teamspeak-setup)       ENABLE_TEAMSPEAK_SETUP=1; ENABLE_TEAMSPEAK=1; TEAMSPEAK_NAMED=1; mark_explicit TEAMSPEAK_SETUP TEAMSPEAK; shift ;;
        --disable-service-control)       ENABLE_SERVICE_CONTROL=0; mark_explicit SERVICE_CONTROL; shift ;;
        --disable-apache-introspection)  ENABLE_APACHE=0; mark_explicit APACHE; shift ;;
        --disable-apache-manage)         ENABLE_APACHE_MANAGE=0; mark_explicit APACHE_MANAGE; shift ;;
        --disable-rkhunter-manage)       ENABLE_RKHUNTER_MANAGE=0; mark_explicit RKHUNTER_MANAGE; shift ;;
        --disable-certbot-introspection) ENABLE_CERTBOT=0; mark_explicit CERTBOT; shift ;;
        --disable-certbot-manage)        ENABLE_CERTBOT_MANAGE=0; mark_explicit CERTBOT_MANAGE; shift ;;
        --disable-docker)                ENABLE_DOCKER=0; mark_explicit DOCKER; shift ;;
        --disable-teamspeak)             ENABLE_TEAMSPEAK=0; mark_explicit TEAMSPEAK; shift ;;
        --disable-cron-manage)           ENABLE_CRON_MANAGE=0; mark_explicit CRON_MANAGE; shift ;;
        --disable-portsentry-manage)     ENABLE_PORTSENTRY_MANAGE=0; mark_explicit PORTSENTRY_MANAGE; shift ;;
        --disable-service-enable)        ENABLE_SERVICE_ENABLE=0; mark_explicit SERVICE_ENABLE; shift ;;
        --disable-package-manage)        ENABLE_PACKAGE_MANAGE=0; mark_explicit PACKAGE_MANAGE; shift ;;
        --disable-patch-manage)          ENABLE_PATCH_MANAGE=0; mark_explicit PATCH_MANAGE; shift ;;
        --disable-host-reboot)           ENABLE_HOST_REBOOT=0; mark_explicit HOST_REBOOT; shift ;;
        --disable-host-system-update)    ENABLE_HOST_SYSTEM_UPDATE=0; mark_explicit HOST_SYSTEM_UPDATE; shift ;;
        --disable-firewall-manage)       ENABLE_FIREWALL_MANAGE=0; mark_explicit FIREWALL_MANAGE; shift ;;
        --disable-mail-setup)            ENABLE_MAIL_SETUP=0; mark_explicit MAIL_SETUP; shift ;;
        --disable-teamspeak-setup)       ENABLE_TEAMSPEAK_SETUP=0; mark_explicit TEAMSPEAK_SETUP; shift ;;
        --enable-all)                    ENABLE_SERVICE_CONTROL=1; ENABLE_APACHE=1; ENABLE_APACHE_MANAGE=1; ENABLE_RKHUNTER_MANAGE=1; ENABLE_CERTBOT=1; ENABLE_CERTBOT_MANAGE=1; ENABLE_DOCKER=1; ENABLE_TEAMSPEAK=1; ENABLE_CRON_MANAGE=1; ENABLE_PORTSENTRY_MANAGE=1; ENABLE_SERVICE_ENABLE=1; ENABLE_PACKAGE_MANAGE=1; ENABLE_PATCH_MANAGE=1; ENABLE_HOST_REBOOT=1; ENABLE_HOST_SYSTEM_UPDATE=1; ENABLE_FIREWALL_MANAGE=1; ENABLE_MAIL_SETUP=1; ENABLE_TEAMSPEAK_SETUP=1; mark_explicit SERVICE_CONTROL APACHE APACHE_MANAGE RKHUNTER_MANAGE CERTBOT CERTBOT_MANAGE DOCKER TEAMSPEAK CRON_MANAGE PORTSENTRY_MANAGE SERVICE_ENABLE PACKAGE_MANAGE PATCH_MANAGE HOST_REBOOT HOST_SYSTEM_UPDATE FIREWALL_MANAGE MAIL_SETUP TEAMSPEAK_SETUP; shift ;;
        --disable-all)                   ENABLE_SERVICE_CONTROL=0; ENABLE_APACHE=0; ENABLE_APACHE_MANAGE=0; ENABLE_RKHUNTER_MANAGE=0; ENABLE_CERTBOT=0; ENABLE_CERTBOT_MANAGE=0; ENABLE_DOCKER=0; ENABLE_TEAMSPEAK=0; ENABLE_CRON_MANAGE=0; ENABLE_PORTSENTRY_MANAGE=0; ENABLE_SERVICE_ENABLE=0; ENABLE_PACKAGE_MANAGE=0; ENABLE_PATCH_MANAGE=0; ENABLE_HOST_REBOOT=0; ENABLE_HOST_SYSTEM_UPDATE=0; ENABLE_FIREWALL_MANAGE=0; ENABLE_MAIL_SETUP=0; ENABLE_TEAMSPEAK_SETUP=0; ENABLE_DEPLOYMENT=0; MODULE_DEPLOYMENT=0; mark_explicit SERVICE_CONTROL APACHE APACHE_MANAGE RKHUNTER_MANAGE CERTBOT CERTBOT_MANAGE DOCKER TEAMSPEAK CRON_MANAGE PORTSENTRY_MANAGE SERVICE_ENABLE PACKAGE_MANAGE PATCH_MANAGE HOST_REBOOT HOST_SYSTEM_UPDATE FIREWALL_MANAGE MAIL_SETUP TEAMSPEAK_SETUP DEPLOYMENT; shift ;;
        --allow-insecure-certs) ALLOW_INSECURE_CERTS=1; shift ;;
        --module)
            case "$2" in
                pipeline-runner)     MODULE_PIPELINE_RUNNER=1 ;;
                no-pipeline-runner)  MODULE_PIPELINE_RUNNER=0 ;;
                server-management)   MODULE_SERVER_MANAGEMENT=1 ;;
                deployment)          MODULE_DEPLOYMENT=1; mark_explicit DEPLOYMENT ;;
                *) log_warn "Unknown module '$2' (expected: pipeline-runner | server-management | deployment)" ;;
            esac
            shift 2 ;;
        --web-root)   DEPLOY_WEB_ROOT="$2"; shift 2 ;;
        --no-pipeline-runner)   MODULE_PIPELINE_RUNNER=0; shift ;;
        -y|--yes)     ASSUME_YES=1; shift ;;
        -h|--help)    show_help; exit 0 ;;
        *) log_warn "Ignoring unknown argument: $1"; shift ;;
    esac
done

# Expand the server-management module to the granular elevation flags it implies.
# (--enable-* flags can still be used on their own for fine-grained control.)
if [ "$MODULE_SERVER_MANAGEMENT" -eq 1 ]; then
    ENABLE_SERVICE_CONTROL=1; ENABLE_APACHE=1; ENABLE_APACHE_MANAGE=1
    ENABLE_RKHUNTER_MANAGE=1; ENABLE_CERTBOT=1; ENABLE_DOCKER=1; ENABLE_TEAMSPEAK=1
    ENABLE_CRON_MANAGE=1; ENABLE_PORTSENTRY_MANAGE=1; ENABLE_SERVICE_ENABLE=1
    ENABLE_PACKAGE_MANAGE=1; ENABLE_MAIL_SETUP=1; ENABLE_TEAMSPEAK_SETUP=1
    mark_explicit SERVICE_CONTROL APACHE APACHE_MANAGE RKHUNTER_MANAGE CERTBOT DOCKER TEAMSPEAK         CRON_MANAGE PORTSENTRY_MANAGE SERVICE_ENABLE PACKAGE_MANAGE MAIL_SETUP TEAMSPEAK_SETUP
fi

# The deployment module is independent (not part of server-management): it provisions the deploy
# target capability. Modelled as ENABLE_DEPLOYMENT so it slots into the same provisioning/teardown,
# posture-summary, NoNewPrivileges and upgrade-preservation machinery as the other capabilities.
if [ "$MODULE_DEPLOYMENT" -eq 1 ]; then
    ENABLE_DEPLOYMENT=1
fi

# The web root the Aetheus setting of Apache serves the challenges from; nothing without that setting.
acme_alias_root() {
    [ -f "$ACME_APACHE_CONF" ] || return 0
    sed -n 's|^Alias /\.well-known/acme-challenge/ \(/.*\)/\.well-known/acme-challenge/[[:space:]]*$|\1|p' "$ACME_APACHE_CONF" | head -n 1
}

# Reads the block older installers wrote in cli.ini (INST-27d). $1 = roots: prints the web roots it names; strip: prints the
# file without it. What is taken for the block is only what those installers wrote, line for line and in a row: their two
# comment lines, or their begin and end marks, with the two settings; a carriage return ends any of them, and the begin mark may
# be glued to a last line that had no line feed. Anything else is the administrator's. A mark left alone goes too, unless a
# method is still set in the file: it then shows where to look.
read_cli_block() {
    awk -v mode="$1" '
        BEGIN {
            open = "# BEGIN aetheus-managed"; close_ = "# END aetheus-managed"
            first = "# Written by the Aetheus agent installer: a certificate requested without options renews"
            second = "# through the Aetheus ACME web root, never through the Apache plugin."
        }
        { raw[NR] = $0; sub(/\r$/, ""); text[NR] = $0 }
        END {
            for (i = 1; i <= NR; i++) {
                j = i; at = length(text[i]) - length(open) + 1; begun = 0; signed = 0; root = ""
                if (at > 0 && substr(text[i], at) == open) { begun = 1; j++ }
                if (j < NR && text[j] == first && text[j + 1] == second) { signed = 1; j += 2 }
                if (!begun && !signed) continue
                if (j <= NR && text[j] == "authenticator = webroot") j++
                if (j <= NR && text[j] ~ /^webroot-path = \//) { root = substr(text[j], 16); j++ }
                if (j <= NR && text[j] == close_) { ended = 1; j++ } else ended = 0
                if (!signed && !ended) continue
                if (mode == "roots" && root != "") print root
                for (k = i; k < j; k++) gone[k] = 1
                if (begun && at > 1) { delete gone[i]; text[i] = substr(text[i], 1, at - 1); raw[i] = text[i] (raw[i] ~ /\r$/ ? "\r" : "") }
                i = j - 1
            }
            if (mode != "strip") exit
            for (i = 1; i <= NR; i++)
                if (!(i in gone) && text[i] ~ /^[ \t]*(authenticator|webroot[-_]path)[ \t]*[=:]/) method = 1
            for (i = 1; i <= NR; i++)
                if (!(i in gone) && (method || (text[i] != open && text[i] != close_))) print raw[i]
        }' "$CERTBOT_CLI_INI"
}

# The ACME web root this server already uses: the one Apache serves, else the recorded one, else the one of the old cli.ini
# block. A run without --acme-webroot keeps it: moving to the default would leave the certificates of the agent without theirs.
# $1 = refused: prints instead those found before it that require_web_root refuses, each with its file, on one line.
acme_webroot_in_use() {
    _awu_alias="$(acme_alias_root)"
    if [ -z "$_awu_alias" ] && [ -f "$ACME_APACHE_CONF" ]; then
        # An alias written another way (quotes, a folder with another ending) is refused like a path, never missed in silence.
        _awu_alias="$(sed -n 's|^[[:space:]]*Alias[[:space:]][[:space:]]*"\{0,1\}/\.well-known/acme-challenge/\{0,1\}"\{0,1\}[[:space:]][[:space:]]*||p' "$ACME_APACHE_CONF" | head -n 1)"
    fi
    _awu_recorded=""
    if [ -f "$CERTBOT_WEBROOTS_FILE" ]; then _awu_recorded="$(head -n 1 "$CERTBOT_WEBROOTS_FILE")"; fi
    _awu_block=""
    if [ -f "$CERTBOT_CLI_INI" ]; then _awu_block="$(read_cli_block roots | tail -n 1)"; fi
    _awu_refused=""
    _awu_last=""
    for _awu_from in "$ACME_APACHE_CONF" "$CERTBOT_WEBROOTS_FILE" "$CERTBOT_CLI_INI"; do
        case "$_awu_from" in
            "$ACME_APACHE_CONF") _awu_root="$_awu_alias" ;;
            "$CERTBOT_WEBROOTS_FILE") _awu_root="$_awu_recorded" ;;
            *) _awu_root="$_awu_block" ;;
        esac
        # In a subshell: require_web_root ends the run on a path it refuses, which here is only passed over.
        if ( require_web_root "$_awu_root" ) >/dev/null 2>&1; then
            [ "${1:-}" = refused ] || printf '%s' "$_awu_root"
            break
        fi
        # The first web root of all, in the work dir of the agent, is Aetheus's own: leaving it is what every update does.
        case "$_awu_root" in ""|"$_awu_last"|"$WORK_DIR/acme-webroot") continue ;; esac
        _awu_last="$_awu_root"
        _awu_refused="${_awu_refused:+$_awu_refused, }$_awu_root ($_awu_from)"
    done
    [ "${1:-}" != refused ] || printf '%s' "$_awu_refused" | LC_ALL=C tr '\000-\037\177' '[?*]'
}

# R-249: the ACME web root the certbot and mail-manage helper templates receive, quoted, as #{ACME_WEBROOT_QUOTED}#.
ACME_WEBROOT_REFUSED=""
if [ -z "$ACME_WEBROOT_OVERRIDE" ]; then
    ACME_WEBROOT_REFUSED="$(acme_webroot_in_use refused)"
    ACME_WEBROOT_OVERRIDE="$(acme_webroot_in_use)"
fi
ACME_WEBROOT="${ACME_WEBROOT_OVERRIDE:-/var/www/aetheus-acme}"

# =============================================================================
# Helper functions
# =============================================================================

# Notes one line in $INSTALL_RECORD_FILE, once.
record_added() {
    grep -qxF -- "$1" "$INSTALL_RECORD_FILE" 2>/dev/null && return 0
    printf '%s\n' "$1" >> "$INSTALL_RECORD_FILE"
    chown root:root "$INSTALL_RECORD_FILE"
    chmod 644 "$INSTALL_RECORD_FILE"
}

folder_is_recorded() {
    [ -f "$INSTALL_RECORD_FILE" ] && grep -qxF -- "folder $1" "$INSTALL_RECORD_FILE"
}

# mkdir -p for folders the host may already have: each one that had to be created is recorded.
make_host_folder() {
    for _mhf_path in "$@"; do
        _mhf_new=""
        _mhf_up="$_mhf_path"
        while [ ! -d "$_mhf_up" ]; do
            _mhf_new="$_mhf_new $_mhf_up"
            _mhf_up="$(dirname "$_mhf_up")"
        done
        mkdir -p "$_mhf_path" || return 1
        # The paths are this script's own or passed require_web_root: none holds a space.
        for _mhf_up in $_mhf_new; do record_added "folder $_mhf_up"; done
    done
}

# Removes the folder $1 when nothing is left in it and no certificate renews through it (certbot refuses a web root that does not
# exist, even one that is always empty); otherwise keeps it and says why. Never a failure: an uninstall goes on.
remove_folder_if_empty() {
    [ -d "$1" ] && [ ! -L "$1" ] || return 0
    _rfe_names="$(certificates_of_webroot "$1" | tr '\n' ' ')"
    if [ -n "$_rfe_names" ]; then
        log_warn "  Kept, because these certificates renew through it: $1 (${_rfe_names% })."
        return 0
    fi
    _rfe_left="$(ls -Aq "$1" | head -n 10 | tr '\n' ' ')"
    if [ -n "$_rfe_left" ]; then
        log_warn "  Kept: $1, which still holds: ${_rfe_left% }"
    elif ! _rfe_error="$(rmdir "$1" 2>&1)"; then
        log_warn "  Kept: $1, empty but not removable: $_rfe_error"
    fi
}

# Erases the folder $1 with all it holds. A mount point is emptied and stays; anything else left is a failure.
erase_folder() {
    if rm -rf "${1:?}"; then return 0; fi
    [ -d "$1" ] && [ -z "$(ls -A "$1")" ] || return 1
    log_warn "  Kept: $1, emptied but not removable (a mount point)."
}

# The folders make_host_folder creates for this installer, and those above them: the only ones an uninstall removes from the
# record. A web root given with --web-root elsewhere than below /var/www is named, never removed.
is_installer_folder() {
    case "$1" in
        *..*|*/|/var/www/*/*) return 1 ;;
        /var/www|/var/www/?*|/etc/needrestart|"$NEEDRESTART_CONF_DIR"|/etc/apache2|/etc/cron.d|/root/snap) return 0 ;;
        /etc/letsencrypt|/etc/letsencrypt/renewal-hooks|/etc/letsencrypt/renewal-hooks/deploy|/var/lib/letsencrypt|/var/log/letsencrypt) return 0 ;;
    esac
    return 1
}

# --purge: takes back the folders this installer created outside its own, the deepest first, and names what it leaves.
remove_recorded_additions() {
    if [ -f "$INSTALL_RECORD_FILE" ]; then
        sed -n 's/^folder //p' "$INSTALL_RECORD_FILE" | LC_ALL=C sort -r | while IFS= read -r _rra_folder; do
            if is_installer_folder "$_rra_folder"; then
                remove_folder_if_empty "$_rra_folder"
            elif [ -d "$_rra_folder" ]; then
                log_warn "  Kept: $_rra_folder, recorded as created by this installer but not one of its usual folders. Remove it by hand if nothing uses it."
            fi
        done
        _rra_packages="$(sed -n 's/^package //p' "$INSTALL_RECORD_FILE" | tr '\n' ' ')"
        _rra_modules="$(sed -n 's/^apache-module //p' "$INSTALL_RECORD_FILE" | tr '\n' ' ')"
        if [ -n "$_rra_packages" ]; then
            log_info "  Kept: the packages this installer added, which something else may use now: ${_rra_packages% }"
        fi
        if [ -n "$_rra_modules" ]; then
            log_info "  Kept: the Apache modules this installer enabled, which a site may use now: ${_rra_modules% }"
        fi
    fi
    if ! grep -qx complete "$INSTALL_RECORD_FILE" 2>/dev/null; then
        log_info "  This agent was first installed by a version that kept no record: the packages, Apache modules and folders that version added are not known, and stay."
    fi
    rm -f "$INSTALL_RECORD_FILE"
}

# Stop the service if it runs; returns 0 always (idempotent). An update does only that: the service stays enabled, so that
# the agent comes back at the next boot when the update fails, or when the machine reboots in the middle of it.
stop_service() {
    if systemctl list-unit-files 2>/dev/null | grep -q "^${SERVICE_NAME}\.service"; then
        if systemctl is-active --quiet "$SERVICE_NAME" 2>/dev/null; then
            log_info "  Stopping ${SERVICE_NAME}..."
            systemctl stop "$SERVICE_NAME" || log_warn "  Failed to stop ${SERVICE_NAME}"
        fi
    fi
}

# Stop and disable the service if it exists, before its unit is removed; returns 0 always (idempotent).
stop_and_disable_service() {
    stop_service
    if systemctl list-unit-files 2>/dev/null | grep -q "^${SERVICE_NAME}\.service"; then
        if systemctl is-enabled --quiet "$SERVICE_NAME" 2>/dev/null; then
            log_info "  Disabling ${SERVICE_NAME}..."
            systemctl disable "$SERVICE_NAME" 2>/dev/null || log_warn "  Failed to disable ${SERVICE_NAME}"
        fi
    fi
}

# Remove the systemd unit file and reload daemon; returns 0 always.
remove_systemd_unit() {
    if [ -f "$SYSTEMD_UNIT_PATH" ]; then
        log_info "  Removing systemd unit..."
        rm -f "$SYSTEMD_UNIT_PATH"
        systemctl daemon-reload
        # Only a unit systemd still holds as failed has a state to clear.
        if systemctl is-failed --quiet "$SERVICE_NAME"; then
            systemctl reset-failed "$SERVICE_NAME"
        fi
    fi
}

# Prints the URL root pinned in $AGENT_UPDATE_URL_FILE, or nothing when the file is missing, is not
# root's alone (another owner, group or other write, a symbolic link) or does not hold one plain URL of
# the scheme the update supervisor accepts.
pinned_update_server_url() {
    [ -f "$AGENT_UPDATE_URL_FILE" ] || return 0
    [ -z "$(paths_others_can_change "$AGENT_UPDATE_URL_FILE" 2>/dev/null)" ] || return 0
    _puu_url="$(head -n 1 "$AGENT_UPDATE_URL_FILE" | tr -d '\r')"
    if update_server_url_valid "$_puu_url"; then
        printf '%s\n' "$_puu_url"
    fi
}

# Whether $1 is one plain URL the root update supervisor may download from: HTTPS, or plain HTTP only to
# this host's loopback (http://localhost, http://127.0.0.1 or http://[::1], then an optional :port and an
# optional /path, nothing else: http://localhost.evil.com or http://127.0.0.1.nip.io is another host).
# The same function, word for word, is in install-agent-linux.sh and agent-posture-upgrade (test-enforced).
update_server_url_valid() {
    case "$1" in
        *[!]A-Za-z0-9.:/_~%[-]*) return 1 ;;
        https://?*) return 0 ;;
        http://*) ;;
        *) return 1 ;;
    esac
    _usuv_rest="${1#http://}"
    case "$_usuv_rest" in
        localhost|localhost[:/]*) _usuv_rest="${_usuv_rest#localhost}" ;;
        127.0.0.1|127.0.0.1[:/]*) _usuv_rest="${_usuv_rest#127.0.0.1}" ;;
        "[::1]"|"[::1]"[:/]*) _usuv_rest="${_usuv_rest#"[::1]"}" ;;
        *) return 1 ;;
    esac
    case "$_usuv_rest" in
        :*)
            _usuv_rest="${_usuv_rest#:}"
            _usuv_port="${_usuv_rest%%/*}"
            case "$_usuv_port" in ''|*[!0-9]*) return 1 ;; esac
            _usuv_rest="${_usuv_rest#"$_usuv_port"}"
            ;;
    esac
    case "$_usuv_rest" in ''|/*) return 0 ;; esac
    return 1
}

# Sets UPDATE_SERVER_URL, the URL the root update supervisor downloads every release from, for an
# upgrade or a supervisor bootstrap. The agent account writes appsettings.json, and the supervisor runs
# as root what it downloads: the agent's ServerUrl ($1) must never repoint it, not even once. So an
# operator's --server-url wins, else the URL root already pinned is kept as it is; a host where root
# never pinned one (no file yet) is refused until the operator gives --server-url (no trust on first
# use), and the refusal prints the command. A file that exists but is not root's alone is refused:
# nothing it holds is trusted.
resolve_update_server_url() {
    _rusu_agent_url="$1"
    UPDATE_SERVER_URL=""
    if [ -n "$SERVER_URL" ]; then
        if ! update_server_url_valid "$SERVER_URL"; then
            log_error "--server-url must be one plain HTTPS URL (HTTP only for loopback); nothing was changed."
            return 1
        fi
        UPDATE_SERVER_URL="$SERVER_URL"
        log_info "Pinning the update URL given by --server-url: $UPDATE_SERVER_URL"
        return 0
    fi
    if [ -e "$AGENT_UPDATE_URL_FILE" ] || [ -L "$AGENT_UPDATE_URL_FILE" ]; then
        UPDATE_SERVER_URL="$(pinned_update_server_url)"
        if [ -z "$UPDATE_SERVER_URL" ]; then
            log_error "$AGENT_UPDATE_URL_FILE is not root's alone or holds no valid URL; nothing was changed."
            log_error "Run again with --server-url <API URL of your Aetheus server> to pin the update URL."
            return 1
        fi
        if [ "${_rusu_agent_url%/}" != "${UPDATE_SERVER_URL%/}" ]; then
            log_warn "The agent's ServerUrl ($_rusu_agent_url) differs from the pinned update URL; keeping $UPDATE_SERVER_URL."
            log_warn "To move the updates to another server, run this upgrade with --server-url <URL>."
        fi
        return 0
    fi
    log_error "No update URL pinned yet ($AGENT_UPDATE_URL_FILE): the agent's ServerUrl is never trusted for it; nothing was changed."
    log_error "Run again with the API URL of your Aetheus server (the one in the enrolment command), plus your other options:"
    log_error "  sudo sh install-agent-linux.sh --$MODE --server-url <API URL of your Aetheus server>"
    if update_server_url_valid "$_rusu_agent_url"; then
        log_error "The agent's appsettings.json says $_rusu_agent_url: use it only once you have checked it is yours."
    fi
    return 1
}

install_agent_update_supervisor() {
    _update_server_url="$1"
    if ! update_server_url_valid "$_update_server_url"; then
        log_error "Agent update supervisor requires one plain HTTPS URL (HTTP is allowed only for loopback)."
        return 1
    fi

    install -d -m 755 "$AETHEUS_HELPER_DIR"
    printf '%s\n' "$_update_server_url" > "$AGENT_UPDATE_URL_FILE"
    chown root:root "$AGENT_UPDATE_URL_FILE"
    chmod 600 "$AGENT_UPDATE_URL_FILE"

    render_host_config agent-update/agent-posture-upgrade "$AGENT_UPDATE_WORKER_PATH.tmp.$$"
    mv "$AGENT_UPDATE_WORKER_PATH.tmp.$$" "$AGENT_UPDATE_WORKER_PATH"
    chown root:root "$AGENT_UPDATE_WORKER_PATH"
    chmod 755 "$AGENT_UPDATE_WORKER_PATH"

    render_host_config agent-update/aetheus-agent-upgrade.service "$AGENT_UPDATE_SERVICE_PATH.tmp.$$"
    mv "$AGENT_UPDATE_SERVICE_PATH.tmp.$$" "$AGENT_UPDATE_SERVICE_PATH"

    render_host_config agent-update/aetheus-agent-upgrade.path "$AGENT_UPDATE_PATH_PATH.tmp.$$"
    mv "$AGENT_UPDATE_PATH_PATH.tmp.$$" "$AGENT_UPDATE_PATH_PATH"
    chown root:root "$AGENT_UPDATE_SERVICE_PATH" "$AGENT_UPDATE_PATH_PATH"
    chmod 644 "$AGENT_UPDATE_SERVICE_PATH" "$AGENT_UPDATE_PATH_PATH"
    printf '%s\n' "$AGENT_POSTURE_VERSION" > "$AGENT_POSTURE_VERSION_FILE"
    chown root:root "$AGENT_POSTURE_VERSION_FILE"
    chmod 644 "$AGENT_POSTURE_VERSION_FILE"
    systemctl daemon-reload
    systemctl enable --now aetheus-agent-upgrade.path
}

# Revoke Docker membership when disabling the capability only for the dedicated account or when a
# root-owned marker proves the installer added it; otherwise report the shared account's
# root-equivalent access without changing membership. See
# docs/retrospectives/RET-001-erreurs-pipelines-aetheus.md.
docker_group_added_by_installer() {
    [ -f "$DOCKER_GROUP_MARKER_FILE" ] && [ "$(cat "$DOCKER_GROUP_MARKER_FILE" 2>/dev/null)" = "$AGENT_USER" ]
}

record_docker_group_added() {
    printf '%s\n' "$AGENT_USER" > "$DOCKER_GROUP_MARKER_FILE"
    chown root:root "$DOCKER_GROUP_MARKER_FILE"
    chmod 644 "$DOCKER_GROUP_MARKER_FILE"
}

revoke_docker_group() {
    is_explicit DOCKER || return 0
    if ! id -nG "$AGENT_USER" 2>/dev/null | tr ' ' '\n' | grep -qx docker; then
        rm -f "$DOCKER_GROUP_MARKER_FILE"
        return 0
    fi
    if docker_group_added_by_installer; then
        log_info "  Removing $AGENT_USER from the docker group (docker disabled; membership added by this installer)..."
        if ! gpasswd -d "$AGENT_USER" docker >/dev/null; then
            log_error "  Could not remove $AGENT_USER from the docker group: the agent keeps docker access."
            return 1
        fi
        rm -f "$DOCKER_GROUP_MARKER_FILE"
        return 0
    fi
    # getent exit 2 = no such account (empty entry, handled below); any other failure is real. This function
    # runs on the left of `||` (set -e is off in it), so that failure is returned explicitly.
    _agent_status=0
    _agent_entry="$(getent passwd "$AGENT_USER")" || _agent_status=$?
    if [ "$_agent_status" -ne 0 ] && [ "$_agent_status" -ne 2 ]; then
        log_error "  Could not read the account $AGENT_USER (getent exit $_agent_status): docker group membership left as it is."
        return 1
    fi
    _agent_home="$(printf '%s' "$_agent_entry" | cut -d: -f6)"
    _agent_shell="$(printf '%s' "$_agent_entry" | cut -d: -f7)"
    case "$_agent_shell" in
        /bin/false|/usr/sbin/nologin|/sbin/nologin|/usr/bin/false) _agent_dedicated=1 ;;
        *) _agent_dedicated=0 ;;
    esac
    # No marker: the membership predates the marker or was not added by this installer. A dedicated
    # account (the one this installer creates) is still cleaned, as an installer from before the marker
    # added it; a shared account keeps it and the agent reports the root-equivalent posture.
    if [ "$_agent_home" != "$WORK_DIR" ] || [ "$_agent_dedicated" -ne 1 ]; then
        log_warn "  $AGENT_USER is in the docker group, which this installer did not add, and is not the dedicated agent account (home '$_agent_home', shell '$_agent_shell'): membership left as it is (root-equivalent; the server page shows it). Remove it by hand if that is intended."
        return 0
    fi
    log_info "  Removing $AGENT_USER from the docker group (docker disabled)..."
    if ! gpasswd -d "$AGENT_USER" docker >/dev/null; then
        log_error "  Could not remove $AGENT_USER from the docker group: the agent keeps docker access."
        return 1
    fi
}

ensure_docker_group() {
    # Opt-in only (--enable-docker). Docker-group membership is ~= root, so it is
    # not granted by default. DockerCollector needs it for `docker ps -a` etc.
    if [ "$ENABLE_DOCKER" -ne 1 ]; then
        # A failed removal is logged and shown in the posture summary; it does not abort an upgrade
        # half-way through.
        revoke_docker_group || log_warn "  Docker group revocation incomplete (see the posture summary); the upgrade goes on."
        return 0
    fi
    if ! getent group docker >/dev/null 2>&1; then
        log_info "  Docker group not found - skipping (install Docker to enable container collection)"
        return 0
    fi
    if id -nG "$AGENT_USER" 2>/dev/null | tr ' ' '\n' | grep -qx docker; then
        # An existing marker is kept; a membership found without one was not added here and is never
        # claimed, so a later --disable-docker or --purge cannot take it from a shared account.
        log_info "  $AGENT_USER already in docker group"
    else
        log_info "  Adding $AGENT_USER to docker group..."
        if usermod -aG docker "$AGENT_USER"; then
            record_docker_group_added
        else
            log_warn "  Failed to add to docker group (non-fatal)"
        fi
    fi
    # Container deploys (pipeline `type: deploy` with a compose file → `docker compose up -d --wait`)
    # need the Compose v2 plugin. The Ubuntu docker.io package has no compose plugin; Ubuntu ships it
    # separately as docker-compose-v2. Best-effort + idempotent (only when `docker compose` is missing).
    if ! docker compose version >/dev/null 2>&1; then
        log_info "  Installing Docker Compose v2 plugin (docker-compose-v2) for container deploys..."
        install_package docker-compose-v2 || log_warn "  Could not install docker-compose-v2 - container deploys (compose) will not work until it is present."
    fi
}

# The TeamSpeak marker is valid only for the agent account it was written for. teamspeak_marker_has
# answers for one record line ("group-added", "dir-created", "state=enabled", "state=disabled").
teamspeak_marker_has() {
    [ -f "$TEAMSPEAK_MARKER_FILE" ] && grep -qx "user=$AGENT_USER" "$TEAMSPEAK_MARKER_FILE" 2>/dev/null \
        && grep -qx "$1" "$TEAMSPEAK_MARKER_FILE" 2>/dev/null
}

# write_teamspeak_marker <state> <group-added 0|1> <dir-created 0|1>
write_teamspeak_marker() {
    {
        printf 'user=%s\n' "$AGENT_USER"
        printf 'state=%s\n' "$1"
        [ "$2" -ne 1 ] || printf 'group-added\n'
        [ "$3" -ne 1 ] || printf 'dir-created\n'
    } > "$TEAMSPEAK_MARKER_FILE"
    chown root:root "$TEAMSPEAK_MARKER_FILE"
    chmod 644 "$TEAMSPEAK_MARKER_FILE"
}

# --disable-teamspeak (R-19): undo only what the marker says this installer did, then record
# state=disabled so the next upgrade does not read the leftover group or directory as a request to
# re-enable. What was found in place is kept and reported.
revoke_teamspeak_access() {
    is_explicit TEAMSPEAK || return 0
    _ts_dir="$INSTALL_DIR/teamspeak"
    _ts_member=0
    if id -nG "$AGENT_USER" 2>/dev/null | tr ' ' '\n' | grep -qx teamspeak; then
        _ts_member=1
    fi
    if [ "$_ts_member" -eq 0 ] && [ ! -d "$_ts_dir" ] && [ ! -f "$TEAMSPEAK_MARKER_FILE" ]; then
        return 0
    fi
    _ts_dir_kept=0
    if [ "$_ts_member" -eq 1 ]; then
        if teamspeak_marker_has group-added; then
            log_info "  Removing $AGENT_USER from the teamspeak group (TeamSpeak access disabled; membership added by this installer)..."
            if ! gpasswd -d "$AGENT_USER" teamspeak >/dev/null; then
                log_error "  Could not remove $AGENT_USER from the teamspeak group: the agent keeps that membership."
                return 1
            fi
        else
            log_warn "  $AGENT_USER is in the teamspeak group, which this installer did not add: membership left as it is. Remove it by hand if that is intended."
        fi
    fi
    if [ -d "$_ts_dir" ]; then
        if teamspeak_marker_has dir-created && [ -n "$INSTALL_DIR" ] && take_dir_back "$_ts_dir"; then
            log_info "  Removing the TeamSpeak credentials directory $_ts_dir (created by this installer)..."
            for _ts_entry in "$_ts_dir"/* "$_ts_dir"/.[!.]*; do
                [ -e "$_ts_entry" ] || [ -L "$_ts_entry" ] || continue
                log_info "    deleting $_ts_entry"
                rm -f -- "$_ts_entry" || log_warn "    could not delete $_ts_entry"
            done
            if ! rmdir "$_ts_dir"; then
                _ts_dir_kept=1
                chown -h "$AGENT_USER" "$_ts_dir"
                log_warn "  $_ts_dir still holds entries this installer cannot delete (subdirectories): left in place."
            fi
        else
            _ts_dir_kept=1
            log_warn "  $_ts_dir was not created by this installer (no record, or a link): left in place."
        fi
    fi
    # The marker keeps the record of what stays, so a later run can still tell it apart.
    # (a membership kept here was never recorded, so only the directory can still be claimed).
    _ts_dir_rec=0
    if [ "$_ts_dir_kept" -eq 1 ] && teamspeak_marker_has dir-created; then
        _ts_dir_rec=1
    fi
    write_teamspeak_marker disabled 0 "$_ts_dir_rec"
}

ensure_teamspeak_access() {
    # Opt-in only (--enable-teamspeak / --module server-management). Grants no sudo.
    # Detection of a running TeamSpeak works WITHOUT this (pidof + default query port 10011);
    # this only (a) lets the collector read ts3server.ini for a NON-default query port by joining
    # the 'teamspeak' group, and (b) scaffolds the agent-local credentials dir so the operator can
    # drop the serveradmin ServerQuery password the typed ServerQuery operation (S-TECH-87) needs.
    if [ "$ENABLE_TEAMSPEAK" -ne 1 ]; then
        revoke_teamspeak_access || log_warn "  TeamSpeak access revocation incomplete (see the posture summary); the upgrade goes on."
        return 0
    fi

    # What this installer added earlier stays recorded; a disabled record claims nothing.
    _ts_group_rec=0; _ts_dir_rec=0
    if teamspeak_marker_has state=enabled; then
        teamspeak_marker_has group-added && _ts_group_rec=1
        teamspeak_marker_has dir-created && _ts_dir_rec=1
    fi

    if getent group teamspeak >/dev/null 2>&1; then
        if id -nG "$AGENT_USER" 2>/dev/null | tr ' ' '\n' | grep -qx teamspeak; then
            log_info "  $AGENT_USER already in teamspeak group"
        else
            log_info "  Adding $AGENT_USER to teamspeak group (read ts3server.ini for query port)..."
            if usermod -aG teamspeak "$AGENT_USER"; then
                _ts_group_rec=1
            else
                log_warn "  Failed to add to teamspeak group (non-fatal)"
            fi
        fi
    else
        log_info "  No 'teamspeak' group found - skipping group membership (default port 10011 still works)"
    fi

    # Scaffold the agent-local credentials dir (inside INSTALL_DIR, owned by the agent, 0700).
    _ts_dir="$INSTALL_DIR/teamspeak"
    _ts_cred="$_ts_dir/query-credentials"
    if [ ! -e "$_ts_dir" ] && [ ! -L "$_ts_dir" ]; then
        if as_agent mkdir "$_ts_dir"; then
            _ts_dir_rec=1
        fi
    fi
    write_teamspeak_marker enabled "$_ts_group_rec" "$_ts_dir_rec"
    if ! take_dir_back "$_ts_dir"; then
        log_warn "  $_ts_dir is not a folder of $AGENT_USER (a link?): left as it is. Remove it, then run this again to use ServerQuery actions."
        return 0
    fi
    chmod 700 "$_ts_dir"
    _ts_cred_set=0
    if is_plain_file "$_ts_cred" && [ -s "$_ts_cred" ]; then
        _ts_cred_set=1
        chmod 600 "$_ts_cred"
        chown -h "$AGENT_USER:$AGENT_GROUP" "$_ts_cred"
    fi
    chown -h "$AGENT_USER:$AGENT_GROUP" "$_ts_dir"
    if [ "$_ts_cred_set" -eq 1 ]; then
        log_info "  TeamSpeak query credential present."
    elif [ "${TEAMSPEAK_NAMED:-0}" -eq 1 ]; then
        # TeamSpeak access was asked for by name (--enable-teamspeak, --enable-teamspeak-setup), not only through a module: the missing credential is a gap to close.
        log_warn "  TeamSpeak ServerQuery credential missing - drop the serveradmin password into:"
        log_warn "    $_ts_cred   (then: chown $AGENT_USER $_ts_cred; chmod 600 it)"
        log_warn "  Until then, TeamSpeak ServerQuery actions will report a missing-credential error."
    else
        log_info "  TeamSpeak ServerQuery credential not set (optional): to use ServerQuery actions, drop the serveradmin password into $_ts_cred (then: chown $AGENT_USER $_ts_cred; chmod 600 it)."
    fi
}

# Minimal JSON string escaper (backslash + double-quote) for values written into
# appsettings.json. Defeats config-structure injection from operator-supplied
# URL/token/name containing " or \.
json_escape() {
    printf '%s' "$1" | sed -e 's/\\/\\\\/g' -e 's/"/\\"/g'
}

# The machine identity the agent will enroll with (MachineIdentity.cs of Aetheus.Agent.Core: same key, same normalization).
# Prints nothing when this host has none or openssl is missing.
machine_id_hash() {
    _mih_raw=""
    for _mih_file in /etc/machine-id /var/lib/dbus/machine-id; do
        [ -r "$_mih_file" ] || continue
        _mih_raw="$(tr -d '[:space:]' < "$_mih_file" | tr '[:upper:]' '[:lower:]')"
        [ -z "$_mih_raw" ] || break
    done
    if [ -z "$_mih_raw" ] || ! command -v openssl >/dev/null 2>&1; then return 0; fi
    printf '%s' "$_mih_raw" | openssl dgst -sha256 -hmac "Aetheus.MachineIdentity.v1" | sed 's/.*[ =]//'
}

# INST-27: asks the server whether this token would install this machine, before anything of the agent already here is
# stopped or removed. The token is not consumed. It goes through standard input: never on a command line, never in a message.
# Without a machine identity only the token is asked about, because the hostname alone cannot tell which server this is.
# Returns 1 with the reason and what to do when the installation would be refused.
check_registration_token() {
    if ! command -v curl >/dev/null 2>&1; then
        log_warn "curl not available - the registration token is not checked before the installation."
        return 0
    fi
    _crt_machine=""
    _crt_hash="$(machine_id_hash)"
    if [ -n "$_crt_hash" ]; then
        _crt_machine=",\"hostname\":\"$(json_escape "$AGENT_NAME")\",\"machineIdHash\":\"$_crt_hash\""
    fi
    _crt_answer="$(printf '{"registrationToken":"%s"%s}' "$(json_escape "$REG_TOKEN")" "$_crt_machine" \
        | curl -s ${CURL_K:-} --max-time 15 -H 'Content-Type: application/json' --data-binary @- -w '\n%{http_code}' \
            "${SERVER_URL%/}/api/auth/registration-token-check")" || _crt_answer="000"
    _crt_status="$(printf '%s\n' "$_crt_answer" | tail -n 1)"
    _crt_code="$(printf '%s\n' "$_crt_answer" | sed -n 's/.*"code":"\([A-Za-z]*\)".*/\1/p' | head -n 1)"
    case "$_crt_status" in
        204)
            log_info "The server accepts this registration token for this machine."
            return 0 ;;
        404|405)
            log_info "This server does not check a token beforehand (older version): it will be checked at the enrollment."
            return 0 ;;
    esac
    case "$_crt_code" in
        RegistrationTokenUsed)
            log_error "This registration token was already used: a token installs one agent only."
            log_error "  Open the \"add an agent\" page again: it makes a new token. Then run its command." ;;
        RegistrationTokenExpired)
            log_error "This registration token has expired."
            log_error "  Open the \"add an agent\" page again: it makes a new token. Then run its command." ;;
        RegistrationTokenUnknown)
            log_error "This server does not know this registration token."
            log_error "  Copy it again in full from the \"add an agent\" page, and check that $SERVER_URL is the server that made it." ;;
        ServerActiveInAnotherOrganization)
            log_error "This machine is still an active server of another organization."
            log_error "  Retire that server, or have an administrator move it, then run this command again. This token stays usable." ;;
        *)
            if [ "$_crt_status" = 429 ]; then
                log_error "Too many installation attempts from this address: wait one minute, then run this command again."
            else
                log_error "The server did not confirm this registration token (HTTP ${_crt_status:-none}). Run this command again in a moment."
            fi ;;
    esac
    log_error "Nothing was changed on this machine: an agent already installed keeps running as it was."
    return 1
}

# Drives the "Last update" field shown on the agent detail page. Stamped on every fresh
# install AND every --upgrade so the UI always reflects the most recent binary swap.
# Format: ISO-8601 UTC ("2026-05-21T14:33:07Z"). Owned by $AGENT_USER (the agent reads it
# at startup) and written by it, mode 644 so the marker is readable even if the agent is later
# moved to a different account. Safe to call when $WORK_DIR doesn't exist yet - we create it.
write_installed_at_marker() {
    if ! id "$AGENT_USER" >/dev/null 2>&1; then
        log_warn "  User $AGENT_USER missing: install timestamp not recorded."
        return 0
    fi
    if [ ! -d "$WORK_DIR" ]; then
        mkdir -p "$WORK_DIR"
        chown "$AGENT_USER:$AGENT_GROUP" "$WORK_DIR"
    fi
    _iat_now="$(date -u +"%Y-%m-%dT%H:%M:%SZ")"
    if printf '%s\n' "$_iat_now" | write_as_agent "$WORK_DIR/.installed-at" 644; then
        log_info "  Recorded install timestamp: $_iat_now"
    else
        log_warn "  Could not record the install timestamp in $WORK_DIR/.installed-at (what is there is not a file?)."
    fi
}

# Refresh the apt package index exactly once per run. A freshly-imaged box (the blank
# VPS-sim, or a cloud image whose /var/lib/apt/lists was never populated) ships no package
# index, so `apt-get install` would fail to locate git/sshpass/acl/dotnet. Best-effort: a
# failed refresh falls back to whatever cached index exists (a warning, not fatal).
# Set to 1 by grant_sudoers_read_acls when a hash-derived capability was requested but setfacl
# (the `acl` package) could not be made available, meaning the sudo grant IS installed but the
# non-root agent cannot read the drop-in to hash it, so the capability reports OFF in the UI.
# Surfaced loudly in print_posture_summary so a `-y` operator can't miss it (the exact symptom that
# made "everything enabled" silently yield package-manage = unavailable on the live box).
ACL_GRANT_DEGRADED=0

APT_UPDATED=0
ensure_apt_updated() {
    if [ "$APT_UPDATED" -eq 1 ]; then
        return 0
    fi
    APT_UPDATED=1
    if command -v apt-get >/dev/null 2>&1; then
        log_info "  Refreshing apt package index..."
        apt-get update >/dev/null 2>&1 || log_warn "  apt-get update failed (continuing with cached index)."
    fi
}

# Whether the package manager already has the package $1.
package_is_installed() {
    if command -v dpkg-query >/dev/null 2>&1; then
        [ "$(dpkg-query -W -f '${db:Status-Status}' "$1" 2>/dev/null)" = installed ]
    else
        command -v rpm >/dev/null 2>&1 && rpm -q "$1" >/dev/null 2>&1
    fi
}

# Install a system package by name via the detected package manager.
# Args: $1 = package name. Returns 0 on success, 1 on failure.
install_package() {
    _ip_pkg="$1"
    _ip_known=0
    if package_is_installed "$_ip_pkg"; then _ip_known=1; fi
    _ip_done=0
    if command -v apt-get >/dev/null 2>&1; then
        ensure_apt_updated
        apt-get install -y "$_ip_pkg" >/dev/null 2>&1 && _ip_done=1
    elif command -v yum >/dev/null 2>&1; then
        yum install -y "$_ip_pkg" >/dev/null 2>&1 && _ip_done=1
    fi
    if [ "$_ip_done" -eq 1 ]; then
        log_info "  '$_ip_pkg' installed."
        [ "$_ip_known" -eq 1 ] || record_added "package $_ip_pkg"
        return 0
    fi
    log_warn "  Failed to install '$_ip_pkg'."
    return 1
}

# Ask user confirmation and install a package if missing.
# Args: $1 = command to check, $2 = package name, $3 = reason description.
# Respects ASSUME_YES. Returns 0 if command available after, 1 otherwise.
ask_install_package() {
    _aip_cmd="$1"; _aip_pkg="$2"; _aip_reason="$3"
    if command -v "$_aip_cmd" >/dev/null 2>&1; then
        return 0
    fi
    if [ "$ASSUME_YES" -eq 1 ]; then
        log_info "  Installing '$_aip_pkg' ($ASSUME_YES mode)..."
        install_package "$_aip_pkg"
        return $?
    fi
    printf "  '%s' is not installed (%s). Install it? [Y/n] " "$_aip_pkg" "$_aip_reason"
    read _aip_answer
    case "$_aip_answer" in
        [nN]*) log_info "  Skipping '$_aip_pkg'."; return 1 ;;
        *) install_package "$_aip_pkg"; return $? ;;
    esac
}

# Ask user confirmation and install a package if a shared library is missing.
# Args: $1 = soname to look up in the linker cache, $2 = apt package, $3 = yum package,
# $4 = reason description. Respects ASSUME_YES. Returns 0 if the library is present after.
ask_install_library() {
    _ail_soname="$1"; _ail_reason="$4"
    _ail_pkg="$2"
    if ! command -v apt-get >/dev/null 2>&1; then
        _ail_pkg="$3"
    fi
    if ldconfig -p 2>/dev/null | grep -Fq "$_ail_soname"; then
        return 0
    fi
    if [ "$ASSUME_YES" -eq 1 ]; then
        log_info "  Installing '$_ail_pkg' (assume-yes mode)..."
    else
        printf "  '%s' is not installed (%s). Install it? [Y/n] " "$_ail_pkg" "$_ail_reason"
        read _ail_answer
        case "$_ail_answer" in
            [nN]*) log_info "  Skipping '$_ail_pkg'."; return 1 ;;
        esac
    fi
    install_package "$_ail_pkg" || return 1
    ldconfig -p 2>/dev/null | grep -Fq "$_ail_soname"
}

# Install the host tools the pipeline-runner module needs. Language SDKs are resolved
# from the repository lock manifest and run inside immutable OCI images.
# No elevation is granted here - these are ordinary packages the agent invokes as
# its own unprivileged user when executing pipeline steps.
ensure_pipeline_runner_packages() {
    log_info "Pipeline-runner module: ensuring build/deploy toolchain..."
    ask_install_package "git" "git" "required to clone pipeline repositories" \
        || log_warn "  git unavailable: pipelines that clone a repository fail on this host."
    ask_install_package "sshpass" "sshpass" "used by SSH-based pipeline deployments" \
        || log_warn "  sshpass unavailable: SSH-based pipeline deployments fail on this host."
    # S-FEAT-BLDX: buildx is the modern (non-legacy) docker build backend. Best-effort: on a box without
    # the plugin, docker build still works via the legacy builder, so a missing plugin never blocks install.
    # It is a plugin of the docker command, not a command of its own, and of no use without Docker (INST-27b).
    if ! command -v docker >/dev/null 2>&1; then
        log_info "  Docker is not installed on this server: docker-buildx-plugin is not needed."
    elif ! docker buildx version >/dev/null 2>&1; then
        ask_install_package "docker-buildx" "docker-buildx-plugin" "used for BuildKit / multi-platform container builds" \
            || log_warn "  docker-buildx unavailable: docker build falls back to the legacy builder."
    fi
    # The .NET SDK the pipelines download runs on this host, and its wasm-tools workload links the
    # frontend with the Node.js bundled in the Emscripten pack. That Node.js needs libatomic.so.1, which
    # a minimal Ubuntu image does not ship: the frontend publish then dies with "error while loading
    # shared libraries: libatomic.so.1" (local mirror CI run 1272). An unprivileged pipeline cannot
    # install it, so the runner module does.
    ask_install_library "libatomic.so.1" "libatomic1" "libatomic" "needed by the Node.js of the .NET wasm-tools workload" \
        || log_warn "  libatomic.so.1 unavailable: a frontend publish with the wasm-tools workload fails on this host."
}

# The deployment module also owns explicit, verified database restores during a release rollback.
# Install client-only tools: no database server or daemon is added to the host. These commands run as
# the unprivileged agent and authenticate with task-scoped protected environment variables.
ensure_backup_restore_packages() {
    log_info "Deployment module: ensuring database backup/restore clients..."
    if command -v apt-get >/dev/null 2>&1; then
        ask_install_package "pg_restore" "postgresql-client" "required for verified PostgreSQL backup restore" \
            || log_warn "  pg_restore unavailable: a verified PostgreSQL restore fails on this host."
        ask_install_package "mysql" "default-mysql-client" "required for verified MySQL backup restore" \
            || log_warn "  mysql client unavailable: a verified MySQL restore fails on this host."
    elif command -v yum >/dev/null 2>&1; then
        ask_install_package "pg_restore" "postgresql" "required for verified PostgreSQL backup restore" \
            || log_warn "  pg_restore unavailable: a verified PostgreSQL restore fails on this host."
        ask_install_package "mysql" "mysql" "required for verified MySQL backup restore" \
            || log_warn "  mysql client unavailable: a verified MySQL restore fails on this host."
    fi
}

# Install optional dependencies before the main setup begins.
ensure_optional_packages() {
    if [ "$MODULE_PIPELINE_RUNNER" -eq 1 ]; then
        ensure_pipeline_runner_packages
    fi
    if [ "$ENABLE_DEPLOYMENT" -eq 1 ]; then
        ensure_backup_restore_packages
    fi
    _eop_need_acl=0
    # ACL is needed for the Apache/Certbot read trees AND for granting the agent read access to the
    # sudoers drop-ins it hashes each heartbeat to self-report its capabilities (package-manage,
    # deployment, …). So require it whenever ANY elevation that writes a sudoers drop-in is enabled -
    # otherwise the grant exists but the non-root agent can't read it and the capability stays OFF.
    if [ "$ENABLE_APACHE" -eq 1 ] || [ "$ENABLE_APACHE_MANAGE" -eq 1 ] || [ "$ENABLE_CERTBOT" -eq 1 ] \
        || [ "$ENABLE_SERVICE_CONTROL" -eq 1 ] || [ "$ENABLE_RKHUNTER_MANAGE" -eq 1 ] \
        || [ "$ENABLE_CRON_MANAGE" -eq 1 ] || [ "$ENABLE_PORTSENTRY_MANAGE" -eq 1 ] \
        || [ "$ENABLE_SERVICE_ENABLE" -eq 1 ] || [ "$ENABLE_PACKAGE_MANAGE" -eq 1 ] \
        || [ "$ENABLE_PATCH_MANAGE" -eq 1 ] || [ "$ENABLE_HOST_REBOOT" -eq 1 ] || [ "$ENABLE_HOST_SYSTEM_UPDATE" -eq 1 ] \
        || [ "$ENABLE_FIREWALL_MANAGE" -eq 1 ] \
        || [ "$ENABLE_MAIL_SETUP" -eq 1 ] || [ "$ENABLE_TEAMSPEAK_SETUP" -eq 1 ] || [ "$ENABLE_DEPLOYMENT" -eq 1 ]; then
        _eop_need_acl=1
    fi
    if [ "$_eop_need_acl" -eq 1 ]; then
        ask_install_package "setfacl" "acl" "required for file ACL management"
        # S-TECH-ACLB: you explicitly requested an elevation that writes a sudoers drop-in (package-manage,
        # deployment, apache/certbot, mail, teamspeak, service-control, ...). Without 'acl' the non-root
        # agent cannot read that drop-in to self-report the capability, so it would silently stay OFF. Fail
        # hard here instead of degrading in silence - the operator asked for the capability, so a missing
        # setfacl is a hard error, not a best-effort skip.
        if ! command -v setfacl >/dev/null 2>&1; then
            log_error "'acl' (setfacl) is required for the elevation you requested but could not be installed. Run 'apt-get install -y acl' then re-run, or drop the elevation flags."
            exit 1
        fi
    else
        # Not required by an elevation, but the read-only SSH configuration grant (aetheus-agent-read-grant)
        # is an ACL: without setfacl it is skipped and the SSH card shows those files as unknown.
        ask_install_package "setfacl" "acl" "lets the agent read the SSH configuration it monitors" \
            || log_warn "  setfacl unavailable: the agent will not be able to read the SSH files that need an ACL (the SSH card shows them as unknown)."
    fi
}

# Ensure the ICU runtime is present. The self-contained .NET agent does NOT bundle ICU, so a bare
# Ubuntu/Debian image (the blank VPS-sim, or a minimal cloud image) makes the runtime FailFast at
# startup ("Couldn't find a valid ICU package") - which the pre-start probe then misreports as a
# backend-connectivity failure. Mandatory regardless of capability modules: without ICU the agent
# never boots. Package installation remains best-effort; the runtime probe stays the hard gate.
ensure_icu() {
    if command -v ldconfig >/dev/null 2>&1 && ldconfig -p 2>/dev/null | grep -Eq 'libicuuc|libicui18n'; then
        log_info "  ICU runtime already present."
        return 0
    fi
    log_info "Ensuring ICU runtime (required by the .NET agent)..."
    if command -v apt-get >/dev/null 2>&1; then
        ensure_apt_updated
        # Debian/Ubuntu ship no unversioned 'libicu' runtime package - pick the highest libicuNN.
        _icu_pkg="$(apt-cache --names-only search '^libicu[0-9][0-9]*$' 2>/dev/null | awk '{print $1}' | sort -V | tail -n1)"
        if [ -n "$_icu_pkg" ] && apt-get install -y "$_icu_pkg" >/dev/null 2>&1; then
            record_added "package $_icu_pkg"
            log_info "  ICU runtime installed ($_icu_pkg)."
            return 0
        fi
    elif command -v yum >/dev/null 2>&1; then
        # RHEL/CentOS/Fedora provide the unversioned 'libicu'.
        if yum install -y libicu >/dev/null 2>&1; then
            record_added "package libicu"
            log_info "  ICU runtime installed (libicu)."
            return 0
        fi
    fi
    log_warn "  Could not install ICU automatically - the agent may FailFast at startup."
    log_warn "  Install it manually (e.g. 'apt-get install libicu74') or publish with InvariantGlobalization."
    return 1
}

# Grants the agent account $2 (rX, rwX) on everything below $1 and, by default, on what appears there later. The folders
# are granted after what they hold, deepest first, and one the agent account already owns is left out with its content,
# so nothing is granted through a name the agent can change. Files with several names are left out too.
grant_agent_tree() {
    _gat_list="$(mktemp)" || return 1
    _gat_status=0
    # One step at a time: a pipeline would hide a list that is not whole.
    { find -H "$1" -type d \( -user "$AGENT_USER" -o -perm -o+w \) -prune -o -type f -links 1 -print0 > "$_gat_list" \
        && xargs -0r setfacl -m "u:$AGENT_USER:$2" -- < "$_gat_list" \
        && find -H "$1" -type d \( -user "$AGENT_USER" -o -perm -o+w \) -prune -o -type d -print0 > "$_gat_list" \
        && LC_ALL=C sort -rz -o "$_gat_list" "$_gat_list" \
        && xargs -0r setfacl -m "u:$AGENT_USER:$2,d:u:$AGENT_USER:$2" -- < "$_gat_list"; } || _gat_status=1
    rm -f -- "$_gat_list"
    return "$_gat_status"
}

# Lowers the agent's write on the Apache sites directories to read while root works on what they hold. The caller, or
# apply_read_acls at the end, gives it back.
withdraw_apache_sites_write() {
    for _was_dir in /etc/apache2/sites-available /etc/apache2/sites-enabled; do
        [ -d "$_was_dir" ] || continue
        getfacl -p "$_was_dir" 2>/dev/null | grep -q "^user:$AGENT_USER:.w" || continue
        setfacl -m "u:$AGENT_USER:rx" "$_was_dir" || return 1
    done
}

# Grant the agent READ-ONLY access to a config tree via POSIX ACL - no sudo, no
# group, no root execution. Falls back to a clear warning if setfacl is absent.
# Args: $1 = human label, $2.. = directories.
grant_read_acl() {
    _gra_label="$1"; shift
    if ! command -v setfacl >/dev/null 2>&1; then
        log_warn "  setfacl not available - skipping ACL for ${_gra_label}."
        return 0
    fi
    for _gra_dir in "$@"; do
        [ -d "$_gra_dir" ] || continue
        log_info "  Granting $AGENT_USER read access to $_gra_dir (${_gra_label})..."
        # What the agent account put there itself (a folder in the Apache sites) is never walked by root.
        if [ -n "$(find -H "$_gra_dir" \( -type d \( -user "$AGENT_USER" -o -perm -o+w \) -o -type f -links +1 \) -print -quit)" ]; then
            grant_agent_tree "$_gra_dir" rX \
                || log_warn "  setfacl failed on $_gra_dir (non-fatal)"
            continue
        fi
        # rX = read + dir-traverse only; default ACL so new files inherit it.
        setfacl -R  -m "u:$AGENT_USER:rX" "$_gra_dir" 2>/dev/null \
            || log_warn "  setfacl failed on $_gra_dir (non-fatal)"
        setfacl -R -d -m "u:$AGENT_USER:rX" "$_gra_dir" 2>/dev/null \
            || log_warn "  default ACL failed on $_gra_dir (non-fatal: new files there are not readable by the agent)"
    done
}

# Take back what grant_read_acl (or another agent grant) gave: the agent user's access entries and, on
# directories, its default entries, recursively. Only the "u:$AGENT_USER" entries are named, so the
# entries of other users and groups, the owners and the base permission bits stay as they are (setfacl
# recomputes the mask from the entries left). A path that does not exist, or whose top carries no entry
# for the agent (the option was never enabled, or already revoked), is left untouched: idempotent.
# Args: $1 = human label, $2.. = paths (directories or files).
revoke_agent_acl() {
    _raa_label="$1"; shift
    if ! command -v setfacl >/dev/null 2>&1 || ! command -v getfacl >/dev/null 2>&1; then
        return 0
    fi
    for _raa_path in "$@"; do
        [ -e "$_raa_path" ] || continue
        getfacl -p "$_raa_path" 2>/dev/null | grep -q "user:$AGENT_USER:" || continue
        log_info "  Removing $AGENT_USER ACL entries from $_raa_path (${_raa_label})..."
        _raa_bare="$(mktemp)"
        only_agent_acls "$_raa_path" > "$_raa_bare"
        setfacl -R -x "u:$AGENT_USER" "$_raa_path" 2>/dev/null \
            || log_warn "  setfacl could not remove the $AGENT_USER entries on $_raa_path"
        if [ -d "$_raa_path" ]; then
            setfacl -R -d -x "u:$AGENT_USER" "$_raa_path" 2>/dev/null \
                || log_warn "  setfacl could not remove the $AGENT_USER default entries on $_raa_path"
        fi
        clear_bare_acls "$_raa_path" "$_raa_bare"
        rm -f "$_raa_bare"
    done
}

# setfacl adds a mask to each path it names a user on, and to each folder default entries that then take the place of the
# umask for what is created there. Removing the user leaves both. Lists the paths below $1 whose only named entries are the
# agent's: without it their ACL says nothing more than their mode. A name getfacl has to escape is left out, and keeps them.
only_agent_acls() {
    getfacl -Rps "$1" 2>/dev/null | awk -v agent="user:$AGENT_USER:" '
        function flush() { if (path != "" && ours && !others && index(path, "\\") == 0) print path }
        /^# file: / { flush(); path = substr($0, 9); ours = 0; others = 0; next }
        /^#/ || /^$/ { next }
        {
            entry = $0; sub(/^default:/, "", entry)
            if (index(entry, agent) == 1) ours = 1
            else if (entry ~ /^(user|group):[^:]/) others = 1
        }
        END { flush() }' | LC_ALL=C sort
}

# Turns the paths of the list $2 back into plain modes, once the agent's entries below $1 are gone. Only what the agent
# account can no longer replace: nothing it owns, and no file with several names.
clear_bare_acls() {
    [ -s "$2" ] || return 0
    _cba_newline='
'
    find -H "$1" -name "*$_cba_newline*" -prune -o -type d \( -user "$AGENT_USER" -o -perm -o+w \) -prune \
        -o \( -type d -o -type f -links 1 \) ! -user "$AGENT_USER" -print | LC_ALL=C sort > "$2.safe"
    LC_ALL=C comm -12 "$2" "$2.safe" | xargs -r -d '\n' setfacl -b -- \
        || log_warn "  setfacl could not clear what the $AGENT_USER entries left on $1"
    rm -f "$2.safe"
}

# Every ACL the installer may have granted to the agent user, taken back before --purge deletes the
# account (an entry left behind names a numeric uid that the next account created with it inherits).
revoke_agent_acls() {
    revoke_agent_acl "Apache introspection" /etc/apache2 /etc/httpd
    revoke_agent_acl "Apache logs" /var/log/apache2 /var/log/httpd
    revoke_agent_acl "Certbot introspection" /etc/letsencrypt
    revoke_agent_acl "RKHunter log" /var/log/rkhunter.log
    revoke_agent_acl "static web root" "$DEPLOY_WEB_ROOT"
}

# The sticky bit on the Apache sites directories (set by --enable-apache-manage) is recorded only when this
# installer is the one setting it: a directory found already sticky (an administrator's choice, or an older
# installer that kept no record) is never claimed, so the revocation below cannot strip a bit it did not set.
dir_is_sticky() {
    [ -k "$1" ]
}

record_apache_sticky() {
    grep -qxF "$1" "$APACHE_STICKY_MARKER_FILE" 2>/dev/null && return 0
    printf '%s\n' "$1" >> "$APACHE_STICKY_MARKER_FILE"
    chown root:root "$APACHE_STICKY_MARKER_FILE"
    chmod 644 "$APACHE_STICKY_MARKER_FILE"
}

# --disable-apache-manage (and --purge): undo what --enable-apache-manage set up on the Apache sites
# directories beyond its sudoers drop-in and helpers, and nothing else.
#   - the agent's write ACL entry on sites-available / sites-enabled: lowered to the read entry the Apache
#     introspection grants when that introspection stays enabled, removed otherwise (entries of other users
#     and groups are not named);
#   - the sticky bit, only on a directory the marker records (set by this installer); an unrecorded sticky
#     bit is kept and reported;
#   - the vhosts carrying the "# Managed by Aetheus" marker that the agent owns (and their sites-enabled
#     link), given back to root:root, the owner Debian gives every file of /etc/apache2. A vhost someone
#     else owns is left as it is.
# Missing directories and files are skipped; a second run finds nothing to undo: idempotent.
revoke_apache_manage() {
    for _ram_dir in /etc/apache2/sites-available /etc/apache2/sites-enabled; do
        [ -d "$_ram_dir" ] || continue
        if command -v setfacl >/dev/null 2>&1 && command -v getfacl >/dev/null 2>&1 \
            && getfacl -p "$_ram_dir" 2>/dev/null | grep -q "^user:$AGENT_USER:.w"; then
            if [ "${ENABLE_APACHE:-0}" -eq 1 ]; then
                log_info "  Lowering the $AGENT_USER write ACL on $_ram_dir to read (Apache introspection stays)..."
                setfacl -m "u:$AGENT_USER:rx" "$_ram_dir" 2>/dev/null \
                    || log_warn "  setfacl could not lower the $AGENT_USER entry on $_ram_dir"
            else
                log_info "  Removing the $AGENT_USER write ACL on $_ram_dir..."
                setfacl -x "u:$AGENT_USER" "$_ram_dir" 2>/dev/null \
                    || log_warn "  setfacl could not remove the $AGENT_USER entry on $_ram_dir"
            fi
        fi
        if grep -qxF "$_ram_dir" "$APACHE_STICKY_MARKER_FILE" 2>/dev/null; then
            if dir_is_sticky "$_ram_dir"; then
                log_info "  Clearing the sticky bit Aetheus set on $_ram_dir..."
                chmod -t "$_ram_dir"
            fi
            # grep exit 1 = no other directory left in the marker: an empty marker, not an error.
            grep -vxF "$_ram_dir" "$APACHE_STICKY_MARKER_FILE" > "$APACHE_STICKY_MARKER_FILE.new" || [ $? -eq 1 ]
            mv "$APACHE_STICKY_MARKER_FILE.new" "$APACHE_STICKY_MARKER_FILE"
        elif dir_is_sticky "$_ram_dir"; then
            log_warn "  Keeping the sticky bit on $_ram_dir: no record shows Aetheus set it (clear it with 'chmod -t $_ram_dir' if it did)."
        fi
    done
    if [ -f "$APACHE_STICKY_MARKER_FILE" ] && [ ! -s "$APACHE_STICKY_MARKER_FILE" ]; then
        rm -f "$APACHE_STICKY_MARKER_FILE"
    fi
    for _ram_vhost in /etc/apache2/sites-available/*.conf; do
        is_plain_file "$_ram_vhost" || continue
        head -n 1 "$_ram_vhost" | grep -Fq '# Managed by Aetheus' || continue
        if [ "$(stat -c %U "$_ram_vhost" 2>/dev/null)" = "$AGENT_USER" ]; then
            log_info "  Giving $_ram_vhost back to root:root..."
            chown -h root:root "$_ram_vhost"
        fi
        _ram_link="/etc/apache2/sites-enabled/$(basename "$_ram_vhost")"
        if [ -L "$_ram_link" ] && [ "$(stat -c %U "$_ram_link" 2>/dev/null)" = "$AGENT_USER" ]; then
            chown -h root:root "$_ram_link"
        fi
    done
}

apply_read_acls() {
    if [ "$ENABLE_APACHE" -eq 1 ] && ! withdraw_apache_sites_write; then
        log_warn "  setfacl could not lower the $AGENT_USER write on the Apache sites: its read access is left as it was."
    elif [ "$ENABLE_APACHE" -eq 1 ]; then
        grant_read_acl "Apache introspection" /etc/apache2 /etc/httpd
        # R-19: the log tab tails error.log/access.log, which Debian keeps in a root:adm 0750 directory
        # (0640 files) and RHEL in a root 0700 one. The same read-only ACL (r on the files, traverse+list
        # on the directory, default entry so the files logrotate creates inherit it) on these two Apache
        # directories only: never the adm group, which reads every log of the host.
        grant_read_acl "Apache logs" /var/log/apache2 /var/log/httpd
    else
        # --disable-apache-introspection: the read ACL goes, so the next upgrade derives it as disabled.
        revoke_agent_acl "Apache introspection" /etc/apache2 /etc/httpd
        revoke_agent_acl "Apache logs" /var/log/apache2 /var/log/httpd
    fi
    if [ "$ENABLE_CERTBOT" -eq 1 ]; then
        grant_read_acl "Certbot introspection" /etc/letsencrypt
    else
        revoke_agent_acl "Certbot introspection" /etc/letsencrypt
    fi
    # The recursive read-only grant above (rX on all of /etc/apache2) would remove the directory
    # write ACL installed for Apache management. Re-assert directory rwx LAST, but never install a
    # default write ACL on new entries. Sticky directories prevent the agent from unlinking or
    # replacing root-owned/shared-host vhosts while still allowing it to manage files it owns.
    if [ "$ENABLE_APACHE_MANAGE" -eq 1 ] && command -v setfacl >/dev/null 2>&1; then
        for d in /etc/apache2/sites-available /etc/apache2/sites-enabled; do
            if [ -d "$d" ]; then
                setfacl -m "u:$AGENT_USER:rwx" "$d" 2>/dev/null \
                    || log_warn "  setfacl failed on $d: the agent cannot manage its vhosts there."
                setfacl -x "d:u:$AGENT_USER" "$d" 2>/dev/null \
                    || log_warn "  could not drop the default ACL of $AGENT_USER on $d."
                if ! dir_is_sticky "$d"; then
                    chmod +t "$d"
                    record_apache_sticky "$d"
                fi
            fi
        done
    fi
}

# Derive unchanged capabilities from the installed host posture so upgrades neither widen nor drop
# operator-selected privileges; explicit flags retain precedence for their own capability. See
# docs/retrospectives/RET-001-erreurs-pipelines-aetheus.md.
preserve() {
    is_explicit "$1" && return 0
    eval "ENABLE_$1=1"
    [ -z "${2:-}" ] || log_info "  Preserving existing $2."
}
derive_existing_posture() {
    if [ -f "$SUDOERS_FILE" ]; then
        preserve SERVICE_CONTROL "service-control sudoers rule"
    fi
    if [ -f "$APACHE_MANAGE_SUDOERS_FILE" ]; then
        preserve APACHE_MANAGE "Apache-manage sudoers rule"
        preserve APACHE  # implies the read ACL too
    fi
    if [ -f "$RKHUNTER_MANAGE_SUDOERS_FILE" ]; then
        preserve RKHUNTER_MANAGE "RKHunter-manage sudoers rule"
    fi
    # certbot-manage was historically absent from this derivation, so every reinstall
    # silently revoked it via apply_sudoers and the production HTTPS issuance broke.
    if [ -f "$CERTBOT_MANAGE_SUDOERS_FILE" ]; then
        preserve CERTBOT_MANAGE "Certbot-manage sudoers rule"
        preserve CERTBOT        # implies the read ACL
        preserve APACHE_MANAGE  # certbot-manage drives apache2ctl through the helper
        preserve APACHE
    fi
    if [ -f "$CRON_MANAGE_SUDOERS_FILE" ]; then
        preserve CRON_MANAGE "cron-manage sudoers rule"
    fi
    if [ -f "$PORTSENTRY_MANAGE_SUDOERS_FILE" ]; then
        preserve PORTSENTRY_MANAGE "portsentry-manage sudoers rule"
    fi
    if [ -f "$SERVICE_ENABLE_SUDOERS_FILE" ]; then
        preserve SERVICE_ENABLE "service-enable sudoers rule"
    fi
    if [ -f "$PACKAGE_MANAGE_SUDOERS_FILE" ]; then
        preserve PACKAGE_MANAGE "package-manage sudoers rule"
    fi
    if [ -f "$PATCH_MANAGE_SUDOERS_FILE" ]; then
        preserve PATCH_MANAGE "patch-manage sudoers rule"
    fi
    if [ -f "$REBOOT_MANAGE_SUDOERS_FILE" ]; then
        preserve HOST_REBOOT "host-reboot sudoers rule"
    fi
    if [ -f "$SYSTEM_UPDATE_SUDOERS_FILE" ]; then
        preserve HOST_SYSTEM_UPDATE "host-system-update sudoers rule"
    fi
    if [ -f "$FIREWALL_MANAGE_SUDOERS_FILE" ]; then
        preserve FIREWALL_MANAGE "firewall-manage sudoers rule"
    fi
    if [ -f "$MAIL_MANAGE_SUDOERS_FILE" ]; then
        preserve MAIL_SETUP "mail-setup sudoers rule"
    fi
    if [ -f "$TEAMSPEAK_SETUP_SUDOERS_FILE" ]; then
        preserve TEAMSPEAK_SETUP "teamspeak-setup sudoers rule"
    fi
    if [ -f "$DEPLOY_MANAGE_SUDOERS_FILE" ]; then
        preserve DEPLOYMENT "deployment-module sudoers rule"
    fi
    if command -v getfacl >/dev/null 2>&1; then
        if getfacl -p /etc/apache2 2>/dev/null | grep -q "user:$AGENT_USER:"; then
            preserve APACHE "Apache read ACL"
        fi
        if getfacl -p /etc/letsencrypt 2>/dev/null | grep -q "user:$AGENT_USER:"; then
            preserve CERTBOT "Certbot read ACL"
        fi
    fi
    if id -nG "$AGENT_USER" 2>/dev/null | tr ' ' '\n' | grep -qx docker; then
        preserve DOCKER "docker-group membership"
    fi
    # TeamSpeak (R-19): the marker is the state. state=disabled (left by --disable-teamspeak) keeps the
    # capability off even while a group membership or directory found in place remains; state=enabled
    # keeps it on. Hosts installed before the marker existed have no marker and keep TEAMSPEAK=1 when the
    # group membership (or the credentials directory) exists, as before; their first upgrade writes the marker.
    if teamspeak_marker_has state=enabled; then
        preserve TEAMSPEAK "TeamSpeak access provisioning"
    elif ! teamspeak_marker_has state=disabled; then
        if id -nG "$AGENT_USER" 2>/dev/null | tr ' ' '\n' | grep -qx teamspeak || [ -d "$INSTALL_DIR/teamspeak" ]; then
            preserve TEAMSPEAK "TeamSpeak access provisioning"
        fi
    fi
    # Managing Apache or Certbot reads the trees it manages, and the manage sudoers drop-in is itself the
    # witness of the introspection on the next upgrade: a --disable-*-introspection that keeps the manage
    # capability keeps the read ACL too, said out loud, instead of revoking a grant the next upgrade restores.
    if [ "$ENABLE_APACHE_MANAGE" -eq 1 ] && [ "$ENABLE_APACHE" -eq 0 ]; then
        log_warn "  Apache management stays enabled and needs the Apache read ACL: keeping the Apache introspection (add --disable-apache-manage to remove both)."
        ENABLE_APACHE=1
    fi
    if [ "$ENABLE_CERTBOT_MANAGE" -eq 1 ] && [ "$ENABLE_CERTBOT" -eq 0 ]; then
        log_warn "  Certbot management stays enabled and needs the Certbot read ACL: keeping the Certbot introspection (add --disable-certbot-manage to remove both)."
        ENABLE_CERTBOT=1
    fi
}

# Names, through the log function $1 and after the word $2, the data in WORK_DIR that is not the agent's own.
report_application_data() {
    while IFS='|' read -r _rad_name _rad_what; do
        if [ -e "$WORK_DIR/$_rad_name" ] || [ -L "$WORK_DIR/$_rad_name" ]; then
            "$1" "  $2 $WORK_DIR/$_rad_name ($_rad_what)."
        fi
    done <<'DATA'
backups|backup archives
.deployments|deployed applications and the data they share with their containers
docker-compose|Compose stacks started from Aetheus, with the files beside them
deploy|releases and secrets of deployed applications
projects|state of the projects' deployments
DATA
}

# Removes, before a reinstall, the states of the previous agent. WORK_DIR is also the HOME of the agent account: backups
# (BackupConstants.BaseDir), the data of delivered applications (~/.deployments, docker-compose/, deploy/, projects/) and
# whatever a pipeline put there live beside them. So this is a closed list, each entry with the code that writes it again,
# and everything it does not name stays. A new state of the agent is added here only when a reinstall must not find it.
# Two known states are left on purpose: w/, the run workspaces, which RunWorkspaceReaper sweeps when the agent starts, and
# .agent-last-reboot.json (RebootOccurrenceJournal), which stops a planned reboot from being run twice.
# It runs with the agent account's rights: a file another account wrote below, a container's, stays and is reported, and
# rm removes a link, never what it points to.
purge_agent_work_dir() {
    [ -d "$WORK_DIR" ] || return 0
    [ -n "$(ls -A "$WORK_DIR" 2>/dev/null)" ] || return 0
    log_info "  Removing the previous agent's own states from $WORK_DIR..."
    # In order: enrolment (EnrollmentService), its encryption keys (LinuxCredentialProtector), install date
    # (write_installed_at_marker), exits (AgentExitJournal), interrupted maintenance (DockerStorageMaintenanceService),
    # updates (AgentSelfUpdateOperationExecutor, AgentUpdateRecoveryState, agent-posture-upgrade), reports not sent under
    # the former enrolment (DeploymentBuildRefusalOutbox), then what interrupted steps left (ContainerRunExecutor,
    # ScannerOperationExecutor, AiRunOperationExecutor).
    for _entry in \
        "$WORK_DIR/.credentials" "$WORK_DIR"/.credentials.corrupt-* "$WORK_DIR/.enrollment-state" \
        "$WORK_DIR/keys" \
        "$WORK_DIR/.installed-at" \
        "$WORK_DIR/.agent-running.json" "$WORK_DIR/.agent-last-exit.json" \
        "$WORK_DIR/.docker-maintenance-pending" \
        "$WORK_DIR/.agent-update" "$WORK_DIR/.agent-update-pending" "$WORK_DIR"/.agent-posture-upgrade-* \
        "$WORK_DIR/outbox" \
        "$WORK_DIR/cw" "$WORK_DIR/container-state" "$WORK_DIR/scans" "$WORK_DIR/ai-temp"; do
        [ -e "$_entry" ] || [ -L "$_entry" ] || continue
        as_agent rm -rf -- "$_entry" || log_warn "  Could not remove all of $_entry (see above); remove it by hand."
    done
    # preserve_production_environment has just copied this one out, or found the same content there. Left behind, it would
    # stop a later reinstall as a conflict once the secrets have changed.
    if [ -f "$LEGACY_PRODUCTION_ENV_FILE" ] && [ ! -L "${LEGACY_PRODUCTION_ENV_FILE%/*}" ]; then
        as_agent rm -f -- "$LEGACY_PRODUCTION_ENV_FILE" || log_warn "  Could not remove $LEGACY_PRODUCTION_ENV_FILE; remove it by hand."
    fi
    report_application_data log_info "Keeping"
    log_info "  Keeping everything else in $WORK_DIR that is not a state of the agent."
}

# Removes, in a reinstall, the key files the agents from before $WORK_DIR/keys left in INSTALL_DIR: the new agent would take
# them for its own (LinuxCredentialProtector, MigrateLegacyMaterial). They are worth something only with the credentials
# they protect, so they stay as long as purge_agent_work_dir could not erase those. An update never comes here: there the
# agent still needs them.
purge_former_agent_keys() {
    # Never through a link: without the agent account, root runs the command itself.
    [ -d "$INSTALL_DIR/data/keys" ] && [ ! -L "$INSTALL_DIR/data" ] || return 0
    for _pfk_entry in "$WORK_DIR/.credentials" "$WORK_DIR"/.credentials.corrupt-*; do
        if [ -e "$_pfk_entry" ] || [ -L "$_pfk_entry" ]; then
            log_warn "  $_pfk_entry is still there: keeping $INSTALL_DIR/data/keys, which may protect it."
            return 0
        fi
    done
    log_info "  Removing the previous agent's keys from $INSTALL_DIR/data/keys..."
    as_agent rm -rf -- "$INSTALL_DIR/data/keys" || log_warn "  Could not remove all of $INSTALL_DIR/data/keys (see above); remove it by hand."
}

# Excludes the agent from needrestart's automatic restarts (apt, unattended-upgrades). Written even when
# needrestart is not installed yet: needrestart reads conf.d when a later apt run brings it in, and an
# unread Perl drop-in is harmless. Rendered to a temporary file then moved, so a rerun is idempotent.
write_needrestart_exclusion() {
    log_info "Excluding the agent from needrestart automatic restarts..."
    make_host_folder "$NEEDRESTART_CONF_DIR"
    render_host_config agent/needrestart-aetheus-agent.conf "$NEEDRESTART_CONF_FILE.tmp.$$"
    chown root:root "$NEEDRESTART_CONF_FILE.tmp.$$"
    chmod 644 "$NEEDRESTART_CONF_FILE.tmp.$$"
    mv -f "$NEEDRESTART_CONF_FILE.tmp.$$" "$NEEDRESTART_CONF_FILE"
}

write_sudoers() {
    # Only ever called when --enable-service-control is active. Service start/stop
    # genuinely needs privilege and cannot be done via file ACLs, so this is the
    # single remaining sudo grant. Hardened: exact commands (no wildcards - shell
    # meta-chars would bypass the restriction), runas root only (not ALL), env
    # reset + fixed secure_path, and Docker/Apache/Certbot are NEVER added here
    # (docker = group; apache2ctl/certbot are GTFOBins root-escalation wrappers;
    #  apache/certbot use read-only ACLs instead).
    # Note on the docker.service entries below: this rule grants ONLY the systemctl start/stop/restart/status
    # lifecycle of the docker DAEMON (argv-exact, no wildcard) - NOT the docker CLI, which is the real
    # container-escape surface (`docker run -v /:/host`) and stays behind the docker group. The whole rule is
    # opt-in (written only when service-control is enabled), so the daemon-lifecycle grant is an explicit
    # choice, scoped so the agent can bounce a wedged daemon without gaining a root shell.
    log_info "Configuring narrow service-control sudoers rule..."
    render_host_config agent/sudoers.d/aetheus-agent "$SUDOERS_FILE"
    chmod 440 "$SUDOERS_FILE"
    visudo -cf "$SUDOERS_FILE" || {
        log_error "Invalid sudoers syntax"
        rm -f "$SUDOERS_FILE"
        exit 1
    }
}

# Item #6 - controlled sudo escalation for Apache manage. Strictly follows the recipe in
# docs/contracts/security.md#controlled-sudo-escalation:
#   - exact argv (no wildcards) so apache2ctl -f <arbitrary> and friends are unreachable
#   - noexec for fixed systemctl commands; a root-owned no-argument helper for configtest,
#     because apache2ctl must exec apache2 (ADR-019 compensating boundary)
#   - timestamp_timeout=0 so a concurrent process cannot inherit the sudo cache
#   - env_reset + fixed secure_path to neutralise PATH-style injection vectors
#   - one justification comment per Cmnd_Alias entry - forces manual review on extension
# The retention of the Apache logs (APACHE_LOG_RETENTION_DAYS), part of --enable-apache-manage: the logrotate
# policy of /var/log/apache2/*.log becomes the Aetheus one (daily, that many files, maxage, compressed, Apache
# reloaded gracefully after the rotation the way the distribution does it). It replaces the distribution's
# /etc/logrotate.d/apache2 in place rather than adding a second file, because logrotate refuses a log two
# policies match ("duplicate log entry", the whole run then fails): the vhost logs live in /var/log/apache2 under
# names the distribution's *.log already matches, and the vhost files of existing projects are theirs to keep.
# The distribution's file is copied once, while it is still the one in place, and put back by
# restore_apache_log_retention. Run on every install and --upgrade (an agent update from the UI included), so the
# policy follows the number above. No Debian Apache log directory (Apache not installed yet, or a RHEL layout):
# nothing is written, and it is said, so a later apt install of Apache ships its own file untouched.
install_apache_log_retention() {
    if [ ! -d "$APACHE_LOG_DIR_DEBIAN" ]; then
        log_warn "  $APACHE_LOG_DIR_DEBIAN not found: the ${APACHE_LOG_RETENTION_DAYS}-day Apache log retention is not installed (run --upgrade once Apache is installed)."
        return 0
    fi
    if [ -L "$APACHE_LOGROTATE_FILE" ]; then
        log_warn "  $APACHE_LOGROTATE_FILE is a symbolic link: the Apache log retention is not installed."
        return 0
    fi
    log_info "  Installing the ${APACHE_LOG_RETENTION_DAYS}-day retention of the Apache logs ($APACHE_LOGROTATE_FILE)..."
    mkdir -p "$(dirname "$APACHE_LOGROTATE_DISTRIBUTION_COPY")"
    if [ -f "$APACHE_LOGROTATE_FILE" ] && ! grep -Fq '# Managed by Aetheus' "$APACHE_LOGROTATE_FILE"; then
        cp "$APACHE_LOGROTATE_FILE" "$APACHE_LOGROTATE_DISTRIBUTION_COPY"
        chown root:root "$APACHE_LOGROTATE_DISTRIBUTION_COPY"
        chmod 644 "$APACHE_LOGROTATE_DISTRIBUTION_COPY"
    fi
    _ialr_new="$APACHE_LOGROTATE_DISTRIBUTION_COPY.aetheus-new"
    render_host_config apache/logrotate.d/apache2 "$_ialr_new"
    chown root:root "$_ialr_new"
    chmod 644 "$_ialr_new"
    # logrotate reads the policy before it is put in place: a policy it refuses never replaces a working one.
    if command -v logrotate >/dev/null 2>&1 && ! logrotate -d "$_ialr_new" >/dev/null 2>&1; then
        rm -f "$_ialr_new"
        log_warn "  logrotate refused the Aetheus Apache log policy: $APACHE_LOGROTATE_FILE is left as it was."
        return 0
    fi
    mv "$_ialr_new" "$APACHE_LOGROTATE_FILE"
}

# Puts the distribution's Apache logrotate policy back (--disable-apache-manage, --purge). Only a policy carrying
# the Aetheus marker is replaced; without the copy it is kept, and said, rather than leaving the logs unrotated.
restore_apache_log_retention() {
    grep -Fq '# Managed by Aetheus' "$APACHE_LOGROTATE_FILE" 2>/dev/null || return 0
    if [ -f "$APACHE_LOGROTATE_DISTRIBUTION_COPY" ]; then
        log_info "  Restoring the distribution's Apache log rotation ($APACHE_LOGROTATE_FILE)..."
        mv "$APACHE_LOGROTATE_DISTRIBUTION_COPY" "$APACHE_LOGROTATE_FILE"
    else
        log_warn "  No copy of the distribution's $APACHE_LOGROTATE_FILE: the Aetheus ${APACHE_LOG_RETENTION_DAYS}-day policy stays in place."
    fi
}

write_apache_manage_sudoers() {
    log_info "Configuring Apache-manage sudoers (item #6, ultra-strict allow-list)..."
    mkdir -p "$(dirname "$APACHE_CONFIGTEST_HELPER_PATH")"
    render_host_config apache/aetheus-apache-configtest "$APACHE_CONFIGTEST_HELPER_PATH"
    chown root:root "$APACHE_CONFIGTEST_HELPER_PATH"
    chmod 755 "$APACHE_CONFIGTEST_HELPER_PATH"

    # The blue-green switch step invokes its reload helper as `sudo -n <path>` with argv exactly one
    # element, so the three-word `systemctl reload apache2.service` grant above is unreachable from
    # it. A shell step could pass three words; a typed step has no shell. Hence this second
    # no-argument helper, on the same fixed-purpose pattern as configtest above.
    render_host_config apache/aetheus-apache-reload "$APACHE_RELOAD_HELPER_PATH"
    chown root:root "$APACHE_RELOAD_HELPER_PATH"
    chmod 755 "$APACHE_RELOAD_HELPER_PATH"

    # R-119: enable or disable a module. One fixed word on the command line, the module name on stdin,
    # re-validated by the helper, which rolls the change back when configtest or the restart fails.
    render_host_config apache/aetheus-apache-module "$APACHE_MODULE_HELPER_PATH"
    chown root:root "$APACHE_MODULE_HELPER_PATH"
    chmod 755 "$APACHE_MODULE_HELPER_PATH"

    # Read-only: prints one site file of sites-enabled or sites-available that the agent account cannot open (certbot
    # writes <site>-le-ssl.conf as root, 0600), so the project deletion can tell whether a site still uses a certificate.
    render_host_config apache/aetheus-apache-read-site "$APACHE_READ_SITE_HELPER_PATH"
    chown root:root "$APACHE_READ_SITE_HELPER_PATH"
    chmod 755 "$APACHE_READ_SITE_HELPER_PATH"

    render_host_config apache/sudoers.d/aetheus-apache "$APACHE_MANAGE_SUDOERS_FILE"
    chmod 440 "$APACHE_MANAGE_SUDOERS_FILE"
    visudo -cf "$APACHE_MANAGE_SUDOERS_FILE" || {
        log_error "Invalid Apache-manage sudoers syntax"
        rm -f "$APACHE_MANAGE_SUDOERS_FILE"
        rm -f "$APACHE_CONFIGTEST_HELPER_PATH"
        rm -f "$APACHE_MODULE_HELPER_PATH"
        rm -f "$APACHE_READ_SITE_HELPER_PATH"
        rm -f "$APACHE_RELOAD_HELPER_PATH"
        exit 1
    }

    # Directory write is needed to create vhosts and enable them with symlinks. Do NOT grant a
    # default ACL: it would make unrelated future vhosts agent-writable. Sticky-bit protection
    # prevents the agent from unlinking/replacing root-owned shared-host entries. On upgrade, take
    # ownership only of files carrying the explicit Aetheus marker so existing managed vhosts stay
    # editable without widening access to unrelated sites. The agent's write is withdrawn while root
    # looks at the files, so none can become a link in between, then granted.
    if command -v setfacl >/dev/null 2>&1; then
        if withdraw_apache_sites_write; then
            for f in /etc/apache2/sites-available/*.conf; do
                is_plain_file "$f" || continue
                if head -n 1 "$f" | grep -Fq '# Managed by Aetheus'; then
                    chmod u+rw "$f"
                    chown -h "$AGENT_USER:$AGENT_GROUP" "$f"
                    enabled="/etc/apache2/sites-enabled/$(basename "$f")"
                    [ -L "$enabled" ] && chown -h "$AGENT_USER:$AGENT_GROUP" "$enabled"
                fi
            done
        else
            log_warn "  setfacl failed on the Apache sites directories: the owner of the managed vhosts is not checked."
        fi
        for d in /etc/apache2/sites-available /etc/apache2/sites-enabled; do
            if [ -d "$d" ]; then
                setfacl -m "u:$AGENT_USER:rwx" "$d" \
                    || log_warn "  setfacl failed on $d: the agent cannot manage its vhosts there."
                setfacl -x "d:u:$AGENT_USER" "$d" 2>/dev/null \
                    || log_warn "  could not drop the default ACL of $AGENT_USER on $d."
                if ! dir_is_sticky "$d"; then
                    chmod +t "$d"
                    record_apache_sticky "$d"
                fi
                log_info "  Sticky directory ACL on $d granted to $AGENT_USER."
            fi
        done
    else
        log_warn "  setfacl not available - cannot set write ACL on Apache sites dirs."
    fi

    # The apache-proxy step renders a reverse-proxy vhost (ProxyPass), so the proxy modules must be
    # loaded; the generic project vhosts (deploy/config-templates/apache) also redirect and forward the
    # WebSocket upgrade (rewrite, proxy_wstunnel) and keep access_token out of the access log
    # (setenvif). a2enmod is idempotent; enable them at install time (configtest later confirms).
    if command -v a2enmod >/dev/null 2>&1; then
        _wam_before=" $(ls /etc/apache2/mods-enabled 2>/dev/null | tr '\n' ' ')"
        a2enmod proxy proxy_http headers rewrite proxy_wstunnel setenvif >/dev/null 2>&1 \
            && log_info "  Enabled Apache modules: proxy, proxy_http, headers, rewrite, proxy_wstunnel, setenvif." \
            || log_warn "  Could not enable Apache proxy modules (a2enmod) - reverse proxy may need them."
        for _wam_load in /etc/apache2/mods-enabled/*.load; do
            [ -L "$_wam_load" ] || continue
            _wam_name="${_wam_load##*/}"
            case "$_wam_before" in *" $_wam_name "*) ;; *) record_added "apache-module ${_wam_name%.load}" ;; esac
        done
    fi
}

# Certbot management - root-owned issue helper + NOPASSWD sudoers. certbot's argv is domain-variable
# (can't be argv-exact granted), so the helper IS the security boundary: it re-validates each domain,
# performs real ACME issuance through a dedicated webroot in production. The explicit local mode
# creates a self-signed certificate for a disposable local simulator without contacting ACME.
# Domains/email arrive via env (env_keep), never on the argv list.
write_certbot_manage() {
    log_info "Configuring certbot management: root-owned production ACME/local TLS helper + sudoers..."
    warn_refused_acme_webroot
    ensure_helper_dir
    write_certbot_helpers

    render_host_config certbot/sudoers.d/aetheus-certbot "$CERTBOT_MANAGE_SUDOERS_FILE"
    chmod 440 "$CERTBOT_MANAGE_SUDOERS_FILE"
    visudo -cf "$CERTBOT_MANAGE_SUDOERS_FILE" || {
        log_error "Invalid certbot-manage sudoers syntax"
        rm -f "$CERTBOT_MANAGE_SUDOERS_FILE"
        exit 1
    }
    write_certbot_conventions
}

# The value $1 as one word of a shell script, whatever it holds.
sh_quote() {
    printf "'%s'" "$(printf '%s' "$1" | sed "s/'/'\\\\''/g")"
}

# Says once that the ACME web root found on this server is not the one used from now on.
warn_refused_acme_webroot() {
    [ -n "$ACME_WEBROOT_REFUSED" ] || return 0
    log_warn "  The ACME web root is now $ACME_WEBROOT: the one this server used is refused, $ACME_WEBROOT_REFUSED. Only a direct child of /var/www is accepted, its name made of the characters A-Z a-z 0-9 . _ - only. The certificates of the agent move to the new one when Apache serves it and their renewal test passes; the others keep theirs. Check them with: certbot renew --dry-run"
    ACME_WEBROOT_REFUSED=""
}

write_certbot_helpers() {
    # Substitute only the host's ACME_WEBROOT and reject unresolved placeholders; require_web_root
    # bounds it to a direct child of /var/www. See
    # docs/retrospectives/RET-001-erreurs-pipelines-aetheus.md.
    ACME_WEBROOT_QUOTED="$(sh_quote "$ACME_WEBROOT")"
    render_host_config certbot/aetheus-certbot-issue "$CERTBOT_ISSUE_HELPER_PATH"
    chown root:root "$CERTBOT_ISSUE_HELPER_PATH"
    chmod 755 "$CERTBOT_ISSUE_HELPER_PATH"

    # Lifecycle helper: renew/delete/revoke a named lineage (or renew all). The cert name is the only
    # variable and is re-validated here against the SAME shape the backend/agent enforce, so a fixed
    # certbot verb runs argv-exact - certbot stays GTFOBins-forbidden as a free-form sudo target.
    render_host_config certbot/aetheus-certbot-manage "$CERTBOT_MANAGE_HELPER_PATH"
    chown root:root "$CERTBOT_MANAGE_HELPER_PATH"
    chmod 755 "$CERTBOT_MANAGE_HELPER_PATH"
}

# What the certificates the agent issues need to renew, and nothing about the others.
write_certbot_conventions() {
    make_host_folder "$(dirname "$CERTBOT_CLI_INI")" "$(dirname "$CERTBOT_APACHE_DEPLOY_HOOK")" "$ACME_WEBROOT"
    # Before the block of an older installer goes: it may be the only place that names a former web root.
    record_acme_webroots
    remove_certbot_cli_block

    # Webroot renewals do not touch Apache, so nothing reloads it: without this hook a renewed
    # certificate is only served after the next restart.
    render_host_config certbot/renewal-hooks-deploy/aetheus-apache "$CERTBOT_APACHE_DEPLOY_HOOK"
    chmod 755 "$CERTBOT_APACHE_DEPLOY_HOOK"

    # Weekly renewal rehearsal: a broken renewal surfaces weeks before the certificate expires.
    render_host_config certbot/aetheus-certbot-renewal-check.service "/etc/systemd/system/$CERTBOT_RENEWAL_CHECK_UNIT.service"
    render_host_config certbot/aetheus-certbot-renewal-check.timer "/etc/systemd/system/$CERTBOT_RENEWAL_CHECK_UNIT.timer"
    systemctl daemon-reload
    systemctl enable --now "$CERTBOT_RENEWAL_CHECK_UNIT.timer" >/dev/null 2>&1 \
        || log_warn "  Could not enable $CERTBOT_RENEWAL_CHECK_UNIT.timer."

    # The agent's own certificates follow its web root when --acme-webroot moves it. Every other one keeps its method: only the
    # "Normalize" action of the Certbot section, which asks first, converts those.
    if command -v certbot >/dev/null 2>&1; then
        if ! "$CERTBOT_MANAGE_HELPER_PATH" normalize-own; then
            log_warn "  Some certificates of the agent could not be moved to $ACME_WEBROOT - see the output above and the Certbot section."
            # What Apache serves is what renews: a move that failed is given up whole, for the next certificates too.
            _wcc_served="$(acme_alias_root)"
            if [ -z "$_wcc_served" ] || [ "$_wcc_served" = "$ACME_WEBROOT" ]; then
                :
            elif ! ( require_web_root "$_wcc_served" ) >/dev/null 2>&1; then
                log_warn "  Apache still serves $_wcc_served, which this installer refuses as a web root: the certificates that use it go on renewing, until the agent issues its next certificate, which makes Apache serve $ACME_WEBROOT instead. Run this update again before that."
            else
                log_warn "  The ACME web root stays $_wcc_served."
                ACME_WEBROOT="$_wcc_served"
                ACME_WEBROOT_OVERRIDE="$_wcc_served"
                write_certbot_helpers
                record_acme_webroots
            fi
        fi
        _wcc_roots="$(mktemp)"
        known_acme_webroots > "$_wcc_roots"
        report_acme_certificates "$_wcc_roots"
        rm -f "$_wcc_roots"
    fi
}

# Records the ACME web roots of this server, the one in use first.
record_acme_webroots() {
    mkdir -p "$CERTBOT_STATE_DIR"
    chmod 755 "$CERTBOT_STATE_DIR"
    { printf '%s\n' "$ACME_WEBROOT"; known_acme_webroots; } | awk '!seen[$0]++' > "$CERTBOT_WEBROOTS_FILE.new"
    chmod 644 "$CERTBOT_WEBROOTS_FILE.new"
    mv -f "$CERTBOT_WEBROOTS_FILE.new" "$CERTBOT_WEBROOTS_FILE"
}

# The ACME web roots this server has had, one per line: the recorded ones, the one Apache serves, the one an older installer
# wrote in its cli.ini block, the default one, and the first one of all, in the agent's work dir.
known_acme_webroots() {
    {
        if [ -f "$CERTBOT_WEBROOTS_FILE" ]; then cat "$CERTBOT_WEBROOTS_FILE"; fi
        acme_alias_root
        if [ -f "$CERTBOT_CLI_INI" ]; then read_cli_block roots; fi
        printf '%s\n' "$ACME_WEBROOT" /var/www/aetheus-acme "$WORK_DIR/acme-webroot"
    } | awk '/^\//' | LC_ALL=C sort -u
}

# Takes the block older installers wrote in cli.ini out of it (INST-27d). What the administrator wrote stays, the file too when it
# is a link; a file that held nothing else goes. Lines that cannot be told from the administrator's are left, and said.
remove_certbot_cli_block() {
    [ -e "$CERTBOT_CLI_INI" ] || return 0
    _rcb_marks='aetheus-managed|Written by the Aetheus agent installer'
    _rcb_found=0
    grep -Eq "$_rcb_marks" "$CERTBOT_CLI_INI" || _rcb_found=$?
    [ "$_rcb_found" -ne 1 ] || return 0
    _rcb_file="$(readlink -f "$CERTBOT_CLI_INI")"
    _rcb_new="$_rcb_file.aetheus-new"
    if [ "$_rcb_found" -ne 0 ] || ! cp -p "$_rcb_file" "$_rcb_new" || ! read_cli_block strip > "$_rcb_new"; then
        rm -f "$_rcb_new"
        log_warn "  $CERTBOT_CLI_INI could not be read or rewritten: left as it is. If it holds a '# BEGIN aetheus-managed' block, remove that block by hand: it applies to every certificate of this server."
        return 0
    fi
    if cmp -s "$_rcb_new" "$_rcb_file"; then
        rm -f "$_rcb_new"
    else
        if [ -s "$_rcb_new" ] || [ -L "$CERTBOT_CLI_INI" ]; then
            mv -f "$_rcb_new" "$_rcb_file"
        else
            rm -f "$_rcb_new" "$_rcb_file"
        fi
        log_info "  Removed the Aetheus block of $CERTBOT_CLI_INI: it applied to every certificate of this server."
    fi
    if [ -f "$CERTBOT_CLI_INI" ] && grep -Eq "$_rcb_marks" "$CERTBOT_CLI_INI"; then
        log_warn "  $CERTBOT_CLI_INI still holds lines of an older Aetheus installer, mixed with others in a way that does not tell whose they are: left as they are. Remove by hand its 'aetheus-managed' lines, and the 'authenticator' and 'webroot-path' lines you did not write."
    fi
}

remove_certbot_conventions() {
    if [ -f "/etc/systemd/system/$CERTBOT_RENEWAL_CHECK_UNIT.timer" ]; then
        systemctl disable --now "$CERTBOT_RENEWAL_CHECK_UNIT.timer" >/dev/null
    fi
    rm -f "/etc/systemd/system/$CERTBOT_RENEWAL_CHECK_UNIT.service" "/etc/systemd/system/$CERTBOT_RENEWAL_CHECK_UNIT.timer" \
        "/var/lib/systemd/timers/stamp-$CERTBOT_RENEWAL_CHECK_UNIT.timer"
    systemctl daemon-reload
    # The block may be the only place that names the web root of the certificates that stay.
    if [ -d "$CERTBOT_STATE_DIR" ] || { [ -f "$CERTBOT_CLI_INI" ] && [ -n "$(read_cli_block roots)" ]; }; then
        record_acme_webroots
    fi
    remove_certbot_cli_block
    # The deploy hook and the web root stay while the agent does: its certificates still renew through them. --purge
    # decides for them (purge_certbot_traces).
}

# The names of the certificates that renew through the web root $1, one per line.
certificates_of_webroot() {
    for _cow_conf in "$CERTBOT_RENEWAL_DIR"/*.conf; do
        [ -f "$_cow_conf" ] || continue
        if awk -v root="$1" '
            /^[[:space:]]*\[\[webroot_map\]\]/ { in_map = 1; next }
            /^[[:space:]]*\[/ { in_map = 0; next }
            {
                at = index($0, "="); if (at == 0) next
                key = substr($0, 1, at - 1); value = substr($0, at + 1)
                gsub(/[[:space:]]/, "", key); gsub(/^[[:space:]]+|[[:space:]]+$/, "", value)
                if (key == "authenticator" && value == "webroot") method = 1
                if (key != "webroot_path" && !in_map) next
                n = split(value, paths, /[[:space:]]*,[[:space:]]*/)
                for (i = 1; i <= n; i++) if (paths[i] == root) uses = 1
            }
            END { exit !(method && uses) }' "$_cow_conf"; then
            basename "$_cow_conf" .conf
        fi
    done
}

# Says how the certificates of the ACME web roots listed in the file $1 renew, from what is on the disk now: their own renewal
# file, the web root, what Apache serves, and cli.ini, which certbot puts above every renewal file.
report_acme_certificates() {
    _rac_served=""
    if [ -L "$ACME_APACHE_LINK" ]; then _rac_served="$(acme_alias_root)"; fi
    _rac_imposed=""
    if [ -f "$CERTBOT_CLI_INI" ]; then
        _rac_imposed="$(awk '{ sub(/\r$/, "") } /^[ \t]*(authenticator|webroot|webroot[-_](path|map)|apache|nginx|standalone|manual)[ \t]*([=: ]|$)/ { printf "%s%s", sep, $0; sep = "; " }' "$CERTBOT_CLI_INI")"
    fi
    while IFS= read -r _rac_root; do
        _rac_names="$(certificates_of_webroot "$_rac_root" | tr '\n' ' ')"
        _rac_names="${_rac_names% }"
        [ -n "$_rac_names" ] || continue
        if [ ! -d "$_rac_root" ]; then
            log_warn "  These certificates cannot renew, their web root $_rac_root does not exist: $_rac_names. Create it, or issue them again."
        elif [ -d /etc/apache2 ] && ! command -v apache2ctl >/dev/null 2>&1; then
            # The folder alone, which the unit of the agent needs, is not an Apache.
            log_warn "  These certificates renew through $_rac_root: $_rac_names. Apache is not installed here, and Aetheus sets up no other web server for them: they renew only if one of your sites (nginx, for example) serves that folder; check with: certbot renew --dry-run"
        elif [ -d /etc/apache2 ] && [ "$_rac_served" != "$_rac_root" ]; then
            log_warn "  These certificates renew through $_rac_root, which the Aetheus setting of Apache does not serve: $_rac_names. They renew only if one of your sites serves it; check with: certbot renew --dry-run"
        elif [ -z "$_rac_imposed" ]; then
            log_info "  These certificates renew through $_rac_root: $_rac_names."
        fi
    done < "$1"
    if [ -n "$_rac_imposed" ]; then
        log_warn "  $CERTBOT_CLI_INI sets a renewal method that certbot applies to every certificate of this server, whatever its own: $_rac_imposed. Check them with: certbot renew --dry-run"
    fi
}

# --purge: what certificate management wrote on this server. A certificate that renews through an Aetheus web root keeps what
# its renewal needs (the folder, the Apache setting that serves it, the reload after a renewal), and the output says so: its
# method is in its own renewal file, so it goes on renewing without the agent. Runs once the agent's write access on the Apache
# sites is taken back.
purge_certbot_traces() {
    _pct_roots="$(mktemp)"
    known_acme_webroots > "$_pct_roots"
    remove_certbot_conventions
    _pct_needed=0
    while IFS= read -r _pct_root; do
        _pct_names="$(certificates_of_webroot "$_pct_root" | tr '\n' ' ')"
        [ -n "$_pct_names" ] || continue
        case "$_pct_root" in
            "$WORK_DIR"/*) log_warn "  These certificates renew through $_pct_root, which this uninstall erases: ${_pct_names% }. Issue them again before they expire." ;;
            *)
                _pct_needed=1
                # A recorded folder is kept, and said, with the others of the record.
                folder_is_recorded "$_pct_root" || remove_folder_if_empty "$_pct_root" ;;
        esac
    done < "$_pct_roots"

    if [ "$_pct_needed" -eq 1 ]; then
        for _pct_path in "$ACME_APACHE_CONF" "$CERTBOT_APACHE_DEPLOY_HOOK"; do
            [ ! -f "$_pct_path" ] || log_warn "  Kept, for the same certificates: $_pct_path"
        done
        awk -v erased="$WORK_DIR/" 'index($0, erased) != 1' "$_pct_roots" > "$_pct_roots.kept"
        report_acme_certificates "$_pct_roots.kept"
        rm -f "$_pct_roots.kept"
        log_warn "  Once these certificates are deleted, or renew another way, what is kept for them can be removed by hand."
    else
        rm -f "$CERTBOT_APACHE_DEPLOY_HOOK"
        remove_acme_apache_settings
        while IFS= read -r _pct_root; do
            # A web root that was there before the agent is not its to remove.
            [ "$_pct_root" = /var/www/aetheus-acme ] || folder_is_recorded "$_pct_root" || continue
            for _pct_path in "$_pct_root/.well-known/acme-challenge" "$_pct_root/.well-known" "$_pct_root"; do
                remove_folder_if_empty "$_pct_path"
            done
        done < "$_pct_roots"
    fi
    rm -f "$_pct_roots"

    if [ -d "$CERTBOT_STATE_DIR" ]; then
        rm -f "$CERTBOT_WEBROOTS_FILE" "$CERTBOT_WEBROOTS_FILE.new" "$CERTBOT_STATE_DIR/acme-proxy-rules" \
            "$CERTBOT_STATE_DIR/renewal-check" "$CERTBOT_STATE_DIR/renewal-check.tmp"
        rm -rf "${CERTBOT_STATE_DIR:?}/vhost-originals"
        remove_folder_if_empty "$CERTBOT_STATE_DIR"
    fi
}

# Takes back the Apache settings of the certificate helpers: the alias that served the challenges, and the condition put ahead
# of the proxying rules of the sites (a comment line and the RewriteCond below it). Apache is tested before it is reloaded, and
# every file is put back when it refuses.
remove_acme_apache_settings() {
    [ -d /etc/apache2 ] || return 0
    _raa_saved="$(mktemp -d)"
    # grep exit 1 = no site holds the condition; above, something under /etc/apache2 could not be read.
    grep -rlF --exclude="${ACME_APACHE_CONF##*/}" '# aetheus-acme-webroot: keeps the ACME challenge' /etc/apache2 > "$_raa_saved/found" || [ $? -eq 1 ] \
        || log_warn "  Part of /etc/apache2 could not be read: a site there may keep the '# aetheus-acme-webroot' line and the RewriteCond below it, which are harmless."
    while IFS= read -r _raa_site; do
        if is_plain_file "$_raa_site"; then printf '%s\n' "$_raa_site"; fi
    done < "$_raa_saved/found" > "$_raa_saved/sites"
    _raa_count=0
    while IFS= read -r _raa_site; do
        _raa_count=$((_raa_count + 1))
        cp -p "$_raa_site" "$_raa_saved/$_raa_count"
        awk '/^[ \t]*# aetheus-acme-webroot: keeps the ACME challenge/ { marked = 1; next }
             marked && /^[ \t]*RewriteCond .*acme-challenge/ { marked = 0; next }
             { marked = 0; print }' "$_raa_saved/$_raa_count" > "$_raa_saved/new"
        cp "$_raa_saved/new" "$_raa_site"
    done < "$_raa_saved/sites"
    _raa_alias=0
    if [ -f "$ACME_APACHE_CONF" ]; then
        _raa_alias=1
        cp -p "$ACME_APACHE_CONF" "$_raa_saved/alias"
        _raa_link=0
        if [ -L "$ACME_APACHE_LINK" ]; then _raa_link=1; fi
        rm -f "$ACME_APACHE_LINK" "$ACME_APACHE_CONF"
    fi
    if [ "$_raa_count" -gt 0 ] || [ "$_raa_alias" -eq 1 ]; then
        if command -v apache2ctl >/dev/null 2>&1 && ! apache2ctl configtest >/dev/null 2>&1; then
            _raa_count=0
            while IFS= read -r _raa_site; do
                _raa_count=$((_raa_count + 1))
                cp "$_raa_saved/$_raa_count" "$_raa_site"
            done < "$_raa_saved/sites"
            if [ "$_raa_alias" -eq 1 ]; then
                cp -p "$_raa_saved/alias" "$ACME_APACHE_CONF"
                [ "$_raa_link" -eq 0 ] || ln -s ../conf-available/aetheus-acme-webroot.conf "$ACME_APACHE_LINK"
            fi
            log_warn "  Apache refuses its configuration without the ACME settings of Aetheus: kept (run apache2ctl configtest)."
        else
            log_info "  Removed the ACME settings of Aetheus from Apache."
            # The note a2enconf keeps of what it enabled, in a folder it creates for the first one.
            rm -f /var/lib/apache2/conf/enabled_by_admin/aetheus-acme-webroot
            if [ -d /var/lib/apache2/conf/enabled_by_admin ] && [ -z "$(ls -A /var/lib/apache2/conf/enabled_by_admin)" ]; then
                remove_folder_if_empty /var/lib/apache2/conf/enabled_by_admin
            fi
            if systemctl is-active --quiet apache2; then
                systemctl reload apache2 || log_warn "  Apache could not be reloaded."
            fi
        fi
    fi
    rm -rf "${_raa_saved:?}"
}

# Apply the configured sudoers state. With service-control disabled there is NO
# /etc/sudoers.d/aetheus-agent at all (the agent runs with zero sudo).
apply_sudoers() {
    if [ "$ENABLE_SERVICE_CONTROL" -eq 1 ]; then
        write_sudoers
    else
        rm -f "$SUDOERS_FILE"
        log_info "No sudoers rule installed (service control disabled - fully sandboxed)."
    fi
    if [ "$ENABLE_APACHE_MANAGE" -eq 1 ]; then
        write_apache_manage_sudoers
        install_apache_log_retention
    else
        rm -f "$APACHE_MANAGE_SUDOERS_FILE"
        rm -f "$APACHE_CONFIGTEST_HELPER_PATH"
        rm -f "$APACHE_MODULE_HELPER_PATH"
        rm -f "$APACHE_READ_SITE_HELPER_PATH"
        rm -f "$APACHE_RELOAD_HELPER_PATH"
        revoke_apache_manage
        restore_apache_log_retention
    fi
    # Certbot management: root-owned webroot ACME helper + NOPASSWD sudoers.
    if [ "$ENABLE_CERTBOT_MANAGE" -eq 1 ]; then
        write_certbot_manage
    else
        rm -f "$CERTBOT_MANAGE_SUDOERS_FILE" "$CERTBOT_ISSUE_HELPER_PATH" "$CERTBOT_MANAGE_HELPER_PATH"
        remove_certbot_conventions
    fi
    if [ "$ENABLE_RKHUNTER_MANAGE" -eq 1 ]; then
        write_rkhunter_manage_sudoers
    else
        rm -f "$RKHUNTER_MANAGE_SUDOERS_FILE" "$RKHUNTER_HELPER_PATH"
        # The read ACL write_rkhunter_manage_sudoers and the helper put on the log goes with them.
        revoke_agent_acl "RKHunter log" /var/log/rkhunter.log
    fi
    # Phase 3 - cron management: root-owned helper + NOPASSWD sudoers for that one binary.
    if [ "$ENABLE_CRON_MANAGE" -eq 1 ]; then
        write_cron_manage
    else
        rm -f "$CRON_MANAGE_SUDOERS_FILE" "$CRON_HELPER_PATH"
    fi
    # Phase 3 - portsentry management: root-owned unblock-ip + portsentry-setup helpers + NOPASSWD sudoers.
    if [ "$ENABLE_PORTSENTRY_MANAGE" -eq 1 ]; then
        write_portsentry_manage
    else
        rm -f "$PORTSENTRY_MANAGE_SUDOERS_FILE" "$UNBLOCK_HELPER_PATH" "$PORTSENTRY_SETUP_HELPER_PATH"
    fi
    # Phase 3 (option B) - fixed-unit systemctl enable --now allow-list (argv-exact, no helper).
    if [ "$ENABLE_SERVICE_ENABLE" -eq 1 ]; then
        write_service_enable_sudoers
    else
        rm -f "$SERVICE_ENABLE_SUDOERS_FILE"
    fi
    # S-FEAT-W8KN - fixed-package apt-get install/purge allow-list (argv-exact, no helper).
    if [ "$ENABLE_PACKAGE_MANAGE" -eq 1 ]; then
        write_package_manage_sudoers
    else
        rm -f "$PACKAGE_MANAGE_SUDOERS_FILE"
    fi
    # ADR-024 4.1 - fixed apt-get upgrade allow-list (argv-exact, no helper) for fleet OS patching.
    if [ "$ENABLE_PATCH_MANAGE" -eq 1 ]; then
        write_patch_manage_sudoers
    else
        rm -f "$PATCH_MANAGE_SUDOERS_FILE"
    fi
    # Recette R-8 - fixed systemctl reboot allow-list (argv-exact, no helper) for the reboots Aetheus schedules.
    if [ "$ENABLE_HOST_REBOOT" -eq 1 ]; then
        write_host_reboot_sudoers
        write_reboot_timer
    else
        remove_host_reboot
    fi
    # O-36 - root oneshot unit + helper for the system updates before the scheduled reboots, and the argv-exact grant
    # that starts it. Its own opt-in: --enable-host-reboot does not imply it.
    if [ "$ENABLE_HOST_SYSTEM_UPDATE" -eq 1 ]; then
        write_system_update
    else
        remove_system_update
    fi
    # ADR-024 4.2 - root-owned ufw helper + path-only sudoers for firewall control.
    if [ "$ENABLE_FIREWALL_MANAGE" -eq 1 ]; then
        write_firewall_manage
    else
        rm -f "$FIREWALL_MANAGE_SUDOERS_FILE" "$FIREWALL_HELPER_PATH"
    fi
    # S-FEAT-W8KN - mail setup: root-owned helper + NOPASSWD sudoers for that one binary.
    if [ "$ENABLE_MAIL_SETUP" -eq 1 ]; then
        write_mail_setup
    else
        rm -f "$MAIL_MANAGE_SUDOERS_FILE" "$MAIL_SETUP_HELPER_PATH" "$MAIL_MANAGE_HELPER_PATH"
    fi
    # TeamSpeak setup: root-owned helper + NOPASSWD sudoers for that one binary.
    if [ "$ENABLE_TEAMSPEAK_SETUP" -eq 1 ]; then
        write_teamspeak_setup
    else
        rm -f "$TEAMSPEAK_SETUP_SUDOERS_FILE" "$TEAMSPEAK_SETUP_HELPER_PATH"
    fi
    # Deployment module - unit template + root-owned deploy-restart helper + NOPASSWD sudoers + base dir.
    if [ "$ENABLE_DEPLOYMENT" -eq 1 ]; then
        write_deploy_module
    else
        # Teardown leaves $DEPLOY_BASE_DIR in place (it holds deployed apps); only the privileged
        # bits are removed. daemon-reload only when the template actually went away.
        if [ -f "$DEPLOY_UNIT_TEMPLATE_PATH" ]; then
            rm -f "$DEPLOY_MANAGE_SUDOERS_FILE" "$DEPLOY_RESTART_HELPER_PATH" "$DEPLOY_UNIT_TEMPLATE_PATH"
            systemctl daemon-reload
        else
            rm -f "$DEPLOY_MANAGE_SUDOERS_FILE" "$DEPLOY_RESTART_HELPER_PATH"
        fi
    fi
    grant_sudoers_read_acls
}

# The agent hashes the sudoers drop-ins each heartbeat to self-report its elevation posture (the
# backend derives PackageManagementAvailable / DeploymentTargetAvailable from those hashes - and
# gates the install/uninstall UI on them). Drop-ins are root:root 0440, so the non-root agent cannot
# read them without an explicit grant - give it READ-ONLY POSIX ACL on each aetheus-* drop-in.
# Read only, never write: sudo still owns the files and visudo still accepts them (a read ACL adds no
# group/other WRITE bit, which is all sudo refuses). Without this the capability stays OFF even when
# the grant is present - the file exists but is unreadable to the agent, so no hash is reported.
grant_sudoers_read_acls() {
    # A hash-derived capability is dead-on-arrival without setfacl, so try harder than the best-effort
    # ensure_optional_packages pass (which can race a not-yet-refreshed apt index on a freshly-imaged
    # box): one last-chance install before we give up. install_package refreshes the index itself.
    if ! command -v setfacl >/dev/null 2>&1; then
        log_warn "  setfacl missing, attempting to install 'acl' (needed to self-report capabilities)..."
        install_package acl || log_warn "  installing 'acl' failed; checked again just below."
    fi
    if ! command -v setfacl >/dev/null 2>&1; then
        # Which REQUESTED capabilities the backend derives from a drop-in hash; these are the ones the
        # operator will see as "unavailable" in the UI despite the sudo grant being correctly installed.
        _gsr_blocked=""
        [ "$ENABLE_PACKAGE_MANAGE" -eq 1 ] && _gsr_blocked="$_gsr_blocked package-manage"
        [ "$ENABLE_PATCH_MANAGE" -eq 1 ] && _gsr_blocked="$_gsr_blocked patch-manage"
        [ "$ENABLE_HOST_REBOOT" -eq 1 ] && _gsr_blocked="$_gsr_blocked host-reboot"
        [ "$ENABLE_HOST_SYSTEM_UPDATE" -eq 1 ] && _gsr_blocked="$_gsr_blocked host-system-update"
        [ "$ENABLE_FIREWALL_MANAGE" -eq 1 ] && _gsr_blocked="$_gsr_blocked firewall-manage"
        [ "$ENABLE_DEPLOYMENT" -eq 1 ]     && _gsr_blocked="$_gsr_blocked deployment"
        if [ -n "$_gsr_blocked" ]; then
            ACL_GRANT_DEGRADED=1
            log_warn "  ============================================================"
            log_warn "  WARNING: 'acl' (setfacl) is unavailable and could not be installed."
            log_warn "  The sudo grant IS installed, but the non-root agent cannot read the"
            log_warn "  /etc/sudoers.d/aetheus-* drop-ins to hash them, so these REQUESTED"
            log_warn "  capabilities will report UNAVAILABLE in the UI:"
            log_warn "    ${_gsr_blocked# }"
            log_warn "  Fix: install acl, then re-run this installer (idempotent):"
            log_warn "    apt-get update && apt-get install -y acl"
            log_warn "  ============================================================"
        else
            log_warn "  setfacl not available; sudoers drop-ins won't be hashable. No hash-derived"
            log_warn "  capability was requested, so this is non-blocking."
        fi
        return 0
    fi
    _gsr_any=0
    for _gsr_file in /etc/sudoers.d/aetheus-*; do
        [ -f "$_gsr_file" ] || continue
        if setfacl -m "u:$AGENT_USER:r" "$_gsr_file" 2>/dev/null; then
            _gsr_any=1
        else
            log_warn "  setfacl read grant failed on $_gsr_file (non-fatal)"
        fi
    done
    if [ "$_gsr_any" -eq 1 ]; then
        log_info "  Granted $AGENT_USER read access to sudoers drop-ins (capability self-report)."
    fi
}

# Major version of the running systemd ("systemd 245 (245.4-4ubuntu3)" gives 245); 0 when it cannot be
# read, so a caller testing for a minimum treats an unknown version as too old.
systemd_major_version() {
    _sd_version="$(systemctl --version 2>/dev/null | awk 'NR == 1 { print $2; exit }')"
    case "$_sd_version" in
        ""|*[!0-9]*) echo 0 ;;
        *) echo "$_sd_version" ;;
    esac
}

# Create the root-owned helper directory (root:root, 0755 - agent can traverse + exec but NOT
# write, so it cannot tamper with the helpers it is allowed to sudo).
ensure_helper_dir() {
    mkdir -p "$AETHEUS_HELPER_DIR"
    # A failure here must stop the install: an agent-writable helper directory would let it rewrite what it may sudo.
    chown root:root "$AETHEUS_HELPER_DIR"
    chmod 755 "$AETHEUS_HELPER_DIR"
}

# Phase 3 - cron management. Deploys the root-owned cron-apply helper (the security boundary: it
# re-validates every argument and can ONLY write /etc/cron.d/aetheus-<id>) and a NOPASSWD sudoers
# grant for exactly that binary. noexec is intentionally NOT set on this Cmnd_Alias: the helper is a
# vetted shell script that must exec coreutils (chmod/chown) - it is itself the boundary, not a
# general GTFOBins tool. See docs/contracts/security.md#controlled-sudo-escalation.
write_cron_manage() {
    log_info "Configuring cron-manage helper + sudoers (Phase 3, root-owned helper boundary)..."
    ensure_helper_dir
    render_host_config cron/cron-apply "$CRON_HELPER_PATH"
    chown root:root "$CRON_HELPER_PATH"
    chmod 755 "$CRON_HELPER_PATH"

    render_host_config cron/sudoers.d/aetheus-cron "$CRON_MANAGE_SUDOERS_FILE"
    chmod 440 "$CRON_MANAGE_SUDOERS_FILE"
    visudo -cf "$CRON_MANAGE_SUDOERS_FILE" || {
        log_error "Invalid cron-manage sudoers syntax"
        rm -f "$CRON_MANAGE_SUDOERS_FILE"
        exit 1
    }
}

# Deployment module - makes this host a cross-agent deploy target. Three pieces, all posed at install
# time so nothing is ever generated from a pipeline YAML (anti-injection):
#   1. A systemd unit TEMPLATE (aetheus-app@.service). The instance name %i is the validated <app>;
#      ExecStart points at the agent-owned $DEPLOY_BASE_DIR/<app>/current/run script SHIPPED INSIDE THE
#      ARTIFACT - the "how to start" never travels in the task, only the app name does.
#   2. A root-owned deploy-restart helper (the security boundary: re-validates <app>, can ONLY restart
#      aetheus-app@<app>.service) + a NOPASSWD sudoers grant for exactly that binary. noexec is
#      omitted (the helper is a vetted script that must exec systemctl) - same recipe as cron-apply.
#   3. The agent-owned $DEPLOY_BASE_DIR tree (it writes releases/ and atomically flips current).
# See docs/contracts/security.md#controlled-sudo-escalation.
# S-FEAT-DPU2 (v2 isolation - IMPLEMENTED): the unit template below runs each deployed app under a
# transient per-app systemd identity (DynamicUser) with a StateDirectory for its writable state,
# instead of the shared agent user. The ownership split that makes this work: $DEPLOY_BASE_DIR/%i
# stays AGENT-managed (the agent writes releases/ and flips 'current' as $AGENT_USER) but its group is
# the dedicated read-only $DEPLOY_READ_GROUP (setgid base dir, mode 0750 on each release - GROUP-readable,
# never world: the payload carries cleartext substituted secrets). The unit grants the app that group via
# SupplementaryGroups, so the transient uid reads the payload without joining the agent's group. The app's
# writable HOME moves off the deploy tree onto /var/lib/aetheus-app-%i (systemd StateDirectory,
# auto-owned by the transient uid, persisted across redeploys).
# Residual (documented limitation): apps sharing $DEPLOY_READ_GROUP can read each other's release trees -
# closing that fully needs per-app groups (in tension with the anti-injection no-useradd-at-deploy model).
# NOTE: smoke-test on a real systemd box (DataProtection-key persistence + release-read under the
# transient uid) when first enabling the module on a host - the VPS-sim is the place to validate it.
write_deploy_module() {
    log_info "Configuring deployment module: unit template + deploy-restart helper + sudoers + base dir..."
    ensure_helper_dir

    render_host_config deploy/aetheus-app@.service "$DEPLOY_UNIT_TEMPLATE_PATH"
    chmod 644 "$DEPLOY_UNIT_TEMPLATE_PATH"

    render_host_config deploy/deploy-restart "$DEPLOY_RESTART_HELPER_PATH"
    chown root:root "$DEPLOY_RESTART_HELPER_PATH"
    chmod 755 "$DEPLOY_RESTART_HELPER_PATH"

    render_host_config deploy/sudoers.d/aetheus-deploy "$DEPLOY_MANAGE_SUDOERS_FILE"
    chmod 440 "$DEPLOY_MANAGE_SUDOERS_FILE"
    visudo -cf "$DEPLOY_MANAGE_SUDOERS_FILE" || {
        log_error "Invalid deploy sudoers syntax"
        rm -f "$DEPLOY_MANAGE_SUDOERS_FILE"
        exit 1
    }

    # S-FEAT-DPU2: dedicated read-only group for deployed apps to read their payload via SupplementaryGroups.
    getent group "$DEPLOY_READ_GROUP" >/dev/null 2>&1 || groupadd --system "$DEPLOY_READ_GROUP"

    # Agent-owned base dir: the agent writes releases/ and flips the 'current' symlink here (no sudo).
    # Group = the deploy-read group with setgid (2750) so every release dir/file the agent extracts under
    # it inherits that group - the transient DynamicUser then reads the payload via its group membership,
    # owner-agent keeps write, and other host users get nothing (o---).
    # $WORK_DIR is the agent's: root takes it back for these three commands, so that 'deploy' cannot become a link meanwhile.
    mkdir -p "$WORK_DIR"
    _wdm_status=0
    if ! take_dir_back "$WORK_DIR/."; then
        _wdm_status=1
    elif [ -L "$DEPLOY_BASE_DIR" ]; then
        log_warn "  $DEPLOY_BASE_DIR is a link: its owner and mode are left as they are."
    else
        { mkdir -p "$DEPLOY_BASE_DIR" && chown -h "$AGENT_USER:$DEPLOY_READ_GROUP" "$DEPLOY_BASE_DIR" && chmod 2750 "$DEPLOY_BASE_DIR"; } || _wdm_status=1
    fi
    chown "$AGENT_USER" "$WORK_DIR"
    if [ "$_wdm_status" -ne 0 ]; then
        log_error "Cannot prepare the deployment folder $DEPLOY_BASE_DIR."
        exit 1
    fi

    # $WORK_DIR is also the agent's systemd StateDirectory. It stays private (no read/list access),
    # but the deployed app's DynamicUser must be able to traverse this one parent component before
    # reaching the group-readable deploy tree. A named ACL grants exactly execute to the dedicated
    # deploy group; StateDirectoryMode=0710 below preserves the ACL mask across agent restarts.
    # Never widen this to world execute: the parent also contains credentials, keys and backups.
    if ! command -v setfacl >/dev/null 2>&1; then
        log_error "Deployment module requires 'setfacl' to grant safe traverse-only access on $WORK_DIR."
        exit 1
    fi
    setfacl -m "g:$DEPLOY_READ_GROUP:--x" "$WORK_DIR"

    # Static web root: make it agent-writable via ACL so a pipeline can publish a static site
    # (e.g. the vitrine) there without sudo, while Apache (www-data) still reads it. Recursive +
    # default ACL so files created later inherit the grant; so an upgrade that finds the grant has nothing
    # to walk (from then on the agent changes names there). Requires 'acl' (setfacl); the installer
    # already depends on it for other hash-derived capabilities.
    if [ -n "$DEPLOY_WEB_ROOT" ]; then
        make_host_folder "$DEPLOY_WEB_ROOT"
        if command -v setfacl >/dev/null 2>&1; then
            _wdm_acl="$(getfacl -p "$DEPLOY_WEB_ROOT/." 2>/dev/null)"
            if printf '%s\n' "$_wdm_acl" | grep -q "^user:$AGENT_USER:rwx" && printf '%s\n' "$_wdm_acl" | grep -q "^default:user:$AGENT_USER:rwx"; then
                log_info "Web root $DEPLOY_WEB_ROOT is already agent-writable (ACL)."
            elif setfacl -R -x "u:$AGENT_USER" "$DEPLOY_WEB_ROOT/." && setfacl -R -d -x "u:$AGENT_USER" "$DEPLOY_WEB_ROOT/." && grant_agent_tree "$DEPLOY_WEB_ROOT" rwx; then
                log_info "Web root $DEPLOY_WEB_ROOT is agent-writable (ACL) for static-site publishing."
            else
                log_warn "setfacl failed on $DEPLOY_WEB_ROOT: static-site publishing cannot write there."
            fi
        else
            log_warn "setfacl missing: cannot grant agent write on $DEPLOY_WEB_ROOT (install 'acl' and re-run)."
        fi
    fi

    systemctl daemon-reload
}

# Phase 3 - portsentry IP unblock. Deploys the root-owned unblock-ip helper (validates the IP, then
# removes it from iptables/ip6tables + /etc/hosts.deny) and a NOPASSWD sudoers grant for exactly that
# binary. Keeps /etc/hosts.deny (a 'spawn'-capable root-RCE file) out of any standing agent ACL.
write_portsentry_manage() {
    log_info "Configuring portsentry-unblock helper + sudoers (Phase 3, root-owned helper boundary)..."
    ensure_helper_dir
    render_host_config portsentry/unblock-ip "$UNBLOCK_HELPER_PATH"
    chown root:root "$UNBLOCK_HELPER_PATH"
    chmod 755 "$UNBLOCK_HELPER_PATH"

    # Root-owned portsentry-setup helper: apt-installs portsentry and writes the scan mode + TCP/UDP port
    # lists into the config, then enables the service. Re-validates every positional arg (the agent already
    # validated, but the helper is the boundary) and never evals input. Replaces the old back-side sed/apt
    # shell chain the agent CommandValidator rejected.
    render_host_config portsentry/portsentry-setup "$PORTSENTRY_SETUP_HELPER_PATH"
    chown root:root "$PORTSENTRY_SETUP_HELPER_PATH"
    chmod 755 "$PORTSENTRY_SETUP_HELPER_PATH"

    render_host_config portsentry/sudoers.d/aetheus-portsentry "$PORTSENTRY_MANAGE_SUDOERS_FILE"
    chmod 440 "$PORTSENTRY_MANAGE_SUDOERS_FILE"
    visudo -cf "$PORTSENTRY_MANAGE_SUDOERS_FILE" || {
        log_error "Invalid portsentry-manage sudoers syntax"
        rm -f "$PORTSENTRY_MANAGE_SUDOERS_FILE"
        exit 1
    }
}

# Phase 3 (option B) - systemctl enable --now on a FIXED list of pre-existing units. `systemctl
# enable` is otherwise forbidden (mints new root services); permitted here ONLY argv-exact, no
# wildcards, against units that already exist. Mirrors the AETHEUS_SYSTEMCTL unit set.
# See docs/contracts/security.md#controlled-sudo-escalation.
write_service_enable_sudoers() {
    log_info "Configuring service-enable sudoers (Phase 3 option B, fixed-unit allow-list)..."
    render_host_config service-enable/sudoers.d/aetheus-service-enable "$SERVICE_ENABLE_SUDOERS_FILE"
    chmod 440 "$SERVICE_ENABLE_SUDOERS_FILE"
    visudo -cf "$SERVICE_ENABLE_SUDOERS_FILE" || {
        log_error "Invalid service-enable sudoers syntax"
        rm -f "$SERVICE_ENABLE_SUDOERS_FILE"
        exit 1
    }
}

# S-FEAT-W8KN - install/uninstall a managed OS package via apt-get. Each entry is an EXACT argv for a
# package in the closed allow-list (kept in lockstep with Aetheus.Shared.Constants.ManageablePackages
# by SudoersAuditTests). Names are the real apt package names (docker.io / mysql-server
# / mariadb-server / mongodb-org), NOT the service keys. `apt-get update` is allow-listed so a fresh box
# with an empty index can refresh before install. INSTALL covers the full list; PURGE is restricted to
# the Removable subset (protected packages - databases, ufw/fail2ban, docker - cannot be uninstalled). No
# wildcards: anything outside the list is refused by sudo at the OS level. noexec is intentionally NOT set
# - apt-get must exec dpkg + maintainer scripts; the argv-exact allow-list (no -o / config-file flags) is
# the boundary. See docs/contracts/security.md#controlled-sudo-escalation.
write_package_manage_sudoers() {
    log_info "Configuring package-manage sudoers (S-FEAT-W8KN, fixed-package allow-list)..."
    render_host_config package/sudoers.d/aetheus-package "$PACKAGE_MANAGE_SUDOERS_FILE"
    chmod 440 "$PACKAGE_MANAGE_SUDOERS_FILE"
    visudo -cf "$PACKAGE_MANAGE_SUDOERS_FILE" || {
        log_error "Invalid package-manage sudoers syntax"
        rm -f "$PACKAGE_MANAGE_SUDOERS_FILE"
        exit 1
    }
}

write_patch_manage_sudoers() {
    log_info "Configuring patch-manage sudoers (ADR-024 4.1, apt-get upgrade, argv-exact)..."
    render_host_config patch/sudoers.d/aetheus-patch "$PATCH_MANAGE_SUDOERS_FILE"
    chmod 440 "$PATCH_MANAGE_SUDOERS_FILE"
    visudo -cf "$PATCH_MANAGE_SUDOERS_FILE" || {
        log_error "Invalid patch-manage sudoers syntax"
        rm -f "$PATCH_MANAGE_SUDOERS_FILE"
        exit 1
    }
}

write_host_reboot_sudoers() {
    log_info "Configuring host-reboot sudoers (recette R-8, systemctl reboot, argv-exact)..."
    render_host_config reboot/sudoers.d/aetheus-reboot "$REBOOT_MANAGE_SUDOERS_FILE"
    chmod 440 "$REBOOT_MANAGE_SUDOERS_FILE"
    visudo -cf "$REBOOT_MANAGE_SUDOERS_FILE" || {
        log_error "Invalid host-reboot sudoers syntax"
        rm -f "$REBOOT_MANAGE_SUDOERS_FILE"
        exit 1
    }
}

# ADR-066 - the root helper with which Aetheus sets the hour of the host's own nightly reboot, and its path-only grant. An
# existing timer is left exactly as it is: the helper alone writes it. Each script takes the place of the former one by
# rename, because the reboot unit may be running it.
write_reboot_timer() {
    log_info "Configuring the nightly reboot timer helper + sudoers (ADR-066, root-owned helper boundary)..."
    ensure_helper_dir
    render_host_config reboot/nightly-reboot-check "$NIGHTLY_REBOOT_CHECK_PATH.new"
    render_host_config reboot/reboot-timer "$REBOOT_TIMER_HELPER_PATH.new"
    for _wrt_script in "$NIGHTLY_REBOOT_CHECK_PATH" "$REBOOT_TIMER_HELPER_PATH"; do
        chown root:root "$_wrt_script.new"
        chmod 755 "$_wrt_script.new"
        mv -fT "$_wrt_script.new" "$_wrt_script"
    done
    mkdir -p "$NIGHTLY_REBOOT_STATE_DIR"
    chown root:root "$NIGHTLY_REBOOT_STATE_DIR"
    chmod 755 "$NIGHTLY_REBOOT_STATE_DIR"
    # Root alone can open it, so nobody else can hold the lock of the helper.
    : >> "$NIGHTLY_REBOOT_STATE_DIR/lock"
    chown root:root "$NIGHTLY_REBOOT_STATE_DIR/lock"
    chmod 600 "$NIGHTLY_REBOOT_STATE_DIR/lock"

    render_host_config reboot/sudoers.d/aetheus-reboot-timer "$REBOOT_TIMER_SUDOERS_FILE"
    chmod 440 "$REBOOT_TIMER_SUDOERS_FILE"
    visudo -cf "$REBOOT_TIMER_SUDOERS_FILE" || {
        log_error "Invalid nightly reboot timer sudoers syntax"
        rm -f "$REBOOT_TIMER_SUDOERS_FILE"
        exit 1
    }
}

# Takes the host-reboot right back: the grants first (the agent can no longer set an hour), then the timer, so that the
# host stops restarting at night, then the helper and its state. A host that never had it is left untouched.
remove_host_reboot() {
    rm -f "$REBOOT_MANAGE_SUDOERS_FILE" "$REBOOT_TIMER_SUDOERS_FILE"
    _rhr_timer="${NIGHTLY_REBOOT_UNIT_DIR:?}/aetheus-nightly-reboot.timer"
    _rhr_service="${NIGHTLY_REBOOT_UNIT_DIR:?}/aetheus-nightly-reboot.service"
    if [ -f "$_rhr_timer" ] || [ -f "$_rhr_service" ]; then
        log_info "Removing the nightly reboot timer..."
        if [ -f "$_rhr_timer" ]; then
            systemctl disable --now aetheus-nightly-reboot.timer
        fi
        if [ -f "$_rhr_service" ]; then
            systemctl stop aetheus-nightly-reboot.service
        fi
        rm -f "$_rhr_timer" "$_rhr_service"
        systemctl daemon-reload
    fi
    rm -f "$REBOOT_TIMER_HELPER_PATH" "$NIGHTLY_REBOOT_CHECK_PATH"
    if [ -d "$NIGHTLY_REBOOT_STATE_DIR" ]; then
        rm -f "${NIGHTLY_REBOOT_STATE_DIR:?}/lock" "${NIGHTLY_REBOOT_STATE_DIR:?}/last" "${NIGHTLY_REBOOT_STATE_DIR:?}/last.new"
        remove_folder_if_empty "$NIGHTLY_REBOOT_STATE_DIR"
    fi
}

# O-36 - the system updates before the reboots Aetheus schedules. They run in the root oneshot unit, outside the agent's
# sandbox (dpkg needs to write the system and load kernel modules) and outside its cgroup (an agent restart neither kills
# nor orphans them). The unit's root-owned helper is the boundary: a fixed apt-get update then a non-interactive upgrade
# that keeps local configuration files. The grant only lets the agent start that unit (argv-exact, no wildcard).
write_system_update() {
    log_info "Configuring system-update unit + helper + sudoers (O-36, systemctl --no-block start, argv-exact)..."
    ensure_helper_dir
    render_host_config system-update/aetheus-system-update "$SYSTEM_UPDATE_HELPER_PATH"
    chown root:root "$SYSTEM_UPDATE_HELPER_PATH"
    chmod 755 "$SYSTEM_UPDATE_HELPER_PATH"

    render_host_config system-update/aetheus-system-update.service "$SYSTEM_UPDATE_UNIT_PATH"
    chown root:root "$SYSTEM_UPDATE_UNIT_PATH"
    chmod 644 "$SYSTEM_UPDATE_UNIT_PATH"
    systemctl daemon-reload

    render_host_config system-update/sudoers.d/aetheus-system-update "$SYSTEM_UPDATE_SUDOERS_FILE"
    chmod 440 "$SYSTEM_UPDATE_SUDOERS_FILE"
    visudo -cf "$SYSTEM_UPDATE_SUDOERS_FILE" || {
        log_error "Invalid system-update sudoers syntax"
        remove_system_update
        exit 1
    }
}

# O-36 - takes the system-update right back: the grant first (the agent can no longer start the unit), then the unit
# and its helper. A run in progress is left to finish: stopping dpkg midway would leave the system half-upgraded.
remove_system_update() {
    rm -f "$SYSTEM_UPDATE_SUDOERS_FILE"
    if [ -f "$SYSTEM_UPDATE_UNIT_PATH" ]; then
        rm -f "$SYSTEM_UPDATE_UNIT_PATH"
        systemctl daemon-reload
    fi
    rm -f "$SYSTEM_UPDATE_HELPER_PATH"
}

write_firewall_manage() {
    log_info "Configuring firewall-manage helper + sudoers (ADR-024 4.2, ufw)..."
    ensure_helper_dir
    # Root-owned helper = the security boundary: it re-validates every argument, re-enforces anti-lockout
    # with the REAL SSH port, and never evals. The template declares no placeholder => nothing is expanded inside.
    render_host_config firewall/aetheus-firewall "$FIREWALL_HELPER_PATH"
    chown root:root "$FIREWALL_HELPER_PATH"
    chmod 755 "$FIREWALL_HELPER_PATH"

    render_host_config firewall/sudoers.d/aetheus-firewall "$FIREWALL_MANAGE_SUDOERS_FILE"
    chmod 440 "$FIREWALL_MANAGE_SUDOERS_FILE"
    visudo -cf "$FIREWALL_MANAGE_SUDOERS_FILE" || {
        log_error "Invalid firewall-manage sudoers syntax"
        rm -f "$FIREWALL_MANAGE_SUDOERS_FILE"
        exit 1
    }
}

# S-FEAT-W8KN - mail setup. Deploys the root-owned mail-setup helper (the security boundary: it
# re-validates every argument, reads the admin password from stdin, and performs the full
# postfix/dovecot/opendkim install+configure for ONE domain) and a NOPASSWD sudoers grant for exactly
# that binary. The old MailService.SetupAsync enqueued a free-form apt/postconf/systemctl shell pipeline
# that always failed for the non-root agent; this is the typed OperationKind.MailSetup path. noexec is
# intentionally NOT set on this Cmnd_Alias: the helper is a vetted script that must exec apt-get /
# postconf / systemctl / doveadm - it is itself the boundary. See
# docs/contracts/security.md#controlled-sudo-escalation.
write_mail_setup() {
    log_info "Configuring mail-setup helper + sudoers (S-FEAT-W8KN, root-owned helper boundary)..."
    ensure_helper_dir
    render_host_config mail/mail-setup "$MAIL_SETUP_HELPER_PATH"
    chown root:root "$MAIL_SETUP_HELPER_PATH"
    chmod 755 "$MAIL_SETUP_HELPER_PATH"

    # Keep mail operations behind the root-owned helper with argument validation and passwords on
    # stdin; share the certbot ACME web root so mail certificates use the same renewal path. See
    # docs/retrospectives/RET-001-erreurs-pipelines-aetheus.md.
    warn_refused_acme_webroot
    ACME_WEBROOT_QUOTED="$(sh_quote "$ACME_WEBROOT")"
    render_host_config mail/mail-manage "$MAIL_MANAGE_HELPER_PATH"
    chown root:root "$MAIL_MANAGE_HELPER_PATH"
    chmod 755 "$MAIL_MANAGE_HELPER_PATH"

    render_host_config mail/sudoers.d/aetheus-mail "$MAIL_MANAGE_SUDOERS_FILE"
    chmod 440 "$MAIL_MANAGE_SUDOERS_FILE"
    visudo -cf "$MAIL_MANAGE_SUDOERS_FILE" || {
        log_error "Invalid mail-setup sudoers syntax"
        rm -f "$MAIL_MANAGE_SUDOERS_FILE"
        exit 1
    }
}

# TeamSpeak setup. Deploys the root-owned teamspeak-setup helper (the security boundary: it re-validates
# every argument and performs the full TS3 server install - system user, tarball download/extract,
# license, systemd unit, ports, and serveradmin-credential extraction for the unprivileged agent) and a
# NOPASSWD sudoers grant for exactly that binary. The old TeamspeakService.SetupAsync enqueued a free-form
# useradd/cat>/etc/systemd/systemctl shell pipeline that always failed for the non-root agent; this is the
# typed OperationKind.TeamspeakSetup path. noexec is intentionally NOT set: the helper must exec apt-get /
# curl / tar / systemctl / useradd - it is itself the boundary. See
# docs/contracts/security.md#controlled-sudo-escalation.
write_teamspeak_setup() {
    log_info "Configuring teamspeak-setup helper + sudoers (root-owned helper boundary)..."
    ensure_helper_dir
    render_host_config teamspeak/teamspeak-setup "$TEAMSPEAK_SETUP_HELPER_PATH"
    chown root:root "$TEAMSPEAK_SETUP_HELPER_PATH"
    chmod 755 "$TEAMSPEAK_SETUP_HELPER_PATH"

    render_host_config teamspeak/sudoers.d/aetheus-teamspeak "$TEAMSPEAK_SETUP_SUDOERS_FILE"
    chmod 440 "$TEAMSPEAK_SETUP_SUDOERS_FILE"
    visudo -cf "$TEAMSPEAK_SETUP_SUDOERS_FILE" || {
        log_error "Invalid teamspeak-setup sudoers syntax"
        rm -f "$TEAMSPEAK_SETUP_SUDOERS_FILE"
        exit 1
    }
}

# Items #10.2/#10.3 - root-owned helper (ADR-019) + argv-exact allow-list + Defaults
# timestamp_timeout=0 / env_reset / secure_path. Three commands strictly: check, update,
# propupd. No rkhunter flag reaches sudo; the helper runs the fixed rkhunter argv. noexec is
# omitted because rkhunter, a shell script, must exec grep/tr/cut (recette R3-36).
write_rkhunter_manage_sudoers() {
    log_info "Configuring RKHunter-manage helper + sudoers (items #10.2/#10.3, ultra-strict allow-list)..."
    ensure_helper_dir
    render_host_config rkhunter/aetheus-rkhunter "$RKHUNTER_HELPER_PATH"
    chown root:root "$RKHUNTER_HELPER_PATH"
    chmod 755 "$RKHUNTER_HELPER_PATH"
    # rkhunter writes its log 0600 root; the helper re-grants read after each run, this covers the log
    # already on disk (left by the package's own daily run) so the collector reads it from now on.
    if [ -f /var/log/rkhunter.log ]; then
        setfacl -m "u:$AGENT_USER:r" /var/log/rkhunter.log 2>/dev/null \
            || log_warn "  Could not grant $AGENT_USER read access to /var/log/rkhunter.log"
    fi
    render_host_config rkhunter/sudoers.d/aetheus-rkhunter "$RKHUNTER_MANAGE_SUDOERS_FILE"
    chmod 440 "$RKHUNTER_MANAGE_SUDOERS_FILE"
    visudo -cf "$RKHUNTER_MANAGE_SUDOERS_FILE" || {
        log_error "Invalid RKHunter-manage sudoers syntax"
        rm -f "$RKHUNTER_MANAGE_SUDOERS_FILE"
        exit 1
    }
}

print_posture_summary() {
    log_info ""
    [ "$MODULE_PIPELINE_RUNNER" -eq 1 ] \
        && log_info "  Module pipeline-runner: ON (git/sshpass installed; SDKs use locked OCI images)" \
        || log_info "  Module pipeline-runner: off"
    log_info "  Elevation posture (server-management; all OFF by default - opt in with --module server-management or --enable-*):"
    if [ "$ENABLE_SERVICE_CONTROL" -eq 1 ]; then
        log_info "    service-control : ON  (sudoers rule installed; NoNewPrivileges=false)"
    elif sudo_grant_enabled; then
        log_info "    service-control : off (no service-control sudoers; another grant keeps NoNewPrivileges=false)"
    else
        log_info "    service-control : off (no sudoers; NoNewPrivileges=true, full sandbox)"
    fi
    [ "$ENABLE_APACHE"  -eq 1 ] && log_info "    apache read ACL : ON" || log_info "    apache read ACL : off"
    if [ "$ENABLE_APACHE_MANAGE" -eq 1 ]; then
        log_info "    apache manage   : ON  (fixed configtest helper + argv-exact systemctl; ACL +rw on sites-available)"
    else
        log_info "    apache manage   : off (no Apache write/reload privileges)"
    fi
    if [ "$ENABLE_RKHUNTER_MANAGE" -eq 1 ]; then
        log_info "    rkhunter manage : ON  (sudoers ${RKHUNTER_MANAGE_SUDOERS_FILE}; root helper ${RKHUNTER_HELPER_PATH}, argv-exact)"
    else
        log_info "    rkhunter manage : off (cannot run rkhunter scan/update/propupd)"
    fi
    [ "$ENABLE_CERTBOT" -eq 1 ] && log_info "    certbot read ACL: ON" || log_info "    certbot read ACL: off"
    if [ "$ENABLE_DOCKER" -eq 1 ]; then
        log_info "    docker group    : ON"
    elif id -nG "$AGENT_USER" 2>/dev/null | tr ' ' '\n' | grep -qx docker; then
        # Said as it is: off was asked, but the account is still a member (not the dedicated account,
        # or gpasswd failed), so the agent still has root-equivalent access to the Docker socket.
        log_warn "    docker group    : off requested, but $AGENT_USER is STILL a member of the docker group"
    else
        log_info "    docker group    : off"
    fi
    [ "$ENABLE_TEAMSPEAK" -eq 1 ] && log_info "    teamspeak access: ON" || log_info "    teamspeak access: off"
    if [ "$ENABLE_CRON_MANAGE" -eq 1 ]; then
        log_info "    cron manage     : ON  (root helper ${CRON_HELPER_PATH}; sudoers ${CRON_MANAGE_SUDOERS_FILE})"
    else
        log_info "    cron manage     : off (cannot write cron jobs)"
    fi
    if [ "$ENABLE_PORTSENTRY_MANAGE" -eq 1 ]; then
        log_info "    portsentry mgmt : ON  (root helpers ${UNBLOCK_HELPER_PATH} + ${PORTSENTRY_SETUP_HELPER_PATH}; sudoers ${PORTSENTRY_MANAGE_SUDOERS_FILE})"
    else
        log_info "    portsentry mgmt : off (cannot unblock IPs or install/configure portsentry)"
    fi
    if [ "$ENABLE_SERVICE_ENABLE" -eq 1 ]; then
        log_info "    service enable  : ON  (sudoers ${SERVICE_ENABLE_SUDOERS_FILE}; fixed-unit, argv-exact, noexec)"
    else
        log_info "    service enable  : off (config-deploy cannot enable units on boot)"
    fi
    if [ "$ENABLE_PACKAGE_MANAGE" -eq 1 ]; then
        log_info "    package manage  : ON  (sudoers ${PACKAGE_MANAGE_SUDOERS_FILE}; fixed-package, argv-exact)"
    else
        log_info "    package manage  : off (cannot install/uninstall managed packages)"
    fi
    if [ "$ENABLE_PATCH_MANAGE" -eq 1 ]; then
        log_info "    patch manage    : ON  (sudoers ${PATCH_MANAGE_SUDOERS_FILE}; apt-get upgrade, argv-exact)"
    else
        log_info "    patch manage    : off (can see pending updates; cannot apply them)"
    fi
    if [ "$ENABLE_HOST_REBOOT" -eq 1 ]; then
        log_info "    host reboot     : ON  (sudoers ${REBOOT_MANAGE_SUDOERS_FILE}; systemctl reboot, argv-exact; root helper ${REBOOT_TIMER_HELPER_PATH})"
    else
        log_info "    host reboot     : off (Aetheus cannot run the reboots it schedules)"
    fi
    if [ "$ENABLE_HOST_SYSTEM_UPDATE" -eq 1 ]; then
        log_info "    system update   : ON  (unit ${SYSTEM_UPDATE_UNIT_PATH}; sudoers ${SYSTEM_UPDATE_SUDOERS_FILE}; before each scheduled reboot)"
    else
        log_info "    system update   : off (no system updates before the scheduled reboots)"
    fi
    if [ "$ENABLE_FIREWALL_MANAGE" -eq 1 ]; then
        log_info "    firewall manage : ON  (helper ${FIREWALL_HELPER_PATH}; sudoers ${FIREWALL_MANAGE_SUDOERS_FILE})"
    else
        log_info "    firewall manage : off (cannot view/control ufw rules)"
    fi
    if [ "$ENABLE_MAIL_SETUP" -eq 1 ]; then
        log_info "    mail setup      : ON  (root helper ${MAIL_SETUP_HELPER_PATH}; sudoers ${MAIL_MANAGE_SUDOERS_FILE})"
    else
        log_info "    mail setup      : off (Mail section 'Setup' cannot run)"
    fi
    if [ "$ENABLE_TEAMSPEAK_SETUP" -eq 1 ]; then
        log_info "    teamspeak setup : ON  (root helper ${TEAMSPEAK_SETUP_HELPER_PATH}; sudoers ${TEAMSPEAK_SETUP_SUDOERS_FILE})"
    else
        log_info "    teamspeak setup : off (TeamSpeak 'Install' cannot run)"
    fi
    if [ "$ENABLE_DEPLOYMENT" -eq 1 ]; then
        log_info "    deployment      : ON  (unit template ${DEPLOY_UNIT_TEMPLATE_PATH}; root helper ${DEPLOY_RESTART_HELPER_PATH}; sudoers ${DEPLOY_MANAGE_SUDOERS_FILE})"
    else
        log_info "    deployment      : off (cannot be a cross-agent deploy target)"
    fi

    # Loud, unmissable re-statement of the acl/setfacl degradation: the per-capability lines above
    # print "ON" (the grant is genuinely installed) but without setfacl the agent can't hash the
    # drop-in, so the UI will still report them OFF. Repeat it here at the very end of the run so a
    # `-y` operator scrolling to the success banner sees it.
    if [ "$ACL_GRANT_DEGRADED" -eq 1 ]; then
        log_warn ""
        log_warn "  NOTE: capabilities above marked ON depend on the 'acl' package, which is missing."
        log_warn "        Until you 'apt-get install -y acl' and re-run this installer, the agent"
        log_warn "        cannot self-report them and they stay UNAVAILABLE in the dashboard."
    fi

    # Tip: hint the user they can grant more capabilities later
    if [ "$ENABLE_SERVICE_CONTROL" -eq 0 ] && [ "$ENABLE_APACHE" -eq 0 ] && \
       [ "$ENABLE_APACHE_MANAGE" -eq 0 ] && [ "$ENABLE_RKHUNTER_MANAGE" -eq 0 ] && \
       [ "$ENABLE_CERTBOT" -eq 0 ] && [ "$ENABLE_DOCKER" -eq 0 ] && [ "$ENABLE_TEAMSPEAK" -eq 0 ] && \
       [ "$ENABLE_CRON_MANAGE" -eq 0 ] && [ "$ENABLE_PORTSENTRY_MANAGE" -eq 0 ] && \
       [ "$ENABLE_SERVICE_ENABLE" -eq 0 ] && [ "$ENABLE_PACKAGE_MANAGE" -eq 0 ] && [ "$ENABLE_PATCH_MANAGE" -eq 0 ] && [ "$ENABLE_HOST_REBOOT" -eq 0 ] && [ "$ENABLE_HOST_SYSTEM_UPDATE" -eq 0 ] && [ "$ENABLE_FIREWALL_MANAGE" -eq 0 ] && \
       [ "$ENABLE_MAIL_SETUP" -eq 0 ] && [ "$ENABLE_TEAMSPEAK_SETUP" -eq 0 ] && [ "$ENABLE_DEPLOYMENT" -eq 0 ]; then
        log_info ""
        log_info "  Tip: re-run with --upgrade --enable-<flag> to grant more capabilities."
        log_info "       Use $0 -h for the full flag list."
    fi
}

# Whether any capability that installs a sudoers grant (apply_sudoers) is on. The sandbox of the agent
# unit is derived from it, so a grant can never be installed and then blocked by NoNewPrivileges.
sudo_grant_enabled() {
    for _grant in "$ENABLE_SERVICE_CONTROL" "$ENABLE_APACHE_MANAGE" "$ENABLE_CERTBOT_MANAGE" \
        "$ENABLE_RKHUNTER_MANAGE" "$ENABLE_CRON_MANAGE" "$ENABLE_PORTSENTRY_MANAGE" \
        "$ENABLE_SERVICE_ENABLE" "$ENABLE_PACKAGE_MANAGE" "$ENABLE_PATCH_MANAGE" "$ENABLE_HOST_REBOOT" "$ENABLE_HOST_SYSTEM_UPDATE" \
        "$ENABLE_FIREWALL_MANAGE" "$ENABLE_MAIL_SETUP" "$ENABLE_TEAMSPEAK_SETUP" "$ENABLE_DEPLOYMENT"; do
        [ "$_grant" -eq 1 ] && return 0
    done
    return 1
}

# The memory backstop of the agent's cgroup (incident of 2026-11-27: a compile beside a deployment took
# a 16 GB host to its last page and froze it for six hours). Sets AGENT_MEMORY_HIGH, AGENT_MEMORY_MAX
# and AGENT_MEMORY_SWAP_MAX for the unit template. Defaults follow the host: MemoryHigh 40 % and
# MemoryMax 50 % of MemTotal (in MiB, rounded down), swap capped at 2G; a host whose MemTotal cannot be
# read gets the same shares as systemd percentages of the physical memory. An option given now wins and
# is recorded in AGENT_MEMORY_LIMITS_FILE; without one, the recorded choice of an earlier run wins, so an
# agent update from the UI (which runs --upgrade without these options) keeps it. "auto" drops it.
compute_agent_memory_limits() {
    _aml_total_kib=""
    if [ -r "$MEMINFO_PATH" ]; then
        _aml_total_kib="$(awk '$1 == "MemTotal:" { print $2; exit }' "$MEMINFO_PATH")"
    fi
    case "$_aml_total_kib" in ''|*[!0-9]*) _aml_total_kib=0 ;; esac
    if [ "$_aml_total_kib" -ge 1024 ]; then
        _aml_total_mib=$((_aml_total_kib / 1024))
        _aml_default_high="$((_aml_total_mib * 40 / 100))M"
        _aml_max_mib=$((_aml_total_mib * 50 / 100))
        # On a host of 8 GiB or less, half the memory is too little for a .NET build: the agent may then use
        # all but 2 GiB, which the system and the deployed applications keep.
        if [ "$_aml_total_mib" -le 8192 ] && [ $((_aml_total_mib - 2048)) -gt "$_aml_max_mib" ]; then
            _aml_max_mib=$((_aml_total_mib - 2048))
        fi
        _aml_default_max="${_aml_max_mib}M"
    else
        log_warn "MemTotal is unreadable in $MEMINFO_PATH: the agent's memory limits are set as shares of the physical memory."
        _aml_default_high="40%"
        _aml_default_max="50%"
    fi
    _aml_default_swap="2G"

    _aml_recorded_high=""
    _aml_recorded_max=""
    _aml_recorded_swap=""
    if [ -f "$AGENT_MEMORY_LIMITS_FILE" ]; then
        # POSIX ERE only (sed -E): GNU's \| alternation is not portable.
        _aml_recorded_high="$(sed -n -E 's/^MemoryHigh=([0-9]+[KMGT]?|[0-9]+%|infinity)$/\1/p' "$AGENT_MEMORY_LIMITS_FILE" | head -n 1)"
        _aml_recorded_max="$(sed -n -E 's/^MemoryMax=([0-9]+[KMGT]?|[0-9]+%|infinity)$/\1/p' "$AGENT_MEMORY_LIMITS_FILE" | head -n 1)"
        _aml_recorded_swap="$(sed -n -E 's/^MemorySwapMax=([0-9]+[KMGT]?|[0-9]+%|infinity)$/\1/p' "$AGENT_MEMORY_LIMITS_FILE" | head -n 1)"
        for _aml_recorded in "$_aml_recorded_high" "$_aml_recorded_max" "$_aml_recorded_swap"; do
            if [ -n "$_aml_recorded" ] && ! memory_limit_valid "$_aml_recorded"; then
                log_warn "Ignoring the recorded memory limit $_aml_recorded in $AGENT_MEMORY_LIMITS_FILE: not a limit systemd reads."
            fi
        done
        memory_limit_valid "$_aml_recorded_high" || _aml_recorded_high=""
        memory_limit_valid "$_aml_recorded_max" || _aml_recorded_max=""
        memory_limit_valid "$_aml_recorded_swap" || _aml_recorded_swap=""
    fi
    case "$MEMORY_HIGH_OPTION" in auto) _aml_recorded_high="" ;; ?*) _aml_recorded_high="$MEMORY_HIGH_OPTION" ;; esac
    case "$MEMORY_MAX_OPTION" in auto) _aml_recorded_max="" ;; ?*) _aml_recorded_max="$MEMORY_MAX_OPTION" ;; esac
    case "$MEMORY_SWAP_MAX_OPTION" in auto) _aml_recorded_swap="" ;; ?*) _aml_recorded_swap="$MEMORY_SWAP_MAX_OPTION" ;; esac

    AGENT_MEMORY_HIGH="${_aml_recorded_high:-$_aml_default_high}"
    AGENT_MEMORY_MAX="${_aml_recorded_max:-$_aml_default_max}"
    AGENT_MEMORY_SWAP_MAX="${_aml_recorded_swap:-$_aml_default_swap}"

    # systemd throttles at MemoryHigh before it kills at MemoryMax: a MemoryHigh above MemoryMax never applies.
    # A default MemoryHigh above a chosen MemoryMax (--memory-max 4G alone on a 16 GB host) follows it down to
    # 80 % of it; only a MemoryHigh the operator chose above MemoryMax is refused.
    _aml_high_mib="$(memory_limit_mib "$AGENT_MEMORY_HIGH")"
    _aml_max_mib="$(memory_limit_mib "$AGENT_MEMORY_MAX")"
    if [ -z "$_aml_recorded_high" ] && [ -n "$_aml_high_mib" ] && [ -n "$_aml_max_mib" ] && [ "$_aml_high_mib" -gt "$_aml_max_mib" ]; then
        AGENT_MEMORY_HIGH="$((_aml_max_mib * 80 / 100))M"
        _aml_high_mib="$((_aml_max_mib * 80 / 100))"
    fi
    if [ -n "$_aml_high_mib" ] && [ -n "$_aml_max_mib" ] && [ "$_aml_high_mib" -gt "$_aml_max_mib" ]; then
        log_error "MemoryHigh=$AGENT_MEMORY_HIGH is above MemoryMax=$AGENT_MEMORY_MAX: give --memory-high a value at most --memory-max."
        exit 1
    fi

    if [ -n "$_aml_recorded_high$_aml_recorded_max$_aml_recorded_swap" ]; then
        {
            [ -z "$_aml_recorded_high" ] || printf 'MemoryHigh=%s\n' "$_aml_recorded_high"
            [ -z "$_aml_recorded_max" ] || printf 'MemoryMax=%s\n' "$_aml_recorded_max"
            [ -z "$_aml_recorded_swap" ] || printf 'MemorySwapMax=%s\n' "$_aml_recorded_swap"
        } > "$AGENT_MEMORY_LIMITS_FILE"
        chmod 644 "$AGENT_MEMORY_LIMITS_FILE"
    else
        rm -f "$AGENT_MEMORY_LIMITS_FILE"
    fi
    # The limits are information; only a MemoryMax under 1 GiB (a .NET build does not fit) is a warning.
    _aml_notice="  Agent memory limits: MemoryMax=$AGENT_MEMORY_MAX MemorySwapMax=$AGENT_MEMORY_SWAP_MAX for the agent and its steps together (OOMPolicy=continue), MemoryHigh=$AGENT_MEMORY_HIGH for each step in its own cgroup: a step past MemoryMax is killed. Raise it with --memory-max SIZE (or infinity), auto returns to the default."
    _aml_max_mib="$(memory_limit_mib "$AGENT_MEMORY_MAX")"
    if [ -n "$_aml_max_mib" ] && [ "$_aml_max_mib" -lt 1024 ]; then
        log_warn "$_aml_notice"
    else
        log_info "$_aml_notice"
    fi
}

write_systemd_unit() {
    log_info "Writing systemd unit: $SYSTEMD_UNIT_PATH"
    EXEC_START="$INSTALL_DIR/Aetheus.Agent.Linux"
    if [ ! -f "$EXEC_START" ]; then
        EXEC_START="/usr/bin/dotnet $INSTALL_DIR/Aetheus.Agent.Linux.dll"
    fi

    # Enable NoNewPrivileges only when no sudo grant is active because it blocks all sudo and setuid
    # escalation; retain the remaining sandbox when an explicit grant requires elevation. See
    # docs/retrospectives/RET-001-erreurs-pipelines-aetheus.md.
    if sudo_grant_enabled; then
        NNP_BLOCK="# RELAXED: a sudo grant (any --enable-* capability that installs a sudoers drop-in, or
# --module deployment) requires NoNewPrivileges=false (sudo needs setgid(0) for 'systemctl reload
# apache2', the certbot helper, etc.). This is a deliberate trade-off (sudo escalation surface) -
# disable those capabilities to restore NoNewPrivileges=true.
NoNewPrivileges=false"
        # A sudo grant is dead on arrival if the elevated (root) process is left with no
        # capabilities: the setuid sudo binary execs as uid 0 but, with an empty bounding set, can't
        # even setgid(0) ('sudo: unable to change to root gid') let alone let apt/systemctl do their
        # work. So when a grant is in play, leave CapabilityBoundingSet at its default (full set) and
        # don't block setuid execution. The remaining sandbox (syscall filter, kernel protections,
        # and ProtectSystem where it still applies) stays; the argv-exact sudoers allow-list is the
        # real boundary.
        SANDBOX_PRIV_BLOCK="RestrictSUIDSGID=false
# CapabilityBoundingSet intentionally left at the default (full set) so the sudo grant can elevate."
    else
        # Set NoNewPrivileges in the sandboxed branch so the rendered service unit retains its
        # zero-elevation boundary. See docs/retrospectives/RET-001-erreurs-pipelines-aetheus.md.
        NNP_BLOCK="# Fully sandboxed: no sudo grant, so privilege escalation is blocked outright.
NoNewPrivileges=true"
        # Fully sandboxed collector: no sudo grant, so strip every capability and block setuid exec.
        SANDBOX_PRIV_BLOCK="RestrictSUIDSGID=true
# CapabilityBoundingSet emptied - a non-root collector needs no capabilities.
CapabilityBoundingSet="
    fi

    # Allow broad writes only for helpers that install or manage system software; keep ProtectSystem
    # strict with narrow writable paths for Apache, certbot, cron, the reboot timer and rkhunter. See
    # docs/retrospectives/RET-001-erreurs-pipelines-aetheus.md.
    READ_WRITE_PATHS_BLOCK=""
    if [ "$ENABLE_PACKAGE_MANAGE" -eq 1 ] || [ "$ENABLE_PATCH_MANAGE" -eq 1 ] \
       || [ "$ENABLE_FIREWALL_MANAGE" -eq 1 ] || [ "$ENABLE_MAIL_SETUP" -eq 1 ] \
       || [ "$ENABLE_DEPLOYMENT" -eq 1 ] || [ "$ENABLE_PORTSENTRY_MANAGE" -eq 1 ] \
       || [ "$ENABLE_TEAMSPEAK_SETUP" -eq 1 ]; then
        PROTECT_SYSTEM_BLOCK="# RELAXED: package/mail/deploy/portsentry/TeamSpeak grants write broad system paths, so the read-only system mount is off.
ProtectSystem=false"
    else
        PROTECT_SYSTEM_BLOCK="ProtectSystem=strict"
        if [ "$ENABLE_APACHE_MANAGE" -eq 1 ]; then
            make_host_folder /etc/apache2
            READ_WRITE_PATHS_BLOCK="$READ_WRITE_PATHS_BLOCK /etc/apache2"
        fi
        if [ "$ENABLE_CRON_MANAGE" -eq 1 ]; then
            # cron-apply writes /etc/cron.d/aetheus-<id> from inside this unit's mount namespace.
            make_host_folder /etc/cron.d
            READ_WRITE_PATHS_BLOCK="$READ_WRITE_PATHS_BLOCK /etc/cron.d"
        fi
        if [ "$ENABLE_HOST_REBOOT" -eq 1 ]; then
            # reboot-timer writes its two units from inside this unit's mount namespace. The directory stays root's: the
            # agent account itself still cannot write there.
            READ_WRITE_PATHS_BLOCK="$READ_WRITE_PATHS_BLOCK /etc/systemd/system"
        fi
        if [ "$ENABLE_RKHUNTER_MANAGE" -eq 1 ]; then
            # rkhunter --update/--propupd write its database, and every run rewrites its log. The '-'
            # lets the unit start before rkhunter is installed.
            READ_WRITE_PATHS_BLOCK="$READ_WRITE_PATHS_BLOCK -/var/lib/rkhunter -/var/log"
        fi
        if [ "$ENABLE_CERTBOT_MANAGE" -eq 1 ]; then
            # Allow the unit's helpers to write challenge files and renewal-check evidence inside
            # its mount namespace. See docs/retrospectives/RET-001-erreurs-pipelines-aetheus.md.
            _rw_acme_webroot="${ACME_WEBROOT_OVERRIDE:-/var/www/aetheus-acme}"
            make_host_folder /etc/letsencrypt /var/lib/letsencrypt /var/log/letsencrypt "$_rw_acme_webroot"
            mkdir -p "$CERTBOT_STATE_DIR"
            READ_WRITE_PATHS_BLOCK="$READ_WRITE_PATHS_BLOCK /etc/letsencrypt /var/lib/letsencrypt /var/log/letsencrypt $_rw_acme_webroot $CERTBOT_STATE_DIR"
        fi
    fi

    # Home directories stay out of reach. The certbot helpers are the one exception: snap-packaged
    # certbot refuses to start unless it can create /root/snap/certbot/<revision> ("cannot create user
    # data directory ... Permission denied"), so with --enable-certbot-manage the homes are an empty
    # tmpfs and only /root/snap is bound in. Without it, every new or renewed certificate failed under
    # this unit (aetheus-nightly 2503, qa.app and qa.api, 2026-10-02).
    #
    # An agent self-update runs this script from aetheus-agent-upgrade.service, which hides the homes
    # itself (ProtectHome=true): /root is read-only there, and a plain mkdir aborted the upgrade, which
    # then rolled back to the old agent (1.2.398 -> 1.2.402, 2026-10-03). The directory is created when
    # the homes are reachable; the leading '-' lets the unit start without it, certbot then failing as
    # it did before rather than the whole agent.
    PROTECT_HOME_BLOCK="ProtectHome=true"
    #
    # ProtectHome=tmpfs exists from systemd 242 only (see the SSH binds below): an older systemd, or one
    # whose version cannot be read, ignores the value and leaves the homes readable. There the unit
    # keeps ProtectHome=true and snap certbot stays unable to create its user data directory.
    if [ "$ENABLE_CERTBOT_MANAGE" -eq 1 ]; then
        if [ "$(systemd_major_version)" -ge 242 ]; then
            if ! make_host_folder /root/snap 2>/dev/null; then
                echo "WARNING: /root/snap cannot be created here (homes hidden); snap certbot needs it, run the installer outside the upgrade worker to create it." >&2
            fi
            PROTECT_HOME_BLOCK="ProtectHome=tmpfs
BindPaths=-/root/snap"
        else
            log_warn "systemd older than 242 (or its version is unreadable): the homes stay hidden with ProtectHome=true and snap certbot cannot create its user data directory under /root/snap."
        fi
    fi

    # Read-only host observation (docs/contracts/security.md, "Read-only host observation rights"):
    # fresh install and --upgrade both end here, so both end with the same rights.
    #  1. The root-owned helper, run by its own oneshot unit before every start of the agent: read ACLs
    #     on the SSH configuration.
    #  2. The unit joins systemd-journal, whose members may read the journal and nothing else: the kernel
    #     messages that name an OOM victim come from it, ProtectKernelLogs=true staying on.
    #  3. The .ssh directory of each login user is bound read-only into the otherwise empty homes. The
    #     list comes from /etc/passwd, which stays readable when this script runs from the upgrade
    #     worker (ProtectHome=true): a '-' skips a directory that does not exist.
    ensure_helper_dir
    render_host_config agent/aetheus-agent-read-grant "$AGENT_READ_GRANT_HELPER_PATH"
    chown root:root "$AGENT_READ_GRANT_HELPER_PATH"
    chmod 755 "$AGENT_READ_GRANT_HELPER_PATH"
    render_host_config agent/aetheus-agent-read-grant.service "$AGENT_READ_GRANT_SERVICE_PATH"
    chown root:root "$AGENT_READ_GRANT_SERVICE_PATH"
    chmod 644 "$AGENT_READ_GRANT_SERVICE_PATH"

    JOURNAL_GROUP_BLOCK="# systemd-journal does not exist on this host: the kernel log cannot be read, OOM kills are counted without a process name."
    if getent group systemd-journal >/dev/null 2>&1; then
        JOURNAL_GROUP_BLOCK="# Read-only access to the systemd journal (kernel messages: the process an OOM kill took). A group, not
# capability: ProtectKernelLogs=true stays on and the agent still cannot write the kernel log.
SupplementaryGroups=systemd-journal"
    fi

    #     ProtectHome=tmpfs exists from systemd 242 only: an older systemd (Debian 10, CentOS 7/8, Ubuntu
    #     18.04) does not know the value, ignores the line and leaves the homes readable. Below 242 the
    #     unit keeps ProtectHome=true and binds nothing; the SSH key files then stay "unknown".
    _ssh_bind=""
    if [ "$(systemd_major_version)" -ge 242 ]; then
        for _ssh_dir in $("$AGENT_READ_GRANT_HELPER_PATH" --list-ssh-dirs); do
            _ssh_bind="$_ssh_bind -$_ssh_dir"
        done
    else
        log_warn "systemd older than 242 (or its version is unreadable): the homes stay hidden with ProtectHome=true and the SSH key files cannot be shown to the agent (they stay unknown)."
    fi
    if [ -n "$_ssh_bind" ]; then
        # Opening any path below the homes needs them replaced by an empty tmpfs; only the listed
        # directories are bound in, read-only.
        if [ "$PROTECT_HOME_BLOCK" = "ProtectHome=true" ]; then
            PROTECT_HOME_BLOCK="ProtectHome=tmpfs"
        fi
        PROTECT_HOME_BLOCK="$PROTECT_HOME_BLOCK
BindReadOnlyPaths=${_ssh_bind# }"
    fi

    # A deployment target needs an ACL mask with execute on the private state directory so the
    # named aetheus-deploy ACL can traverse to $DEPLOY_BASE_DIR. Without deployment, keep 0700.
    STATE_DIRECTORY_MODE="0700"
    if [ "$ENABLE_DEPLOYMENT" -eq 1 ]; then
        STATE_DIRECTORY_MODE="0710"
    fi

    ADDRESS_FAMILIES="AF_UNIX AF_INET AF_INET6"
    if [ "$ENABLE_MAIL_SETUP" -eq 1 ] || [ "$ENABLE_PORTSENTRY_MANAGE" -eq 1 ]; then
        # Postfix postqueue uses getifaddrs(), which needs a netlink socket under this unit's sandbox,
        # and so does iptables-nft, through which unblock-ip removes a DROP rule.
        ADDRESS_FAMILIES="$ADDRESS_FAMILIES AF_NETLINK"
    fi

    compute_agent_memory_limits
    render_host_config agent/aetheus-agent.service "$SYSTEMD_UNIT_PATH"
}

# Faithful "can the agent itself reach the backend?" probe - runs the agent
# binary in --probe-backend mode (one-shot HTTP GET /health/live using the
# same .NET HTTP stack the running agent will use) so TLS/DNS/proxy issues
# invisible to curl surface NOW instead of inside a systemd start timeout.
# Args: $1 = server URL (logged for context only - the probe reads appsettings).
# Returns 0 on reachable, 1 otherwise. Hard-fails by default (the caller may
# choose to demote to a warning via PROBE_BACKEND_SOFT=1).
run_backend_probe() {
    _pb_url="${1:-}"
    _pb_dll="$INSTALL_DIR/Aetheus.Agent.Linux.dll"
    _pb_bin="$INSTALL_DIR/Aetheus.Agent.Linux"

    log_info "Probing backend with the agent runtime (TLS/DNS faithfulness check)..."

    # Pick the deployment shape: single-file binary if present, else dotnet + dll.
    if [ -f "$_pb_bin" ]; then
        set -- "$_pb_bin" --probe-backend
    elif [ -f "$_pb_dll" ] && command -v dotnet >/dev/null 2>&1; then
        set -- dotnet "$_pb_dll" --probe-backend
    else
        log_warn "  No agent binary found at $INSTALL_DIR - skipping runtime probe."
        return 0
    fi

    # Run as the agent user, away from the terminal of root (as_agent), with the install dir as CWD
    # so the probe loads the same appsettings.json the running service will read.
    if ! id "$AGENT_USER" >/dev/null 2>&1; then
        log_warn "  User $AGENT_USER missing - skipping runtime probe (root never runs the agent's files)."
        return 0
    fi
    _pb_rc=0
    # shellcheck disable=SC2016 # expanded by the inner shell
    _pb_output="$(as_agent sh -c 'cd "$1" && shift && exec "$@"' _ "$INSTALL_DIR" "$@" 2>&1)" || _pb_rc=$?

    # Print the probe output verbatim - it already says what happened.
    [ -n "$_pb_output" ] && printf '  %s\n' "$_pb_output"

    if [ "$_pb_rc" -eq 0 ]; then
        return 0
    fi

    # Distinguish a missing .NET runtime from an actual network failure. The .NET
    # apphost returns exit 150 ("framework not found") and prints "No frameworks
    # were found" / "must install or update .NET" - that is NOT a connectivity
    # problem, so reporting it as one (and pointing at TLS/DNS/proxy) sends the
    # operator down the wrong path. This agent build is framework-dependent; the
    # box needs the .NET runtime, or a self-contained agent build.
    if [ "$_pb_rc" -eq 150 ] || printf '%s' "$_pb_output" | grep -qE 'No frameworks were found|must install or update \.NET'; then
        log_error ".NET runtime missing - the agent could not start (exit $_pb_rc)."
        log_error "  This build is framework-dependent and the .NET 10 runtime is not installed here."
        log_error "  This is NOT a backend connectivity problem (the URL above is irrelevant for now)."
        log_error "  Fix: install the .NET 10 runtime, then re-run this installer:"
        log_error "    d=\"\$(mktemp -d)\" && curl -fsSL ${DOTNET_INSTALLER_URL} -o \"\$d/dotnet-install.sh\" \\"
        log_error "      && echo \"${DOTNET_INSTALLER_SHA256}  \$d/dotnet-install.sh\" | sha256sum -c - \\"
        log_error "      && sudo bash \"\$d/dotnet-install.sh\" --version ${DOTNET_RUNTIME_VERSION} --runtime dotnet --install-dir /usr/share/dotnet \\"
        log_error "      && sudo ln -sf /usr/share/dotnet/dotnet /usr/local/bin/dotnet"
        log_error "  Or use a self-contained agent build (no runtime needed on the target)."
        return 1
    fi

    log_error "Agent runtime cannot reach the backend (exit $_pb_rc)."
    if [ -n "$_pb_url" ]; then
        log_error "  Configured ServerUrl: $_pb_url"
    fi
    log_error "  This is the failure that would have eaten the systemd start timeout."
    log_error "  Common causes: TLS cert chain missing for .NET runtime, HTTPS proxy required,"
    log_error "  IPv6-only DNS that the .NET resolver picks differently from curl."
    return 1
}

# Print the most useful diagnostics when something goes wrong.
diagnose_failure() {
    _df_url="${1:-}"
    printf "\n"
    log_info "=== Diagnostics ==="
    log_info "Last 40 log lines:"
    journalctl -u "$SERVICE_NAME" -n 40 --no-pager || log_warn "  journalctl unavailable (exit $?)."
    printf "\n"
    log_info "Service status:"
    # systemctl status exits 3 for a stopped unit and 4 for an unknown one: both are diagnostics shown above.
    systemctl status "$SERVICE_NAME" --no-pager -l || [ $? -le 4 ] || log_warn "  systemctl status failed."
    printf "\n"
    log_info "Next steps:"
    if [ -n "$_df_url" ]; then
        log_info "  - Verify API reachable: curl -s -o /dev/null -w '%{http_code}\\n' ${_df_url}/health/live"
    fi
    log_info "  - Tail logs: journalctl -u $SERVICE_NAME -f"
    log_info "  - If the registration token is stale or already consumed, generate a"
    log_info "    fresh one in the web UI and re-run: sudo sh $0"
    log_info "  - Config: $INSTALL_DIR/appsettings.json"
}

# Wait for service to become active, then scan journal for enrollment outcome.
# Args: $1 = server URL (for diagnostic hint), $2 = since timestamp (ISO, optional).
# Returns 0 on healthy, 1 otherwise.
run_health_check() {
    _hc_url="${1:-}"
    _hc_since="${2:-}"
    printf "\n"
    log_info "Running health check..."

    # Phase 1 - wait for "active" state. Type=notify means the host signals ready
    # as soon as ExecuteAsync starts, typically within 2-5s. Give it up to 20s.
    _hc_waited=0
    _hc_max=20
    while [ "$_hc_waited" -lt "$_hc_max" ]; do
        if systemctl is-active --quiet "$SERVICE_NAME" 2>/dev/null; then
            break
        fi
        sleep 1
        _hc_waited=$((_hc_waited + 1))
    done

    if ! systemctl is-active --quiet "$SERVICE_NAME" 2>/dev/null; then
        log_error "Service did not reach 'active' within ${_hc_max}s."
        diagnose_failure "$_hc_url"
        return 1
    fi
    log_info "  Service active after ${_hc_waited}s."

    # Phase 2 - enrollment alone is not readiness: protocol/capabilities are authoritative only
    # after the initial heartbeat. Do not return success while the UI can still observe P? and an
    # empty capability set.
    log_info "  Waiting up to 45s for enrollment and initial compatibility heartbeat..."
    _hc_waited=0
    _hc_max=45
    _hc_enrolled=0
    _hc_contract_ready=0
    _hc_journal=""
    while [ "$_hc_waited" -lt "$_hc_max" ]; do
        if [ -n "$_hc_since" ]; then
            _hc_journal="$(journalctl -u "$SERVICE_NAME" --since "$_hc_since" --no-pager 2>/dev/null || echo '')"
        else
            _hc_journal="$(journalctl -u "$SERVICE_NAME" -n 200 --no-pager 2>/dev/null || echo '')"
        fi
        printf '%s\n' "$_hc_journal" | grep -qE 'Enrolled successfully|Agent already enrolled|Agent is enrolled and ready' \
            && _hc_enrolled=1
        printf '%s\n' "$_hc_journal" | grep -Fq 'Initial heartbeat sent; agent contract is ready' \
            && _hc_contract_ready=1
        if [ "$_hc_enrolled" -eq 1 ] && [ "$_hc_contract_ready" -eq 1 ]; then
            break
        fi
        if printf '%s\n' "$_hc_journal" | grep -qE 'Enrollment failed|Enrollment HTTP call.*failed|No registration token configured|credentials is missing or unreadable|Enrollment failed after [0-9]+ attempts'; then
            break
        fi
        if ! systemctl is-active --quiet "$SERVICE_NAME" 2>/dev/null; then
            break
        fi
        sleep 1
        _hc_waited=$((_hc_waited + 1))
    done

    # Negative signals (most recent match wins).
    _hc_err="$(printf '%s\n' "$_hc_journal" \
        | grep -E 'Enrollment failed|Enrollment HTTP call.*failed|No registration token configured|credentials is missing or unreadable|Enrollment failed after [0-9]+ attempts' \
        | tail -1)"

    if [ -n "$_hc_err" ]; then
        log_error "Enrollment problem detected in logs:"
        log_error "  $_hc_err"
        diagnose_failure "$_hc_url"
        return 1
    fi

    # Positive signals.
    if [ "$_hc_enrolled" -eq 1 ] && [ "$_hc_contract_ready" -eq 1 ]; then
        _hc_server_id="$(printf '%s\n' "$_hc_journal" \
            | grep -oE 'Server ID [a-zA-Z0-9-]+' | tail -1)"
        if [ -n "$_hc_server_id" ]; then
            log_info "  Enrollment OK (${_hc_server_id})."
        else
            log_info "  Enrollment OK."
        fi
        if ! systemctl is-active --quiet "$SERVICE_NAME" 2>/dev/null; then
            log_warn "  ...but service is no longer active. Investigating."
            diagnose_failure "$_hc_url"
            return 1
        fi
        return 0
    fi

    if [ "$_hc_enrolled" -ne 1 ]; then
        log_error "  No successful enrollment outcome was observed; installation fails closed."
    else
        log_error "  Enrollment succeeded but no initial compatibility heartbeat was observed; installation fails closed."
    fi
    diagnose_failure "$_hc_url"
    return 1
}

# Check all required host templates before changing the host because every mode except purge renders
# them. See docs/retrospectives/RET-001-erreurs-pipelines-aetheus.md.
if [ "$MODE" != "purge" ]; then
    require_host_config
fi

# =============================================================================
# Mode: BOOTSTRAP UPDATE SUPERVISOR
# =============================================================================
if [ "$MODE" = "bootstrap-update-supervisor" ]; then
    log_info "BOOTSTRAP mode: installing only the root-owned agent update supervisor."
    if [ ! -f "$INSTALL_DIR/appsettings.json" ]; then
        log_error "No existing config at $INSTALL_DIR/appsettings.json."
        exit 1
    fi
    if ! systemctl list-unit-files 2>/dev/null | grep -q "^${SERVICE_NAME}\.service"; then
        log_error "Service ${SERVICE_NAME} is not installed."
        exit 1
    fi
    EXISTING_URL="$(installed_server_url)"
    resolve_update_server_url "$EXISTING_URL" || exit 1
    case "$UPDATE_SERVER_URL" in https://*) ;; *) log_error "The update URL must use HTTPS: $UPDATE_SERVER_URL"; exit 1 ;; esac
    install_agent_update_supervisor "$UPDATE_SERVER_URL"
    for _supervisor_file in \
        "$AGENT_POSTURE_VERSION_FILE" "$AGENT_UPDATE_URL_FILE" \
        "$AGENT_UPDATE_WORKER_PATH" "$AGENT_UPDATE_SERVICE_PATH" "$AGENT_UPDATE_PATH_PATH"; do
        [ -f "$_supervisor_file" ] || { log_error "Supervisor file missing: $_supervisor_file"; exit 1; }
        [ "$(stat -c %u "$_supervisor_file")" = 0 ] || { log_error "Supervisor file is not root-owned: $_supervisor_file"; exit 1; }
        [ "$(stat -c %g "$_supervisor_file")" = 0 ] || { log_error "Supervisor file group is not root: $_supervisor_file"; exit 1; }
    done
    [ "$(cat "$AGENT_POSTURE_VERSION_FILE")" = "$AGENT_POSTURE_VERSION" ] || exit 1
    [ "$(stat -c %a "$AGENT_POSTURE_VERSION_FILE")" = 644 ] || exit 1
    [ "$(stat -c %a "$AGENT_UPDATE_URL_FILE")" = 600 ] || exit 1
    [ "$(stat -c %a "$AGENT_UPDATE_WORKER_PATH")" = 755 ] || exit 1
    [ "$(stat -c %a "$AGENT_UPDATE_SERVICE_PATH")" = 644 ] || exit 1
    [ "$(stat -c %a "$AGENT_UPDATE_PATH_PATH")" = 644 ] || exit 1
    systemctl is-enabled --quiet aetheus-agent-upgrade.path
    systemctl is-active --quiet aetheus-agent-upgrade.path
    log_info "Agent update supervisor bootstrap complete; the running agent binary was not replaced."
    exit 0
fi

# =============================================================================
# Mode: PURGE
# =============================================================================
if [ "$MODE" = "purge" ]; then
    log_warn "PURGE mode: this will remove the service, $INSTALL_DIR, $WORK_DIR, and the $AGENT_USER user."
    log_warn "  $WORK_DIR is erased whole and for good, with the backups and the data of the applications deployed there:"
    report_application_data log_warn "Erasing"
    log_warn "  Copy elsewhere first what must be kept."
    if [ "$ASSUME_YES" -ne 1 ]; then
        printf "Type 'PURGE' to confirm: "
        read _confirm
        if [ "$_confirm" != "PURGE" ]; then
            log_info "Aborted."
            exit 0
        fi
    fi

    log_info "Stopping and disabling service..."
    stop_and_disable_service
    if [ -f "$AGENT_UPDATE_PATH_PATH" ]; then
        systemctl disable --now aetheus-agent-upgrade.path
    fi
    rm -f "$AGENT_UPDATE_SERVICE_PATH" "$AGENT_UPDATE_PATH_PATH" \
        "$AGENT_UPDATE_WORKER_PATH" "$AGENT_UPDATE_URL_FILE" \
        "$AGENT_POSTURE_VERSION_FILE" "$AGENT_UPDATE_REQUEST_FILE"
    remove_systemd_unit
    rm -f "$NEEDRESTART_CONF_FILE"

    # Take the agent account's read ACLs back (SSH configuration) before the account and the helper go.
    if [ -x "$AGENT_READ_GRANT_HELPER_PATH" ]; then
        "$AGENT_READ_GRANT_HELPER_PATH" --revoke \
            || log_warn "  Revoking the agent read ACLs failed; check the SSH configuration ACLs by hand."
    fi
    rm -f "$AGENT_READ_GRANT_HELPER_PATH" "$AGENT_READ_GRANT_SERVICE_PATH"
    systemctl daemon-reload
    # The distribution's Apache log rotation, before the helper directory holding its copy goes.
    restore_apache_log_retention
    # And the ACLs the installer granted itself (Apache, Certbot, logs, web root), while the account
    # still exists: setfacl names the entries by user name, and userdel below would orphan them.
    if id "$AGENT_USER" >/dev/null 2>&1; then
        # First, so that the agent can change nothing below the Apache sites any more.
        revoke_agent_acls
        revoke_apache_manage
    fi

    if [ -f "$SUDOERS_FILE" ]; then
        log_info "Removing sudoers file..."
        rm -f "$SUDOERS_FILE"
    fi
    if [ -f "$APACHE_MANAGE_SUDOERS_FILE" ]; then
        log_info "Removing Apache-manage sudoers file..."
        rm -f "$APACHE_MANAGE_SUDOERS_FILE"
    fi
    rm -f "$APACHE_CONFIGTEST_HELPER_PATH"
    rm -f "$APACHE_MODULE_HELPER_PATH"
    rm -f "$APACHE_READ_SITE_HELPER_PATH"
    rm -f "$APACHE_RELOAD_HELPER_PATH"
    if [ -f "$RKHUNTER_MANAGE_SUDOERS_FILE" ]; then
        log_info "Removing RKHunter-manage sudoers file..."
        rm -f "$RKHUNTER_MANAGE_SUDOERS_FILE" "$RKHUNTER_HELPER_PATH"
    fi
    if [ -f "$CRON_MANAGE_SUDOERS_FILE" ] || [ -f "$PORTSENTRY_MANAGE_SUDOERS_FILE" ] || \
       [ -f "$SERVICE_ENABLE_SUDOERS_FILE" ] || [ -f "$PACKAGE_MANAGE_SUDOERS_FILE" ] || \
       [ -f "$PATCH_MANAGE_SUDOERS_FILE" ] || [ -f "$REBOOT_MANAGE_SUDOERS_FILE" ] || [ -f "$SYSTEM_UPDATE_SUDOERS_FILE" ] || [ -f "$FIREWALL_MANAGE_SUDOERS_FILE" ] || \
       [ -f "$MAIL_MANAGE_SUDOERS_FILE" ] || [ -f "$DEPLOY_MANAGE_SUDOERS_FILE" ] || \
       [ -f "$CERTBOT_MANAGE_SUDOERS_FILE" ] || [ -f "$TEAMSPEAK_SETUP_SUDOERS_FILE" ] || \
       [ -d "$AETHEUS_HELPER_DIR" ]; then
        log_info "Removing privileged-capability sudoers files + helpers..."
        rm -f "$CRON_MANAGE_SUDOERS_FILE" "$PORTSENTRY_MANAGE_SUDOERS_FILE" "$SERVICE_ENABLE_SUDOERS_FILE"
        rm -f "$PACKAGE_MANAGE_SUDOERS_FILE" "$PATCH_MANAGE_SUDOERS_FILE" "$SYSTEM_UPDATE_SUDOERS_FILE" "$FIREWALL_MANAGE_SUDOERS_FILE" "$MAIL_MANAGE_SUDOERS_FILE" "$DEPLOY_MANAGE_SUDOERS_FILE"
        remove_host_reboot
        rm -f "$CERTBOT_MANAGE_SUDOERS_FILE" "$TEAMSPEAK_SETUP_SUDOERS_FILE"
        rm -f "$CRON_HELPER_PATH" "$UNBLOCK_HELPER_PATH" "$PORTSENTRY_SETUP_HELPER_PATH" "$MAIL_SETUP_HELPER_PATH" "$MAIL_MANAGE_HELPER_PATH" "$DEPLOY_RESTART_HELPER_PATH" "$FIREWALL_HELPER_PATH" "$SYSTEM_UPDATE_HELPER_PATH"
        rm -f "$CERTBOT_ISSUE_HELPER_PATH" "$CERTBOT_MANAGE_HELPER_PATH" "$TEAMSPEAK_SETUP_HELPER_PATH"
        remove_system_update
        remove_folder_if_empty "$AETHEUS_HELPER_DIR"
    fi
    purge_certbot_traces
    # Deployment unit template lives under /etc/systemd/system (not $AETHEUS_HELPER_DIR); remove it too.
    # Deployed app instances under $WORK_DIR/deploy go away with the $WORK_DIR rm -rf below.
    if [ -f "$DEPLOY_UNIT_TEMPLATE_PATH" ]; then
        log_info "Removing deploy unit template..."
        rm -f "$DEPLOY_UNIT_TEMPLATE_PATH"
        systemctl daemon-reload
    fi

    # cd out of INSTALL_DIR in case the script is running from inside it;
    # rm -rf is fine for open file descriptors but some shells get upset
    # if their CWD disappears.
    cd /

    if [ -d "$INSTALL_DIR" ]; then
        log_info "Removing $INSTALL_DIR..."
        erase_folder "$INSTALL_DIR"
    fi
    # Previous agent files a rollback could not put back (agent-posture-upgrade, keep_saved_files).
    rm -rf -- /var/lib/aetheus-agent-previous.*

    if [ -d "$WORK_DIR" ]; then
        log_info "Removing $WORK_DIR..."
        erase_folder "$WORK_DIR"
    fi

    if id "$AGENT_USER" >/dev/null 2>&1; then
        # Only a membership this installer recorded is withdrawn (decision D12); one it did not add is
        # not its to remove.
        if docker_group_added_by_installer; then
            gpasswd -d "$AGENT_USER" docker >/dev/null || log_warn "  Could not remove $AGENT_USER from the docker group."
        fi
        if id -nG "$AGENT_USER" | tr ' ' '\n' | grep -qx teamspeak; then
            gpasswd -d "$AGENT_USER" teamspeak >/dev/null || log_warn "  Could not remove $AGENT_USER from the teamspeak group."
        fi
        log_info "Deleting user $AGENT_USER..."
        userdel "$AGENT_USER" 2>/dev/null || log_warn "userdel reported issues (non-fatal)"
        # Group is auto-removed by userdel on distros using USERGROUPS_ENAB yes;
        # clean up explicitly just in case.
        if getent group "$AGENT_GROUP" >/dev/null 2>&1; then
            groupdel "$AGENT_GROUP" 2>/dev/null || log_warn "groupdel reported issues (non-fatal)"
        fi
    fi
    if getent group "$DEPLOY_READ_GROUP" >/dev/null 2>&1; then
        groupdel "$DEPLOY_READ_GROUP" || log_warn "  Could not remove the group $DEPLOY_READ_GROUP."
    fi

    rm -f "$DOCKER_GROUP_MARKER_FILE" "$APACHE_STICKY_MARKER_FILE" "$TEAMSPEAK_MARKER_FILE" "$AGENT_MEMORY_LIMITS_FILE"

    log_info ""
    remove_recorded_additions
    log_info "Purge complete. The agent is fully removed from this system."
    # Empty on a server that never held the production secrets: nothing to keep then.
    if [ -d "$PRODUCTION_STATE_DIR" ] && ! rmdir "$PRODUCTION_STATE_DIR" 2>/dev/null; then
        log_info "  Kept: $PRODUCTION_STATE_DIR (production secrets)."
    fi
    exit 0
fi

# Restores the executable bit on the native binaries the agent runs, in the prepared files ($1) before they
# land in $INSTALL_DIR. A tarball packed on Windows (.NET TarFile) loses the Unix +x bit, so this is never
# left to the archive. Two kinds of binary:
#   - Aetheus.Agent.Linux: the self-contained apphost that systemd ExecStart and the pre-start probe
#     run directly (absent in a framework-dependent build, hence the existence check).
#   - aetheus-fn/<rid>/aetheus-fn: the pipeline-functions executable (PLAN-002 lot 1.0g), one per
#     Linux C library. It is bind-mounted read-only into a step container that runs as a non-root
#     user, so it must be world-readable and world-executable (755), not only owner-executable.
restore_executable_modes() {
    if [ -f "$1/Aetheus.Agent.Linux" ]; then
        chmod +x "$1/Aetheus.Agent.Linux"
    fi
    for _fn_bin in "$1"/aetheus-fn/*/aetheus-fn; do
        [ -f "$_fn_bin" ] || continue
        chmod 755 "$_fn_bin"
    done
}

# What the host files written after the payload need, with a margin: units, helpers, sudoers, configuration, dated copy of
# the production secrets.
HOST_FILES_KIB=8192

# Stops when a file system the run writes to has not the room for it. The payload of $1 goes next to INSTALL_DIR and is
# renamed into it, or copied when INSTALL_DIR is a file system of its own. Counts what root can still write; a file system
# that does not say how much is left is not judged here: the copy then fails by itself.
require_room() {
    _rr_payload="$(du -sk --exclude="$1/data" --exclude="$1/plugins" --exclude="$1/teamspeak" "$1" | cut -f1)"
    _rr_payload="${_rr_payload:-0}"
    for _rr_place in "$(dirname "$INSTALL_DIR")" "$INSTALL_DIR" "$WORK_DIR" "$PRODUCTION_STATE_DIR" "$AETHEUS_HELPER_DIR" /etc "${TMPDIR:-/tmp}"; do
        _rr_need="$HOST_FILES_KIB"
        case "$_rr_place" in "$(dirname "$INSTALL_DIR")"|"$INSTALL_DIR") _rr_need=$((HOST_FILES_KIB + _rr_payload)) ;; esac
        while [ ! -d "$_rr_place" ]; do _rr_place="$(dirname "$_rr_place")"; done
        _rr_blocks="$(stat -f -c %f "$_rr_place")" && _rr_size="$(stat -f -c %S "$_rr_place")" || continue
        _rr_free=$((_rr_blocks * _rr_size / 1024))
        if [ "$_rr_free" -lt "$_rr_need" ]; then
            log_error "Not enough disk space for $_rr_place: $_rr_free KiB left, $_rr_need KiB needed. Nothing was changed."
            exit 1
        fi
    done
}

# Whether $2 holds, byte for byte, every entry stage_payload copies from the folder $1.
payload_copied_whole() {
    for _pcw_entry in "$1"/* "$1"/.[!.]* "$1"/..?*; do
        [ -e "$_pcw_entry" ] || continue
        case "${_pcw_entry##*/}" in
            appsettings.json|data|plugins|teamspeak|"$UPGRADE_STAGING_MARKER") continue ;;
        esac
        diff -rq -- "$_pcw_entry" "$2/${_pcw_entry##*/}" || return 1
    done
}

# Prepares the new files of the folder $1 (an extracted archive, the private upgrade copy or INSTALL_DIR itself) in a
# folder only root can enter, next to INSTALL_DIR: everything but appsettings.json, what the agent writes for itself
# (data/, plugins/, teamspeak/) and the upgrade marker, with the final modes. Nothing on the host changes yet; a payload
# holding anything but folders and regular files is refused, and so is one that could not be copied whole (a full disk):
# the run stops here. The EXIT trap removes the folder.
stage_payload() {
    mkdir -p "$(dirname "$INSTALL_DIR")"
    if ! PAYLOAD_STAGE="$(mktemp -d "$(dirname "$INSTALL_DIR")/.aetheus-agent-payload.XXXXXX")"; then
        PAYLOAD_STAGE=""
        log_error "Could not create a folder next to $INSTALL_DIR for the new files. Nothing was changed."
        exit 1
    fi
    trap remove_upgrade_staging EXIT
    trap 'exit 129' HUP
    trap 'exit 130' INT
    trap 'exit 143' TERM
    _sp_copied=1
    if [ "$(physical_dir "$1")" = "$(physical_dir "$INSTALL_DIR")" ]; then
        copy_installed_agent "$1" "$PAYLOAD_STAGE" || _sp_copied=0
        [ "$_sp_copied" -eq 0 ] || refuse_installer_of_the_agent
    else
        # "{} +", never "{} \;": find reports the failure of a command only in the first form.
        find "$1" -maxdepth 1 -mindepth 1 \
            ! -name 'appsettings.json' ! -name data ! -name plugins ! -name teamspeak \
            ! -name "$UPGRADE_STAGING_MARKER" \
            -exec cp -RP -t "$PAYLOAD_STAGE" -- {} + || _sp_copied=0
    fi
    if [ "$_sp_copied" -ne 1 ]; then
        log_error "Could not copy all the agent files next to $INSTALL_DIR (disk full? see above). Nothing was changed."
        exit 1
    fi
    _sp_other="$(find "$PAYLOAD_STAGE" ! -type d ! -type f -print | head -n 5)"
    if [ -n "$_sp_other" ]; then
        log_error "The agent files hold something other than folders and regular files; nothing was changed:"
        printf '%s\n' "$_sp_other"
        exit 1
    fi
    # Not when the source is INSTALL_DIR: the agent account can change it meanwhile, and root opens nothing there.
    if [ "$(physical_dir "$1")" != "$(physical_dir "$INSTALL_DIR")" ] && ! payload_copied_whole "$1" "$PAYLOAD_STAGE"; then
        log_error "The copy of the agent files next to $INSTALL_DIR differs from $1 (see above). Nothing was changed."
        exit 1
    fi
    chown -hR root:root "$PAYLOAD_STAGE"
    chmod -R go-w,ug-s "$PAYLOAD_STAGE"
    restore_executable_modes "$PAYLOAD_STAGE"
}

# In stage_payload, for a run started in INSTALL_DIR: the files are about to become root's, and root renders the templates and
# runs the installer again at the next upgrade. Those two must come from root's own copy, never from the agent account.
refuse_installer_of_the_agent() {
    id "$AGENT_USER" >/dev/null 2>&1 || return 0
    for _ria_name in "$INSTALLER_SELF_NAME" "$INSTALLER_TEMPLATES_NAME"; do
        [ -e "$PAYLOAD_STAGE/$_ria_name" ] || continue
        [ -n "$(paths_others_can_change "$PAYLOAD_STAGE/$_ria_name")" ] || continue
        log_error "Refused: $AGENT_USER can change $INSTALL_DIR/$_ria_name, which root would run or trust. Nothing was changed."
        log_error "Start again from a fresh archive outside $INSTALL_DIR: the command of the \"add an agent\" page does it."
        exit 1
    done
}

# Stops when the prepared files lack what root runs or trusts later, or the agent itself. place_payload replaces what
# carries those names in INSTALL_DIR, so own_install_dir never makes root's a file the agent account left there.
check_payload_stage() {
    _cps_missing=""
    for _cps_name in "$INSTALLER_SELF_NAME" "$INSTALLER_TEMPLATES_NAME/manifest"; do
        [ -s "$PAYLOAD_STAGE/$_cps_name" ] || _cps_missing="$_cps_missing $_cps_name"
    done
    [ -s "$PAYLOAD_STAGE/Aetheus.Agent.Linux.dll" ] || [ -s "$PAYLOAD_STAGE/Aetheus.Agent.Linux" ] || _cps_missing="$_cps_missing Aetheus.Agent.Linux"
    if [ -n "$_cps_missing" ]; then
        log_error "The agent files are not whole, missing or empty:$_cps_missing. Extract the whole archive again. Nothing was changed."
        exit 1
    fi
}

# Puts the prepared files in INSTALL_DIR, which root takes back first: each entry replaces the one of the same name whole,
# so nothing the agent left there, a link or an open file, is written through or kept. The other entries stay.
# own_install_dir gives the folder back.
place_payload() {
    mkdir -p "$INSTALL_DIR"
    if ! take_dir_back "$INSTALL_DIR/."; then
        log_error "Cannot take $INSTALL_DIR back to replace the agent files."
        exit 1
    fi
    for _pp_entry in "$PAYLOAD_STAGE"/* "$PAYLOAD_STAGE"/.[!.]* "$PAYLOAD_STAGE"/..?*; do
        [ -e "$_pp_entry" ] || continue
        rm -rf -- "${INSTALL_DIR:?}/${_pp_entry##*/}"
        mv -T -- "$_pp_entry" "$INSTALL_DIR/${_pp_entry##*/}"
    done
    rm -rf -- "$PAYLOAD_STAGE"
    PAYLOAD_STAGE=""
}

# Ownership of INSTALL_DIR after the install or the upgrade. The agent owns what it runs and writes
# (binaries, appsettings.json, data/, teamspeak/). Root alone owns what root runs on the next upgrade
# started from INSTALL_DIR: install-agent-linux.sh and agent-host-config/ (templates of the root
# helpers, sudoers and units), never writable by group or others. The folder itself is root's,
# given back last, writable by the agent's group so the agent can still write appsettings.json and data/, and sticky
# so it can neither rename nor replace the two root entries. reexec_upgrade_from_staging checks
# exactly this before running anything from INSTALL_DIR as root.
own_install_dir() {
    if ! take_dir_back "$INSTALL_DIR/."; then
        log_error "Cannot take $INSTALL_DIR back to set the owners of the agent files."
        exit 1
    fi
    for _oid_entry in "$INSTALL_DIR"/* "$INSTALL_DIR"/.[!.]* "$INSTALL_DIR"/..?*; do
        [ -e "$_oid_entry" ] && [ ! -L "$_oid_entry" ] || continue
        case "${_oid_entry##*/}" in
            "$INSTALLER_SELF_NAME"|"$INSTALLER_TEMPLATES_NAME"|.aetheus-server-url) ;;
            *) give_tree_to_agent "$_oid_entry" ;;
        esac
    done
    for _oid_entry in "$INSTALL_DIR/$INSTALLER_SELF_NAME" "$INSTALL_DIR/$INSTALLER_TEMPLATES_NAME"; do
        if [ -L "$_oid_entry" ]; then
            log_warn "  $_oid_entry is a symbolic link, left as it is: in-place upgrades will be refused."
            continue
        fi
        [ -e "$_oid_entry" ] || continue
        chown -R root:root "$_oid_entry"
        # chmod never follows a link found inside (find lists it, ! -type l skips it).
        find "$_oid_entry" ! -type l -exec chmod go-w {} +
    done
    if [ -f "$INSTALL_DIR/$INSTALLER_SELF_NAME" ] && [ ! -L "$INSTALL_DIR/$INSTALLER_SELF_NAME" ]; then
        chmod 755 "$INSTALL_DIR/$INSTALLER_SELF_NAME"
    fi
    chown root:"$AGENT_GROUP" "$INSTALL_DIR"
    chmod 1775 "$INSTALL_DIR"
}

# =============================================================================
# Mode: UPGRADE
# =============================================================================
if [ "$MODE" = "upgrade" ]; then
    log_info "UPGRADE mode: replacing binaries + service, preserving config and data."

    # Preconditions: existing install must be present.
    if [ ! -f "$INSTALL_DIR/appsettings.json" ]; then
        log_error "No existing config at $INSTALL_DIR/appsettings.json."
        log_error "Upgrade requires a prior installation. Use the default mode to install fresh."
        exit 1
    fi
    if ! systemctl list-unit-files 2>/dev/null | grep -q "^${SERVICE_NAME}\.service"; then
        log_error "Service ${SERVICE_NAME} not installed. Use the default mode to install fresh."
        exit 1
    fi

    SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"

    # Never copy over the directory this script runs from: a run started in $INSTALL_DIR has
    # re-executed itself from a private temp copy before the arguments were parsed (see
    # reexec_upgrade_from_staging), so reaching this point from $INSTALL_DIR means that step
    # did not happen, and the copy below would rewrite this very file while it runs.
    if [ "$(physical_dir "$SCRIPT_DIR")" = "$(physical_dir "$INSTALL_DIR")" ]; then
        log_error "The upgrade is still running from $INSTALL_DIR instead of its private temp copy; stopping before any change."
        exit 1
    fi

    if [ ! -f "$SCRIPT_DIR/Aetheus.Agent.Linux.dll" ] && [ ! -f "$SCRIPT_DIR/Aetheus.Agent.Linux" ]; then
        log_error "New agent binaries not found in $SCRIPT_DIR."
        exit 1
    fi

    # Capture the server URL from the existing config for the health-check hint.
    EXISTING_URL="$(installed_server_url)"
    # The supervisor's download URL never follows that agent-written value (see resolve_update_server_url);
    # resolved before anything is stopped, so a refusal changes nothing.
    resolve_update_server_url "$EXISTING_URL" || exit 1

    log_info "Preparing the new files next to $INSTALL_DIR..."
    require_room "$SCRIPT_DIR"
    stage_payload "$SCRIPT_DIR"
    check_payload_stage

    # An update leaves the service enabled or disabled as it found it.
    _service_was_enabled=0
    if systemctl is-enabled --quiet "$SERVICE_NAME" 2>/dev/null; then _service_was_enabled=1; fi

    log_info "Stopping service before swapping binaries..."
    AGENT_STOPPED=1
    stop_service

    log_info "Replacing the agent files in $INSTALL_DIR (preserving appsettings.json)..."
    place_payload

    # Re-chown in case new files came in as root (the installer and its templates stay root's).
    if id "$AGENT_USER" >/dev/null 2>&1; then
        own_install_dir
        hand_config_to_agent "$INSTALL_DIR/appsettings.json"
    else
        log_warn "User $AGENT_USER missing - upgrade continued but service will fail to start. Run default install mode."
    fi

    # Preserve the operator's existing elevation posture across the upgrade
    # (never silently widen or drop it); explicit --enable-* flags override.
    derive_existing_posture
    ensure_optional_packages
    ensure_icu || log_warn "  Going on without ICU: the health check below shows whether the agent starts."
    apply_sudoers
    write_systemd_unit
    write_needrestart_exclusion
    install_agent_update_supervisor "$UPDATE_SERVER_URL"
    if id "$AGENT_USER" >/dev/null 2>&1; then
        apply_read_acls
        ensure_docker_group
        ensure_teamspeak_access
    fi

    # Pre-start runtime probe: an upgraded binary can ship with a newer .NET
    # runtime that handles TLS differently, so re-verify the agent itself can
    # reach the backend BEFORE we ask systemd to start it.
    if ! run_backend_probe "$EXISTING_URL"; then
        exit 1
    fi

    write_installed_at_marker

    _service_start_ts="$(date -u +"%Y-%m-%d %H:%M:%S UTC")"
    log_info "Reloading systemd and starting service..."
    systemctl daemon-reload
    if [ "$_service_was_enabled" -eq 1 ]; then
        systemctl enable "$SERVICE_NAME"
    else
        log_info "  $SERVICE_NAME was disabled before this update and stays so: it runs now, not at the next boot (systemctl enable $SERVICE_NAME changes that)."
    fi
    systemctl start "$SERVICE_NAME"

    if ! run_health_check "$EXISTING_URL" "$_service_start_ts"; then
        exit 1
    fi
    AGENT_STOPPED=0

    log_info ""
    log_info "Upgrade complete."
    log_info "  Config preserved: $INSTALL_DIR/appsettings.json"
    log_info "  Data preserved:   $WORK_DIR"
    log_info "  Logs:             journalctl -u $SERVICE_NAME -f"
    print_posture_summary
    exit 0
fi

# =============================================================================
# Mode: INSTALL (default)
# =============================================================================

# --- Interactive prompts ---
if [ -z "$SERVER_URL" ]; then
    if [ -n "$URL_FROM_MARKER" ] && [ "$URL_FROM_MARKER" != "https://aetheus.example.com" ]; then
        SERVER_URL="$URL_FROM_MARKER"
        log_info "Using server URL from marker: $SERVER_URL"
    else
        printf "Aetheus server URL [%s]: " "$DEFAULT_SERVER_URL"
        read SERVER_URL
        if [ -z "$SERVER_URL" ]; then
            SERVER_URL="$DEFAULT_SERVER_URL"
        fi
    fi
fi

if [ -z "$REG_TOKEN" ]; then
    printf "Registration token (input hidden): "
    # Only a terminal has an echo to hide; piped input has none.
    if [ -t 0 ]; then stty -echo; fi
    read REG_TOKEN
    if [ -t 0 ]; then stty echo; fi
    printf "\n"
fi

if [ -z "$REG_TOKEN" ]; then
    log_error "Registration token cannot be empty. Generate one in the Aetheus web UI."
    exit 1
fi

TOKEN_LEN=${#REG_TOKEN}
if [ "$TOKEN_LEN" -gt 10 ]; then
    TOKEN_FIRST="$(printf '%s' "$REG_TOKEN" | cut -c1-5)"
    TOKEN_LAST="$(printf '%s' "$REG_TOKEN" | cut -c$((TOKEN_LEN - 4))-)"
    printf "  Token received: %s...%s (%d chars)\n" "$TOKEN_FIRST" "$TOKEN_LAST" "$TOKEN_LEN"
else
    printf "  Token received: %d chars\n" "$TOKEN_LEN"
fi

# --- Prefer HTTPS for a remote backend ---
# The agent publishes its own ServerUrl as the package base URL, and NuGet refuses to
# push over plain HTTP ("NuGet requires HTTPS sources"), which broke the observability
# package publisher in production. Upgrade a remote http:// endpoint to https:// only
# when HTTPS actually answers, so a local or self-hosted dev backend keeps working.
case "$SERVER_URL" in
    http://*)
        SERVER_URL_HOST="${SERVER_URL#http://}"
        SERVER_URL_HOST="${SERVER_URL_HOST%%/*}"
        SERVER_URL_HOST="${SERVER_URL_HOST%%:*}"
        case "$SERVER_URL_HOST" in
            localhost|127.*|::1|host.docker.internal|10.*|192.168.*|172.1[6-9].*|172.2[0-9].*|172.3[01].*)
                log_info "Keeping http:// for local backend $SERVER_URL_HOST."
                ;;
            *)
                SERVER_URL_HTTPS="https://${SERVER_URL#http://}"
                if command -v curl >/dev/null 2>&1; then
                    HTTPS_PROBE="$(curl -s -o /dev/null -w "%{http_code}" --max-time 10 "${SERVER_URL_HTTPS}/health/live" 2>/dev/null || echo "000")"
                    if [ "$HTTPS_PROBE" = "200" ]; then
                        log_warn "Server URL was http://; HTTPS answers, switching to $SERVER_URL_HTTPS."
                        log_warn "  Plain HTTP breaks NuGet package publishing and sends the enrolment token in clear."
                        SERVER_URL="$SERVER_URL_HTTPS"
                    else
                        log_warn "Server URL uses http:// and HTTPS did not answer (got $HTTPS_PROBE) - keeping http://."
                        log_warn "  NuGet package publishing will refuse this source."
                    fi
                fi
                ;;
        esac
        ;;
esac

# --- Refuse an address the update supervisor would refuse (INST-27c) ---
# install_agent_update_supervisor asks the same question once the new agent is in place: asked only there, a refused address
# left the server without a running agent.
if ! update_server_url_valid "$SERVER_URL"; then
    log_error "Server URL '$SERVER_URL' is refused: the agent is updated by root from it, so it must be one plain HTTPS URL (HTTP only for this machine itself: localhost, 127.0.0.1, [::1])."
    log_error "Nothing was changed on this machine: an agent already installed keeps running as it was."
    exit 1
fi

# --- Validate that ServerUrl points to the backend API, not the frontend ---
# The backend exposes GET /health/live (anonymous liveness probe); the frontend
# (Blazor WASM) does not. This catches the classic mistake of using
# https://aetheus.example.com (frontend) instead of
# https://aetheus-api.example.com (backend API).
log_info "Validating server URL reachability: ${SERVER_URL}/health/live"
if command -v curl >/dev/null 2>&1; then
    # Honour --allow-insecure-certs here too: a self-signed backend (dev / localhost)
    # would otherwise make this pre-flight curl fail TLS verification (code 000) even
    # though the agent itself is configured to bypass it.
    CURL_K=""
    [ "$ALLOW_INSECURE_CERTS" -eq 1 ] && CURL_K="-k"
    HEALTH_HTTP_CODE="$(curl -s $CURL_K -o /dev/null -w '%{http_code}' --max-time 10 "${SERVER_URL}/health/live" || echo "000")"
    if [ "$HEALTH_HTTP_CODE" != "200" ]; then
        log_error "Server URL '${SERVER_URL}' did not respond 200 on /health/live (got ${HEALTH_HTTP_CODE})."
        log_error "Make sure you pointed at the backend API, not the frontend."
        log_error "Example: https://aetheus-api.example.com (API) - NOT https://aetheus.example.com (front)."
        exit 1
    fi
    log_info "Server URL is reachable (HTTP 200 on /health/live)."
else
    log_warn "curl not available - skipping server URL validation."
fi

if [ -z "$AGENT_NAME" ]; then
    AGENT_NAME="$(hostname)"
    log_info "Using hostname as agent name: $AGENT_NAME (changeable from the web UI)"
fi

# --- Resolve script location ---
SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
if [ ! -f "$SCRIPT_DIR/Aetheus.Agent.Linux.dll" ] && [ ! -f "$SCRIPT_DIR/Aetheus.Agent.Linux" ]; then
    log_error "Agent binaries not found in $SCRIPT_DIR. Extract the agent archive first."
    exit 1
fi

# --- Check the token before the previous agent is touched ---
check_registration_token || exit 1

# --- Preserve the elevation posture of a pre-existing install ---
# An agent is disposable: re-running the enrolment command from the UI must be
# idempotent, never a downgrade. apply_sudoers revokes (rm -f) every capability whose
# flag is 0, so without this derivation a plain reinstall silently disarmed the agent
# (certbot, Apache, docker, deployment...) and the production pipelines broke. This runs
# BEFORE the cleanup below, because the cleanup deletes the very sudoers files that act
# as the on-disk witnesses of the posture. Explicit --enable-*/--disable-* flags still win.
derive_existing_posture
_first_install=0
if [ ! -f "$SYSTEMD_UNIT_PATH" ] && [ ! -d "$INSTALL_DIR" ] && [ ! -d "$WORK_DIR" ] && [ ! -f "$INSTALL_RECORD_FILE" ]; then _first_install=1; fi

# --- Prepare the agent files ---
# Before anything of the installed agent is stopped or removed: a full disk or a copy that is not whole stops the run here,
# with the previous agent running as it was.
# Without the payload's default appsettings.json: the installer writes the real one (render_host_config) after
# own_install_dir, and an agent-owned copy of it in the sticky INSTALL_DIR is what fs.protected_regular=2 refused
# root a write to (production 2026-12-17). Same steps when the script runs from INSTALL_DIR.
log_info "Preparing the agent files next to $INSTALL_DIR..."
require_room "$SCRIPT_DIR"
stage_payload "$SCRIPT_DIR"
check_payload_stage

# --- Clean any previous installation ---
# Stop + remove service, sudoers, stale config and the agent's own states in the work dir, so the
# reinstall starts from a known state; backups and applications stay (purge_agent_work_dir). We never
# rm -rf "$INSTALL_DIR" because this script typically lives inside it - removing it would kill the
# running shell.
if [ "$_first_install" -eq 1 ]; then record_added complete; fi
preserve_production_environment
log_info "Cleaning previous installation (if any)..."
AGENT_STOPPED=1
stop_and_disable_service
remove_systemd_unit

if [ -f "$SUDOERS_FILE" ]; then
    log_info "  Removing old sudoers rules..."
    rm -f "$SUDOERS_FILE"
fi
if [ -f "$APACHE_MANAGE_SUDOERS_FILE" ]; then
    log_info "  Removing old Apache-manage sudoers rules..."
    rm -f "$APACHE_MANAGE_SUDOERS_FILE"
fi
rm -f "$APACHE_CONFIGTEST_HELPER_PATH"
rm -f "$APACHE_MODULE_HELPER_PATH"
rm -f "$APACHE_READ_SITE_HELPER_PATH"
if [ -f "$RKHUNTER_MANAGE_SUDOERS_FILE" ]; then
    log_info "  Removing old RKHunter-manage sudoers rules..."
    rm -f "$RKHUNTER_MANAGE_SUDOERS_FILE" "$RKHUNTER_HELPER_PATH"
fi

if [ -f "$INSTALL_DIR/appsettings.json" ]; then
    log_info "  Removing old appsettings.json (stale token/enrollment)..."
    rm -f "$INSTALL_DIR/appsettings.json"
fi

purge_agent_work_dir
purge_former_agent_keys

# --- Create system user ---
log_info "Creating system user: $AGENT_USER"
if id "$AGENT_USER" >/dev/null 2>&1; then
    # Re-install is normal - keep the existing system user instead of yelling.
    log_info "User $AGENT_USER already exists - reusing"
else
    useradd -r -s /bin/false -d "$WORK_DIR" "$AGENT_USER"
fi
if [ -d "$PRODUCTION_STATE_DIR" ]; then
    own_production_state_dir
fi
# --- Add agent user to docker group (required for container/image collection) ---
ensure_docker_group

# --- Create directories ---
log_info "Creating directories..."
mkdir -p "$WORK_DIR"
chown "$AGENT_USER:$AGENT_GROUP" "$WORK_DIR"

# --- Place the prepared agent files in INSTALL_DIR ---
log_info "Placing the agent files in $INSTALL_DIR..."
place_payload
own_install_dir

# --- Provision TeamSpeak access (opt-in: --enable-teamspeak / --module server-management) ---
ensure_teamspeak_access

# --- Write configuration ---
# JSON-escape operator-supplied values so a " or \ in the URL/token/name cannot
# break out of its string and inject config structure.
log_info "Writing configuration to $INSTALL_DIR/appsettings.json..."

# Auto-enable insecure certs for localhost (self-signed dev cert) - parity with
# the Windows installer. Explicit opt-in elsewhere via --allow-insecure-certs.
case "$SERVER_URL" in
    *://localhost*|*://127.0.0.1*|*://\[::1\]*) ALLOW_INSECURE_CERTS=1 ;;
esac
ALLOW_INSECURE_JSON="false"
if [ "$ALLOW_INSECURE_CERTS" -eq 1 ]; then
    ALLOW_INSECURE_JSON="true"
    log_warn "AllowInsecureCerts enabled (DEV mode): TLS validation bypassed for backend API and pipeline git clones"
fi

SERVER_URL_J="$(json_escape "$SERVER_URL")"
REG_TOKEN_J="$(json_escape "$REG_TOKEN")"
AGENT_NAME_J="$(json_escape "$AGENT_NAME")"
WORK_DIR_J="$(json_escape "$WORK_DIR")"
DOCKER_STORAGE_DEPLOYMENT_ONLY=false
# A deployment-capable pipeline runner is still a general runner. Restrict the task gate only
# when the host was deliberately installed without the pipeline-runner module.
if [ "$MODULE_DEPLOYMENT" -eq 1 ] && [ "$MODULE_PIPELINE_RUNNER" -eq 0 ]; then
    DOCKER_STORAGE_DEPLOYMENT_ONLY=true
fi
render_host_config agent/appsettings.json "$INSTALL_DIR/appsettings.json"
hand_config_to_agent "$INSTALL_DIR/appsettings.json"

ensure_optional_packages
ensure_icu || log_warn "  Going on without ICU: the health check below shows whether the agent starts."
apply_sudoers
write_systemd_unit
write_needrestart_exclusion
install_agent_update_supervisor "$SERVER_URL"
apply_read_acls

# --- Faithful pre-start probe ---
# Fails fast (well before the 120s systemd TimeoutStartSec) if the .NET HTTP
# stack can't reach the backend even though curl could - typically a TLS cert
# chain or proxy issue that only the runtime sees.
if ! run_backend_probe "$SERVER_URL"; then
    exit 1
fi

write_installed_at_marker

# --- Enable and start ---
_service_start_ts="$(date -u +"%Y-%m-%d %H:%M:%S UTC")"
log_info "Enabling and starting service..."
systemctl daemon-reload
systemctl enable "$SERVICE_NAME"
systemctl start "$SERVICE_NAME"

# --- Health check (only inspect logs since this start) ---
if ! run_health_check "$SERVER_URL" "$_service_start_ts"; then
    exit 1
fi
AGENT_STOPPED=0

log_info ""
log_info "Aetheus Agent is running!"
log_info ""
log_info "  Server URL: $SERVER_URL"
log_info "  Agent name: $AGENT_NAME"
log_info ""
log_info "  Status:  systemctl status $SERVICE_NAME"
log_info "  Logs:    journalctl -u $SERVICE_NAME -f"
log_info "  Config:  $INSTALL_DIR/appsettings.json"
log_info "  Install: $INSTALL_DIR"
log_info "  Data:    $WORK_DIR"
print_posture_summary
