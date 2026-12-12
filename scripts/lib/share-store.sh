#!/usr/bin/env bash
# The core share store (#399): SeaweedFS on a fresh install, MinIO kept where it already holds data.
# Source after comms-profiles.sh: reads and writes .env with _comms_env_get and comms_env_set.

# Prints the store recorded in FLEET_SHARE_STORE, recording it first when the key is absent:
# `minio` when the project's MinIO volume exists, `seaweedfs` when Docker lists the volumes and it
# is not among them. A recorded store is never changed. Returns 1 and records nothing when the
# recorded value is not a store, or when Docker cannot list the volumes: an unknown answer must
# not settle a MinIO host on an empty store.
share_record_store() {
  local file="$1" project="$2" store volumes
  if grep -q '^FLEET_SHARE_STORE=' "$file" 2>/dev/null; then
    store=$(_comms_env_get "$file" FLEET_SHARE_STORE)
    case "$store" in
      minio|seaweedfs) printf '%s\n' "$store"; return 0 ;;
    esac
    printf 'invalid FLEET_SHARE_STORE=%s; expected seaweedfs or minio\n' "$store" >&2
    return 1
  fi
  if ! volumes=$(docker volume ls -q); then
    printf 'Docker could not list volumes, so whether %s holds MinIO share data is unknown. FLEET_SHARE_STORE was not recorded.\n' \
      "${project}_minio_data" >&2
    return 1
  fi
  # A here-string, not a pipe: under pipefail, grep -q closing early on a long list would fail the
  # writer and read as "no MinIO volume".
  if grep -qxF "${project}_minio_data" <<< "$volumes"; then store=minio; else store=seaweedfs; fi
  comms_env_set "$file" FLEET_SHARE_STORE "$store" >&2 || return 1
  printf '%s\n' "$store"
}

# The SeaweedFS store's signing key, generated once. A recorded key is never replaced.
share_ensure_signing_key() {
  local file="$1" store="$2" key
  [[ "$store" == seaweedfs && -z "$(_comms_env_get "$file" FLEET_SHARE_SEAWEEDFS_SIGNING_KEY)" ]] || return 0
  # Checked before anything is written: a failed or empty generator must not record a blank key.
  if ! key=$(openssl rand -hex 32) || [[ ! "$key" =~ ^[0-9a-f]{64}$ ]]; then
    printf 'Could not generate FLEET_SHARE_SEAWEEDFS_SIGNING_KEY; nothing was written.\n' >&2
    return 1
  fi
  comms_env_set "$file" FLEET_SHARE_SEAWEEDFS_SIGNING_KEY "$key" || return 1
  printf 'Generated FLEET_SHARE_SEAWEEDFS_SIGNING_KEY\n'
}

# The MinIO store's images are no longer published: a host can run it only with both still local.
share_minio_images_present() {
  docker image inspect minio/minio >/dev/null 2>&1 && docker image inspect minio/mc >/dev/null 2>&1
}

share_container() {
  case "$1" in minio) printf 'fleet-minio\n' ;; *) printf 'fleet-share\n' ;; esac
}
