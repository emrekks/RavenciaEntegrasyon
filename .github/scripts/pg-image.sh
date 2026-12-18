#!/usr/bin/env bash
# The PostgreSQL image of Validate's jobs. Name and digest are read from deploy/compose/compose.yaml (the image production
# runs), so the CI copy cannot drift from it. Two modes:
#   pg-image.sh mirror  copies the image, with the same digest, into this owner's GitHub Container Registry
#                       (ghcr.io/<owner>/ci-mirror/postgres) unless it is already there. Needs packages: write.
#   pg-image.sh pull    pulls it for a job: the GHCR copy first, then Amazon's public copy of Docker Hub, and Docker Hub itself
#                       only when both fail. The reference that was pulled goes to POSTGRES_IMAGE_REF (GITHUB_ENV).
# Docker Hub refused GitHub's runners on 16 Dec 2026 (401, 429) and again on 19 Dec ("Data limit exceeded" from the registry
# the service container named): a registry the runners are not rate-limited on comes first, and the digest decides what runs.
set -Eeuo pipefail

mode="${1:-}"
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd -P)"
pinned="$(sed -nE 's/^[[:space:]]*image: (postgres:[^[:space:]]+@sha256:[0-9a-f]{64})[[:space:]]*$/\1/p' "$root/deploy/compose/compose.yaml" | head -n 1)"
[[ -n "$pinned" ]] || { echo "No pinned postgres image in deploy/compose/compose.yaml." >&2; exit 1; }
name_tag="${pinned%%@*}"
digest="${pinned#*@}"
owner="${GITHUB_REPOSITORY_OWNER:-}"
owner="${owner,,}"
ghcr_tag="ghcr.io/${owner}/ci-mirror/${name_tag}"
ghcr="${ghcr_tag}@${digest}"
ecr="public.ecr.aws/docker/library/${pinned}"

login() {
  [[ -n "$owner" && -n "${GITHUB_TOKEN:-}" ]] || return 1
  trap 'docker logout ghcr.io >/dev/null 2>&1 || true' EXIT
  printf '%s' "$GITHUB_TOKEN" | docker login ghcr.io --username "${GITHUB_ACTOR:-github-actions}" --password-stdin >/dev/null
}

case "$mode" in
  mirror)
    login || { echo "No GHCR login (owner or token missing): the copy is not made." >&2; exit 1; }
    if docker buildx imagetools inspect "$ghcr" >/dev/null 2>&1; then
      echo "GHCR copy present: $ghcr"
      exit 0
    fi
    copied=false
    for source in "$ecr" "$pinned"; do
      if docker buildx imagetools create --tag "$ghcr_tag" "$source"; then copied=true; break; fi
      echo "Copy from $source failed." >&2
    done
    [[ "$copied" == true ]] || { echo "No source could be copied to $ghcr_tag." >&2; exit 1; }
    # The copy must be the very same image: its manifest digest is the pinned one or it is not used.
    docker buildx imagetools inspect "$ghcr" >/dev/null || { echo "The copy at $ghcr_tag does not have the pinned digest $digest." >&2; exit 1; }
    echo "GHCR copy made: $ghcr"
    ;;
  pull)
    login || echo "No GHCR login; a public package can still be pulled." >&2
    for ref in "$ghcr" "$ecr" "$pinned"; do
      for _ in 1 2; do
        if docker pull --quiet "$ref" >/dev/null; then
          echo "PostgreSQL image from $ref"
          if [[ -n "${GITHUB_ENV:-}" ]]; then echo "POSTGRES_IMAGE_REF=$ref" >> "$GITHUB_ENV"; fi
          exit 0
        fi
        sleep 5
      done
      echo "Could not pull $ref." >&2
    done
    echo "The PostgreSQL image could not be pulled from any source." >&2
    exit 1
    ;;
  *)
    echo "usage: pg-image.sh mirror|pull" >&2
    exit 2
    ;;
esac
