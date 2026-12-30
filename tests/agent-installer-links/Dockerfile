# SPDX-License-Identifier: EUPL-1.2
# Disposable host of tests/agent-installer-links/run.sh: the packages the installer would fetch, already there, because
# the container has no network. systemctl, journalctl, curl and the package commands are stand-ins (scenario.sh).
FROM ubuntu:24.04
RUN apt-get update \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends acl libicu74 sudo \
    && rm -rf /var/lib/apt/lists/*
# Safe image default: run.sh opts back into uid 0 because the installer under test runs as root.
RUN useradd --system --no-create-home --shell /usr/sbin/nologin installer-links-runtime
USER installer-links-runtime
CMD ["sleep", "infinity"]
