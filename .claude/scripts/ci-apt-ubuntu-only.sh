#!/usr/bin/env bash
# Leaves only Ubuntu's own package sources enabled on a CI runner, so that `apt-get update` (which Playwright's
# `install-deps` / `install --with-deps` runs first) no longer fails when a source the job does not use is down.
# 15 Dec 2026, Validate run 49618962072: packages.microsoft.com, preinstalled on the runner image, answered 403 three times
# in a row and a correct commit was refused; everything Chromium needs comes from the Ubuntu archive.
#   bash .claude/scripts/ci-apt-ubuntu-only.sh [apt directory, default /etc/apt]
# Every *.list / *.sources file under sources.list.d that names no Ubuntu archive is renamed to <name>.disabled (apt skips
# that ending without a notice). A file that names the Ubuntu archive is never touched, nor is sources.list itself. When no
# Ubuntu source is found at all the layout is not the one this script knows: it changes nothing and says so.
# For throwaway CI runners only; do not run it on a machine that is kept.
set -Eeuo pipefail

apt_dir="${1:-/etc/apt}"
# The Ubuntu archive, its security and ports hosts and the regional mirrors (http://<region>.archive.ubuntu.com/ubuntu,
# http://ports.ubuntu.com/ubuntu-ports), or the runner image's mirror list (mirror+file:/etc/apt/apt-mirrors.txt).
ubuntu_source='ubuntu\.com/ubuntu|apt-mirrors\.txt'

# Text after a # does not count: a commented-out Ubuntu line is not an enabled source.
names_ubuntu() { grep -qE "^[^#]*($ubuntu_source)" -- "$1"; }

run_as_root=()
if [[ ! -w "$apt_dir/sources.list.d" ]]; then run_as_root=(sudo); fi

shopt -s nullglob
ubuntu_found=0
others=()
if [[ -f "$apt_dir/sources.list" ]] && names_ubuntu "$apt_dir/sources.list"; then ubuntu_found=1; fi
for file in "$apt_dir"/sources.list.d/*.list "$apt_dir"/sources.list.d/*.sources; do
  if names_ubuntu "$file"; then ubuntu_found=1; else others+=("$file"); fi
done

if [[ "$ubuntu_found" -eq 0 ]]; then
  echo "No Ubuntu package source found under $apt_dir; nothing was changed."
  exit 0
fi
if [[ "${#others[@]}" -eq 0 ]]; then
  echo "Only Ubuntu package sources are enabled under $apt_dir; nothing to disable."
  exit 0
fi
for file in "${others[@]}"; do
  "${run_as_root[@]}" mv -- "$file" "$file.disabled"
  echo "Disabled package source ${file##*/} (not needed by this job)."
done
