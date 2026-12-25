#!/usr/bin/env bash
# What the fleet relies on in Google's Antigravity CLI (`agy`), checked against the real pinned
# binary. A gemini agent runs that CLI, and it is closed: nothing below can be read from source.
#
#   bash tests/antigravity-cli/run.sh
#
# The binary runs only inside a container started with `--network none`. In there a stand-in
# answers for the Gemini API (fake_gemini.py, scripted, no model), a recording MCP server answers
# 401 to anything without its header (mcp_recorder.py), and a watcher records every host the CLI
# looks up or connects to (netwatch.py). No Google account, no real key, no real model.
# checks.py drives the CLI the way GeminiExecutor does and asserts: a turn, the key in
# X-Goog-Api-Key and nowhere else, resume by id with history, what an unknown id does, a killed
# process, the model's shell and write tools, MCP tools with the header on every request and the
# 401 on OAuth discovery, a message and instructions at the fleet's limits arriving whole (and the
# CLI cutting what is over its own), the model list, and that the pinned binary neither reaches
# its updater nor changes.
#
#   AGENT_IMAGE    run the checks in this agent image instead: its own /usr/local/bin/agy (the
#                  launcher, which fetches the pinned release once, with network, into a temporary
#                  cache volume), its own `prepare config` writing the MCP file. Default: the release
#                  named in provider-cli-pins.env, downloaded for this machine's architecture and
#                  checked against its sha256 there, in RUNTIME_IMAGE, with the MCP file written by
#                  the agent build on this machine (dotnet build src/Fleet.Agent -c Release, or AGENT_DLL).
#   RUNTIME_IMAGE  image of the default run; needs python3 and bash (default python:3.12-slim)
#   AGY_TARBALL    a release archive already on disk, instead of downloading it (still checked)
#   PLATFORM       linux/amd64 or linux/arm64: the other architecture's release, under emulation
#                  (slow; for checking the x64 archive from an arm64 machine)
#   NATIVE_POLICY_ONLY=1  run only the print-mode native permission fixture with the verified archive
#   TRANSCRIPT     copy what was sent and received to this file
#   KEEP=1         leave the work directory behind and print where
#
# Exit 0: pass, 1: assertion, 2: infrastructure.
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$HERE/../.." && pwd)"
fail_assert() { echo "FAIL $*" >&2; exit 1; }
fail_infra() { echo "INFRA $*" >&2; exit 2; }
command -v docker > /dev/null || fail_infra "missing docker"
docker version --format '{{.Server.Version}}' > /dev/null || fail_infra "Docker daemon unavailable"

# The pin is provider-cli-pins.env's (#800): one place holds the version, the URLs and the checksums.
PINS="$REPO_ROOT/provider-cli-pins.env"
pin() { sed -n "s/^$1=//p" "$PINS" | tail -n 1; }
VERSION="$(pin AGY_CLI_VERSION)"
[ -n "$VERSION" ] || fail_infra "no AGY_CLI_VERSION in provider-cli-pins.env"

ID="fleet-agy-$$"
LOOPBACK_FIXTURE="${ID}-loopback"
WORK="$(mktemp -d)"
chmod 755 "$WORK"
mkdir -p "$WORK/in" "$WORK/out"
RUNTIME_IMAGE="${RUNTIME_IMAGE:-python:3.12-slim}"
cleanup() {
    docker rm -f "$ID" "$LOOPBACK_FIXTURE" > /dev/null 2>&1 || true
    docker volume rm "$ID-cache" > /dev/null 2>&1 || true
    if [ -n "${KEEP:-}" ]; then echo "kept: $WORK" >&2; return; fi
    # Files the container created are root-owned on Linux.
    if [ "${NATIVE_POLICY_ONLY:-0}" != 1 ]; then
        docker run --rm -v "$WORK:/work" "${AGENT_IMAGE:-$RUNTIME_IMAGE}" sh -c 'rm -rf /work/out /work/tree' > /dev/null 2>&1 || true
    fi
    rm -rf "$WORK"
}
trap cleanup EXIT

if [ "${NATIVE_POLICY_ONLY:-0}" = 1 ] && [ "${ACP_LOOPBACK_ONLY:-0}" = 1 ]; then
    fail_infra "choose one fixture mode"
fi
if { [ "${ACP_LOOPBACK_ONLY:-0}" = 1 ] || [ "${NATIVE_POLICY_ONLY:-0}" = 1 ]; } && [ -n "${AGENT_IMAGE:-}" ]; then
    fail_infra "the isolated fixture modes use the verified release archive, not AGENT_IMAGE"
fi

if [ -n "${AGENT_IMAGE:-}" ]; then
    echo "Checks run in: $AGENT_IMAGE (its own agy and its own prepare)"
    # The image must carry the switch itself: a shell in the container runs agy too.
    [ "$(docker run --rm --network none --entrypoint sh "$AGENT_IMAGE" -c 'printf %s "${AGY_CLI_DISABLE_AUTO_UPDATE:-}"')" = true ] \
        || fail_assert "the image does not set AGY_CLI_DISABLE_AUTO_UPDATE=true"
    # Nothing of agy is in the image (#800): `agy` is the launcher and root's cache starts empty.
    docker run --rm --network none --entrypoint sh "$AGENT_IMAGE" -c '
        [ "$(readlink -f /usr/local/bin/agy)" = /usr/local/lib/phleet/provider-cli.sh ] &&
        [ "$(stat -c "%u %a" /var/cache/phleet-cli)" = "0 700" ] && [ -z "$(ls -A /var/cache/phleet-cli)" ]' \
        || fail_assert "the image carries agy itself, or its cache is not an empty root-only directory"
    # The image's agy is the launcher (#800): it fetches the pinned release on first use. Do that once,
    # with network, into a temporary volume; the checks below then run on that cache with none.
    docker volume create "$ID-cache" > /dev/null || fail_infra "could not create the cache volume"
    warmed="$(docker run --rm -v "$ID-cache:/var/cache/phleet-cli" --entrypoint agy "$AGENT_IMAGE" --version)" \
        || fail_infra "the image's agy launcher could not fetch the pinned release"
    [ "$warmed" = "$VERSION" ] || fail_assert "the image's agy reports '$warmed', the pin is $VERSION"
    RC=0
    docker run --rm --network none --name "$ID" --entrypoint sh -v "$ID-cache:/var/cache/phleet-cli" \
        -e HOME=/root -e HARNESS_PREPARE=image -e AGY_EXPECTED_VERSION="$VERSION" \
        -v "$HERE:/harness:ro" -v "$WORK/out:/out" \
        -v "$HERE/fixtures/appsettings.json:/app/appsettings.json:ro" -v "$HERE/fixtures/mcp.json:/workspace/.mcp.json:ro" \
        "$AGENT_IMAGE" -c 'python3 /harness/acp_handshake.py && python3 /harness/acp_tool_grants.py --agent-dll /app/Fleet.Agent.dll && exec python3 /harness/checks.py' || RC=$?
else
    case "${PLATFORM:-$(docker version --format '{{.Server.Arch}}')}" in
        amd64 | x86_64 | linux/amd64) ARCH=amd64 ;;
        arm64 | aarch64 | linux/arm64) ARCH=arm64 ;;
        *) fail_infra "no pinned release for this architecture" ;;
    esac
    URL="$(pin "AGY_CLI_URL_${ARCH^^}")"; SHA256="$(pin "AGY_CLI_SHA256_${ARCH^^}")"; MEMBER="$(pin AGY_CLI_MEMBER)"
    [ -n "$URL" ] && [ -n "$SHA256" ] && [ -n "$MEMBER" ] || fail_infra "provider-cli-pins.env names no agy archive for $ARCH"
    ASSET="${URL##*/}"
    TARBALL="${AGY_TARBALL:-$WORK/$ASSET}"
    if [ -z "${AGY_TARBALL:-}" ]; then
        curl -fsSL "$URL" -o "$TARBALL" || fail_infra "could not download $ASSET $VERSION"
    fi
    actual="$( (sha256sum "$TARBALL" 2> /dev/null || shasum -a 256 "$TARBALL") | cut -d' ' -f1)"
    [ "$actual" = "$SHA256" ] || fail_assert "$ASSET is not the pinned release (sha256 $actual, the pin is $SHA256)"
    tar xzf "$TARBALL" -C "$WORK/in" "$MEMBER" || fail_infra "the archive holds no file named $MEMBER"
    echo "Checks run in: $RUNTIME_IMAGE with agy $VERSION ($ASSET, sha256 verified)"

    start_private_listener() {
        docker run -d --network none --name "$LOOPBACK_FIXTURE" --platform "linux/$ARCH" \
            --cap-drop ALL --security-opt no-new-privileges \
            -v "$HERE:/harness:ro" "$RUNTIME_IMAGE" python3 /harness/loopback_fixture.py runtime >/dev/null
        for _ in $(seq 1 12); do
            if docker logs "$LOOPBACK_FIXTURE" 2>&1 | grep -q '^PASS synthetic runtime'; then break; fi
            sleep 1
        done
        docker logs "$LOOPBACK_FIXTURE" 2>&1 | grep '^PASS synthetic runtime' \
            || fail_assert "synthetic listener/profile positive control did not start"
    }
    verify_private_listener() {
        [ "$(docker inspect -f '{{.State.Running}}' "$LOOPBACK_FIXTURE")" = true ] \
            || fail_assert "synthetic listener stopped before sibling verification"
    }

    if [ "${NATIVE_POLICY_ONLY:-0}" = 1 ]; then
        chmod 644 "$WORK/in/antigravity"
        start_private_listener
        RC=0
        run_native_policy() {
            docker run --rm --network none --name "$ID" --platform "linux/$ARCH" \
                --cap-drop ALL --security-opt no-new-privileges \
                --tmpfs /out:rw,noexec,nosuid,nodev,mode=0700,uid=0,gid=0 \
                -e AGY_EXPECTED_VERSION="$VERSION" -e NATIVE_POLICY_ONLY=1 \
                -v "$HERE:/harness:ro" -v "$WORK/in:/in:ro" \
                "$RUNTIME_IMAGE" bash -c '
                    install -m 0755 /in/antigravity /tmp/agy || exit 2
                    export PATH=/tmp:$PATH
                    if [ "$1" = 0 ]; then exec python3 /harness/checks.py; fi
                    # With TRANSCRIPT requested, stdout carries only that file.
                    rc=0
                    python3 /harness/checks.py >&2 || rc=$?
                    if [ -f /out/transcript.txt ]; then
                        cat /out/transcript.txt || exit 2
                    else
                        echo "INFRA no native policy transcript at /out/transcript.txt" >&2
                        exit 2
                    fi
                    exit "$rc"
                ' bash "$1"
        }
        if [ -n "${TRANSCRIPT:-}" ]; then
            run_native_policy 1 > "$WORK/native-transcript.txt" || RC=$?
            if [ -s "$WORK/native-transcript.txt" ]; then
                cp "$WORK/native-transcript.txt" "$TRANSCRIPT" || fail_infra "cannot save transcript to $TRANSCRIPT"
            fi
        else
            run_native_policy 0 || RC=$?
        fi
        verify_private_listener
    elif [ "${ACP_LOOPBACK_ONLY:-0}" = 1 ]; then
        # One pinned signed-out session probe, without the historic print-mode tests or any prompts.
        chmod 644 "$WORK/in/antigravity"
        docker run --rm --network none --name "$ID" --platform "linux/$ARCH" \
            --cap-drop ALL --security-opt no-new-privileges \
            -e AGY_EXPECTED_VERSION="$VERSION" -e AGY_ASSERT_SIGNED_OUT=1 \
            -v "$HERE:/harness:ro" -v "$WORK/in:/in:ro" "$RUNTIME_IMAGE" \
            bash -c 'install -m 0755 /in/antigravity /tmp/agy && PATH=/tmp:$PATH exec python3 /harness/acp_handshake.py' \
            || fail_assert "pinned loopback-only signed-out session check failed"

        # Separate synthetic namespace/mount controls. Do not assert native tool execution here.
        mkdir -p "$WORK/workspace"
        printf %s synthetic-workspace-marker > "$WORK/workspace/marker"
        start_private_listener
        docker run --rm --network none --platform "linux/$ARCH" \
            --cap-drop ALL --security-opt no-new-privileges \
            -v "$HERE:/harness:ro" -v "$WORK/workspace:/shared-workspace:ro" \
            "$RUNTIME_IMAGE" python3 /harness/loopback_fixture.py sibling
        verify_private_listener
        exit 0
    else

        # The MCP file is written by the agent's own `prepare config`, not by a copy of it here.
        AGENT_DLL="${AGENT_DLL:-$REPO_ROOT/src/Fleet.Agent/bin/Release/net10.0/Fleet.Agent.dll}"
        [ -f "$AGENT_DLL" ] || fail_infra "no agent build at $AGENT_DLL (dotnet build src/Fleet.Agent -c Release, or set AGENT_DLL)"
        mkdir -p "$WORK/tree/app" "$WORK/tree/workspace"
        cp "$HERE/fixtures/appsettings.json" "$WORK/tree/app/appsettings.json"
        cp "$HERE/fixtures/mcp.json" "$WORK/tree/workspace/.mcp.json"
        HOME=/root dotnet "$AGENT_DLL" prepare config --root "$WORK/tree" > "$WORK/prepare.out" 2>&1 \
            || { cat "$WORK/prepare.out" >&2; fail_infra "prepare config failed"; }
        cp "$WORK/tree/root/.gemini/config/mcp_config.json" "$WORK/in/mcp_config.json" \
            || { cat "$WORK/prepare.out" >&2; fail_assert "prepare config wrote no mcp_config.json for a gemini agent"; }
        python3 "$HERE/acp_tool_grants.py" --prepare-only "$WORK/in/mcp_grants_config.json" \
            --agent-dll "$AGENT_DLL" --mcp-port 18913 --stdio-script /tmp/stdio_grants_mcp.py --stdio-log /tmp/stdio_calls.jsonl \
            || fail_assert "prepare config failed for ACP tool grants fixture"
        chmod 644 "$WORK/in/mcp_config.json" "$WORK/in/mcp_grants_config.json" "$WORK/in/antigravity"

        RC=0
        docker run --rm --network none --name "$ID" --platform "linux/$ARCH" -e HOME=/root -e AGY_EXPECTED_VERSION="$VERSION" \
            -v "$HERE:/harness:ro" -v "$WORK/in:/in:ro" -v "$WORK/out:/out" \
            "$RUNTIME_IMAGE" bash -c 'install -m 0755 /in/antigravity /usr/local/bin/agy && python3 /harness/acp_handshake.py && python3 /harness/acp_tool_grants.py --mcp-config /in/mcp_grants_config.json --mcp-port 18913 --stdio-script /tmp/stdio_grants_mcp.py --stdio-log /tmp/stdio_calls.jsonl && exec python3 /harness/checks.py' || RC=$?
    fi
fi

if [ -n "${TRANSCRIPT:-}" ] && [ -f "$WORK/out/transcript.txt" ]; then
    cp "$WORK/out/transcript.txt" "$TRANSCRIPT"
fi
case "$RC" in
    0) echo "PASS antigravity cli $VERSION" ;;
    1) exit 1 ;;
    *) fail_infra "the checks did not run to the end (exit $RC)" ;;
esac
