#!/usr/bin/env bash
set -euo pipefail
unset PHLEET_SETUP_KEY PHLEET_VERSION
exec phleet up --dir /opt/phleet
