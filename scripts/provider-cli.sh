#!/bin/bash
# Provider CLI launcher (#800). The images do not redistribute Claude Code or the Antigravity CLI:
# this script is installed as /usr/local/bin/claude and /usr/local/bin/agy. On first use it
# downloads the exact archive pinned in provider-cli-pins.env, checks its SHA-256, keeps the one
# member the pin names in a private cache and runs it; later calls run the cached binary directly.
# Nothing is downloaded for a CLI that is never called.
#
#   cache   root: /var/cache/phleet-cli (root:root 0700 in the image). Any other uid:
#           $HOME/.cache/phleet-cli (for `phleet auth --user`, its per-login staging directory).
#           Before any lookup or lock it must be a real directory owned by the caller with mode
#           0700; otherwise nothing is downloaded or run.
#   PHLEET_CLI_PINS, PHLEET_CLI_CACHE   the pin file and the cache, for tests only. An overridden
#           cache is checked the same way.
set -euo pipefail
# Only for this script's own tools when a caller starts it with no PATH; never exported.
PATH="${PATH:-/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin}"

tool="${0##*/}"
fail() { echo "provider-cli: $tool: $*" >&2; exit 1; }

case "$tool" in
    claude) prefix=CLAUDE_CODE ;;
    agy) prefix=AGY_CLI ;;
    *) fail "unknown provider CLI name (expected claude or agy)" ;;
esac

pins="${PHLEET_CLI_PINS:-/usr/local/lib/phleet/provider-cli-pins.env}"
[ -r "$pins" ] || fail "the pin file $pins is missing"
pin() { sed -n "s/^$1=//p" "$pins" | tail -n 1; }

machine="$(uname -m)"
case "$machine" in
    x86_64|amd64) arch=amd64 ;;
    aarch64|arm64) arch=arm64 ;;
    *) fail "no pinned build for architecture $machine" ;;
esac
version="$(pin "${prefix}_VERSION")"
url="$(pin "${prefix}_URL_${arch^^}")"
sha256="$(pin "${prefix}_SHA256_${arch^^}")"
member="$(pin "${prefix}_MEMBER")"
[ -n "$version" ] && [ -n "$url" ] && [ -n "$member" ] && [[ "$sha256" =~ ^[0-9a-f]{64}$ ]] \
    || fail "the pin for $arch in $pins is incomplete"

uid="$(id -u)"
if [ -n "${PHLEET_CLI_CACHE:-}" ]; then
    cache="$PHLEET_CLI_CACHE"
elif [ "$uid" = 0 ]; then
    cache=/var/cache/phleet-cli
else
    [ -n "${HOME:-}" ] || fail "HOME is not set, so uid $uid has no cache"
    cache="$HOME/.cache/phleet-cli"
fi
# Create the cache private when it is missing; never adopt one that someone else made.
if [ ! -e "$cache" ] && [ ! -L "$cache" ]; then
    mkdir -p "${cache%/*}" 2> /dev/null || true
    mkdir -m 0700 "$cache" 2> /dev/null || true
fi
[ ! -L "$cache" ] || fail "refusing the cache $cache: it is a symlink"
[ -d "$cache" ] || fail "refusing the cache $cache: it is not a directory"
[ "$(stat -c %u "$cache")" = "$uid" ] || fail "refusing the cache $cache: it is not owned by uid $uid"
[ "$(stat -c %a "$cache")" = 700 ] || fail "refusing the cache $cache: its mode must be 0700"

bin="$cache/$tool-$version-$arch/$tool"
run() {
    # agy replaces itself in the background unless this is exactly "true"; the images set it too.
    [ "$tool" != agy ] || export AGY_CLI_DISABLE_AUTO_UPDATE=true
    exec "$bin" "$@"
}
[ -f "$bin" ] && [ -x "$bin" ] && run "$@"

# First use: one download per cache, however many callers start at once.
: > "$cache/.lock" 2> /dev/null || fail "cannot write the cache $cache"
exec 9> "$cache/.lock"
flock 9
if [ ! -f "$bin" ] || [ ! -x "$bin" ]; then
    rm -rf "$cache"/.download.*
    work="$(mktemp -d "$cache/.download.XXXXXX")"
    echo "provider-cli: downloading $tool $version for $arch (first use)..." >&2
    curl -fsSL --retry 3 -o "$work/archive" "$url" \
        || { rm -rf "$work"; fail "could not download $tool $version from $url"; }
    printf '%s  %s\n' "$sha256" "$work/archive" | sha256sum -c --status - \
        || { rm -rf "$work"; fail "$url does not match the pinned SHA-256 $sha256; nothing was kept"; }
    tar -xzf "$work/archive" -C "$work" --no-same-owner "$member" 2> /dev/null && [ -f "$work/$member" ] \
        || { rm -rf "$work"; fail "$url has no member $member"; }
    mkdir -p "${bin%/*}"
    install -m 0755 "$work/$member" "${bin%/*}/.$tool.partial"
    mv -f "${bin%/*}/.$tool.partial" "$bin"
    rm -rf "$work"
fi
exec 9>&-
run "$@"
