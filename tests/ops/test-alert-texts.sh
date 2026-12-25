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
says "root disk 91% used (limit 85%)" "Sunucunun diski %91 dolu (uyarı sınırı %85)"
says "PostgreSQL connections 85/100 (limit 80%)" "Veritabanının bağlantı sayısı sınıra yaklaştı (100 bağlantıdan 85 tanesi kullanılıyor)"
says "scheduler leaders 0 (expected 1)" "Zamanlanmış işleri başlatan bölüm çalışmıyor"
says "WAL archiving is failing (12 failures; wal-archive.sh status)" "Veritabanının ara yedeği alınamıyor (12 hata)"
says "no WAL segment archived for 45 min (limit 20 min)" "Veritabanının ara yedeği 45 dakikadır alınmadı (uyarı sınırı 20 dakika)"
says "no WAL segment archived for -1 min (limit 20 min)" "Veritabanının ara yedeği hiç alınmadı"
says "newest backup 20261224T203000Z is 31h old (limit 30h)" "Sunucudaki en yeni yedek 31 saat önce alınmış (uyarı sınırı 30 saat)"
says "no backup set found in marketplacehub_backup_staging" "Sunucuda hiç yedek bulunamadı"
says "fail2ban sshd jail: PROBLEM: the jail is stopped" "Sunucuya art arda yanlış giriş deneyenleri engelleyen koruma çalışmıyor"
says "Secrets escrow is older than the secrets. (secrets-escrow.sh)" "Sunucu anahtarlarının yedeği eksik ya da güncel değil"
says "something new" "Sunucu denetimi şu sorunu bildirdi: something new"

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

one="$(health_alert_text 10 "/health/ready HTTP 000")"
assert_eq "Panel yanıt vermiyor. Bu sorun yaklaşık 10 dakikadır sürüyor." "$(head -n 1 <<<"$one")" "one problem: it opens the message"
assert_contains "$one" "Ne yapmalısın: " "and the message says what to do"
two="$(health_alert_text 15 "/health/ready HTTP 000" "api unhealthy")"
assert_contains "$two" "Panel yanıt vermiyor. Sunucuda 2 sorun var, yaklaşık 15 dakikadır sürüyor:" "two problems: counted"
assert_contains "$two" $'\n- Panel yanıt vermiyor.\n- Panelin sunucudaki ana bölümü sağlıklı çalışmıyor.\n' "and listed"

finish "alert texts"
