#!/usr/bin/env bash
# Standalone Phleet CLI installer — downloads and verifies the release binary.
# Usage:
#   curl -fsSL https://raw.githubusercontent.com/anurmatov/phleet/main/install.sh | bash
#   curl -fsSL https://raw.githubusercontent.com/anurmatov/phleet/main/install.sh | bash -s -- --version v0.1.0
set -euo pipefail

REPO="${PHLEET_REPO:-anurmatov/phleet}"

phleet_tag_valid() {
  [[ "$1" =~ ^v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-rc\.(0|[1-9][0-9]*))?$ ]]
}

phleet_detect_platform() {
  local os arch
  case "$(uname -s)" in
    Linux)  os="linux" ;;
    Darwin) os="darwin" ;;
    *) echo "Unsupported OS: $(uname -s) (download the Windows binary from GitHub Releases)" >&2; return 1 ;;
  esac
  case "$(uname -m)" in
    x86_64|amd64)  arch="amd64" ;;
    arm64|aarch64) arch="arm64" ;;
    *) echo "Unsupported architecture: $(uname -m)" >&2; return 1 ;;
  esac
  printf '%s-%s\n' "$os" "$arch"
}

phleet_release_tag() {
  local tag="$1"
  if [[ -z "$tag" ]]; then
    tag=$(curl -fsSL "https://api.github.com/repos/$REPO/releases/latest" \
      | sed -n 's/.*"tag_name"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' | head -n1)
    [[ -n "$tag" && "$tag" != *-* ]] || { echo "Could not resolve latest stable release tag" >&2; return 1; }
  fi
  phleet_tag_valid "$tag" || { echo "Invalid Phleet release tag: $tag" >&2; return 1; }
  printf '%s\n' "$tag"
}

phleet_install() {
  local tag="" install_dir="${PHLEET_INSTALL_DIR:-}"
  while [[ "$#" -gt 0 ]]; do
    case "$1" in
      --version) [[ -n "${2:-}" ]] || { echo '--version requires a tag' >&2; return 1; }; tag="$2"; shift 2 ;;
      --dir)     [[ -n "${2:-}" ]] || { echo '--dir requires a path' >&2; return 1; }; install_dir="$2"; shift 2 ;;
      *) echo 'Usage: install.sh [--version vX.Y.Z] [--dir PATH]' >&2; return 1 ;;
    esac
  done

  local platform asset url tmp expected actual
  platform=$(phleet_detect_platform)
  tag=$(phleet_release_tag "$tag")
  asset="phleet-${platform}"
  url="https://github.com/$REPO/releases/download/$tag"

  tmp=$(mktemp -d)
  trap 'rm -rf -- "${_phleet_tmp:-}"' EXIT
  _phleet_tmp="$tmp"

  curl -fsSL "$url/SHA256SUMS" -o "$tmp/SHA256SUMS"
  curl -fsSL "$url/$asset" -o "$tmp/$asset"

  expected=$(awk -v f="$asset" '$2 == f { print $1; exit }' "$tmp/SHA256SUMS")
  if [[ ! "$expected" =~ ^[0-9a-f]{64}$ ]]; then
    echo "Release SHA256SUMS missing entry for $asset" >&2
    return 1
  fi
  if command -v sha256sum >/dev/null 2>&1; then
    actual=$(sha256sum "$tmp/$asset" | awk '{ print $1 }')
  else
    actual=$(shasum -a 256 "$tmp/$asset" | awk '{ print $1 }')
  fi
  if [[ "$actual" != "$expected" ]]; then
    echo "SHA-256 mismatch for $asset" >&2
    return 1
  fi

  if [[ -z "$install_dir" ]]; then
    if [[ -w /usr/local/bin ]]; then
      install_dir="/usr/local/bin"
    else
      install_dir="${HOME}/.local/bin"
    fi
  fi
  mkdir -p "$install_dir"
  chmod 0755 "$tmp/$asset"
  mv "$tmp/$asset" "$install_dir/phleet"

  echo "Installed phleet $tag to $install_dir/phleet"
  case ":$PATH:" in
    *":$install_dir:"*) ;;
    *) echo "Add to PATH:  export PATH=\"$install_dir:\$PATH\"" ;;
  esac
  echo "Next step:    phleet init"
}

if [[ -z "${BASH_SOURCE[0]:-}" || "${BASH_SOURCE[0]}" == "$0" ]]; then
  phleet_install "$@"
fi
