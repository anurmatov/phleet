#!/usr/bin/env bash

# component, Dockerfile, build context relative to the release source.
phleet_images() {
  cat <<'IMAGES'
agent Dockerfile .
orchestrator src/Fleet.Orchestrator/Dockerfile .
bridge src/Fleet.Consultation/Dockerfile .
memory src/Fleet.Memory/Dockerfile .
temporal-bridge Dockerfile.temporal .
telegram src/Fleet.Telegram/Dockerfile .
whisper whisper/Dockerfile .
dashboard src/fleet-dashboard/Dockerfile .
comms src/Fleet.Comms/Dockerfile .
secrets src/Fleet.SecretProxy/Dockerfile .
push-relay src/Fleet.PushRelay/Dockerfile .
IMAGES
}

phleet_image() {
  if [[ -n "$2" ]]; then
    printf 'ghcr.io/anurmatov/phleet-%s:%s\n' "$1" "$2"
  else
    printf 'fleet:%s\n' "$1"
  fi
}

phleet_model() {
  local source="$1" models="$1/models/fleet-memory"
  if [[ ! -s "$models/all-MiniLM-L6-v2.onnx" || ! -s "$models/all-MiniLM-L6-v2-vocab.txt" ]]; then
    bash "$source/scripts/download-onnx-model.sh"
  fi
}

phleet_build_images() {
  local source="$1" comms="$2" secrets="$3" component dockerfile context
  shift 3
  phleet_model "$source" || return 1
  while read -r component dockerfile context; do
    [[ "$component" != comms || "$comms" == true ]] || continue
    [[ "$component" != secrets || "$secrets" == true ]] || continue
    [[ "$component" != push-relay ]] || continue
    docker build "$@" -f "$source/$dockerfile" -t "fleet:$component" "$source/$context" || return 1
  done < <(phleet_images)
}

# Compose runs from fleet/. Keep runtime mounts relative to that directory,
# but resolve init files from the exact source bundle (or local checkout).
phleet_render_compose() {
  local template="$1" source_ref="$2" tag="$3" backup="$4" image_pattern image_ref
  image_pattern='ghcr.io/anurmatov/phleet-([a-z-]+):\$\{PHLEET_VERSION:-v[0-9.]+\}'
  if [[ -n "$tag" ]]; then
    image_ref="ghcr.io/anurmatov/phleet-\1:$tag"
  else
    image_ref='fleet:\1'
  fi
  sed -E \
    -e "s|$image_pattern|$image_ref|g" \
    -e "s~\./deploy/(comms-(mysql-init|minio-init|seaweedfs)|fleet-share):~$source_ref/deploy/\1:~" \
    -e "s|:-\./fleet/media-backup}|:-${backup}}|" \
    "$template"
}

phleet_pull_images() {
  local state="$1" project="$2" compose="$3" tag="$4" images image
  shift 4
  images=$(cd "$state" && docker compose -p "$project" -f "$compose" --env-file .env "$@" config --images) || return 1
  # Reuse cached images, including legacy third-party images that are no longer
  # published. Compose's missing policy can still try to refresh :latest.
  while IFS= read -r image; do
    [[ -n "$image" ]] || continue
    docker image inspect "$image" >/dev/null 2>&1 || docker pull "$image" || return 1
  done <<< "$(phleet_image agent "$tag")"$'\n'"$images"
}
