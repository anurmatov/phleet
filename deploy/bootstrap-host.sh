#!/usr/bin/env bash
# Run on the Docker host. Only a fresh install consumes the owner's setup key.
set -euo pipefail

dir=${PHLEET_DIR:-/opt/phleet}
bin=${PHLEET_INSTALL_DIR:-/usr/local/bin}
version=${PHLEET_VERSION:-}
key=${PHLEET_SETUP_KEY:-}
unset PHLEET_SETUP_KEY PHLEET_VERSION

if [[ ! -f "$dir/.env" ]]; then
  if (( ${#key} < 32 )) || [[ "$key" == REPLACE_ME* || "$key" == random_password ]]; then
    echo 'Set PHLEET_SETUP_KEY to at least 32 random characters (openssl rand -hex 32).' >&2
    exit 1
  fi
  export FLEET_ORCHESTRATOR_BIND_ADDRESS="${ORCHESTRATOR_BIND_ADDR:-127.0.0.1}"
  export FLEET_DASHBOARD_BIND_ADDRESS="${DASHBOARD_BIND_ADDR:-127.0.0.1}"
fi

if [[ ! -x "$bin/phleet" || ! -f "$dir/.env" ]]; then
  installer=$(mktemp)
  trap 'rm -f "$installer"' EXIT
  curl -fsSL https://raw.githubusercontent.com/anurmatov/phleet/main/install.sh -o "$installer"
  bash "$installer" --check --dir "$bin"
  args=(--dir "$bin")
  if [[ -n "$version" ]]; then args+=(--version "$version"); fi
  bash "$installer" "${args[@]}"
fi

"$bin/phleet" doctor --pre-install
if [[ -f "$dir/.env" ]]; then
  "$bin/phleet" up --dir "$dir"
else
  PHLEET_SETUP_KEY="$key" "$bin/phleet" init --dir "$dir" --no-open
fi
