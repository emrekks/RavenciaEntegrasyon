#!/usr/bin/env bash
set -Eeuo pipefail

# Keeps the host's alert e-mail settings in step with the panel (Admin Paneli › Sunucu › Alarm E-postası). Runs as root:
# from send-alert.sh before each alert, and from every deploy (fast-deploy.sh, through sudo).
#   - asks the API over loopback (GET /internal/alert-settings; Caddy and the API answer it only from the server's
#     own networks, and only with the token in deploy/secrets/alert_sync_token.txt);
#   - 200: the panel's settings (three lines: sender, recipients separated by commas, app password) are written to
#     the cache /var/lib/ravencia-alerts/alert_smtp.txt and, when writable (deploy), to deploy/secrets/alert_smtp.txt;
#   - 204: the panel has none yet; an existing deploy/secrets/alert_smtp.txt (e.g. written with
#     `sudo ravencia-alarm-eposta`) is imported into the panel once (POST /internal/alert-settings/import);
#   - API down or unreachable: nothing changes; send-alert.sh uses the cache, then the secrets file.
# The panel's answer, the token and the settings stay in memory and in pipes: with a full or read-only disk the panel is still
# asked and --print still answers; only the host copies are then not refreshed.
# The panel is the source of truth once it has settings: a later hand edit of the secrets file is overwritten.
# --print: prints the settings send-alert.sh should use (panel, else cache, else secrets file); nothing else on stdout.
#   Nothing printed and exit 0: no e-mail channel is configured (the panel says so, or there is no token to ask it with, and no
#   copy exists). An exit other than 0: the settings could not be read (a file that is there but cannot be read, or no usable
#   answer from the panel and no copy), so whether there is a channel is unknown.
# Never prints the token or the password except through --print's stdout (a pipe to send-alert.sh).
# Test hooks: RAVENCIA_ALERT_SMTP_FILE, RAVENCIA_ALERT_CACHE_FILE, RAVENCIA_ALERT_TOKEN_FILE, RAVENCIA_ALERT_SYNC_URL,
# RAVENCIA_ALERT_SYNC_RESOLVE (curl --resolve value; "none" to skip).

print=false
[[ "${1:-}" != --print ]] || print=true

script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$script_dir/../.." && pwd -P)"
secrets_dir="$repository_root/deploy/secrets"
smtp_file="${RAVENCIA_ALERT_SMTP_FILE:-$secrets_dir/alert_smtp.txt}"
cache_file="${RAVENCIA_ALERT_CACHE_FILE:-/var/lib/ravencia-alerts/alert_smtp.txt}"
token_file="${RAVENCIA_ALERT_TOKEN_FILE:-$secrets_dir/alert_sync_token.txt}"

# Prints the file; nothing when it is missing or empty; status 1 when it is there but cannot be read.
read_secret() {
  if [[ -r "$1" ]]; then cat -- "$1"; elif sudo -n test -s "$1" 2>/dev/null; then sudo -n cat -- "$1"; else [[ ! -s "$1" ]]; fi
}

site_address="https://panel.ravencia.com"
environment_value="$(read_secret "$secrets_dir/production.env" 2>/dev/null | sed -n 's/^MARKETPLACEHUB_SITE_ADDRESS=//p' | head -n 1 | tr -d '[:space:]' || true)"
[[ "$environment_value" != https://* ]] || site_address="${environment_value%/}"
sync_url="${RAVENCIA_ALERT_SYNC_URL:-$site_address/internal/alert-settings}"
authority="${site_address#https://}"
authority="${authority%%/*}"
resolve="${RAVENCIA_ALERT_SYNC_RESOLVE:-${authority%%:*}:443:127.0.0.1}"

# Three valid-looking lines (sender, recipients, password) in $1.
valid_settings() {
  local -a lines
  mapfile -t lines < <(printf '%s\n' "${1//$'\r'/}")
  [[ ${#lines[@]} -ge 3 && "${lines[0]}" == *@* && "${lines[1]}" == *@* && -n "${lines[2]// /}" ]]
}

# Writes the settings $1 to $2 (0600 root) when the content differs. Status 1 when they could not be written; what was there stays.
store() {
  local content="$1" target="$2" temporary="$2.tmp.$$"
  if [[ -r "$target" && "$(cat -- "$target" 2>/dev/null)" == "$content" ]]; then return 0; fi
  mkdir -p -- "$(dirname -- "$target")" 2>/dev/null || return 1
  chmod 0700 -- "$(dirname -- "$target")" 2>/dev/null || true
  if (umask 077 && printf '%s\n' "$content" > "$temporary") 2>/dev/null && mv -f -- "$temporary" "$target" 2>/dev/null; then
    $print || echo "Alert e-mail settings refreshed in $target."
  else
    rm -f -- "$temporary" 2>/dev/null || true
    return 1
  fi
}

resolve_args=()
[[ "$resolve" == none ]] || resolve_args=(--resolve "$resolve")
# panel_request <curl arguments>: the answer's body, then its HTTP status on a line of its own. The token reaches curl through a
# pipe, neither on its command line nor in a file.
panel_request() {
  curl --silent --max-time 8 --config <(printf 'header = "X-Ravencia-Host-Token: %s"\n' "$token") "${resolve_args[@]}" \
    --write-out '\n%{http_code}' "$@" 2>/dev/null
}

# true: there is a token, but the panel gave no usable answer, so whether it has settings is not known here.
unknown=false
token="$(read_secret "$token_file" | tr -d '[:space:]')" || { token=""; unknown=true; }
if [[ -n "$token" ]]; then
  # An answer that broke off is no answer.
  answer="$(panel_request "$sync_url")" || answer=""
  status="${answer##*$'\n'}"
  [[ "$status" =~ ^[0-9]{3}$ ]] || status=000
  panel_settings="${answer%$'\n'*}"
  panel_settings="${panel_settings%$'\n'}"
  case "$status" in
    200)
      if valid_settings "$panel_settings"; then
        stored=true
        for copy in "$cache_file" "$smtp_file"; do store "$panel_settings" "$copy" || stored=false; done
        if $print; then printf '%s\n' "$panel_settings"; exit 0; fi
        $stored || { echo "The alert e-mail settings could not be written to the host (disk full or read-only)." >&2; exit 1; }
      else
        unknown=true
      fi
      ;;
    204)
      # The panel has no settings yet: offer the host file once.
      if host_settings="$(read_secret "$smtp_file" 2>/dev/null)" && valid_settings "$host_settings"; then
        import_status="$(printf '%s\n' "$host_settings" | panel_request -H 'Content-Type: text/plain; charset=utf-8' \
          --data-binary @- --output /dev/null "$sync_url/import")" || true
        import_status="${import_status##*$'\n'}"
        $print || echo "Alert e-mail settings import into the panel: HTTP ${import_status:-000}."
      fi
      ;;
    *)
      unknown=true
      $print || echo "The panel did not answer the alert settings request (HTTP $status); the host files are used." >&2
      ;;
  esac
fi

if $print; then
  cached="$(cat -- "$cache_file" 2>/dev/null)" || cached=""
  if valid_settings "$cached"; then printf '%s\n' "$cached"
  else
    # A cache that is there but unusable tells that there were settings, unless the panel itself says it has none.
    [[ ! -s "$cache_file" || "${status:-}" == 204 ]] || unknown=true
    host_settings="$(read_secret "$smtp_file")"
    # No copy, and the panel gave no answer: unknown, not "not configured".
    [[ -n "$host_settings" || "$unknown" == false ]] || exit 1
    [[ -z "$host_settings" ]] || printf '%s\n' "$host_settings"
  fi
fi
