#!/usr/bin/env bash
set -Eeuo pipefail

# Sends one operator alert to every configured channel.
# Usage: send-alert.sh "<message>" ["<failed systemd unit>"]
# With a unit the text of alert-texts.sh for it is sent; the message is what goes when that text cannot be made.
#
# Channels (root-owned files in deploy/secrets/, never committed):
#   alert_smtp.txt         e-mail through Gmail SMTP (security plan Y1); three lines:
#                            1. sender Gmail address  2. recipient address  3. 16-character app password
#                          Sent with curl to smtps://smtp.gmail.com:465 as an RFC 5322 message: the text and its HTML form
#                          with the logo inside (alert-email/, the files the panel's own e-mails use too).
#   alert_webhook_url.txt  one chat webhook URL:
#                            Telegram: https://api.telegram.org/bot<TOKEN>/sendMessage?chat_id=<CHAT_ID>
#                            Slack (or Slack-compatible, e.g. Discord .../slack): https://hooks.slack.com/services/...
# When both exist the alert goes to both; the exit code is 1 when any configured channel failed.
# When neither exists the alert is skipped with a note on stderr (exit 0), so the units work before an
# operator configures a channel; every deploy warns about it until one is configured. A channel whose settings could not
# be read (a full disk, an unreadable file) is not "none": it counts as a failed channel, so the caller tries again.
# Never prints the URL or the password: the webhook URL (it carries the bot's token) and the SMTP credentials reach curl through
# a pipe (--config <(...)), not on its command line, where ps would show them. Nothing here writes to a disk, so a full or
# read-only one does not stop the alert that reports it.
# Test hooks: RAVENCIA_ALERT_URL_FILE, RAVENCIA_ALERT_SMTP_FILE, RAVENCIA_ALERT_SMTP_URL, RAVENCIA_ALERT_EMAIL_DIR.

message="${1:?usage: send-alert.sh <message> [<failed unit>]}"
# systemd starts the units without a locale: lengths are counted in characters, so a cut never splits a Turkish letter.
export LC_ALL=C.UTF-8

script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
if [[ -n "${2:-}" ]]; then
  # In a shell of its own: a problem in the texts must not keep the alert from going.
  # shellcheck source=deploy/scripts/alert-texts.sh
  unit_message="$(source "$script_dir/alert-texts.sh" && unit_failed_text "$2")" || unit_message=""
  [[ -z "$unit_message" ]] || message="$unit_message"
fi
repository_root="$(cd -- "$script_dir/../.." && pwd -P)"
url_file="${RAVENCIA_ALERT_URL_FILE:-$repository_root/deploy/secrets/alert_webhook_url.txt}"
smtp_file="${RAVENCIA_ALERT_SMTP_FILE:-$repository_root/deploy/secrets/alert_smtp.txt}"
smtp_url="${RAVENCIA_ALERT_SMTP_URL:-smtps://smtp.gmail.com:465}"

# Prints a root-owned secret file (directly when readable, else through sudo); nothing when missing, status 1 when it is
# there but cannot be read.
read_secret() {
  if [[ -r "$1" ]]; then
    cat -- "$1"
  elif sudo -n test -s "$1" 2>/dev/null; then
    sudo -n cat -- "$1"
  else
    [[ ! -s "$1" ]]
  fi
}

# One line, no control characters, bounded length.
host_name="$(hostname -s 2>/dev/null || echo server)"
clean_message="$(printf '%s' "$message" | tr '\r\n\t' '   ' | tr -d '\000-\037')"
text="[Ravencia $host_name] $clean_message"
# Bounded for the chat channel: cut after the last whole sentence, or between words when no sentence ends in its second half.
if (( ${#text} > 900 )); then
  cut="${text:0:900}"
  text="${cut%[.!?] *}"
  if (( ${#text} < ${#cut} && ${#text} >= 450 )); then
    text="${cut:0:${#text}+1}"
  else
    cut="${cut:0:899}"
    text="${cut% *}…"
  fi
fi

channels=0
failed=0

# config_value <text>: a value inside double quotes in a curl config file.
config_value() {
  local value="${1//\\/\\\\}"
  printf '%s' "${value//\"/\\\"}"
}

send_webhook() {
  local url="$1" chat_id escaped chat_pattern='[?&]chat_id=([^&]+)'
  local -a curl_common=(curl --silent --show-error --fail --max-time 15 --retry 2 --retry-delay 5 --output /dev/null)
  [[ "$url" == https://* ]] || { echo "alert_webhook_url.txt must contain an https:// URL; webhook alert skipped." >&2; return 1; }
  if [[ "$url" == https://api.telegram.org/* ]]; then
    [[ "$url" =~ $chat_pattern ]] || { echo "Telegram alert URL needs ?chat_id=<id>; alert skipped." >&2; return 1; }
    chat_id="${BASH_REMATCH[1]}"
    "${curl_common[@]}" --config <(printf 'url = "%s"\n' "$(config_value "${url%%\?*}")") --data-urlencode "chat_id=$chat_id" \
      --data-urlencode "text=$text" \
      || { echo "Telegram alert could not be delivered." >&2; return 1; }
  else
    escaped="${text//\\/\\\\}"
    escaped="${escaped//\"/\\\"}"
    "${curl_common[@]}" --config <(printf 'url = "%s"\n' "$(config_value "$url")") -H 'Content-Type: application/json' \
      --data "{\"text\":\"$escaped\"}" \
      || { echo "Webhook alert could not be delivered." >&2; return 1; }
  fi
}

# a***@example.com: enough to tell the addresses apart in the journal, not the address itself.
masked_address() {
  printf '%s***@%s' "${1:0:1}" "${1#*@}"
}

# The HTML form, by the rules of the panel's AlertEmailContent.cs: the title is the first sentence (or the first line, or the part
# before " — ") without "Ravencia: ", the body the rest; every variable text is escaped ("{" too, so none stands for a placeholder).
email_dir="${RAVENCIA_ALERT_EMAIL_DIR:-$script_dir/alert-email}"
logo_content_id="ravencia-logo@ravencia.com"
trim() { local value="$1"; value="${value#"${value%%[![:space:]]*}"}"; printf '%s' "${value%"${value##*[![:space:]]}"}"; }
html_escape() {
  printf '%s' "$1" | LC_ALL=C tr '\t' ' ' | LC_ALL=C tr -d '\000-\011\013-\037\177' \
    | LC_ALL=C sed -e 's/&/\&amp;/g' -e 's/</\&lt;/g' -e 's/>/\&gt;/g' -e 's/"/\&quot;/g' -e 's/{/\&#123;/g'
}
# render_html <true when the logo goes with the message>; status 1 when there is no template.
render_html() {
  local html text line after="" title body dash logo
  html="$(cat -- "$email_dir/template.html" 2>/dev/null)" || return 1
  [[ "$html" == *'{{TITLE}}'*'{{BODY}}'* ]] || return 1
  text="$(trim "${message//$'\r'/}")"
  [[ "$text" != 'Ravencia: '* ]] || text="$(trim "${text#Ravencia: }")"
  line="${text%%$'\n'*}"
  after="${text#"$line"}"
  title="${line%%. *}"
  dash="${line%% — *}"
  if (( ${#dash} < ${#title} )); then title="$dash"; body="${line#"$title" — }$after"; else body="${line#"$title"}"; body="${body#. }$after"; fi
  title="${title%.}"
  if (( ${#title} == 0 || ${#title} > 120 )); then title="Ravencia Uyarısı"; body="$text"; fi
  title="$(html_escape "$title")"
  body="$(html_escape "$(trim "$body")" | LC_ALL=C sed -e 's/^- /\&bull; /' -e '$!s/$/<br>/')"
  if [[ "$1" == true ]]; then
    logo="<img src=\"cid:$logo_content_id\" width=\"220\" height=\"40\" alt=\"Ravencia\" style=\"display:block;border:0;width:220px;height:40px;font-family:Arial,Helvetica,sans-serif;font-size:20px;color:#ffffff;\">"
  else
    logo='<span style="font-family:Arial,Helvetica,sans-serif;font-size:20px;line-height:40px;font-weight:bold;color:#ffffff;">Ravencia</span>'
  fi
  # The replacements are quoted: bash 5.2 would read an unquoted "&" in them as the matched text.
  html=${html/'{{LOGO}}'/"$logo"}
  html=${html/'{{SOURCE}}'/"Sunucu"}
  # Istanbul is UTC+3 all year; written out, so it does not depend on the host's time zone files.
  html=${html/'{{TIME}}'/"$(TZ='<+03>-3' date '+%d.%m.%Y %H:%M')"}
  html=${html/'{{TITLE}}'/"$title"}
  html=${html/'{{BODY}}'/"$body"}
  printf '%s\n' "$html"
}
# mime_part <boundary> <content type>: stdin as one text part in base64 (76 columns, CRLF inside).
mime_part() {
  printf -- '--%s\nContent-Type: %s; charset=UTF-8\nContent-Transfer-Encoding: base64\n\n' "$1" "$2"
  LC_ALL=C sed 's/$/\r/' | base64
}
# The MIME headers and parts. The logo is read first: without it the message goes with the name in text, without the template
# as text alone. A design file never keeps an alert from going.
mime_body() {
  local alternative="=_ravencia-alternative" related="=_ravencia-related" logo html
  logo="$(base64 -- "$email_dir/logo.png" 2>/dev/null)" || logo=""
  html="$(render_html "$([[ -z "$logo" ]] || echo true)")" || html=""
  [[ -n "$html" ]] || echo "E-mail alert: its design (alert-email/template.html) could not be read; sent as plain text." >&2
  printf 'Content-Type: multipart/alternative; boundary="%s"\n\n' "$alternative"
  printf '%s\n\n-- \n%s, %s\n' "$message" "$host_name" "$(date -u '+%Y-%m-%d %H:%M:%S UTC')" | mime_part "$alternative" text/plain
  if [[ -n "$html" && -n "$logo" ]]; then
    printf -- '--%s\nContent-Type: multipart/related; type="text/html"; boundary="%s"\n\n' "$alternative" "$related"
    printf '%s\n' "$html" | mime_part "$related" text/html
    printf -- '--%s\nContent-Type: image/png; name="ravencia.png"\nContent-Transfer-Encoding: base64\n' "$related"
    printf 'Content-ID: <%s>\nContent-Disposition: inline; filename="ravencia.png"\n\n%s\n--%s--\n' "$logo_content_id" "$logo" "$related"
  elif [[ -n "$html" ]]; then
    printf '%s\n' "$html" | mime_part "$alternative" text/html
  fi
  printf -- '--%s--\n' "$alternative"
}

# One message per recipient, each naming all of them in To: an address the server refuses must not keep the alert from the
# others, and curl stops the whole message at the first refused RCPT. Delivered to at least one: the alert is out (status 0)
# and the addresses it did not reach are named, masked; delivered to none: the channel failed. All of it takes at most
# email_budget seconds, whatever the number of recipients: the units that call this are stopped after two and four minutes
# (ravencia-alert@.service, ravencia-healthwatch.service), and the webhook has gone out before.
email_budget="${RAVENCIA_ALERT_EMAIL_BUDGET_SECONDS:-50}"
send_email() {
  local from="$1" recipients_line="$2" password="$3" subject encoded_subject mail status recipient delivered=0
  local address_pattern='^[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}$'
  local -a recipients
  IFS=',' read -r -a recipients < <(printf '%s\n' "$recipients_line")
  for recipient in "${recipients[@]}"; do
    [[ "$recipient" =~ $address_pattern ]] || { recipients=(); break; }
  done
  [[ "$from" =~ $address_pattern && ${#recipients[@]} -gt 0 && -n "$password" ]] \
    || { echo "alert_smtp.txt needs three lines: sender address, recipient address(es) separated by commas, app password; e-mail alert skipped." >&2; return 1; }
  subject="[Ravencia] ${clean_message:0:80}"
  # RFC 2047: the subject may carry Turkish letters.
  encoded_subject="=?UTF-8?B?$(printf '%s' "$subject" | base64 | tr -d '\n')?="
  mail="$(
    printf 'From: Ravencia <%s>\n' "$from"
    printf 'To: %s\n' "$(printf '<%s>, ' "${recipients[@]}" | sed 's/, $//')"
    printf 'Subject: %s\n' "$encoded_subject"
    printf 'Date: %s\n' "$(LC_ALL=C date -R)"
    printf 'Message-ID: <%s.%s.ravencia@%s>\n' "$(date -u +%s)" "$$" "$host_name"
    printf 'MIME-Version: 1.0\n'
    mime_body
  )"
  local started="$SECONDS" remaining
  for recipient in "${recipients[@]}"; do
    remaining=$((email_budget - (SECONDS - started)))
    (( remaining > 0 )) || { echo "E-mail alert: its $email_budget s were used up; the remaining recipient(s) were not tried." >&2; break; }
    status=0
    printf '%s\n' "$mail" | timeout "$remaining" curl --silent --show-error --max-time 20 --retry 1 --retry-delay 5 --ssl-reqd --crlf \
      --config <(printf 'user = "%s"\n' "$(config_value "$from:$password")") --url "$smtp_url" --mail-from "$from" --mail-rcpt "$recipient" --upload-file - || status=$?
    case "$status" in
      0) delivered=$((delivered + 1)) ;;
      # The server was not reached, did not answer in time or refused the sign-in (124: the time above ran out): the next
      # recipient would meet the same, so none is tried, and a wrong password is not offered again and again.
      6 | 7 | 28 | 35 | 67 | 124)
        echo "E-mail alert: the mail server could not be used (curl exit $status); the other recipient(s) were not tried." >&2
        break ;;
      *) echo "E-mail alert could not be delivered to $(masked_address "$recipient") (curl exit $status)." >&2 ;;
    esac
  done
  (( delivered > 0 )) || { echo "E-mail alert reached none of its ${#recipients[@]} recipient(s)." >&2; return 1; }
}

# The webhook first: it is one short request, and a mail server that does not answer must not use up the caller's time before it.
url_read=0
url="$(read_secret "$url_file")" || url_read=$?
url="${url%%$'\n'*}"
url="${url//[[:space:]]/}"
if (( url_read != 0 )); then
  channels=$((channels + 1))
  failed=$((failed + 1))
  echo "The alert webhook URL could not be read; webhook alert not sent." >&2
elif [[ -n "$url" ]]; then
  channels=$((channels + 1))
  send_webhook "$url" || failed=$((failed + 1))
fi

# The panel's settings when the API answers (alert-settings-sync.sh also refreshes the host copies), else the cache,
# else deploy/secrets/alert_smtp.txt. RAVENCIA_ALERT_SKIP_SYNC=true reads the file only (tests).
smtp_read=0
if [[ "${RAVENCIA_ALERT_SKIP_SYNC:-false}" == true ]]; then
  smtp_settings="$(read_secret "$smtp_file")" || smtp_read=$?
else
  smtp_settings="$(RAVENCIA_ALERT_SMTP_FILE="$smtp_file" "$script_dir/alert-settings-sync.sh" --print 2>/dev/null)" || smtp_read=$?
fi
if (( smtp_read != 0 )); then
  channels=$((channels + 1))
  failed=$((failed + 1))
  echo "The alert e-mail settings could not be read (no answer from the panel and no copy on the host, or an unreadable file); e-mail alert not sent." >&2
elif [[ -n "$smtp_settings" ]]; then
  channels=$((channels + 1))
  # The first three lines (missing ones empty), without any white space (a CR included).
  mapfile -t smtp_lines < <(printf '%s\n\n\n' "$smtp_settings")
  send_email "${smtp_lines[0]//[[:space:]]/}" "${smtp_lines[1]//[[:space:]]/}" "${smtp_lines[2]//[[:space:]]/}" || failed=$((failed + 1))
fi
unset smtp_settings smtp_lines

if (( channels == 0 )); then
  # Still exit 0 (the units must not fail for it), but leave a trace in the journal
  # and the deploy log; deploy scripts also warn (warn_when_alerts_unconfigured).
  echo "No alert channel is configured (deploy/secrets/alert_smtp.txt or alert_webhook_url.txt); alert not sent: ${message:0:200}" >&2
  exit 0
fi
if (( failed > 0 )); then
  # healthwatch.sh reads this line: somebody was told, so it does not repeat the alert on every run.
  (( failed == channels )) || echo "Alert delivered to $((channels - failed)) of $channels channel(s)."
  exit 1
fi
echo "Alert sent to $channels channel(s)."
