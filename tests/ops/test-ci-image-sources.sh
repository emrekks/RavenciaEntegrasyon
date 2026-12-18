#!/usr/bin/env bash
# Validate must not depend on Docker Hub for PostgreSQL (Docker Hub refused the runners on 16 Dec 2026 and 19 Dec 2026):
# no workflow names a postgres image itself or starts a service container, the image comes from deploy/compose/compose.yaml
# through .github/scripts/pg-image.sh (GHCR copy with the same digest first, Docker Hub last), and every FROM line of the
# images the jobs build is pinned by digest.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
cd -- "$repository_root"

echo "ci image sources"

workflows=(.github/workflows/*.yml)
script=.github/scripts/pg-image.sh

literal="$(grep -nE '(^|[^A-Za-z0-9_-])postgres:[0-9]' "${workflows[@]}" || true)"
assert_eq "" "$literal" "no workflow names a postgres image (it is read from deploy/compose/compose.yaml)"

services="$(grep -nE '^[[:space:]]+services:[[:space:]]*$' "${workflows[@]}" || true)"
assert_eq "" "$services" "no workflow job starts a service container (it could only name one registry)"

direct="$(grep -nE 'docker (pull|run)[^|]*(public\.ecr\.aws|docker\.io|postgres[:@ ])' "${workflows[@]}" || true)"
assert_eq "" "$direct" "no workflow pulls or runs a registry image directly"

for job in backend-postgres backup-chain postgres-boot; do
  body="$(awk -v job="$job" '$0 ~ "^  " job ":" { on = 1; next } on && /^  [a-z]/ { exit } on { print }' .github/workflows/ci.yml)"
  assert_contains "$body" "pg-image.sh pull" "$job pulls PostgreSQL through pg-image.sh"
  assert_contains "$body" "packages: read" "$job may read the GHCR copy"
  assert_contains "$body" "image-mirror" "$job waits for the copy job"
done
assert_contains "$(cat .github/workflows/ci.yml)" "pg-image.sh mirror" "a job fills the GHCR copy"

body="$(cat "$script")"
ghcr_line="$(grep -n 'for ref in' "$script" | head -n 1)"
# shellcheck disable=SC2016
assert_contains "$ghcr_line" '"$ghcr" "$ecr" "$pinned"' "pull order: GHCR copy, Amazon's copy, Docker Hub last"
assert_contains "$body" 'compose.yaml' "the image and digest are read from compose.yaml"

unpinned="$(grep -hnE '^FROM [^ ]+' Dockerfile deploy/caddy/Dockerfile* | grep -vE '^[0-9]+:FROM [^ ]+@sha256:[0-9a-f]{64}( |$)' | grep -vE '^[0-9]+:FROM (build|web|validation)( |$)' || true)"
assert_eq "" "$unpinned" "every FROM of the built images is pinned by digest"

finish "ci image sources"
