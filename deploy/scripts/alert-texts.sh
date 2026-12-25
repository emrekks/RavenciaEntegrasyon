#!/usr/bin/env bash
# Sourced by healthwatch.sh: the owner's Turkish sentence for each problem line of the health watch. The lines themselves stay
# English in the journal and in last.txt; only the alert carries these. A line without a sentence here is sent as it is, behind
# a Turkish introduction, so a new check is never silent (tests/ops/test-alert-texts.sh holds the known lines).

# A systemd unit by the name of what it does.
unit_name_tr() {
  case "${1%.service}" in
    ravencia-backup) printf 'yedek alma' ;;
    ravencia-restore-drill) printf 'aylık yedek denemesi' ;;
    ravencia-maintenance) printf 'aylık sunucu bakımı' ;;
    ravencia-offsite-copy) printf 'yedeğin sunucu dışına kopyalanması' ;;
    ravencia-secrets-escrow) printf 'sunucu anahtarlarının yedeği' ;;
    ravencia-wal-basebackup | ravencia-wal-ship | ravencia-wal-delta) printf 'veritabanının ara yedeği (%s)' "${1%.service}" ;;
    ravencia-crowdsec-allowlist) printf 'saldırı korumasının izin listesi' ;;
    ravencia-alert@*) printf 'uyarı gönderme' ;;
    *) printf '%s' "$1" ;;
  esac
}

container_state_tr() {
  case "$1" in
    missing | exited | dead | created) printf 'çalışmıyor' ;;
    starting) printf 'hâlâ açılıyor' ;;
    restarting) printf 'sürekli yeniden başlıyor' ;;
    unhealthy) printf 'sağlıklı çalışmıyor' ;;
    *) printf 'sağlıklı değil (%s)' "$1" ;;
  esac
}

# problem_text_tr "<problem line>": one sentence.
problem_text_tr() {
  local line="$1" when unit names=""
  if [[ "$line" == 'the health watch cannot write its state'* ]]; then
    printf 'Sunucu denetimi kendi kaydını yazamıyor; disk dolmuş ya da yazmaya kapanmış olabilir'
  elif [[ "$line" =~ ^/health/ready\ HTTP\ ([0-9]+) ]]; then
    if [[ "${BASH_REMATCH[1]}" == 000 ]]; then printf 'Panel yanıt vermiyor'; else printf 'Panel çalışmaya hazır değil (yanıt kodu %s)' "${BASH_REMATCH[1]}"; fi
  elif [[ "$line" =~ ^/health/queues\ HTTP\ ([0-9]+) ]]; then
    case "${BASH_REMATCH[1]}" in
      503) printf 'Arka plan işleri birikti; sipariş, stok ve fiyat işleri gecikiyor olabilir' ;;
      000) printf 'Arka plan işlerinin durumu okunamadı, panel yanıt vermedi' ;;
      *) printf 'Arka plan işlerinin durumu okunamadı (yanıt kodu %s)' "${BASH_REMATCH[1]}" ;;
    esac
  elif [[ "$line" =~ ^TLS\ certificate\ of\ ([^ ]+)\ ends\ in\ (-?[0-9]+)\ days ]]; then
    if (( BASH_REMATCH[2] > 0 )); then
      printf 'Panel adresinin güvenlik sertifikası %s gün sonra bitiyor ve kendiliğinden yenilenmedi' "${BASH_REMATCH[2]}"
    else
      printf 'Panel adresinin güvenlik sertifikası bitti ya da bugün bitiyor ve kendiliğinden yenilenmedi'
    fi
  elif [[ "$line" =~ ^worker\ copies\ running\ ([0-9]+)\ of\ ([0-9]+) ]]; then
    printf 'Arka plan işlerini yapan %s kopyadan yalnız %s tanesi çalışıyor' "${BASH_REMATCH[2]}" "${BASH_REMATCH[1]}"
  elif [[ "$line" =~ ^worker\ ([a-z]+)$ ]]; then
    printf 'Arka plan işlerini yapan bölüm %s' "$(container_state_tr "${BASH_REMATCH[1]}")"
  elif [[ "$line" =~ ^api\ ([a-z]+)$ ]]; then
    printf 'Panelin sunucudaki ana bölümü %s' "$(container_state_tr "${BASH_REMATCH[1]}")"
  elif [[ "$line" =~ ^root\ disk\ ([0-9]+)%\ used\ \(limit\ ([0-9]+)%\) ]]; then
    printf 'Sunucunun diski %%%s dolu (uyarı sınırı %%%s)' "${BASH_REMATCH[1]}" "${BASH_REMATCH[2]}"
  elif [[ "$line" =~ ^PostgreSQL\ connections\ ([0-9]+)/([0-9]+) ]]; then
    printf 'Veritabanının bağlantı sayısı sınıra yaklaştı (%s bağlantıdan %s tanesi kullanılıyor)' "${BASH_REMATCH[2]}" "${BASH_REMATCH[1]}"
  elif [[ "$line" =~ ^scheduler\ leaders\ ([0-9]+) ]]; then
    if [[ "${BASH_REMATCH[1]}" == 0 ]]; then
      printf 'Zamanlanmış işleri başlatan bölüm çalışmıyor'
    else
      printf 'Zamanlanmış işleri aynı anda %s bölüm başlatıyor, bir tane olmalı' "${BASH_REMATCH[1]}"
    fi
  elif [[ "$line" =~ ^WAL\ archiving\ is\ failing\ \(([0-9]+) ]]; then
    printf 'Veritabanının ara yedeği alınamıyor (%s hata)' "${BASH_REMATCH[1]}"
  elif [[ "$line" =~ ^no\ WAL\ segment\ archived\ for\ (-?[0-9]+)\ min\ \(limit\ ([0-9]+) ]]; then
    if (( BASH_REMATCH[1] < 0 )); then
      printf 'Veritabanının ara yedeği hiç alınmadı'
    else
      printf 'Veritabanının ara yedeği %s dakikadır alınmadı (uyarı sınırı %s dakika)' "${BASH_REMATCH[1]}" "${BASH_REMATCH[2]}"
    fi
  elif [[ "$line" =~ ^the\ last\ full\ backup\ copy\ on\ Google\ Drive\ is\ ([0-9]+)h\ old\ \(limit\ ([0-9]+)h ]]; then
    printf "Google Drive'daki son tam yedek %s saat önce alınmış (uyarı sınırı %s saat)" "${BASH_REMATCH[1]}" "${BASH_REMATCH[2]}"
  elif [[ "$line" == 'the last Google Drive copy carries no WAL archive'* ]]; then
    printf "Google Drive'a giden son yedekte veritabanının ara yedeği yok"
  elif [[ "$line" =~ ^the\ WAL\ archive\ in\ the\ last\ Google\ Drive\ copy\ is\ ([0-9]+)h\ old\ \(limit\ ([0-9]+)h ]]; then
    printf "Google Drive'a giden son yedekteki veritabanı ara yedeği %s saatlik (uyarı sınırı %s saat)" "${BASH_REMATCH[1]}" "${BASH_REMATCH[2]}"
  elif [[ "$line" =~ ^Google\ Drive\ has\ ([0-9]+)\ MiB\ free,.*\(~([0-9]+)\ MiB ]]; then
    printf "Google Drive'da %s MB boş yer kaldı, sonraki yedek için yaklaşık %s MB gerekiyor; Drive'da yer aç ya da yedekleri saklama süresini kısalt" \
      "${BASH_REMATCH[1]}" "${BASH_REMATCH[2]}"
  elif [[ "$line" =~ ^the\ 15-minute\ WAL\ deltas\ have\ not\ reached\ Google\ Drive\ since\ ([^ ]+)\ \((.*)\)$ ]]; then
    local since="${BASH_REMATCH[1]}" reason="${BASH_REMATCH[2]}"
    when="$(TZ='<+03>-3' date -d "$since" '+%d.%m.%Y %H:%M' 2>/dev/null)" || when="$since"
    printf "15 dakikalık yedekler Google Drive'a gitmiyor (%s tarihinden beri)" "$when"
    [[ "$reason" == 'no error recorded' ]] || printf ', nedeni: %s' "$reason"
  elif [[ "$line" =~ ^failed\ systemd\ unit\(s\):\ (.*)\ \(journalctl ]]; then
    for unit in ${BASH_REMATCH[1]}; do names+="${names:+, }$(unit_name_tr "$unit")"; done
    printf 'Sunucuda hatayla biten iş var: %s' "$names"
  elif [[ "$line" == 'fail2ban sshd jail:'* ]]; then
    printf 'Sunucuya art arda yanlış giriş deneyenleri engelleyen koruma çalışmıyor'
  elif [[ "$line" == *'(secrets-escrow.sh)' ]]; then
    printf 'Sunucu anahtarlarının yedeği eksik ya da güncel değil'
  elif [[ "$line" =~ ^newest\ backup\ [^\ ]+\ is\ ([0-9]+)h\ old\ \(limit\ ([0-9]+)h ]]; then
    printf 'Sunucudaki en yeni yedek %s saat önce alınmış (uyarı sınırı %s saat)' "${BASH_REMATCH[1]}" "${BASH_REMATCH[2]}"
  elif [[ "$line" == 'no backup set found'* ]]; then
    printf 'Sunucuda hiç yedek bulunamadı'
  elif [[ "$line" == 'the WAL archive was never published for the off-site copy'* ]]; then
    printf 'Veritabanının ara yedeği sunucu dışına gönderilmek üzere hiç hazırlanmadı'
  elif [[ "$line" =~ ^the\ off-site\ WAL\ archive\ on\ the\ host\ is\ ([0-9]+)h\ old\ \(limit\ ([0-9]+)h ]]; then
    printf 'Sunucu dışına gidecek veritabanı ara yedeği %s saattir yenilenmedi (uyarı sınırı %s saat)' "${BASH_REMATCH[1]}" "${BASH_REMATCH[2]}"
  elif [[ "$line" =~ ^archived\ WAL\ has\ waited\ ([0-9]+)\ min.*\(limit\ ([0-9]+) ]]; then
    printf 'Veritabanının 15 dakikalık yedeği %s dakikadır bekliyor (uyarı sınırı %s dakika)' "${BASH_REMATCH[1]}" "${BASH_REMATCH[2]}"
  else
    printf 'Sunucu denetimi şu sorunu bildirdi: %s' "$line"
  fi
}

# health_alert_text <minutes> <problem line>...: the first problem is the first sentence, so the subject says what is wrong.
health_alert_text() {
  local minutes="$1" line
  shift
  printf '%s. ' "$(problem_text_tr "$1")"
  if (( $# > 1 )); then
    printf 'Sunucuda %s sorun var, yaklaşık %s dakikadır sürüyor:\n\n' "$#" "$minutes"
    for line in "$@"; do printf -- '- %s.\n' "$(problem_text_tr "$line")"; done
  else
    printf 'Bu sorun yaklaşık %s dakikadır sürüyor.\n' "$minutes"
  fi
  printf '\nNe yapmalısın: Paneli açıp çalıştığına bak. Sorun sürerse docs/RUNBOOK-OLAY.md belgesindeki adımları izle. Sorun sürdükçe bu uyarı saatte bir yinelenir, düzelince ayrıca haber verilir.'
}
