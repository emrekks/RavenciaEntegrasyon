#!/usr/bin/env bash
# deploy/scripts/alert-texts.sh: every problem line healthwatch.sh and lib.sh can write has its Turkish sentence in the alert.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
# shellcheck source=deploy/scripts/lib.sh
source "$repository_root/deploy/scripts/lib.sh"
# shellcheck source=deploy/scripts/alert-texts.sh
source "$repository_root/deploy/scripts/alert-texts.sh"
echo "alert texts"

says() { assert_eq "$2" "$(problem_text_tr "$1")" "${1:0:70}"; }
says "the health watch cannot write its state in /x (disk full or read-only)" "Sunucu denetimi kendi kaydını yazamıyor; disk dolmuş ya da yazmaya kapanmış olabilir"
says "/health/ready HTTP 000" "Panel yanıt vermiyor"
says "/health/ready HTTP 502" "Panel çalışmaya hazır değil (yanıt kodu 502)"
says "/health/queues HTTP 503" "Arka plan işleri birikti; sipariş, stok ve fiyat işleri gecikiyor olabilir"
says "/health/queues HTTP 000" "Arka plan işlerinin durumu okunamadı, panel yanıt vermedi"
says "TLS certificate of panel.example.com ends in 9 days (Jan 3 10:00:00 2027 GMT, limit 14 days), Caddy has not renewed it" \
  "Panel adresinin güvenlik sertifikası 9 gün sonra bitiyor ve kendiliğinden yenilenmedi"
says "worker copies running 1 of 2" "Arka plan işlerini yapan 2 kopyadan yalnız 1 tanesi çalışıyor"
says "worker unhealthy" "Arka plan işlerini yapan bölüm sağlıklı çalışmıyor"
says "api starting" "Panelin sunucudaki ana bölümü hâlâ açılıyor"
says "tenant isolation refusals not read from the journal for 75 min" "Kiracı ayrımının durdurduğu işlem olup olmadığı 75 dakikadır okunamıyor"
says "root disk 91% used (limit 85%)" "Sunucunun diski %91 dolu (uyarı sınırı %85)"
says "PostgreSQL connections 85/100 (limit 80%)" "Veritabanının bağlantı sayısı sınıra yaklaştı (100 bağlantıdan 85 tanesi kullanılıyor)"
says "scheduler leaders 0 (expected 1)" "Zamanlanmış işleri başlatan bölüm çalışmıyor"
says "WAL archiving is failing (12 failures; wal-archive.sh status)" "Veritabanının ara yedeği alınamıyor (12 hata)"
says "no WAL segment archived for 45 min (limit 20 min)" "Veritabanının ara yedeği 45 dakikadır alınmadı (uyarı sınırı 20 dakika)"
says "no WAL segment archived for -1 min (limit 20 min)" "Veritabanının ara yedeği hiç alınmadı"
says "newest backup 20261224T203000Z is 31h old (limit 30h)" "Sunucudaki en yeni yedek 31 saat önce alınmış (uyarı sınırı 30 saat)"
says "no backup set found in marketplacehub_backup_staging" "Sunucuda hiç yedek bulunamadı"
says "TLS certificate of panel.example.com ends in 0 days (x, limit 14 days), Caddy has not renewed it" \
  "Panel adresinin güvenlik sertifikası bitti ya da bugün bitiyor ve kendiliğinden yenilenmedi"
says "/health/queues HTTP 502" "Arka plan işlerinin durumu okunamadı (yanıt kodu 502)"
says "worker missing" "Arka plan işlerini yapan bölüm çalışmıyor"
says "api restarting" "Panelin sunucudaki ana bölümü sürekli yeniden başlıyor"
says "api paused" "Panelin sunucudaki ana bölümü sağlıklı değil (paused)"
says "scheduler leaders 2 (expected 1)" "Zamanlanmış işleri aynı anda 2 bölüm başlatıyor, bir tane olmalı"

# fail2ban and the escrow keep their reason; the lines are the scripts' own.
f2b="Sunucuya art arda yanlış giriş deneyenleri engelleyen koruma"
# shellcheck disable=SC2016 # the script's own "$failures"
mapfile -t f2b_lines < <(grep -o 'echo "PROBLEM: [^"]*"' "$repository_root/deploy/scripts/install-fail2ban-sshd.sh" | sed -e 's/^echo "//' -e 's/"$//' -e 's/\$failures/7/')
assert_eq 3 "${#f2b_lines[@]}" "install-fail2ban-sshd.sh has three problem lines"
says "fail2ban sshd jail: ${f2b_lines[0]}" "$f2b yanlış denemeleri görmüyor, ayarı eksik (sunucuda deploy/scripts/install-fail2ban-sshd.sh çalıştırılınca düzelir)"
says "fail2ban sshd jail: ${f2b_lines[1]}" "$f2b çalışmıyor (fail2ban kapalı ya da giriş kuralı yüklü değil)"
says "fail2ban sshd jail: ${f2b_lines[2]}" "$f2b hiçbir denemeyi saymıyor (kayıtlarda 7 yanlış deneme var)"
says "fail2ban sshd jail: install-fail2ban-sshd.sh --check exited 1" "$f2b denetlenemedi (install-fail2ban-sshd.sh --check exited 1)"
escrow_script="$(cat "$repository_root/deploy/backup/secrets-escrow.sh")"
for reason in "missing|yok" "of unknown age (no fingerprint)|var ama ne zaman alındığı bilinmiyor" "older than the current secrets or age key|eski, anahtarlar yedekten sonra değişmiş"; do
  assert_contains "$escrow_script" "stale \"${reason%%|*}\"" "secrets-escrow.sh still says: ${reason%%|*}"
  says "Secrets escrow is ${reason%%|*}. (secrets-escrow.sh)" "Sunucu anahtarlarının yedeği ${reason#*|}"
done
says "Secrets escrow cannot be made: no age public key (panel: x). (secrets-escrow.sh)" "Sunucu anahtarlarının yedeği alınamıyor, şifreleme anahtarı yok (Admin Paneli › Sunucu › Yedek)"
says "Secrets escrow cannot be made: deploy/secrets/credential_key.txt is missing. (secrets-escrow.sh)" "Sunucu anahtarlarının yedeği alınamıyor, sunucuda credential_key.txt dosyası yok"
says "Secrets escrow is older than the current secrets or age key. Refresh it: sudo systemctl start ravencia-secrets-escrow.service (secrets-escrow.sh)" "Sunucu anahtarlarının yedeği eski, anahtarlar yedekten sonra değişmiş"
says "sudo: a password is required (secrets-escrow.sh)" "Sunucu anahtarlarının yedeği denetlenemedi (sudo: a password is required)"
says "something new" "Sunucu denetimi şu sorunu bildirdi: something new"

says "the last Google Drive copy carries no secrets escrow (extra/escrow, ravencia-secrets-escrow)" \
  "Google Drive'a giden son yedekte sunucu anahtarlarının yedeği yok; sunucu kaybolursa mağaza anahtarları o yedekle açılmaz"

# The lines lib.sh writes, from the functions themselves: a changed wording there shows up here.
sudo_cmd=()
systemctl() { printf 'ravencia-backup.service loaded failed failed x\nravencia-wal-ship.service loaded failed failed x\n'; }
says "$(failed_units_problem)" "Sunucuda hatayla biten iş var: yedek alma, veritabanının ara yedeği (ravencia-wal-ship)"
says "$(wal_offsite_host_problem "" 100000 13)" "Veritabanının ara yedeği sunucu dışına gönderilmek üzere hiç hazırlanmadı"
says "$(wal_offsite_host_problem 0 72000 13)" "Sunucu dışına gidecek veritabanı ara yedeği 20 saattir yenilenmedi (uyarı sınırı 13 saat)"
says "$(drive_copy_problem 108000 0 26)" "Google Drive'daki son tam yedek 30 saat önce alınmış (uyarı sınırı 26 saat)"
says "$(drive_copy_problem 60 -1 26)" "Google Drive'a giden son yedekte veritabanının ara yedeği yok"
says "$(drive_copy_problem 60 108000 26)" "Google Drive'a giden son yedekteki veritabanı ara yedeği 30 saatlik (uyarı sınırı 26 saat)"
says "$(wal_delta_host_problem 5400 60)" "Veritabanının 15 dakikalık yedeği 90 dakikadır bekliyor (uyarı sınırı 60 dakika)"
says "$(wal_delta_drive_problem 2026-12-24T21:30:00Z 10 "Drive (403) kapalı")" \
  "15 dakikalık yedekler Google Drive'a gitmiyor (25.12.2026 00:30 tarihinden beri), nedeni: Drive (403) kapalı"
says "$(drive_space_problem 1048576000 943718400 209715200 60)" \
  "Google Drive'da 100 MB boş yer kaldı, sonraki yedek için yaklaşık 220 MB gerekiyor; Drive'da yer aç ya da yedekleri saklama süresini kısalt"

# Every line healthwatch.sh itself writes, taken from its source with example values: a new check without a sentence fails here
# (set -u also stops on a variable this test does not know).
# The variables are used by the lines evaluated below.
# shellcheck disable=SC2034
{
  state_dir=/x path=/health/ready status=503 worker_health=unhealthy api_health=unhealthy worker_ids=(a) worker_replicas=2 disk_percent=90 disk_limit=85
  connections=85 max_connections=100 connection_limit_percent=80 leaders=0 archived_ago=2700 wal_max_age_minutes=20 newest_backup=20261224T203000Z
  now=1798480000 refusals_since=1798475500 backup_age_hours=31 backup_max_age_hours=30 f2b_problem="${f2b_lines[0]}" f2b_status=1 escrow_output="Secrets escrow is missing." escrow_hint=" Refresh it: sudo systemctl start ravencia-secrets-escrow.service"
}
checked=0
while IFS= read -r literal; do
  BASH_REMATCH=(x 5 7)
  eval "line=$literal"
  # shellcheck disable=SC2154
  sentence="$(problem_text_tr "$line")"
  assert_not_contains "$sentence" "şu sorunu bildirdi" "healthwatch.sh: ${line:0:60}"
  checked=$((checked + 1))
done < <(grep -oE 'problems\+=\(".*"\)' "$repository_root/deploy/scripts/healthwatch.sh" | sed -e 's/^problems+=(//' -e 's/)$//' | grep -vE '^"\$[a-z_0-9]+"$')
if (( checked >= 12 )); then pass "$checked lines of healthwatch.sh were read"; else fail "only $checked lines of healthwatch.sh were read"; fi

# The picture archive's warnings, from backup.sh with example values.
# shellcheck disable=SC2034
media_need_kib=2048 media_path=a.jpg media_missing=3 media_untrusted=" x" reader_gid=1 checked=0
while IFS= read -r literal; do
  set -- /backup/20261206T161244Z
  eval "line=$literal"
  assert_not_contains "$(media_warning_text_tr "$line")" "şunu bildirdi" "backup.sh: ${line:0:60}"
  checked=$((checked + 1))
done < <(grep -oE 'media_warning ".*"' "$repository_root/deploy/backup/backup.sh" | sed -E 's/^media_warning ("[^"]*").*$/\1/')
if (( checked >= 13 )); then pass "$checked warnings of backup.sh were read"; else fail "only $checked warnings of backup.sh were read"; fi
assert_eq "Aylık denemede 4 görsel yedekten geri gelmedi (yedek tarihi 06.12.2026 19:12)" \
  "$(media_warning_text_tr "restore drill of 20261206T161244Z: 4 archived pictures missing, corrupt or not written (first lines above).")" "the drill's pictures"
assert_contains "$(media_alert_text 1 "the store check stopped early.")" "sorun var. Görsel yedeğinin denetimi yarım kaldı. Siparişler" "one picture warning is not counted"

# Every unit that alerts through OnFailure= has a text of its own; another name is sent as it is.
while IFS= read -r unit; do
  unit="$(basename -- "$unit")"
  text="$(unit_failed_text "$unit")"
  assert_not_contains "$text" "Sunucuda bir iş hatayla bitti" "$unit has its text"
  assert_contains "$text" "journalctl -u $unit -n 100" "$unit: where its records are"
done < <(grep -l '^OnFailure=ravencia-alert@' "$repository_root"/deploy/systemd/*.service)
assert_contains "$(unit_failed_text deneme)" "Sunucuda bir iş hatayla bitti: deneme." "an unknown unit is named"
assert_contains "$(disk_warning_text "something else")" "Yedek alma işi şunu bildirdi: something else" "an unknown disk warning is sent as it is"

one="$(health_alert_text 10 "/health/ready HTTP 000")"
assert_eq "Panel yanıt vermiyor. Bu sorun yaklaşık 10 dakikadır sürüyor." "$(head -n 1 <<<"$one")" "one problem: it opens the message"
assert_contains "$one" "Ne yapmalısın: " "and the message says what to do"
two="$(health_alert_text 15 "/health/ready HTTP 000" "api unhealthy")"
assert_contains "$two" "Panel yanıt vermiyor. Sunucuda 2 sorun var, yaklaşık 15 dakikadır sürüyor:" "two problems: counted"
assert_contains "$two" $'\n- Panel yanıt vermiyor.\n- Panelin sunucudaki ana bölümü sağlıklı çalışmıyor.\n' "and listed"

# The texts never stop their caller: without the file, or with a function that fails, the fallback goes.
assert_eq "$(health_alert_text 10 "api unhealthy")" "$(alert_text "x" health_alert_text 10 "api unhealthy")" "alert_text gives the text"
assert_eq "yedek metin" "$(alert_texts_file=/none/alert-texts.sh alert_text "yedek metin" health_alert_text 10 "api unhealthy" 2>/dev/null)" "no text file: the fallback"
assert_eq "yedek metin" "$(alert_text "yedek metin" false)" "a failing text: the fallback"

finish "alert texts"
