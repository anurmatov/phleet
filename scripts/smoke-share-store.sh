#!/usr/bin/env bash
# #399, disposable CI only: the fresh-install share store from the example services, on a runner
# that holds no minio/* image. Never run against a live stack.
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/.." && pwd)
cd "$ROOT"
: "${SEAWEEDFS_IMAGE:?CI must pass the pinned image}"
: "${GRPCURL_IMAGE:?CI must pass the pinned image}"
PROJECT=share399-smoke
NETWORK=${PROJECT}_fleet-net
for name in fleet-share fleet-share-init share399-invalid; do
  if docker container inspect "$name" >/dev/null 2>&1; then echo "Refusing to touch existing container $name" >&2; exit 1; fi
done
if docker network inspect "$NETWORK" >/dev/null 2>&1 || docker volume inspect "${PROJECT}_share_seaweedfs_data" >/dev/null 2>&1; then
  echo "Refusing to touch an existing $PROJECT network or volume" >&2; exit 1
fi
minio_images() { docker image ls --format '{{.Repository}}' | grep -c '^minio/' || true; }
[[ "$(minio_images)" == 0 ]] || { echo 'This runner already holds minio/* images: not a cold host' >&2; exit 1; }
FIXTURE=$(mktemp -d)
ENV="$FIXTURE/.env"
cp "$ROOT/docker-compose.example.yml" "$FIXTURE/docker-compose.yml"
ln -s "$ROOT/deploy" "$FIXTURE/deploy"
# The example names its network; the disposable project gets its own.
printf 'networks:\n  fleet-net:\n    name: %s\n' "$NETWORK" > "$FIXTURE/network.yml"
compose() { docker compose -p "$PROJECT" -f "$FIXTURE/docker-compose.yml" -f "$FIXTURE/network.yml" --env-file "$ENV" --profile share-seaweedfs "$@"; }
cleanup() {
  compose down -v >/dev/null 2>&1 || true
  docker rm -f share399-invalid >/dev/null 2>&1 || true
  rm -rf "$FIXTURE"
}
trap cleanup EXIT
ACCESS=$(openssl rand -hex 12)
SECRET=$(openssl rand -hex 32)
SIGNING=$(openssl rand -hex 32)
printf 'FLEET_BASE_DIR=%s\nMINIO_ACCESS_KEY=%s\nMINIO_SECRET_KEY=%s\nFLEET_SHARE_SEAWEEDFS_SIGNING_KEY=%s\n' \
  "$FIXTURE" "$ACCESS" "$SECRET" "$SIGNING" > "$ENV"

# S1: what a fresh install starts needs no minio/* image; the store is the pinned image on loopback.
images=$(compose config --images)
if printf '%s\n' "$images" | grep -q '^minio/'; then echo "minio/* image selected: $images" >&2; exit 1; fi
compose config --format json | python3 -c '
import json, sys
s = json.load(sys.stdin)["services"]
share = s["fleet-share"]
assert share["image"] == sys.argv[1], share["image"]
assert [(p["host_ip"], p["target"]) for p in share["ports"]] == [("127.0.0.1", 9000)], share["ports"]
assert share["networks"]["fleet-net"]["aliases"] == ["fleet-minio"]
assert "fleet-minio" not in s and "fleet-minio-init" not in s
' "$SEAWEEDFS_IMAGE"
echo 'PASS S1 fresh profile selects no minio/* image'

compose up -d --wait --wait-timeout 120 fleet-share
[[ "$(docker exec fleet-share curl -sS -o /dev/null -w '%{http_code}' http://127.0.0.1:9000/healthz)" == 200 ]]
compose up -d fleet-share-init
for _ in {1..40}; do
  state=$(docker inspect -f '{{.State.Status}} {{.State.ExitCode}} {{.RestartCount}}' fleet-share-init)
  [[ "$state" == 'exited 0 0' ]] && break
  [[ "$state" == running* || "$state" == created* ]] || { echo "Init failed: $state" >&2; docker logs fleet-share-init >&2; exit 1; }
  sleep 1
done
[[ "$state" == 'exited 0 0' ]]
compose run -T --rm --no-deps fleet-share-init </dev/null
echo 'PASS S2 healthy, and init succeeds twice'

# S3: the keys read, write and list both buckets.
signed() { docker exec fleet-share curl -sS --aws-sigv4 'aws:amz:us-east-1:s3' --user "$ACCESS:$SECRET" "$@"; }
code() { signed -o /dev/null -w '%{http_code}' "$@"; }
for bucket in share telegram-media; do
  [[ "$(code -X PUT --data-binary "synthetic-$bucket" "http://127.0.0.1:9000/$bucket/agent1/smoke.txt")" == 200 ]]
  [[ "$(code "http://127.0.0.1:9000/$bucket?list-type=2")" == 200 ]]
done
echo 'PASS S3 signed write and list on both buckets'

# S4: a network peer, by the name agents and fleet-telegram use, without a signature: GET only.
peer() { docker run --rm --network "$NETWORK" --entrypoint curl "$SEAWEEDFS_IMAGE" -sS "$@"; }
status() { peer -o /dev/null -w '%{http_code}' "$@"; }
for bucket in share telegram-media; do
  [[ "$(peer "http://fleet-minio:9000/$bucket/agent1/smoke.txt")" == "synthetic-$bucket" ]]
  [[ "$(status -X PUT --data-binary x "http://fleet-minio:9000/$bucket/agent1/anonymous.txt")" == 403 ]]
  [[ "$(status -X DELETE "http://fleet-minio:9000/$bucket/agent1/smoke.txt")" == 403 ]]
  [[ "$(status "http://fleet-minio:9000/$bucket?list-type=2")" == 403 ]]
  [[ "$(signed "http://127.0.0.1:9000/$bucket/agent1/smoke.txt")" == "synthetic-$bucket" ]]
done
echo 'PASS S4 anonymous GET only; upload, delete and listing denied'

# S5: the agents' client, the Dockerfile-pinned mc, through the fleet-minio alias as entrypoint.sh sets it.
MC_VERSION=$(sed -n 's/^ARG MC_VERSION=//p' Dockerfile)
MC_SHA256=$(sed -n 's/^ *amd64) MC_SHA256=\([0-9a-f]\{64\}\) ;;.*/\1/p' Dockerfile)
[[ -n "$MC_VERSION" && ${#MC_SHA256} == 64 ]]
curl -fsSL "https://github.com/minio/mc/releases/download/${MC_VERSION}/mc.linux-amd64.${MC_VERSION}" -o "$FIXTURE/mc"
echo "${MC_SHA256}  $FIXTURE/mc" | sha256sum -c -
chmod +x "$FIXTURE/mc"
docker run --rm --network "$NETWORK" -v "$FIXTURE/mc:/usr/local/bin/mc:ro" -e HOME=/tmp \
  -e ACCESS="$ACCESS" -e SECRET="$SECRET" --entrypoint /bin/sh "$SEAWEEDFS_IMAGE" -c '
  set -eu
  mc alias set fleet http://fleet-minio:9000 "$ACCESS" "$SECRET" --api S3v4 >/dev/null
  printf mc-object > /tmp/f.txt
  mc cp /tmp/f.txt fleet/share/agent1/mc.txt >/dev/null
  mc cp /tmp/f.txt fleet/telegram-media/agent1/mc.txt >/dev/null
  mc ls fleet/share/agent1/ | grep -q " mc.txt$"
  [ "$(mc cat fleet/share/agent1/mc.txt)" = mc-object ]'
echo 'PASS S5 pinned mc cp, ls and cat through fleet-minio:9000'

# S6: telegram-media objects expire after 7 days; share objects do not.
meta() { docker exec fleet-share /bin/sh -c "printf 'fs.meta.cat /buckets/$1\n' | weed shell -master=127.0.0.1:9333 -filer=127.0.0.1:8888"; }
media=$(meta telegram-media/agent1/smoke.txt)
share=$(meta share/agent1/smoke.txt)
grep -Eiq 'ttl_?sec"?[[:space:]]*[:=][[:space:]]*"?604800' <<<"$media" || { echo "no 7-day TTL on the telegram-media object:" >&2; echo "$media" >&2; exit 1; }
! grep -q 604800 <<<"$share" || { echo "share object expires:" >&2; echo "$share" >&2; exit 1; }
echo 'PASS S6 telegram-media objects carry a 7-day TTL, share objects none'

# S7: only S3 and its gRPC listen beyond loopback, and unsigned administration is refused.
docker exec fleet-share netstat -ltn > "$FIXTURE/listeners"
python3 - "$FIXTURE/listeners" <<'PY'
import sys
seen = set()
for line in open(sys.argv[1]):
    if not line.startswith('tcp'): continue
    host, port = line.split()[3].rsplit(':', 1); port = int(port)
    if host == '127.0.0.11': continue  # Docker's embedded DNS
    assert host == '127.0.0.1' or (host in ('0.0.0.0', '::', '[::]') and port in (9000, 19000)), line
    if host != '127.0.0.1': seen.add(port)
assert {9000, 19000} <= seen, seen
PY
rc=0
output=$(docker run --rm --network "$NETWORK" "$GRPCURL_IMAGE" -plaintext \
  -d '{"identity":{"name":"intruder","actions":["Admin"],"credentials":[{"accessKey":"intruder-access","secretKey":"intruder-secret"}]}}' \
  fleet-share:19000 messaging_pb.SeaweedS3IamCache/PutIdentity 2>&1) || rc=$?
[[ "$rc" != 0 && "$output" == *'Code: Unauthenticated'* ]] || { echo "$output" >&2; exit 1; }
echo 'PASS S7 listener boundary and unsigned gRPC refused'

# S8: a missing signing key does not start.
rc=0
output=$(docker run --name share399-invalid --network none --entrypoint /bin/sh \
  -v "$ROOT/deploy/fleet-share:/fleet-share:ro" -e "MINIO_ACCESS_KEY=$ACCESS" -e "MINIO_SECRET_KEY=$SECRET" \
  -e WEED_JWT_FILER_SIGNING_KEY= "$SEAWEEDFS_IMAGE" /fleet-share/start.sh 2>&1) || rc=$?
[[ "$rc" == 1 && "$output" == *'start.sh: WEED_JWT_FILER_SIGNING_KEY '* ]]
echo 'PASS S8 a missing signing key refuses to start'

[[ "$(minio_images)" == 0 ]]
echo 'PASS no minio/* image on the runner before or after'
