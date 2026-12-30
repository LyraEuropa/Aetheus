#!/bin/sh
# SPDX-License-Identifier: EUPL-1.2
# Stand-in for the agent binary: it answers the installer's probe and its health check, then waits. It proves nothing about
# the agent itself.
[ "${1:-}" != --probe-backend ] || exit 0
echo "Agent already enrolled"
echo "Initial heartbeat sent; agent contract is ready"
exec sleep infinity
