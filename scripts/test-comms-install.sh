#!/usr/bin/env bash
# Script-level regression fixtures. These are NOT cold-host or object-preservation evidence.
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/.." && pwd)
DIR=$(mktemp -d)
trap 'rm -rf "$DIR"' EXIT
mkdir -p "$DIR/scripts/lib" "$DIR/fleet" "$DIR/bin"
cp "$ROOT/setup.sh" "$ROOT/upgrade.sh" "$DIR/"
cp "$ROOT"/scripts/lib/*.sh "$DIR/scripts/lib/"
mkdir -p "$DIR/models/fleet-memory"
printf stub > "$DIR/models/fleet-memory/all-MiniLM-L6-v2.onnx"
printf stub > "$DIR/models/fleet-memory/all-MiniLM-L6-v2-vocab.txt"
cp "$ROOT/scripts/mint-identity-token.sh" "$DIR/scripts/"
cp "$ROOT/docker-compose.example.yml" "$DIR/"
export CALLS="$DIR/calls"
cat > "$DIR/bin/docker" <<'MOCK'
#!/usr/bin/env bash
printf '%s\n' "$*" >> "$CALLS"
case "$*" in
  info) exit 0 ;;
  'image inspect minio/'*) exit 1 ;;
  # No Qdrant container or storage: the release check (scripts/test-qdrant-upgrade.sh) has nothing to refuse.
  'container inspect qdrant'*|'volume inspect '*) exit 1 ;;
  *'ps --quiet'*) echo running ;;
  'inspect -f'*) echo healthy ;;
esac
MOCK
chmod +x "$DIR/bin/docker"
export PATH="$DIR/bin:$PATH"
ENV="$DIR/fleet/.env"
# No Docker call from --comms; a recorded true is never rewritten or re-asked.
cat > "$ENV" <<'ENV'
FLEET_AGENT_IDENTITY_KEY=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
FLEET_COMMS_ENABLED=true
FLEET_COMMS_BIND=127.0.0.1:3500
FLEET_COMMS_TRUST_PROXY=false
FLEET_COMMS_CONVERSATIONS_ENABLED=false
ENV
cp "$ENV" "$DIR/before"
printf 'n\n' | bash "$DIR/setup.sh" --comms > "$DIR/output"
cmp "$ENV" "$DIR/before"
[[ ! -f "$CALLS" ]]
grep -q 'Run ./upgrade.sh to apply.' "$DIR/output"
echo 'PASS --comms only asks declined decisions and starts nothing'
cp "$ENV" "$DIR/before"
printf 'n\n' | bash "$DIR/setup.sh" --comms --dry-run > "$DIR/output"
cmp "$ENV" "$DIR/before"
echo 'PASS --comms dry-run preserves file'
# A legacy endpoint with no store must resolve the previewed backfill, not the real file.
cat > "$ENV" <<'ENV'
FLEET_AGENT_IDENTITY_KEY=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
FLEET_COMMS_ENABLED=true
FLEET_COMMS_BIND=127.0.0.1:3500
FLEET_COMMS_TRUST_PROXY=false
FLEET_COMMS_CONVERSATIONS_ENABLED=false
FLEET_COMMS_MEDIA_ENDPOINT=http://comms-minio:9000
ENV
cp "$ENV" "$DIR/before"
printf 'n\n' | bash "$DIR/setup.sh" --comms --dry-run > "$DIR/output"
cmp "$ENV" "$DIR/before"
grep -q 'Media store: minio' "$DIR/output"
[[ ! -f "$CALLS" ]]
echo 'PASS legacy dry-run resolves previewed backfill without writes or Docker'
if bash "$DIR/setup.sh" --comms --skip-services > "$DIR/output" 2>&1; then exit 1; fi
echo 'PASS --comms rejects other flags'
# Run the production setup key block without prompts or lifecycle calls.
sed -n '/^# Agent identity: the key/,/^echo$/p' "$ROOT/setup.sh" | sed '$d' > "$DIR/key-block.sh"
: > "$ENV"
DRY_RUN=false SCRIPT_DIR="$DIR" ENV_FILE="$ENV" ROOT="$ROOT" bash -c '
  source <(sed -n "/^read_env_var() {/,/^# Check if a value/p" "$ROOT/setup.sh" | sed "$ d")
  source "$SCRIPT_DIR/key-block.sh"
' > "$DIR/output"
identity_key=$(grep '^FLEET_AGENT_IDENTITY_KEY=' "$ENV")
cp "$ENV" "$DIR/before"
DRY_RUN=false SCRIPT_DIR="$DIR" ENV_FILE="$ENV" ROOT="$ROOT" bash -c '
  source <(sed -n "/^read_env_var() {/,/^# Check if a value/p" "$ROOT/setup.sh" | sed "$ d")
  source "$SCRIPT_DIR/key-block.sh"
' >> "$DIR/output"
cmp "$ENV" "$DIR/before"
[[ "$(grep -c '^FLEET_AGENT_IDENTITY_KEY=' "$ENV")" == 1 ]]
! grep -qF "${identity_key#*=}" "$DIR/output"
echo 'PASS setup generates a durable key once, preserves it and never prints it'
# No key or an invalid key refuses before even Docker info or any file change.
for value in '' invalid AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA,invalid; do
  printf 'FLEET_COMMS_ENABLED=false\nFLEET_AGENT_IDENTITY_KEY=%s\nFLEET_AGENT_IDENTITY_ENFORCE=false\n' "$value" > "$ENV"
  cp "$ENV" "$DIR/before"
  : > "$CALLS"
  rc=0; bash "$DIR/upgrade.sh" --build --skip-restart > "$DIR/output" 2>&1 || rc=$?
  [[ "$rc" == 1 ]]
  cmp "$ENV" "$DIR/before"
  [[ ! -s "$CALLS" ]]
  grep -q 'agent_identity_misconfigured' "$DIR/output"
done
echo 'PASS missing/invalid identity key stops upgrade before edits or Docker'
# Missing withdrawn images fail before down, rm or up.
cat > "$ENV" <<'ENV'
FLEET_AGENT_IDENTITY_KEY=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
FLEET_COMMS_ENABLED=true
FLEET_COMMS_MEDIA_ENDPOINT=http://comms-minio:9000
ENV
: > "$CALLS"
rc=0; bash "$DIR/upgrade.sh" --build > "$DIR/output" 2>&1 || rc=$?
[[ "$rc" == 1 ]]
grep -q 'legacy MinIO media images are not on this host' "$DIR/output"
! grep -Eq ' down$| rm | up ' "$CALLS"
! grep -q ' pull ' "$CALLS"
grep -qx 'FLEET_COMMS_MEDIA_STORE=minio' "$ENV"
echo 'PASS missing legacy images fail before lifecycle changes'
cat > "$ENV" <<'ENV'
FLEET_AGENT_IDENTITY_KEY=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
FLEET_COMMS_ENABLED=true
FLEET_COMMS_MEDIA_ENDPOINT=http://store
FLEET_COMMS_MEDIA_STORE=invalid
ENV
: > "$CALLS"
rc=0; bash "$DIR/upgrade.sh" --build > "$DIR/output" 2>&1 || rc=$?
[[ "$rc" == 2 ]]
! grep -q '^compose ' "$CALLS"
echo 'PASS invalid store fails before compose'
# Comms disabled, even with an endpoint: remove every optional service but keep keys/volumes.
# All default keys and the agent identity key are present, so upgrade has nothing to add
# and must not touch .env.
cat > "$ENV" <<'ENV'
FLEET_AGENT_IDENTITY_KEY=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
FLEET_COMMS_ENABLED=false
FLEET_COMMS_MEDIA_ENDPOINT=http://comms-minio:9000
FLEET_COMMS_MEDIA_STORE=minio
FLEET_COMMS_MEDIA_SECRET_KEY=preserve-secret
FLEET_WORKFLOW_FAILURE_NOTIFIER_ENABLED=false
FLEET_DURABLE_DELEGATION_ENABLED=false
FLEET_PUSH_ENABLED=false
FLEET_AGENT_IDENTITY_ENFORCE=false
FLEET_SECRETS_ENABLED=false
FLEET_SHARE_STORE=seaweedfs
FLEET_SHARE_SEAWEEDFS_SIGNING_KEY=0000000000000000000000000000000000000000000000000000000000000000
ENV
sed '/^FLEET_AGENT_IDENTITY_ENFORCE=/d' "$ENV" > "$DIR/before"
: > "$CALLS"
bash "$DIR/upgrade.sh" --build --skip-restart > "$DIR/output" 2>&1
cmp "$ENV" "$DIR/before"
rmline=$(grep ' rm -sf ' "$CALLS")
for service in fleet-comms fleet-comms-ops comms-mysql comms-minio comms-minio-init comms-seaweedfs comms-seaweedfs-init; do
  [[ " $rmline " == *" $service "* ]]
done
! grep -Eq ' down .* -v| rm .* -v|image inspect| pull comms|fleet:comms' "$CALLS"
# The share store (#399) is not Comms: its pinned image is still pulled.
grep -q ' --profile share-seaweedfs pull fleet-share$' "$CALLS"
# Secret placeholders are off here: no profile, no image, on any lifecycle command.
! grep -Eq 'profile secrets|fleet:secrets' "$CALLS"
echo 'PASS disabled Comms removes containers but preserves keys and volumes'
# Upgrades append missing defaults, keep a present value, and never
# glue a key onto a last line that has no newline.
printf 'FLEET_AGENT_IDENTITY_KEY=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\nFLEET_COMMS_ENABLED=false\nFLEET_PUSH_ENABLED=true' > "$ENV"
bash "$DIR/upgrade.sh" --build --skip-restart > "$DIR/output" 2>&1
grep -qx 'FLEET_PUSH_ENABLED=true' "$ENV"
grep -qx 'FLEET_DURABLE_DELEGATION_ENABLED=false' "$ENV"
! grep -q '^FLEET_AGENT_IDENTITY_ENFORCE=' "$ENV"
echo 'PASS upgrade adds missing default keys and keeps present values'
# The key is generated once: a second upgrade keeps it, and it is never printed.
identity_key=$(grep '^FLEET_AGENT_IDENTITY_KEY=' "$ENV")
! grep -qF "${identity_key#*=}" "$DIR/output"
bash "$DIR/upgrade.sh" --build --skip-restart > "$DIR/output" 2>&1
[[ "$(grep '^FLEET_AGENT_IDENTITY_KEY=' "$ENV")" == "$identity_key" ]]
[[ "$(grep -c '^FLEET_AGENT_IDENTITY_KEY=' "$ENV")" == 1 ]]
! grep -qF "${identity_key#*=}" "$DIR/output"
echo 'PASS upgrade preserves the required identity key and never prints it'
# Secret placeholders on: the profile is on every lifecycle command, the image is built, and the
# recorded true is never flipped. Off again: neither appears.
sed -i.bak 's/^FLEET_SECRETS_ENABLED=false$/FLEET_SECRETS_ENABLED=true/' "$ENV"
: > "$CALLS"
bash "$DIR/upgrade.sh" --build > "$DIR/output" 2>&1 && { echo 'expected the missing CA to fail the upgrade' >&2; exit 1; }
grep -q 'fleet-secrets did not create its CA' "$DIR/output"
grep -Eq '^compose .* --profile secrets down$' "$CALLS"
grep -Eq '^compose .* --profile secrets up -d --pull never$' "$CALLS"
grep -Eq '^build .* -t fleet:secrets ' "$CALLS"
grep -qx 'FLEET_SECRETS_ENABLED=true' "$ENV"
[[ -d "$DIR/fleet/secret-proxy/state" && -d "$DIR/fleet/secret-proxy/ca" ]]
# With the CA in place (the running service creates it) the same upgrade succeeds.
printf 'synthetic certificate\n' > "$DIR/fleet/secret-proxy/ca/ca.crt"
: > "$CALLS"
bash "$DIR/upgrade.sh" --build > "$DIR/output" 2>&1
grep -q 'reprovision each agent that references a bound secret' "$DIR/output"
# The orchestrator accepts true in any letter case, and Compose strips quotes before it sees the
# value. The scripts must select the forwarder for exactly the same values, or the orchestrator
# would expect a forwarder that was never started.
for spelling in TRUE True '"true"' "'TRUE'"; do
  sed -i.bak "s/^FLEET_SECRETS_ENABLED=.*$/FLEET_SECRETS_ENABLED=$spelling/" "$ENV"
  : > "$CALLS"
  bash "$DIR/upgrade.sh" --build > "$DIR/output" 2>&1
  grep -Eq '^compose .* --profile secrets down$' "$CALLS"
  grep -Eq '^compose .* --profile secrets up -d --pull never$' "$CALLS"
  grep -Eq '^build .* -t fleet:secrets ' "$CALLS"
  grep -qxF "FLEET_SECRETS_ENABLED=$spelling" "$ENV"
done
echo 'PASS upgrade selects the secrets profile for TRUE, True and quoted true, as the orchestrator does'
# A value that is neither true nor false is refused before .env is touched and before any pull,
# stop, build or start. It is never read as "off".
for invalid in yes 1 on enabled; do
  sed -i.bak "s/^FLEET_SECRETS_ENABLED=.*$/FLEET_SECRETS_ENABLED=$invalid/" "$ENV"
  cp "$ENV" "$DIR/before"
  : > "$CALLS"
  rc=0; bash "$DIR/upgrade.sh" --build > "$DIR/output" 2>&1 || rc=$?
  [[ "$rc" == 1 ]]
  grep -q 'FLEET_SECRETS_ENABLED in .env must be true or false' "$DIR/output"
  cmp "$ENV" "$DIR/before"
  ! grep -Eq '^build |^compose |^network |^image ' "$CALLS"
done
echo 'PASS upgrade refuses an invalid FLEET_SECRETS_ENABLED before any change'
# setup.sh reads the same value the same way, before it asks or writes anything.
sed -i.bak "s/^FLEET_SECRETS_ENABLED=.*$/FLEET_SECRETS_ENABLED=yes/" "$ENV"
cp "$ENV" "$DIR/before"
: > "$CALLS"
rc=0; printf 'n\n' | bash "$DIR/setup.sh" --comms > "$DIR/output" 2>&1 || rc=$?
[[ "$rc" == 1 ]]
grep -q 'FLEET_SECRETS_ENABLED in .env must be true or false' "$DIR/output"
cmp "$ENV" "$DIR/before"
! grep -Eq '^build |^compose |^network |^image ' "$CALLS"
echo 'PASS setup refuses an invalid FLEET_SECRETS_ENABLED before any prompt or change'
sed -i.bak 's/^FLEET_SECRETS_ENABLED=.*$/FLEET_SECRETS_ENABLED=false/' "$ENV"
: > "$CALLS"
bash "$DIR/upgrade.sh" --build > "$DIR/output" 2>&1
! grep -Eq 'profile secrets|fleet:secrets' "$CALLS"
echo 'PASS upgrade selects the secrets profile only when FLEET_SECRETS_ENABLED=true'

# Pull failure must also precede every lifecycle operation.
cat > "$ENV" <<'ENV'
FLEET_AGENT_IDENTITY_KEY=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
FLEET_COMMS_ENABLED=true
FLEET_COMMS_MEDIA_ENDPOINT=http://comms-seaweedfs:8333
FLEET_COMMS_MEDIA_STORE=seaweedfs
ENV
sed -i.bak '/case "\$\*" in/a\  *" pull "*) exit 1 ;;' "$DIR/bin/docker"
: > "$CALLS"
rc=0; bash "$DIR/upgrade.sh" --build > "$DIR/output" 2>&1 || rc=$?
[[ "$rc" == 1 ]]
grep -q ' pull comms-seaweedfs' "$CALLS"
! grep -Eq ' down$| rm | up ' "$CALLS"
echo 'PASS pinned image pull failure leaves lifecycle untouched'
# A fresh full dry-run has no .env yet. Preview from the example without creating runtime state.
FRESH="$DIR/fresh"
mkdir -p "$FRESH/scripts/lib" "$DIR/home/.claude" "$DIR/previews"
cp "$ROOT/setup.sh" "$ROOT/.env.example" "$ROOT/docker-compose.example.yml" "$FRESH/"
cp "$ROOT"/scripts/lib/*.sh "$FRESH/scripts/lib/"
cp "$ROOT/scripts/mint-identity-token.sh" "$FRESH/scripts/"
printf '%s\n' '{"claudeAiOauth":{"expiresAt":4102444800000}}' > "$DIR/home/.claude/.credentials.json"
cp "$FRESH/.env.example" "$DIR/example-before"
: > "$CALLS"
if ! printf '1\nn\n' | HOME="$DIR/home" TMPDIR="$DIR/previews" bash "$FRESH/setup.sh" --dry-run > "$DIR/output" 2>&1; then
  cat "$DIR/output" >&2; exit 1
fi
[[ ! -e "$FRESH/fleet" && ! -e "$FRESH/.env" ]]
cmp "$FRESH/.env.example" "$DIR/example-before"
[[ -z "$(ls -A "$DIR/previews")" ]]
! grep -Eq '^build |^compose .* (pull|up|down|rm|run)|^network create ' "$CALLS"
echo 'PASS fresh full dry-run exits zero without real config or leftover previews'
