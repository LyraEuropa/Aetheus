#!/bin/sh
# SPDX-License-Identifier: EUPL-1.2
# Stand-in for the agent binary in tests/nightly-reboot: it answers the installer's probe and health check, then runs what
# the scenario asks, as the agent account and inside the sandbox of the real aetheus-agent.service. It proves nothing about
# the agent itself.
[ "${1:-}" != --probe-backend ] || exit 0
echo "Agent already enrolled"
echo "Initial heartbeat sent; agent contract is ready"
cd /var/lib/aetheus-agent || exit 1
while :; do
    if [ -f ask ]; then
        mv ask asked
        sh ./asked >answer.new 2>&1
        echo "exit=$?" >>answer.new
        mv answer.new answer
    fi
    sleep 0.2
done
