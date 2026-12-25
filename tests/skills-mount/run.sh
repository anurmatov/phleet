#!/usr/bin/env bash
set -euo pipefail

# No private repo, credentials, or named container. Docker is required.
dir=$(mktemp -d)
container=
trap '[[ -z "$container" ]] || docker rm -f "$container" >/dev/null; rm -rf "$dir"' EXIT
mkdir -p "$dir/agent-skills/demo/check" "$dir/workspaces/demo"
printf '%s\n' 'initial-index' >"$dir/agent-skills/demo/index.json"
printf '%s\n' 'initial-body' >"$dir/agent-skills/demo/check/SKILL.md"
container=$(docker run -d --rm \
    --mount "type=bind,src=$dir/agent-skills/demo,dst=/app/skills,readonly" \
    --mount "type=bind,src=$dir/workspaces/demo,dst=/workspace" \
    alpine:3.22 sleep 300)
docker exec "$container" sh -ec '
    test ! -e /workspace/.generated/skills
    if (echo tampered > /app/skills/index.json); then exit 1; fi
    if (echo tampered > /app/skills/check/SKILL.md); then exit 1; fi
    test "$(cat /app/skills/index.json)" = initial-index
    test "$(cat /app/skills/check/SKILL.md)" = initial-body
'
for path in index.json check/SKILL.md; do
    printf '%s\n' updated >"$dir/agent-skills/demo/$path.tmp"
    mv "$dir/agent-skills/demo/$path.tmp" "$dir/agent-skills/demo/$path"
done
docker exec "$container" sh -ec '
    test "$(cat /app/skills/index.json)" = updated
    test "$(cat /app/skills/check/SKILL.md)" = updated
'
rm "$dir/agent-skills/demo/check/SKILL.md"
docker exec "$container" test ! -e /app/skills/check/SKILL.md
