#!/usr/bin/env bash
# Docker Hub images of this CI job (postgres, node, caddy, the Dockerfile frontend) are asked from Google's public copy of
# Docker Hub first; the daemon goes to Docker Hub itself for what the copy does not hold. Every image is pinned by digest, so
# the place it comes from cannot change what it is. On 16 Dec 2026 Docker Hub refused GitHub's runners for an hour (401, then
# 429 on auth.docker.io) and no release could pass Validate. A job's service container starts before any step: it names
# Amazon's public copy in its image line instead (backend-postgres in ci.yml).
set -Eeuo pipefail

config=/etc/docker/daemon.json
current='{}'
if [[ -s "$config" ]]; then current="$(sudo cat "$config")"; fi
merged="$(jq '. + {"registry-mirrors": ["https://mirror.gcr.io"]}' <<<"$current")"
sudo tee "$config" >/dev/null <<<"$merged"
sudo systemctl restart docker
docker info --format 'Docker Hub mirrors: {{json .RegistryConfig.Mirrors}}'
