#!/usr/bin/env bash
# Standalone bootstrap, also sourced by upgrade.sh for the verified download.
set -euo pipefail

phleet_tag_valid() {
  [[ "$1" =~ ^v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-rc\.(0|[1-9][0-9]*))?$ ]]
}

phleet_release_tag() {
  local tag="$1"
  if [[ -z "$tag" ]]; then
    tag=$(curl -fsSL https://api.github.com/repos/anurmatov/phleet/releases/latest |
      jq -er 'select(.draft == false and .prerelease == false) | .tag_name') || return 1
    [[ "$tag" != *-* ]] || return 1
  fi
  phleet_tag_valid "$tag" || { echo "Invalid Phleet release tag: $tag" >&2; return 1; }
  printf '%s\n' "$tag"
}

phleet_fetch_release() {
  local tag="$1" staging="$2" archive url sum file extra actual
  phleet_tag_valid "$tag" || return 1
  archive="phleet-${tag}.tar.gz"
  url="https://github.com/anurmatov/phleet/releases/download/$tag"
  curl -fsSL "$url/SHA256SUMS" -o "$staging/SHA256SUMS" || return 1
  curl -fsSL "$url/$archive" -o "$staging/$archive" || return 1
  read -r sum file extra <"$staging/SHA256SUMS" || return 1
  if [[ ! "$sum" =~ ^[0-9a-f]{64}$ || "$file" != "$archive" || -n "$extra" ]]; then
    echo 'Invalid release SHA256SUMS' >&2; return 1
  fi
  if command -v sha256sum >/dev/null; then
    actual=$(sha256sum <"$staging/$archive") || return 1
  else
    actual=$(shasum -a 256 <"$staging/$archive") || return 1
  fi
  if [[ "${actual%% *}" != "$sum" ]]; then
    echo "SHA-256 mismatch: $archive" >&2; return 1
  fi
  mkdir "$staging/source" || return 1
  tar -xzf "$staging/$archive" -C "$staging/source"
}

phleet_install() {
  local tag="" arg
  local -a setup_args=()
  while [[ "$#" -gt 0 ]]; do
    arg="$1"; shift
    case "$arg" in
      --version) [[ -n "${1:-}" ]] || { echo '--version requires a tag' >&2; return 1; }; tag="$1"; shift ;;
      --build) setup_args+=(--build) ;;
      *) echo 'Usage: install.sh [--version vX.Y.Z] [--build]' >&2; return 1 ;;
    esac
  done
  if [[ -e phleet || -L phleet ]]; then
    echo 'phleet already exists; run upgrade.sh from the existing installation.' >&2; return 1
  fi
  tag=$(phleet_release_tag "$tag")
  # Subshell keeps the staging cleanup separate from the installed tree.
  (
    staging=$(mktemp -d ./.phleet-install.XXXXXX)
    trap 'rm -rf -- "$staging"' EXIT
    phleet_fetch_release "$tag" "$staging"
    mv "$staging/source" phleet
  )
  echo "Installed release source $tag in ./phleet"
  # When piped, stdin is the bootstrap program, not the operator's input.
  if ( : </dev/tty ) 2>/dev/null; then
    bash phleet/setup.sh --version "$tag" "${setup_args[@]}" </dev/tty
  else
    bash phleet/setup.sh --version "$tag" "${setup_args[@]}"
  fi
}

# BASH_SOURCE is empty when this script is piped to bash.
if [[ -z "${BASH_SOURCE[0]:-}" || "${BASH_SOURCE[0]}" == "$0" ]]; then
  phleet_install "$@"
fi
