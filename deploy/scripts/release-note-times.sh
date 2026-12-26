#!/usr/bin/env bash
# When each release note was added to the panel, for the time the "Sürüm Notları" window shows beside it. fast-deploy.sh runs
# this before it builds the web image: a note this server has not built before gets the time of this deploy. The record is
# release-notes/.times.json in the server's checkout (ignored by git, kept between deploys, copied into the image build, read by
# src/MarketplaceHub.Web/scripts/release-notes.mjs).
#   bash deploy/scripts/release-note-times.sh
# The server keeps the record itself because git cannot say when a commit reached main (main is fast-forwarded to branch tips,
# and a branch merges main into itself long before it ships) and the image build has no git (.dockerignore).
# Istanbul time: "14:35", or "26.12 09:00" when the day is not the one in the note's name. Without a record (the first run, a
# new server) every note there is recorded without a time, so none is given a made-up one; the window then shows the note's
# own "Saat:" line, if it has one. A recorded note is never changed. bash and coreutils only: the server has no node. A failure
# here never stops a deploy; the caller ignores it.
set -Eeuo pipefail

repository_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd -P)"
folder="$repository_root/src/MarketplaceHub.Web/release-notes"
record="$folder/.times.json"
now="${RAVENCIA_NOW_EPOCH:-$(date +%s)}"

declare -A times=()
entry='^[[:space:]]*"([0-9a-z-]+)":[[:space:]]*"([0-9. :]*)",?$'
if [[ -f "$record" ]]; then
  while IFS= read -r line; do
    [[ ! "$line" =~ $entry ]] || times["${BASH_REMATCH[1]}"]="${BASH_REMATCH[2]}"
  done < "$record"
fi
first_run=false
((${#times[@]})) || first_run=true

# Istanbul is UTC+3 all year.
read -r today day clock <<<"$(date -u -d "@$((now + 10800))" '+%Y-%m-%d %d.%m %H:%M')"
added=0
for path in "$folder"/*.md; do
  id="${path##*/}"; id="${id%.md}"
  [[ "$id" =~ ^[0-9]{4}-[0-9]{2}-[0-9]{2}-[a-z0-9-]+$ ]] || continue
  [[ -z "${times[$id]+known}" ]] || continue
  if [[ "$first_run" == true ]]; then times[$id]=""
  elif [[ "${id:0:10}" == "$today" ]]; then times[$id]="$clock"; added=$((added + 1))
  else times[$id]="$day $clock"; added=$((added + 1))
  fi
done
((${#times[@]})) || exit 0

{
  printf '{'
  separator=''
  while IFS= read -r id; do
    printf '%s\n  "%s": "%s"' "$separator" "$id" "${times[$id]}"
    separator=,
  done < <(printf '%s\n' "${!times[@]}" | LC_ALL=C sort)
  printf '\n}\n'
} > "$record.partial"
mv -f -- "$record.partial" "$record"
echo "Release note times: $added new, ${#times[@]} recorded."
