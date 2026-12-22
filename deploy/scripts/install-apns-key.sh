#!/usr/bin/env bash
# No trace of a shell that runs this with -x: the key is in its variables.
set +x -Eeuo pipefail

# Puts the APNs key of the iOS app on the server (run as the repository owner, ubuntu): one key for the installation, which signs the
# phone notifications of every workspace (docs/CI-CD-DEPLOY.md).
# Usage: install-apns-key.sh <path-to-.p8> <key-id> <team-id>
#        install-apns-key.sh - <key-id> <team-id>                (the key on stdin)
#        install-apns-key.sh --remove
#   - the private key goes to deploy/secrets/apns_key.txt (root:1654 0640, the Compose secret apns_key of api and worker);
#   - the two ids go to deploy/secrets/production.env (MARKETPLACEHUB_APNS_KEY_ID, MARKETPLACEHUB_APNS_TEAM_ID), which keeps its mode, with
#     the key's fingerprint (MARKETPLACEHUB_APNS_KEY_FINGERPRINT: SHA-256 of the PUBLIC key, no secret).
# A second run replaces what differs. api and worker read the key at their start, and Compose re-creates them only when a setting changed:
# the fingerprint is one, so every change (another key under the same Key ID too) is effective with the next deploy.
# Refused while a deploy runs (it holds ~/deploy-logs/.lock).
# Prints "installed" or "removed" with the Key ID, and never the key. Both files belong to the secrets escrow (secrets-escrow.sh): where it is
# switched on, every run ends with its refresh and says so. A failed refresh keeps the change and exits 3; the same command tries again.

script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="${RAVENCIA_REPOSITORY_ROOT:-$(cd -- "$script_dir/../.." && pwd -P)}"
environment_file="$repository_root/deploy/secrets/production.env"
key_file="$repository_root/deploy/secrets/apns_key.txt"
lock_file="${RAVENCIA_DEPLOY_LOCK:-$HOME/deploy-logs/.lock}"
# lib.sh sets sudo_cmd and apns_key_not_installed.
# shellcheck source=deploy/scripts/lib.sh
source "$script_dir/lib.sh"

usage() { echo "Usage: $0 <path-to-.p8 | -> <key-id> <team-id>  |  $0 --remove" >&2; exit 2; }
refuse() { echo "$1 Nothing was changed." >&2; exit 1; }

# The two ids and the fingerprint in production.env, every other line as it is; written beside it and moved over it, with its owner and mode.
write_settings() {
  local rest
  rest="$("${sudo_cmd[@]}" awk '!/^MARKETPLACEHUB_APNS_(KEY_ID|TEAM_ID|KEY_FINGERPRINT)=/' "$environment_file")"
  # shellcheck disable=SC2016
  { printf '%s\n' "$rest"; (($# == 0)) || printf 'MARKETPLACEHUB_APNS_%s\n' "KEY_ID=$1" "TEAM_ID=$2" "KEY_FINGERPRINT=$3"; } \
    | "${sudo_cmd[@]}" sh -c 'umask 077 && cat > "$1.new" && chown --reference="$1" "$1.new" && chmod --reference="$1" "$1.new" && mv -f -- "$1.new" "$1"' sh "$environment_file"
}

# The last step of both ways, under the deploy lock; the escrow itself takes no lock. As root, like its timer.
refresh_escrow() {
  local output
  if ! "${sudo_cmd[@]}" test -e "$repository_root/deploy/secrets/secrets_escrow.enabled"; then echo "escrow is off"; return 0; fi
  if ! output="$("${sudo_cmd[@]}" env RAVENCIA_ESCROW_SECRETS_DIR="$repository_root/deploy/secrets" bash "$script_dir/../backup/secrets-escrow.sh" 2>&1)"; then
    echo "The change above is kept, but the secrets escrow was not refreshed: ${output##*$'\n'} Then run: sudo bash deploy/backup/secrets-escrow.sh" >&2
    exit 3
  fi
  if [[ "$output" == *"Secrets escrow refreshed"* ]]; then echo "escrow refreshed"; else echo "escrow is fresh"; fi
}

if [[ "${1:-}" == --remove ]]; then
  (($# == 1)) || usage
else
  (($# == 3)) && [[ "$1" == - || "$1" != -* ]] || usage
fi
"${sudo_cmd[@]}" true 2>/dev/null || refuse "This user cannot use sudo without a password; run it as the repository owner (ubuntu)."
"${sudo_cmd[@]}" test -s "$environment_file" || refuse "deploy/secrets/production.env is missing: this is no installed server."
# A deploy reads production.env and the key file: held until this script ends. Opened read-only, as in wait-for-deploy-lock.sh.
if [[ -e "$lock_file" ]]; then
  exec 9<"$lock_file"
  flock --nonblock 9 || refuse "A deploy is running; try again when it has finished."
fi
installed_id="$(read_env_or MARKETPLACEHUB_APNS_KEY_ID "")"
installed_settings="$installed_id $(read_env_or MARKETPLACEHUB_APNS_TEAM_ID "") $(read_env_or MARKETPLACEHUB_APNS_KEY_FINGERPRINT "")"
installed_key="$("${sudo_cmd[@]}" cat -- "$key_file" 2>/dev/null || true)"

if [[ "$1" == --remove ]]; then
  if [[ "$installed_settings" != "  " ]]; then write_settings; fi
  if [[ "$installed_key" != "$apns_key_not_installed" ]]; then printf '%s\n' "$apns_key_not_installed" | write_app_secret "$key_file"; fi
  echo "removed${installed_id:+ $installed_id}"
  refresh_escrow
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
# Of the public key only: production.env and the containers' environment show it.
fingerprint="$(openssl pkey -pubout -outform DER 2>/dev/null <<<"$key" | sha256sum | cut -d' ' -f1)" || refuse "The key file is not an APNs key (.p8)."

if [[ "$installed_key" != "$key" ]]; then printf '%s\n' "$key" | write_app_secret "$key_file"; fi
if [[ "$installed_settings" != "$key_id $team_id $fingerprint" ]]; then write_settings "$key_id" "$team_id" "$fingerprint"; fi
echo "installed $key_id"
refresh_escrow
