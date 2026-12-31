#!/usr/bin/env bash
# Installs what Playwright's Chromium needs on a CI runner; run from src/MarketplaceHub.Web after npm ci.
#   bash "$GITHUB_WORKSPACE/.claude/scripts/ci-chromium.sh" <true|false>   true: the browser itself came from the cache
# Three attempts, each with a time limit. The runner image reads packages from Azure's Ubuntu mirror first; on some runners it
# answers at 100-150 kB/s, and the 30 MB took 2-6 minutes instead of 10 seconds (33 of 242 Validate runs, 26-31 Dec 2026). So the
# first attempt ends after CHROMIUM_FIRST_SECONDS (60), and the next ones leave that mirror out: the runner's mirror list
# (/etc/apt/apt-mirrors.txt) names archive.ubuntu.com after it. Finished downloads are kept between attempts.
# For throwaway CI runners only.
set -uo pipefail

cached="${1:-false}"
here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
mirrors="${APT_MIRRORS_FILE:-/etc/apt/apt-mirrors.txt}"
bash "$here/ci-apt-ubuntu-only.sh" \
  || echo "::warning::Could not switch off the package sources this job does not use; apt runs with all of them"

if [[ "$cached" == true ]]; then install=(npx playwright install-deps chromium); else install=(npx playwright install --with-deps chromium); fi
for attempt in 1 2 3; do
  limit=300
  ((attempt > 1)) || limit="${CHROMIUM_FIRST_SECONDS:-60}"
  status=0
  # sudo: apt runs as root under Playwright, and only root's timeout can end it with everything it started.
  sudo -E env "PATH=$PATH" "HOME=$HOME" timeout --kill-after=10 "$limit" "${install[@]}" || status=$?
  # What root wrote into the user's caches is the user's again (the browser's cache is saved from there).
  sudo chown -R "$(id -u):$(id -g)" "$HOME/.cache/ms-playwright" "$HOME/.npm" 2>/dev/null || true
  ((status != 0)) || exit 0
  echo "::warning::Chromium install failed on attempt $attempt of 3 (exit code $status, limit $limit s)"
  ((attempt < 3)) || exit "$status"
  # An install cut in the middle of unpacking is finished first; without a second mirror in the list it is left alone.
  sudo dpkg --configure -a || true
  if [[ -f "$mirrors" ]] && grep -vq 'azure\.' "$mirrors"; then sudo sed -i '/azure\./d' "$mirrors"; fi
  sleep "${CHROMIUM_WAIT_SECONDS:-5}"
done
