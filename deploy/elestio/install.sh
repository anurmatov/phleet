#!/usr/bin/env bash
set -euo pipefail
export DASHBOARD_BIND_ADDR=172.17.0.1
exec bash "$(dirname "$0")/../bootstrap-host.sh"
