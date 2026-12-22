#!/usr/bin/env bash
# No trace of a shell that runs this with -x: the key is in its variables.
set +x -Eeuo pipefail

# Puts the APNs key of the iOS app on the server (run as the repository owner, ubuntu): one key for the installation, which signs the
# phone notifications of every workspace (docs/CI-CD-DEPLOY.md).
# Usage: install-apns-key.sh <path-to-.p8> <key-id> <team-id>
#        install-apns-key.sh - <key-id> <team-id>                (the key on stdin)
#        install-apns-key.sh --remove
#   - the private key goes to deploy/secrets/apns_key.txt (root:1654 0640, the Compose secret apns_key of api and worker);
#   - the two ids go to deploy/secrets/production.env (MARKETPLACEHUB_APNS_KEY_ID, MARKETPLACEHUB_APNS_TEAM_ID), which keeps its mode.
# A second run replaces what differs. api and worker read the three at their start, so the next deploy makes a new Key ID or a removal
# effective; another key under the same Key ID needs a redeploy (Actions > Deploy > Run workflow, redeploy).
# Prints "installed" or "removed" with the Key ID, and never the key.

script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="${RAVENCIA_REPOSITORY_ROOT:-$(cd -- "$script_dir/../.." && pwd -P)}"
environment_file="$repository_root/deploy/secrets/production.env"
key_file="$repository_root/deploy/secrets/apns_key.txt"
# lib.sh sets sudo_cmd and apns_key_not_installed.
# shellcheck source=deploy/scripts/lib.sh
source "$script_dir/lib.sh"

usage() { echo "Usage: $0 <path-to-.p8 | -> <key-id> <team-id>  |  $0 --remove" >&2; exit 2; }
refuse() { echo "$1 Nothing was changed." >&2; exit 1; }

# The two ids in production.env, every other line as it is; written beside it and moved over it, with its owner and mode.
write_ids() {
  local rest
  rest="$("${sudo_cmd[@]}" awk '!/^MARKETPLACEHUB_APNS_(KEY|TEAM)_ID=/' "$environment_file")"
  # shellcheck disable=SC2016
  { printf '%s\n' "$rest"; (($# == 0)) || printf 'MARKETPLACEHUB_APNS_KEY_ID=%s\nMARKETPLACEHUB_APNS_TEAM_ID=%s\n' "$1" "$2"; } \
    | "${sudo_cmd[@]}" sh -c 'umask 077 && cat > "$1.new" && chown --reference="$1" "$1.new" && chmod --reference="$1" "$1.new" && mv -f -- "$1.new" "$1"' sh "$environment_file"
}

if [[ "${1:-}" == --remove ]]; then
  (($# == 1)) || usage
else
  (($# == 3)) && [[ "$1" == - || "$1" != -* ]] || usage
fi
"${sudo_cmd[@]}" test -s "$environment_file" || refuse "deploy/secrets/production.env is missing: this is no installed server."
installed_id="$(read_env_or MARKETPLACEHUB_APNS_KEY_ID "")"
installed_key="$("${sudo_cmd[@]}" cat -- "$key_file" 2>/dev/null || true)"

if [[ "$1" == --remove ]]; then
  if [[ -n "$installed_id" || -n "$(read_env_or MARKETPLACEHUB_APNS_TEAM_ID "")" ]]; then write_ids; fi
  if [[ "$installed_key" != "$apns_key_not_installed" ]]; then printf '%s\n' "$apns_key_not_installed" | write_app_secret "$key_file"; fi
  echo "removed${installed_id:+ $installed_id}"
  exit 0
fi

source_file="$1" key_id="$2" team_id="$3"
[[ "$key_id" =~ ^[A-Z0-9]{10}$ ]] || refuse "The Key ID must be 10 capital letters and digits."
[[ "$team_id" =~ ^[A-Z0-9]{10}$ ]] || refuse "The Team ID must be 10 capital letters and digits."
if [[ "$source_file" == - ]]; then
  key="$(head -c 2001 | tr -d '\r\0')"
else
  [[ -f "$source_file" && -r "$source_file" ]] || refuse "The key file cannot be read."
  key="$(head -c 2001 -- "$source_file" | tr -d '\r\0')"
fi
# Apple's file is one PKCS#8 block ("BEGIN PRIVATE KEY") with a P-256 key. openssl's own messages are not shown.
((${#key} <= 2000)) || refuse "The key file is not an APNs key (.p8)."
key="$(sed -n '/^-----BEGIN PRIVATE KEY-----$/,/^-----END PRIVATE KEY-----$/p' <<<"$key")"
[[ "$key" == "-----BEGIN PRIVATE KEY-----"*"-----END PRIVATE KEY-----" ]] || refuse "The key file is not an APNs key (.p8)."
description="$(openssl pkey -noout -text_pub 2>/dev/null <<<"$key")" || refuse "The key file is not an APNs key (.p8)."
grep -q '^ASN1 OID: prime256v1' <<<"$description" || refuse "The key file is not an APNs key (.p8)."

if [[ "$installed_key" != "$key" ]]; then printf '%s\n' "$key" | write_app_secret "$key_file"; fi
if [[ "$installed_id" != "$key_id" || "$(read_env_or MARKETPLACEHUB_APNS_TEAM_ID "")" != "$team_id" ]]; then write_ids "$key_id" "$team_id"; fi
echo "installed $key_id"
