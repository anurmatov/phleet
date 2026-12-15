#!/usr/bin/env bash
# Secret-free #395 regression. Exit 0: pass, 1: assertion, 2: infrastructure.
set -euo pipefail
REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
fail_assert() { echo "FAIL $*" >&2; exit 1; }
fail_infra() { echo "INFRA $*" >&2; exit 2; }
trap 'fail_infra "command failed at line $LINENO"' ERR
for tool in awk sed grep wc git cmp mktemp; do
    command -v "$tool" >/dev/null || fail_infra "missing $tool"
done
WORK=$(mktemp -d)
trap 'chmod -R u+rwX "$WORK"; rm -rf "$WORK"' EXIT
mkdir -p "$WORK/bin" "$WORK/outside" "$WORK/home"
export HOME="$WORK/home" GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null
export GIT_CEILING_DIRECTORIES="$WORK" GIT_TERMINAL_PROMPT=0
# Ignore caller repository overrides; all git operations target scratch checkouts.
unset GIT_DIR GIT_WORK_TREE GIT_COMMON_DIR GIT_INDEX_FILE GIT_CONFIG_COUNT
if [ -n "${WRAPPER:-}" ]; then
    SOURCE="$WRAPPER"
    [ -f "$SOURCE" ] || SOURCE="$REPO_ROOT/$WRAPPER"
    [ -f "$SOURCE" ] || fail_infra "wrapper fixture not found"
    cp "$SOURCE" "$WORK/source"
else
    awk '/<< '\''GHWRAPPER'\''/{copy=1;next} /^GHWRAPPER$/{copy=0} copy' \
        "$REPO_ROOT/gh-auth.sh" > "$WORK/source"
fi
[ -s "$WORK/source" ] || fail_assert "wrapper extraction is empty"
# A legacy fixture may read a file. Redirect all such reads into the scratch directory.
sed "s|/tmp/.github-token-|$WORK/.github-token-|g" "$WORK/source" > "$WORK/bin/gh"
printf -v GH_TOKEN 'fleet_placeholder_%043d' 0
export GH_TOKEN
cat > "$WORK/bin/gh-real" <<'FAKE'
#!/bin/bash
printf 'SELECTED=%s\n' "$GH_TOKEN"
if [ "$#" -gt 0 ]; then
    printf '%s\0' "$@" > "$ARGV_CAPTURE"
else
    : > "$ARGV_CAPTURE"
fi
FAKE
chmod +x "$WORK/bin/gh" "$WORK/bin/gh-real"
for owner in owner-a owner-b; do
    git init -q "$WORK/$owner"
    git -C "$WORK/$owner" remote add origin "https://github.com/$owner/repo.git"
done
COUNT=0
check() {
    local label="$1" cwd="$2" expected="$3"
    shift 3
    if [ "$#" -gt 0 ]; then
        printf '%s\0' "$@" > "$WORK/expected-argv"
    else
        : > "$WORK/expected-argv"
    fi
    (cd "$WORK/$cwd"; ARGV_CAPTURE="$WORK/argv" "$WORK/bin/gh" "$@") > "$WORK/selected"
    printf 'SELECTED=%s\n' "$expected" > "$WORK/expected-selected"
    cmp -s "$WORK/expected-selected" "$WORK/selected" || fail_assert "$label: selected token"
    cmp -s "$WORK/expected-argv" "$WORK/argv" || fail_assert "$label: argv changed"
    COUNT=$((COUNT + 1))
    echo "PASS $label (argv byte-equal)"
}
check 'AC1 row 1' outside "$GH_TOKEN.owner-b/repo-b" api -X POST repos/owner-b/repo-b/issues/1/comments --input -
check 'leading slash' outside "$GH_TOKEN.owner-b/repo-b" api /repos/owner-b/repo-b/pulls
check 'URL query' outside "$GH_TOKEN.owner-b/repo-b" api 'https://api.github.com/repos/owner-b/repo-b/pulls?per_page=5'
check 'multiple flags' outside "$GH_TOKEN.owner-b/r" api -H 'Accept: x' --method GET --jq .x repos/owner-b/r
check 'attached short' outside "$GH_TOKEN.owner-b/r" api -XPOST repos/owner-b/r/issues
check 'separator' outside "$GH_TOKEN.owner-b/r" api --paginate -- repos/owner-b/r/issues
check 'input is not endpoint' outside "$GH_TOKEN.owner-a/r" api --input repos/owner-b/body.json repos/owner-a/r/issues
check 'endpoint beats cwd' owner-a "$GH_TOKEN.owner-b/repo-b" api repos/owner-b/repo-b/issues
check 'placeholder uses cwd' owner-a "$GH_TOKEN.owner-a/repo" api 'repos/{owner}/{repo}/pulls'
check 'cluster separate value' outside "$GH_TOKEN.owner-b/r" api -iX GET repos/owner-b/r
check 'cluster attached value' outside "$GH_TOKEN.owner-b/r" api -iXGET repos/owner-b/r
check 'template outside' outside "$GH_TOKEN" api -it 'repos/owner-b/r' user
check 'template inside' owner-a "$GH_TOKEN.owner-a/repo" api -it 'repos/owner-b/r' user
check 'long equals' outside "$GH_TOKEN.owner-b/r" api --method=POST repos/owner-b/r/issues
check 'unknown short' outside "$GH_TOKEN" api -Z repos/owner-b/r
check 'unknown long' outside "$GH_TOKEN" api --no-such-flag repos/owner-b/r
check 'unknown repository hint' outside "$GH_TOKEN.owner-c/r" api repos/owner-c/r/issues
# A valid maximum-length login still routes; the 40-character fixture below must not.
MAX_OWNER=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa
check '39-character owner' outside "$GH_TOKEN.$MAX_OWNER/r" api "repos/$MAX_OWNER/r"
for owner in 'a b' aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa owner.x . .. _; do
    check 'invalid owner' outside "$GH_TOKEN" api "repos/$owner/r"
done
check 'repo flag' outside "$GH_TOKEN.owner-b/r" pr list --repo owner-b/r
check 'short repo flag' outside "$GH_TOKEN.owner-b/r" issue view 1 -R owner-b/r
check 'cwd fallback' owner-a "$GH_TOKEN.owner-a/repo" pr list
check 'no target' outside "$GH_TOKEN" pr list
check 'graphql outside' outside "$GH_TOKEN" api graphql -f query=q
check 'graphql inside' owner-b "$GH_TOKEN.owner-b/repo" api graphql -f query=q
check 'user' outside "$GH_TOKEN" api user
# Exercise every flag table entry, including values shaped like endpoints.
for flag in X H f F q t p; do
    check "short $flag separate" outside "$GH_TOKEN.owner-a/r" api "-$flag" repos/owner-b/value repos/owner-a/r
    check "short $flag attached" outside "$GH_TOKEN.owner-a/r" api "-${flag}repos/owner-b/value" repos/owner-a/r
done
for flag in method header raw-field field jq template preview input hostname cache; do
    check "long $flag separate" outside "$GH_TOKEN.owner-a/r" api "--$flag" repos/owner-b/value repos/owner-a/r
    check "long $flag equals" outside "$GH_TOKEN.owner-a/r" api "--$flag=repos/owner-b/value" repos/owner-a/r
done
for flag in include paginate silent slurp verbose allow-escape-sequences help; do
    check "boolean $flag" outside "$GH_TOKEN.owner-b/r" api "--$flag" repos/owner-b/r
    check "boolean $flag equals" outside "$GH_TOKEN.owner-b/r" api "--$flag=false" repos/owner-b/r
done
check 'boolean short cluster' outside "$GH_TOKEN.owner-b/r" api -ih repos/owner-b/r
check 'unknown cluster tail' outside "$GH_TOKEN" api -iZ repos/owner-b/r
check 'unknown flag uses cwd' owner-a "$GH_TOKEN.owner-a/repo" api --unknown repos/owner-b/r
check 'repo beats endpoint' owner-a "$GH_TOKEN.owner-a/r" api repos/owner-b/r --repo owner-a/r
check 'repo equals' outside "$GH_TOKEN.owner-b/r" pr list --repo=owner-b/r
check 'org unchanged' owner-a "$GH_TOKEN.owner-a/repo" api orgs/owner-b/repos
check 'installation unchanged' outside "$GH_TOKEN" api installation/repositories
check 'other host unchanged' outside "$GH_TOKEN" api https://uploads.github.com/repos/owner-b/r
check 'GHES unchanged' outside "$GH_TOKEN" api https://example.com/repos/owner-b/r
check 'missing repo component' outside "$GH_TOKEN" api repos/owner-b/
check 'query without repo' outside "$GH_TOKEN" api 'repos/owner-b/?x=1'
check 'no arguments' outside "$GH_TOKEN"
check 'no endpoint' outside "$GH_TOKEN" api --method GET
check 'missing flag value' outside "$GH_TOKEN" api -X
check 'lone dash endpoint' outside "$GH_TOKEN" api - repos/owner-b/r
check 'separator ends scan' outside "$GH_TOKEN" api -- --method repos/owner-b/r
check 'newline argument' outside "$GH_TOKEN.owner-b/r" api repos/owner-b/r -f $'body=first\nsecond' -f ''
echo "PASS $COUNT routing and argv cases"
PH="$GH_TOKEN"
check_placeholder() {
    local label="$1" cwd="$2" presented="$3" expected="$4"
    shift 4
    (cd "$WORK/$cwd"; GH_TOKEN="$presented" ARGV_CAPTURE="$WORK/argv" "$WORK/bin/gh" "$@") > "$WORK/selected"
    printf 'SELECTED=%s\n' "$expected" > "$WORK/expected-selected"
    cmp -s "$WORK/expected-selected" "$WORK/selected" || fail_assert "placeholder $label: selected token"
    COUNT=$((COUNT + 1))
    echo "PASS placeholder $label"
}
check_placeholder 'invalid owner' outside "$PH" "$PH" api 'repos/owner.x/r'
check_placeholder 'host-qualified repo' outside "$PH" "$PH.owner-b/r" pr list --repo github.com/owner-b/r
check_placeholder 'outer hint replaced' owner-a "$PH.owner-b/r" "$PH.owner-a/repo" pr list
check_placeholder 'outer hint dropped' outside "$PH.owner-b/r" "$PH" api user
check_placeholder 'short value ignored' outside 'fleet_placeholder_short' '' api user
check_placeholder 'routed explicit repository' owner-a "$PH" "$PH.owner-b/shop.api" pr list -R owner-b/shop.api
check_placeholder 'routed equals' owner-a "$PH" "$PH.owner-b/web" pr view --repo=owner-b/web
check_placeholder 'routed API' owner-a "$PH" "$PH.owner-b/web" api /repos/owner-b/web/pulls
check_placeholder 'routed checkout' owner-a "$PH.owner-b/web" "$PH.owner-a/repo" api graphql -f query=q
check_placeholder 'routed missing checkout' outside "$PH" "$PH" api graphql -f query=q
GH_REPO=owner-b/widget check_placeholder 'routed GH_REPO' owner-a "$PH" "$PH.owner-b/widget" pr list
echo "PASS $COUNT routing and argv cases (with placeholder mode)"
