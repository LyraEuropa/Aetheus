# SPDX-License-Identifier: EUPL-1.2
# Disposable systemd host of tests/agent-installer-uninstall/run.sh: a web server, certbot with its plugin, and Pebble, the ACME
# test server of Let's Encrypt, so a certificate is really issued and really renewed without leaving the container.
ARG WEB=nginx
FROM ghcr.io/letsencrypt/pebble@sha256:0c81f05db371f436c97fb894bd6d2ab8fc9c8e2ce40f8bef8a8e15941bcd75ef AS pebble
FROM ubuntu:24.04
ARG WEB
ARG PLUGIN=nginx
ENV DEBIAN_FRONTEND=noninteractive container=docker
# Every package the installer may ask for is already there: what the install then adds to the disk is its own. The package of
# sshpass stays in the apt cache, with what it recommends installed, for the run where the installer has to add it: the container has
# no network.
RUN rm -f /etc/apt/apt.conf.d/docker-clean \
 && apt-get update -qq \
 && apt-get install -y -qq --no-install-recommends systemd systemd-sysv dbus sudo acl curl ca-certificates procps python3 openssl \
    logrotate libicu74 libatomic1 git sshpass postgresql-client default-mysql-client certbot "$WEB" "python3-certbot-$PLUGIN" >/dev/null \
 && apt-get install -y -qq openssh-client >/dev/null \
 && apt-get install -y -qq --reinstall --download-only sshpass >/dev/null \
 && systemctl mask systemd-udevd.service systemd-udevd-kernel.socket systemd-udevd-control.socket \
    systemd-firstboot.service getty.target console-getty.service systemd-logind.service systemd-resolved.service \
    apt-daily.timer apt-daily-upgrade.timer dpkg-db-backup.timer certbot.timer logrotate.timer motd-news.timer e2scrub_all.timer
COPY --from=pebble /app /usr/local/bin/pebble
COPY --from=pebble /test/certs /test/certs
RUN cp /test/certs/pebble.minica.pem /usr/local/share/ca-certificates/pebble.crt && update-ca-certificates >/dev/null
# Safe image default: run.sh opts back into uid 0 because systemd as PID 1 requires it.
RUN useradd --system --no-create-home --shell /usr/sbin/nologin installer-uninstall-runtime
USER installer-uninstall-runtime
STOPSIGNAL SIGRTMIN+3
CMD ["/sbin/init"]
