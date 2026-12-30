# SPDX-License-Identifier: EUPL-1.2
# Disposable systemd host used by tests/nightly-reboot/run.sh to run the agent installer and the nightly reboot timer it
# installs. Never used in production.
ARG BASE_IMAGE=ubuntu:24.04
FROM ${BASE_IMAGE}
ENV DEBIAN_FRONTEND=noninteractive container=docker
RUN apt-get update -qq \
 && apt-get install -y -qq --no-install-recommends systemd systemd-sysv dbus sudo acl curl ca-certificates tzdata \
    faketime python3 procps >/dev/null \
 && systemctl mask systemd-udevd.service systemd-udevd-kernel.socket systemd-udevd-control.socket \
    systemd-firstboot.service getty.target console-getty.service systemd-logind.service systemd-resolved.service \
    apt-daily.timer apt-daily-upgrade.timer
# `systemctl reboot` only writes a line here: nothing in this container can restart anything.
RUN mv /usr/bin/systemctl /usr/bin/systemctl.real \
 && printf '%s\n' '#!/bin/sh' \
    'for word in "$@"; do case "$word" in reboot|poweroff|halt|kexec|soft-reboot)' \
    '    echo "$(date +%s) systemctl $*" >> /var/log/zz-reboots; exit 0 ;; esac; done' \
    'exec /usr/bin/systemctl.real "$@"' > /usr/bin/systemctl \
 && chmod 755 /usr/bin/systemctl
# Safe image default: run.sh opts back into uid 0 because systemd as PID 1 requires it.
RUN useradd --system --no-create-home --shell /usr/sbin/nologin nightly-reboot-runtime
USER nightly-reboot-runtime
STOPSIGNAL SIGRTMIN+3
CMD ["/sbin/init"]
