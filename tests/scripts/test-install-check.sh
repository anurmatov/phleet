#!/usr/bin/env bash
# Verifies `install.sh --check` preflight behavior with stubbed host tools.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
INSTALL="$ROOT/install.sh"
TMP="$(mktemp -d)"
trap 'rm -rf -- "$TMP"' EXIT

OUT=""
RC=0
TARGET=""

fail() {
  printf 'FAIL: %s\n' "$*" >&2
  exit 1
}

assert_contains() {
  case "$OUT" in
    *"$1"*) ;;
    *) fail "output lacks '$1':\n$OUT" ;;
  esac
}

assert_not_contains() {
  case "$OUT" in
    *"$1"*) fail "output unexpectedly contains '$1':\n$OUT" ;;
  esac
}

write_stub() {
  local dir="$1" name="$2" body="$3"
  printf '#!/bin/bash\n%s\n' "$body" > "$dir/$name"
  chmod +x "$dir/$name"
}

make_bin() {
  local dir="$1"
  local with_curl="$2"
  local with_sha="$3"
  local with_uname="$4"
  mkdir -p "$dir"
  write_stub "$dir" docker '
case "$1" in
  info)
    [[ "${DOCKER_INFO_FAIL:-0}" == "1" ]] && exit 1
    exit 0
    ;;
  compose)
    [[ "${DOCKER_COMPOSE_FAIL:-0}" == "1" ]] && exit 1
    exit 0
    ;;
  *) exit 1 ;;
esac'
  write_stub "$dir" dirname 'printf "%s\n" "${1%/*}"'
  if [[ "$with_curl" == "yes" ]]; then
    write_stub "$dir" curl 'exit 99'
  fi
  if [[ "$with_sha" == "yes" ]]; then
    write_stub "$dir" sha256sum 'exit 0'
  fi
  if [[ "$with_uname" == "yes" ]]; then
    write_stub "$dir" uname '
case "$1" in
  -s) printf "Linux\n" ;;
  -m) printf "x86_64\n" ;;
  *) exit 1 ;;
esac'
  fi
}

run_check() {
  local bin="$1"
  shift
  set +e
  OUT=$(env PATH="$bin" PHLEET_INSTALL_DIR="$TARGET" \
    DOCKER_INFO_FAIL="${DOCKER_INFO_FAIL:-0}" \
    DOCKER_COMPOSE_FAIL="${DOCKER_COMPOSE_FAIL:-0}" \
    "$BASH" "$INSTALL" --check "$@" 2>&1)
  RC=$?
  set -e
}

# All prerequisites pass, and the check does not create the install target.
make_bin "$TMP/pass-bin" yes yes yes
TARGET="$TMP/new-install"
run_check "$TMP/pass-bin"
[[ "$RC" -eq 0 ]] || fail "expected pass, got rc=$RC\n$OUT"
assert_contains "[OK]   OS and architecture (linux-amd64)"
assert_contains "[OK]   curl"
assert_contains "[OK]   SHA-256 tool"
assert_contains "[OK]   Install target ($TARGET)"
assert_contains "[OK]   Docker daemon"
assert_contains "[OK]   Docker Compose v2"
assert_not_contains "[FAIL]"
[[ ! -e "$TARGET" ]] || fail "install target was created during --check"

# Missing Docker daemon.
TARGET="$TMP/new-install"
DOCKER_INFO_FAIL=1 run_check "$TMP/pass-bin"
[[ "$RC" -ne 0 ]] || fail "expected failure for missing daemon\n$OUT"
assert_contains "[FAIL] Docker daemon: install Docker and start the Docker daemon"
assert_contains "[OK]   Docker Compose v2"
[[ ! -e "$TARGET" ]] || fail "install target was created during failing check"

# Missing Docker Compose v2.
TARGET="$TMP/new-install"
DOCKER_COMPOSE_FAIL=1 run_check "$TMP/pass-bin"
[[ "$RC" -ne 0 ]] || fail "expected failure for missing Compose v2\n$OUT"
assert_contains "[FAIL] Docker Compose v2: install Docker Compose v2"
assert_contains "[OK]   Docker daemon"
[[ ! -e "$TARGET" ]] || fail "install target was created during failing check"

# Missing curl.
make_bin "$TMP/no-curl-bin" no yes yes
TARGET="$TMP/new-install"
run_check "$TMP/no-curl-bin"
[[ "$RC" -ne 0 ]] || fail "expected failure for missing curl\n$OUT"
assert_contains "[FAIL] curl: install curl"
assert_contains "[OK]   Docker daemon"
[[ ! -e "$TARGET" ]] || fail "install target was created during failing check"

# Missing SHA-256 tool.
make_bin "$TMP/no-sha-bin" yes no yes
TARGET="$TMP/new-install"
run_check "$TMP/no-sha-bin"
[[ "$RC" -ne 0 ]] || fail "expected failure for missing sha tool\n$OUT"
assert_contains "[FAIL] SHA-256 tool: install sha256sum"
assert_contains "[OK]   Docker daemon"
[[ ! -e "$TARGET" ]] || fail "install target was created during failing check"

# Install target is an existing file rather than a directory.
TARGET="$TMP/not-a-dir"
printf 'keep\n' > "$TARGET"
run_check "$TMP/pass-bin"
[[ "$RC" -ne 0 ]] || fail "expected failure for unwritable install target\n$OUT"
assert_contains "[FAIL] Install target ($TARGET): choose a writable directory"
[[ "$(cat "$TARGET")" == "keep" ]] || fail "install target file was modified"

# Unsupported OS.
make_bin "$TMP/bad-os-bin" yes yes no
write_stub "$TMP/bad-os-bin" uname '
case "$1" in
  -s) printf "Plan9\n" ;;
  -m) printf "x86_64\n" ;;
  *) exit 1 ;;
esac'
TARGET="$TMP/new-install"
run_check "$TMP/bad-os-bin"
[[ "$RC" -ne 0 ]] || fail "expected failure for unsupported OS\n$OUT"
assert_contains "[FAIL] OS and architecture: use Linux or macOS on x86_64 or arm64"
[[ ! -e "$TARGET" ]] || fail "install target was created during failing check"

printf 'install.sh --check tests passed\n'
