#!/usr/bin/env bash
# deploy/scripts/send-alert.sh with a fake curl (no network): e-mail, webhook, both and none.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
script="$repository_root/deploy/scripts/send-alert.sh"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
bin="$work/bin"
calls="$work/calls"
mkdir -p "$bin" "$calls" "$work/tmp"

# Fake curl: each call gets a directory with its argv (one per line), stdin, what --config held and the files in TMPDIR then.
cat > "$bin/curl" <<'STUB'
#!/usr/bin/env bash
set -eu
# The stub keeps its own records also while the script under test may write no file (no_disk).
ulimit -S -f hard 2>/dev/null || true
# The panel sync (alert-settings-sync.sh) is answered from $FAKE_PANEL_FILE (200) or with 204, or with
# FAKE_PANEL_STATUS (000: nobody answers; "cut": the connection breaks inside a 200), and logged apart.
if printf '%s\n' "$@" | grep -q '/internal/alert-settings'; then
  previous=""
  for arg in "$@"; do
    [[ "$previous" != --data-binary ]] || cat > "$FAKE_CURL_DIR/../imported.txt"
    if [[ "$previous" == --config ]]; then
      if [[ -p "$arg" ]]; then echo pipe; else echo file; fi > "$FAKE_CURL_DIR/../sync-config-kind.txt"
      cat -- "$arg" > "$FAKE_CURL_DIR/../sync-config.txt"
    fi
    previous="$arg"
  done
  printf '%s\n' "$*" >> "$FAKE_CURL_DIR/../sync.log"
  # The body, then what --write-out '\n%{http_code}' adds.
  if printf '%s\n' "$@" | grep -q '/import$'; then printf '\n201'; exit 0; fi
  case "${FAKE_PANEL_STATUS:-}" in
    000) printf '\n000'; exit 7 ;;
    cut) head -n 2 -- "$FAKE_PANEL_FILE"; printf '\n200'; exit 18 ;;
    ?*) printf 'no\n%s' "$FAKE_PANEL_STATUS"; exit 0 ;;
  esac
  if [[ -n "${FAKE_PANEL_FILE:-}" ]]; then cat -- "$FAKE_PANEL_FILE"; printf '\n200'; else printf '\n204'; fi
  exit 0
fi
n=$(find "$FAKE_CURL_DIR" -mindepth 1 -maxdepth 1 -type d | wc -l)
dir="$FAKE_CURL_DIR/$n"
mkdir -p "$dir"
printf '%s\n' "$@" > "$dir/argv"
config=""
previous=""
for arg in "$@"; do
  [[ "$previous" != --config ]] || config="$arg"
  previous="$arg"
done
if [[ -n "$config" ]]; then
  if [[ -p "$config" ]]; then echo pipe; else echo file; fi > "$dir/config_kind"
  cat -- "$config" > "$dir/config"
fi
find "${TMPDIR:-/nonexistent}" -mindepth 1 > "$dir/temporary" 2>/dev/null || true
if printf '%s\n' "$@" | grep -qx -- '--upload-file'; then cat > "$dir/stdin"; fi
# FAKE_CURL_REFUSED: the server refuses this recipient (curl's exit 55).
if [[ -n "${FAKE_CURL_REFUSED:-}" ]] && printf '%s\n' "$@" | grep -qxF -- "$FAKE_CURL_REFUSED"; then exit 55; fi
# FAKE_SMTP_EXIT: the mail server itself fails (no answer, refused sign-in); the webhook is not touched by it.
if [[ -n "${FAKE_SMTP_EXIT:-}" ]] && printf '%s\n' "$@" | grep -qx -- '--mail-from'; then exit "$FAKE_SMTP_EXIT"; fi
exit "${FAKE_CURL_EXIT:-0}"
STUB
chmod +x "$bin/curl"

smtp="$work/alert_smtp.txt"
webhook="$work/alert_webhook_url.txt"
password="abcdefghijklmnop"

# NO_DISK=1: no process may write a byte to any file (a file size limit of 0, which pipes do not know), as on a full disk.
run_alert() {
  local status=0
  rm -rf -- "${calls:?}"/*
  output="$(PATH="${EXTRA_BIN:-$bin}:$bin:$PATH" TMPDIR="${ALERT_TMPDIR:-$work/tmp}" NO_DISK="${NO_DISK:-}" FAKE_CURL_DIR="$calls" RAVENCIA_ALERT_SMTP_FILE="$smtp" RAVENCIA_ALERT_URL_FILE="$webhook" \
    RAVENCIA_ALERT_CACHE_FILE="${ALERT_CACHE:-$work/cache/alert_smtp.txt}" RAVENCIA_ALERT_TOKEN_FILE="$work/alert_sync_token.txt" \
    RAVENCIA_ALERT_SYNC_URL="https://panel.example.invalid/internal/alert-settings" \
    bash -c '[[ -z "$NO_DISK" ]] || { trap "" XFSZ; ulimit -S -f 0; }; exec bash "$@"' _ "$script" "$@" 2>&1)" || status=$?
  exit_code="$status"
  call_count="$(find "$calls" -mindepth 1 -maxdepth 1 -type d | wc -l)"
}

# mail_part <content type>: the body of the first message's part of that type, decoded (its lines end in LF).
mail_part() {
  awk -v type="Content-Type: $1" 'index($0, type) == 1 { part = 1; next } part == 1 && $0 == "" { part = 2; next } part == 2 && /^--/ { exit } part == 2' \
    "$calls/0/stdin" | base64 -d | tr -d '\r'
}

echo "send-alert channels"

run_alert "Disk dolu"
assert_eq 0 "$exit_code" "no channel: exit 0"
assert_eq 0 "$call_count" "no channel: curl not called"
assert_contains "$output" "No alert channel is configured" "no channel: note on stderr"

printf 'sender@gmail.com\nowner@example.com\n%s\n' "$password" > "$smtp"
run_alert "Ravencia alarm testi — e-posta kanalı çalışıyor"
assert_eq 0 "$exit_code" "e-mail: exit 0"
assert_eq 1 "$call_count" "e-mail: one curl call"
argv="$(cat "$calls/0/argv")"
assert_contains "$argv" "smtps://smtp.gmail.com:465" "e-mail: Gmail SMTPS URL"
assert_contains "$argv" "--ssl-reqd" "e-mail: TLS required"
assert_contains "$argv" "owner@example.com" "e-mail: recipient"
assert_not_contains "$argv" "$password" "e-mail: password not on the command line"
assert_contains "$(cat "$calls/0/config")" "user = \"sender@gmail.com:$password\"" "e-mail: credentials in the curl config"
assert_eq pipe "$(cat "$calls/0/config_kind")" "e-mail: the credentials come through a pipe, not a file"
assert_eq "" "$(cat "$calls/0/temporary")" "e-mail: no temporary file while it is sent"
mail="$(cat "$calls/0/stdin")"
assert_contains "$mail" "From: Ravencia <sender@gmail.com>" "e-mail: From header"
assert_contains "$mail" "To: <owner@example.com>" "e-mail: To header"
assert_contains "$mail" "Subject: =?UTF-8?B?" "e-mail: encoded Subject"
expected_subject="=?UTF-8?B?$(printf '%s' "[Ravencia] Ravencia alarm testi — e-posta kanalı çalışıyor" | base64 | tr -d '\n')?="
assert_contains "$mail" "Subject: $expected_subject" "e-mail: Subject is [Ravencia] + message"
assert_contains "$mail" "Date: " "e-mail: Date header"
assert_contains "$mail" 'Content-Type: multipart/alternative; boundary="=_ravencia-alternative"' "e-mail: text and HTML forms"
assert_contains "$mail" "Content-Type: text/plain; charset=UTF-8" "e-mail: UTF-8 text part"
assert_contains "$(mail_part text/plain)" "Ravencia alarm testi — e-posta kanalı çalışıyor" "e-mail: the text part is the message"
assert_contains "$mail" 'Content-Type: multipart/related; type="text/html"; boundary="=_ravencia-related"' "e-mail: the HTML form carries its logo"
assert_contains "$mail" "Content-ID: <ravencia-logo@ravencia.com>" "e-mail: the logo has a Content-ID"
html="$(mail_part text/html)"
assert_contains "$html" 'src="cid:ravencia-logo@ravencia.com"' "e-mail: the HTML shows the embedded logo"
assert_contains "$html" ">Ravencia alarm testi</td>" "e-mail: the title is the first part of the message"
assert_contains "$html" ">e-posta kanalı çalışıyor</td>" "e-mail: the body is the rest"
assert_contains "$html" "<strong>Kaynak:</strong> Sunucu" "e-mail: the footer names the server"
assert_eq "1" "$(grep -cE '<strong>Tarih:</strong> [0-9]{2}\.[0-9]{2}\.[0-9]{4} [0-9]{2}:[0-9]{2}$' <<<"$html")" "e-mail: the footer has the date and time"
assert_contains "$html" 'href="https://panel.ravencia.com"' "e-mail: the button opens the panel"
assert_not_contains "$html" "{{" "e-mail: no placeholder left"
assert_eq "$(base64 -w0 "$repository_root/deploy/scripts/alert-email/logo.png")" \
  "$(awk '/^Content-ID/ { part = 1 } part == 1 && $0 == "" { part = 2; next } part == 2 && /^--/ { exit } part == 2' "$calls/0/stdin" | tr -d '\n')" "e-mail: the logo is the file, byte for byte"
assert_eq "" "$(awk 'length($0) > 998' "$calls/0/stdin")" "e-mail: no line over SMTP's limit"
assert_eq "--=_ravencia-alternative--" "$(tail -n 1 "$calls/0/stdin")" "e-mail: closed by its last boundary"

# What an alert quotes comes from outside: it is text in the HTML form, never markup, a header or a placeholder.
run_alert $'Ravencia: Ürün <b>reddedildi</b> & "bekliyor" {{BODY}}. Neden: <script>x</script> \\1 & {{TIME}}\nBcc: x@example.com\n\n- ilk\n- .ikinci'
html="$(mail_part text/html)"
assert_contains "$html" '>Ürün &lt;b&gt;reddedildi&lt;/b&gt; &amp; &quot;bekliyor&quot; &#123;&#123;BODY}}</td>' "escaping: the title"
assert_contains "$html" 'Neden: &lt;script&gt;x&lt;/script&gt; \1 &amp; &#123;&#123;TIME}}<br>' "escaping: the body"
assert_contains "$html" $'&bull; ilk<br>\n&bull; .ikinci</td>' "the lines and the list are kept"
assert_not_contains "$(sed '/^$/q' "$calls/0/stdin")" "Bcc:" "a line of the message is never a header"
assert_contains "$(mail_part text/plain)" $'\nBcc: x@example.com\n' "the text part keeps the message as it is"
long="$(printf 'uzun %.0s' {1..40})"
run_alert "$long. Son"
assert_contains "$(mail_part text/html)" ">Ravencia Uyarısı</td>" "a first sentence too long for a title: the fixed one"
assert_contains "$(mail_part text/html)" ">$long. Son</td>" "and the whole message in the body"
# systemd starts the units without a locale: the subject is still cut between letters, not inside one.
letters="$(printf 'ş%.0s' {1..100})"
LANG='' LC_ALL=C run_alert "$letters"
assert_eq "[Ravencia] $(printf 'ş%.0s' {1..80})" "$(sed -n 's/^Subject: =?UTF-8?B?\(.*\)?=$/\1/p' "$calls/0/stdin" | base64 -d)" "no locale: the subject is 80 whole characters"

# A design file that is missing or unreadable never keeps the alert from going.
mkdir -p "$work/no-logo" "$work/no-design"
cp -- "$repository_root/deploy/scripts/alert-email/template.html" "$work/no-logo/"
RAVENCIA_ALERT_EMAIL_DIR="$work/no-logo" run_alert "Disk dolu"
assert_eq 0 "$exit_code" "no logo: exit 0 ($output)"
assert_not_contains "$(cat "$calls/0/stdin")" "image/png" "no logo: no picture part"
assert_not_contains "$(mail_part text/html)" "cid:" "no logo: the HTML asks for none"
assert_contains "$(mail_part text/html)" ">Ravencia</span>" "no logo: the name in text"
assert_contains "$(mail_part text/plain)" "Disk dolu" "no logo: the text part is there"
RAVENCIA_ALERT_EMAIL_DIR="$work/no-design" run_alert "Disk dolu"
assert_eq 0 "$exit_code" "no template: exit 0 ($output)"
assert_not_contains "$(cat "$calls/0/stdin")" "text/html" "no template: no HTML part"
assert_contains "$output" "sent as plain text" "no template: the journal says so"
assert_contains "$(mail_part text/plain)" "Disk dolu" "no template: the text still goes"
run_alert "Ravencia alarm testi — e-posta kanalı çalışıyor"
assert_not_contains "$output" "$password" "e-mail: password not printed"

# The failed unit (ravencia-alert@.service): its own text; the message is what goes when the texts cannot be read.
run_alert "Yedek metin" "ravencia-backup.service"
assert_contains "$(mail_part text/html)" ">Panelin yedeği alınamadı</td>" "failed unit: its own text"
mkdir -p "$work/bare/deploy/scripts"
cp -- "$script" "$work/bare/deploy/scripts/"
script="$work/bare/deploy/scripts/send-alert.sh" RAVENCIA_ALERT_SKIP_SYNC=true run_alert "Yedek metin" "ravencia-backup.service"
assert_eq 0 "$exit_code" "failed unit, no texts: exit 0"
assert_contains "$(mail_part text/plain)" "Yedek metin" "failed unit, no texts: the message goes"

printf 'https://hooks.slack.com/services/T000/B000/XXXX\n' > "$webhook"
# The chat text is bounded at 900 characters and ends with a whole sentence, or between words.
rm -f -- "$smtp.off"; mv -- "$smtp" "$smtp.off"
sentences="$(printf 'Şu iş durdu ve bekliyor. %.0s' {1..60})"
run_alert "$sentences"
chat="$(sed -n 's/^{"text":"\(.*\)"}$/\1/p' "$calls/0/argv")"
length="$(printf '%s' "$chat" | LC_ALL=C.UTF-8 wc -m)"
if (( length <= 900 && length > 800 )); then pass "chat: at most 900 characters"; else fail "chat: at most 900 characters ($length)"; fi
assert_eq "bekliyor." "${chat##* }" "chat: cut after a whole sentence"
run_alert "$(printf 'uzunkelime %.0s' {1..120})"
chat="$(sed -n 's/^{"text":"\(.*\)"}$/\1/p' "$calls/0/argv")"
assert_eq "uzunkelime…" "${chat##* }" "chat: without sentences, cut between words"
run_alert "Kısa cümle. $(printf 'uzunkelime %.0s' {1..120})"
length="$(sed -n 's/^{"text":"\(.*\)"}$/\1/p' "$calls/0/argv" | LC_ALL=C.UTF-8 wc -m)"
if (( length > 800 )); then pass "chat: a short first sentence does not swallow the rest"; else fail "chat: a short first sentence does not swallow the rest ($length)"; fi
run_alert "Kısa ileti."
assert_contains "$(cat "$calls/0/argv")" "] Kısa ileti.\"}" "chat: a short message is whole"
mv -- "$smtp.off" "$smtp"
run_alert "Both"
assert_eq 0 "$exit_code" "both: exit 0"
assert_eq 2 "$call_count" "both: e-mail and webhook"

export FAKE_CURL_EXIT=67
run_alert "Bad login"
unset FAKE_CURL_EXIT
assert_eq 1 "$exit_code" "failed delivery: exit 1"
assert_not_contains "$output" "$password" "failed delivery: password not printed"

assert_not_contains "$output" "Alert delivered to" "failed delivery on every channel: nothing claimed"

rm -f -- "$smtp"
run_alert "Webhook only"
assert_eq 0 "$exit_code" "webhook only: exit 0"
assert_eq 1 "$call_count" "webhook only: one curl call"
assert_contains "$(cat "$calls/0/config")" 'url = "https://hooks.slack.com/services/T000/B000/XXXX"' "webhook only: webhook URL"
assert_eq pipe "$(cat "$calls/0/config_kind")" "webhook only: the URL comes through a pipe"
assert_not_contains "$(cat "$calls/0/argv")" "T000" "webhook only: the URL is not on the command line"
printf 'https://api.telegram.org/bot12:SECRET/sendMessage?chat_id=-100&x=1\n' > "$webhook"
run_alert "Telegram"
assert_eq 0 "$exit_code" "Telegram: exit 0"
assert_eq 'url = "https://api.telegram.org/bot12:SECRET/sendMessage"' "$(cat "$calls/0/config")" "Telegram: the bot's URL"
assert_contains "$(cat "$calls/0/argv")" $'chat_id=-100\n' "Telegram: the chat"
assert_not_contains "$(cat "$calls/0/argv")" "SECRET" "Telegram: the bot's token is not on the command line"

printf 'not-an-address\nowner@example.com\n%s\n' "$password" > "$smtp"
rm -f -- "$webhook"
printf 'https://hooks.slack.com/services/T000/B000/XXXX\n' > "$webhook"
run_alert "One of two"
assert_eq 1 "$exit_code" "one channel failed: exit 1"
assert_contains "$output" "Alert delivered to 1 of 2 channel(s)." "one channel failed: says how many took it"
rm -f -- "$webhook"
run_alert "Broken file"
assert_eq 1 "$exit_code" "malformed alert_smtp.txt: exit 1"
assert_eq 0 "$call_count" "malformed alert_smtp.txt: curl not called"

echo "panel sync"
token="0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
printf '%s\n' "$token" > "$work/alert_sync_token.txt"
printf 'host@gmail.com\nowner@example.com\n%s\n' "$password" > "$smtp"

# The panel has no settings yet: the host file is used and offered to the panel once.
run_alert "Import"
assert_eq 0 "$exit_code" "panel empty: exit 0"
assert_contains "$(cat "$work/sync.log")" "/internal/alert-settings/import" "panel empty: host file imported"
assert_eq "$(cat "$smtp")" "$(cat "$work/imported.txt")" "panel empty: the import body is the host file"
assert_contains "$(cat "$calls/0/argv")" "owner@example.com" "panel empty: sent with the host file"
assert_not_contains "$(cat "$work/sync.log")" "$token" "panel sync: token not on the command line"
assert_contains "$(cat "$work/sync-config.txt")" "X-Ravencia-Host-Token: $token" "panel sync: token in the curl config"

# The panel has settings: they win, two recipients get the mail, and the cache and host file follow them.
printf 'panel@gmail.com\nfirst@example.com,second@example.com\nqrstuvwxyzabcdef\n' > "$work/panel.txt"
export FAKE_PANEL_FILE="$work/panel.txt"
run_alert "From the panel"
assert_eq 0 "$exit_code" "panel settings: exit 0"
argv="$(cat "$calls/0/argv")"
assert_contains "$argv" "panel@gmail.com" "panel settings: panel sender"
assert_contains "$argv" "first@example.com" "panel settings: first recipient"
assert_not_contains "$argv" "second@example.com" "panel settings: one recipient per message"
assert_contains "$(cat "$calls/1/argv")" "second@example.com" "panel settings: second recipient, in a message of its own"
assert_contains "$(cat "$calls/1/stdin")" "To: <first@example.com>, <second@example.com>" "panel settings: the second message names both too"
assert_contains "$(cat "$calls/0/stdin")" "To: <first@example.com>, <second@example.com>" "panel settings: both recipients in To"
assert_eq "$(cat "$work/panel.txt")" "$(cat "$work/cache/alert_smtp.txt")" "panel settings: cache refreshed"
assert_eq "$(cat "$work/panel.txt")" "$(cat "$smtp")" "panel settings: host file refreshed"
assert_eq same "$(if cmp -s -- "$work/panel.txt" "$smtp"; then echo same; else echo different; fi)" "panel settings: byte for byte, so an unchanged answer is not written again"
# Git Bash on Windows mounts without permission bits (every file reads 644 whatever the umask), so there is nothing to measure.
case "$(uname -s)" in
  MINGW* | MSYS* | CYGWIN*) echo "  skip panel settings: cache is 0600 (no permission bits in Git Bash on Windows)" ;;
  *) assert_eq 600 "$(stat -c '%a' "$work/cache/alert_smtp.txt")" "panel settings: cache is 0600" ;;
esac
assert_not_contains "$output" "qrstuvwxyzabcdef" "panel settings: password not printed"
unset FAKE_PANEL_FILE

# The API is down (no token answer): the cache, i.e. the panel's last settings, is used.
rm -f -- "$work/alert_sync_token.txt"
printf 'host@gmail.com\nowner@example.com\n%s\n' "$password" > "$smtp"
run_alert "API down"
assert_eq 0 "$exit_code" "API down: exit 0"
assert_contains "$(cat "$calls/0/argv")" "panel@gmail.com" "API down: cached panel settings used"

# No disk to write to (full or read-only): no temporary folder, and neither copy on the host can be made. The panel is asked all
# the same and its settings go straight to the mail server.
echo "no writable disk"
printf '%s\n' "$token" > "$work/alert_sync_token.txt"
export FAKE_PANEL_FILE="$work/panel.txt"
rm -rf -- "$work/sync.log" "$work/cache" "$smtp"
sent_with_the_panel_settings() {
  assert_eq 0 "$exit_code" "$1: exit 0 ($output)"
  assert_contains "$(cat "$calls/0/argv")" "panel@gmail.com" "$1: the alert goes with the panel's settings"
  assert_contains "$(cat "$calls/0/config")" "qrstuvwxyzabcdef" "$1: with the credentials"
  assert_contains "$(mail_part text/plain)" "$2" "$1: the whole message"
  assert_contains "$(mail_part text/html)" 'src="cid:ravencia-logo@ravencia.com"' "$1: in its design"
  assert_not_contains "$(cat "$calls/0/argv" "$work/sync.log")" "qrstuvwxyzabcdef" "$1: password not on a command line"
  assert_not_contains "$(cat "$calls/0/argv" "$work/sync.log")" "$token" "$1: token not on a command line"
  assert_eq pipe "$(cat "$work/sync-config-kind.txt")" "$1: the token comes through a pipe, not a file"
  assert_not_contains "$output" "qrstuvwxyzabcdef" "$1: password not printed"
}
real_smtp="$smtp"
smtp=/dev/full/alert_smtp.txt
ALERT_TMPDIR="$work/no-such-dir" ALERT_CACHE=/dev/full/alerts/alert_smtp.txt run_alert "Disk full"
sent_with_the_panel_settings "nowhere to write" "Disk full"
smtp="$real_smtp"
# The strict form: no process may write one byte to any file. Git Bash has no such limit, so there only CI shows it.
if (trap '' XFSZ; ulimit -S -f 0 && ! printf x > "$work/probe") 2>/dev/null; then
  printf 'https://hooks.slack.com/services/T000/B000/XXXX\n' > "$webhook"
  NO_DISK=1 run_alert "Yedek metin" "ravencia-backup.service"
  assert_eq 3 "$call_count" "no byte to a file: the webhook and both recipients"
  assert_contains "$(cat "$calls/0/config")" "https://hooks.slack.com/services/T000/B000/XXXX" "no byte to a file: the webhook goes"
  rm -rf -- "${calls:?}/0"; mv -- "$calls/1" "$calls/0"; rm -f -- "$webhook"
  sent_with_the_panel_settings "no byte to a file" "Panelin yedeği alınamadı"
  assert_eq "" "$(find "$work/cache" "$smtp" -type f -size +0 2>/dev/null)" "no byte to a file: no copy was written"
else
  echo "  SKIPPED: no file size limit here (Git Bash); the strict form of the full disk is shown by CI."
fi
rm -rf -- "$work/cache" "$smtp"

# A deploy runs the sync alone: copies it could not write are said, and the password is not.
sync_status=0
sync_output="$(PATH="$bin:$PATH" FAKE_CURL_DIR="$calls" RAVENCIA_ALERT_SMTP_FILE=/dev/full/alert_smtp.txt RAVENCIA_ALERT_CACHE_FILE=/dev/full/alerts/alert_smtp.txt \
  RAVENCIA_ALERT_TOKEN_FILE="$work/alert_sync_token.txt" RAVENCIA_ALERT_SYNC_URL="https://panel.example.invalid/internal/alert-settings" \
  bash "$repository_root/deploy/scripts/alert-settings-sync.sh" 2>&1)" || sync_status=$?
assert_eq 1 "$sync_status" "deploy sync, copies not written: exit 1"
assert_contains "$sync_output" "could not be written to the host" "deploy sync, copies not written: says so"
assert_not_contains "$sync_output" "qrstuvwxyzabcdef" "deploy sync, copies not written: password not printed"

# The panel gives no usable answer: the copies are used.
export FAKE_PANEL_STATUS=000
mkdir -p "$work/cache"; cp -- "$work/panel.txt" "$work/cache/alert_smtp.txt"
printf 'host@gmail.com\nowner@example.com\n%s\n' "$password" > "$smtp"
run_alert "Panel down"
assert_eq 0 "$exit_code" "panel down, cache: exit 0 ($output)"
assert_contains "$(cat "$calls/0/argv")" "panel@gmail.com" "panel down: the alert goes with the cached settings"
rm -f -- "$work/cache/alert_smtp.txt"
run_alert "Panel down"
assert_eq 0 "$exit_code" "panel down, host file: exit 0 ($output)"
assert_contains "$(cat "$calls/0/argv")" "host@gmail.com" "panel down: the alert goes with the host file when there is no cache"

# No copy either: whether a channel exists is unknown, so the alert failed; it is not "no channel configured".
rm -f -- "$smtp"
unread() {
  assert_eq 1 "$exit_code" "$1: exit 1"
  assert_contains "$output" "The alert e-mail settings could not be read" "$1: says the settings could not be read"
  assert_not_contains "$output" "No alert channel is configured" "$1: not taken for no channel"
  assert_not_contains "$output" "Alert sent to" "$1: nothing claimed"
}
for answer in 000 401 502 200 cut; do
  FAKE_PANEL_STATUS="$answer" run_alert "Disk full"
  unread "panel answer $answer, no copy"
done
printf 'https://hooks.slack.com/services/T000/B000/XXXX\n' > "$webhook"
run_alert "Disk full"
assert_eq 1 "$exit_code" "unread settings and a webhook: exit 1"
assert_contains "$output" "Alert delivered to 1 of 2 channel(s)." "unread settings and a webhook: the webhook took it"
rm -f -- "$webhook"
# No token to ask with: a cache that is there but holds no settings is a failed read, no cache at all is no channel.
mv -- "$work/alert_sync_token.txt" "$work/token.off"
printf 'broken\n' > "$work/cache/alert_smtp.txt"
run_alert "Disk full"
unread "broken cache"
rm -f -- "$work/cache/alert_smtp.txt"
run_alert "No channel"
assert_eq 0 "$exit_code" "no token, no copy: exit 0"
assert_contains "$output" "No alert channel is configured" "no token, no copy: no channel"
mv -- "$work/token.off" "$work/alert_sync_token.txt"
unset FAKE_PANEL_STATUS

# The panel answers that it has none and there is no host file: really no channel.
unset FAKE_PANEL_FILE
run_alert "No channel"
assert_eq 0 "$exit_code" "panel empty, no host file: exit 0"
assert_contains "$output" "No alert channel is configured" "panel empty, no host file: no channel"

# L30-6: one refused address does not keep the alert from the others, and the journal names it masked.
unset FAKE_PANEL_FILE
rm -f -- "$work/cache/alert_smtp.txt" "$webhook"
printf 'sender@gmail.com\nowner@example.com,gone@example.org,third@example.com\n%s\n' "$password" > "$smtp"
export FAKE_CURL_REFUSED="gone@example.org"
run_alert "Disk dolu"
assert_eq 0 "$exit_code" "a refused recipient: the alert is out (exit 0)"
assert_eq 3 "$call_count" "a refused recipient: every recipient is tried"
assert_contains "$(cat "$calls/2/argv")" "third@example.com" "a refused recipient: the one after it still gets the alert"
assert_contains "$output" "could not be delivered to g***@example.org (curl exit 55)" "a refused recipient: named masked"
assert_not_contains "$output" "gone@example.org" "a refused recipient: the address itself is not written"
printf 'sender@gmail.com\ngone@example.org\n%s\n' "$password" > "$smtp"
run_alert "Disk dolu"
assert_eq 1 "$exit_code" "every recipient refused: the channel failed (exit 1)"
assert_contains "$output" "reached none of its 1 recipient(s)" "every recipient refused: said so"
printf 'sender@gmail.com\ngone@example.org,third@example.com\n%s\n' "$password" > "$smtp"
run_alert "Disk dolu"
assert_eq 0 "$exit_code" "a refused recipient before a good one: exit 0"
assert_contains "$output" "could not be delivered to g***@example.org" "a refused recipient before a good one: named masked"
unset FAKE_CURL_REFUSED

# A mail server that does not answer is tried once, not once per recipient, and the webhook has gone out before it.
printf 'sender@gmail.com\nowner@example.com,second@example.com,third@example.com\n%s\n' "$password" > "$smtp"
printf 'https://hooks.slack.com/services/T000/B000/XXXX\n' > "$webhook"
for smtp_exit in 28 7 67; do
  export FAKE_SMTP_EXIT="$smtp_exit"
  run_alert "Disk dolu"
  assert_eq 1 "$exit_code" "mail server fails ($smtp_exit): the e-mail channel failed (exit 1)"
  assert_eq 2 "$call_count" "mail server fails ($smtp_exit): the webhook and one e-mail attempt, not one per recipient"
  assert_contains "$(cat "$calls/0/config")" "https://hooks.slack.com/services/T000/B000/XXXX" "mail server fails ($smtp_exit): the webhook went first"
  assert_contains "$(cat "$calls/1/argv")" "owner@example.com" "mail server fails ($smtp_exit): the first recipient was tried"
  assert_contains "$output" "the other recipient(s) were not tried" "mail server fails ($smtp_exit): said so"
done
unset FAKE_SMTP_EXIT
# The time for e-mail is one sum for all recipients: once it is used up nobody else is tried.
RAVENCIA_ALERT_EMAIL_BUDGET_SECONDS=0 run_alert "Disk dolu"
assert_eq 1 "$exit_code" "no time left for e-mail: the channel failed"
assert_eq 1 "$call_count" "no time left for e-mail: only the webhook was called"
rm -f -- "$webhook"

finish "send-alert"
