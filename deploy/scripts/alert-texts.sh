#!/usr/bin/env bash
# The owner's Turkish texts of the server's alerts: what happened and what to do. Sourced by lib.sh (health watch, backups, restore
# drill), monthly-maintenance.sh and send-alert.sh. The lines these are made from stay English in the journal and in last.txt;
# only the alert carries these. A line without a sentence here is sent as it is, behind a Turkish introduction, so a new check
# is never silent (tests/ops/test-alert-texts.sh holds the known lines).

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
  elif [[ "$line" == 'the last Google Drive copy carries no secrets escrow'* ]]; then
    printf "Google Drive'a giden son yedekte sunucu anahtarlarının yedeği yok; sunucu kaybolursa mağaza anahtarları o yedekle açılmaz"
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
    printf 'Sunucuya art arda yanlış giriş deneyenleri engelleyen koruma '
    if [[ "$line" == *'has no _COMM=sshd-session'* ]]; then
      printf 'yanlış denemeleri görmüyor, ayarı eksik (sunucuda deploy/scripts/install-fail2ban-sshd.sh çalıştırılınca düzelir)'
    elif [[ "$line" == *'gives no Total failed'* ]]; then
      printf 'çalışmıyor (fail2ban kapalı ya da giriş kuralı yüklü değil)'
    elif [[ "$line" =~ the\ journal\ has\ ([0-9]+)\ failed-login ]]; then
      printf 'hiçbir denemeyi saymıyor (kayıtlarda %s yanlış deneme var)' "${BASH_REMATCH[1]}"
    else
      printf 'denetlenemedi (%s)' "${line#fail2ban sshd jail: }"
    fi
  elif [[ "$line" == *'(secrets-escrow.sh)' ]]; then
    printf 'Sunucu anahtarlarının yedeği '
    if [[ "$line" == *'escrow is missing.'* ]]; then
      printf 'yok'
    elif [[ "$line" == *'of unknown age'* ]]; then
      printf 'var ama ne zaman alındığı bilinmiyor'
    elif [[ "$line" == *'older than the current secrets'* ]]; then
      printf 'eski, anahtarlar yedekten sonra değişmiş'
    elif [[ "$line" == *'no age public key'* ]]; then
      printf 'alınamıyor, şifreleme anahtarı yok (Admin Paneli › Sunucu › Yedek)'
    elif [[ "$line" =~ deploy/secrets/([^ ]+)\ is\ missing ]]; then
      printf 'alınamıyor, sunucuda %s dosyası yok' "${BASH_REMATCH[1]}"
    else
      printf 'denetlenemedi (%s)' "${line% (secrets-escrow.sh)}"
    fi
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
  elif [[ "$line" =~ ^tenant\ isolation\ refusals\ not\ read\ from\ the\ journal\ for\ ([0-9]+)\ min ]]; then
    printf 'Kiracı ayrımının durdurduğu işlem olup olmadığı %s dakikadır okunamıyor' "${BASH_REMATCH[1]}"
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

# unit_failed_text "<unit>": the alert of a failed systemd unit (ravencia-alert@.service).
unit_failed_text() {
  local unit="${1%.service}" retry='Bu iş kendi saatinde yeniden çalışır; uyarı yeniden gelirse' runbook=docs/RUNBOOK-GERI-ALMA.md
  case "$unit" in
    ravencia-backup) printf 'Panelin yedeği alınamadı. Sunucudaki yedek alma işi hatayla bitti.' ;;
    ravencia-restore-drill)
      printf 'Aylık yedek denemesi başarısız oldu. Deneme sonuna kadar gitmedi; nedeni bulunana kadar yedekten geri dönülebileceği kesin değil.'
      retry='Bu iş ayda bir çalışır, bekleme:' ;;
    ravencia-maintenance)
      printf 'Aylık sunucu bakımı tamamlanamadı. Sunucunun güncellemeleri eksik kalmış olabilir.'
      retry='Bu iş ayda bir çalışır, bekleme:' runbook=docs/RUNBOOK-OLAY.md ;;
    ravencia-offsite-copy) printf 'Yedek sunucu dışına kopyalanamadı. Kopyalama işi hatayla bitti.' ;;
    ravencia-secrets-escrow) printf 'Sunucu anahtarlarının yedeği yenilenemedi. Yeni bir sunucu kurmak gerekirse bu yedek kullanılır.' ;;
    ravencia-wal-basebackup) printf 'Veritabanının ara yedeği için günlük tam kopya alınamadı. Kopyalama işi hatayla bitti.' ;;
    ravencia-wal-ship) printf 'Veritabanının ara yedeği hazırlanamadı. Sunucu dışına gidecek ara yedek bu kez yenilenmedi.' ;;
    ravencia-wal-delta) printf 'Veritabanının 15 dakikalık yedeği hazırlanamadı. Sunucu dışına gidecek son değişiklikler bu kez hazırlanmadı.' ;;
    ravencia-crowdsec-allowlist)
      printf 'Saldırı korumasının izin listesi yenilenemedi. Listeyi yenileyen iş hatayla bitti.'
      runbook=docs/CI-CD-DEPLOY.md ;;
    *) printf 'Sunucuda bir iş hatayla bitti: %s.' "$unit" ;;
  esac
  printf '\n\nNe yapmalısın: %s %s belgesine bak. İşin kayıtları sunucuda: journalctl -u %s -n 100' "$retry" "$runbook" "$1"
}

# disk_warning_text "<backup.sh's DISK_GUARD_WARNING text>"
disk_warning_text() {
  if [[ "$1" =~ would\ reach\ ([0-9]+)%\ \(limit\ ([0-9]+)%\)\ with\ a\ ~([0-9]+)\ MiB ]]; then
    printf 'Yedeklerin durduğu disk dolmak üzere. Yaklaşık %s MB tutan yeni yedekle birlikte diskin %%%s kadarı dolacak (uyarı sınırı %%%s). Eski haftalık ve aylık yedekler silindi, yine de yer yetmiyor.' \
      "${BASH_REMATCH[3]}" "${BASH_REMATCH[1]}" "${BASH_REMATCH[2]}"
  else
    printf 'Yedeklerin durduğu disk dolmak üzere. Yedek alma işi şunu bildirdi: %s' "$1"
  fi
  printf '\n\nNe yapmalısın: Sunucunun diskinde yer aç ya da yedekleri saklama süresini kısalt. Disk dolarsa yedek alınamaz.'
}

# media_warning_text_tr "<MEDIA_ARCHIVE_WARNING text>": one sentence for a picture archive problem (backup.sh, restore-drill.sh).
media_warning_text_tr() {
  local line="${1%.}"
  if [[ "$line" =~ ^not\ enough\ disk\ for\ ~([0-9]+)\ MiB ]]; then
    printf 'Yaklaşık %s MB yeni görsel için diskte yer yok, yeni görseller bu kez yedeklenmedi' "${BASH_REMATCH[1]}"
  elif [[ "$line" =~ ^([^ ]+)\ could\ not\ be\ stored ]]; then
    printf '%s görseli yedeklenemedi, dosya bozuk olabilir ya da kopyalanamadı' "${BASH_REMATCH[1]}"
  elif [[ "$line" =~ ^the\ store\ copy\ of\ ([^ ]+)\ was\ damaged\ and\ has\ been\ replaced ]]; then
    printf '%s görselinin yedeği bozuktu, sağlam kopyayla değiştirildi' "${BASH_REMATCH[1]}"
  elif [[ "$line" =~ ^the\ store\ copy\ of\ ([^ ]+)\ is\ damaged ]]; then
    printf '%s görselinin yedeği bozuk ve sunucuda sağlam kopyası yok, görsel kaynağından yeniden okunacak' "${BASH_REMATCH[1]}"
  elif [[ "$line" =~ ^([0-9]+)\ archived\ pictures\ of\ set ]]; then
    printf 'Yedekte %s görsel eksik ya da boyutu yanlış' "${BASH_REMATCH[1]}"
  elif [[ "$line" =~ ^restore\ drill\ of\ ([^ ]+):\ ([0-9]+)\ archived\ pictures ]]; then
    printf 'Aylık denemede %s görsel yedekten geri gelmedi (yedek tarihi %s)' "${BASH_REMATCH[2]}" "$(backup_time_tr "${BASH_REMATCH[1]}")"
  elif [[ "$line" =~ ^the\ picture\ archive\ restore\ of\ ([^ ]+)\ did\ not\ run ]]; then
    printf 'Aylık denemede görsellerin geri yüklenmesi yarıda kaldı (yedek tarihi %s)' "$(backup_time_tr "${BASH_REMATCH[1]}")"
  elif [[ "$line" == "the set's picture list could not be written completely" || "$line" == 'the picture list stopped early' ]]; then
    printf 'Yedeğin görsel listesi yarım kaldı'
  elif [[ "$line" == "the set's picture list could not be written"* ]]; then
    printf 'Yedeğin görsel listesi yazılamadı, bu yedekte görsel yok'
  elif [[ "$line" == 'the picture list of set(s)'* ]]; then
    printf 'Eski yedeklerden birinin görsel listesi güvenilir değil, hiçbir görsel silinmedi'
  elif [[ "$line" == "the store's keep list could not be built"* || "$line" == 'pruning the store stopped early'* ]]; then
    printf 'Artık gerekmeyen görsellerin temizliği yapılamadı ya da yarım kaldı'
  elif [[ "$line" == 'could not hand the store to group'* || "$line" == 'the store could not be shared'* ]]; then
    printf "Görseller Google Drive'a gidecek kopyaya hazırlanamadı, Drive kopyası görselsiz gidebilir"
  elif [[ "$line" == 'the store check stopped early' ]]; then
    printf 'Görsel yedeğinin denetimi yarım kaldı'
  else
    printf 'Görsel yedeği şunu bildirdi: %s' "$line"
  fi
}

# media_alert_text <number of warnings> "<the first one>"
media_alert_text() {
  printf 'Ürün görsellerinin yedeğinde sorun var. '
  if (( $1 > 1 )); then printf 'Toplam %s uyarı çıktı, ilki: ' "$1"; fi
  printf '%s. Siparişler ve ürün bilgileri bu sorundan etkilenmedi.\n\nNe yapmalısın: Bu uyarı sonraki yedekte de gelirse docs/RUNBOOK-GERI-ALMA.md belgesindeki görsel yedeği bölümüne bak.' \
    "$(media_warning_text_tr "$2")"
}

# A backup set's name (20261206T161244Z) as Istanbul date and time.
backup_time_tr() {
  if [[ "$1" =~ ^([0-9]{4})([0-9]{2})([0-9]{2})T([0-9]{2})([0-9]{2})([0-9]{2})Z$ ]]; then
    TZ='<+03>-3' date -d "${BASH_REMATCH[1]}-${BASH_REMATCH[2]}-${BASH_REMATCH[3]} ${BASH_REMATCH[4]}:${BASH_REMATCH[5]}:${BASH_REMATCH[6]} UTC" '+%d.%m.%Y %H:%M' 2>/dev/null && return 0
  fi
  printf '%s' "$1"
}

# maintenance_text <none|now|never> "<installed versions or empty>": the monthly maintenance report by what happens to the reboot.
maintenance_text() {
  case "$1" in
    none) printf 'Aylık sunucu bakımı bitti. Sunucunun güncellemeleri kuruldu, yeniden başlatma gerekmedi. Bir şey yapman gerekmiyor.' ;;
    now) printf 'Aylık sunucu bakımı bitti, sunucu şimdi yeniden başlıyor. Güncellemeler kuruldu. Panel birkaç dakika açılmayabilir, sonra kendiliğinden gelir.\n\nNe yapmalısın: On dakika sonra paneli açıp çalıştığına bak.' ;;
    never) printf 'Aylık sunucu bakımı bitti, sunucuyu yeniden başlatman gerekiyor. Güncellemeler kuruldu ama kendiliğinden yeniden başlatma kapalı (RAVENCIA_MAINTENANCE_REBOOT=never).\n\nNe yapmalısın: Uygun bir saatte sunucuyu yeniden başlat; panel o sırada birkaç dakika kapanır.' ;;
  esac
  [[ -z "$2" ]] || printf '\n\nKurulu sürümler: %s' "$2"
}

# monthly_overdue_text <restore-drill|maintenance> <days>: no success of a monthly job for that long (healthwatch.sh).
monthly_overdue_text() {
  case "$1" in
    restore-drill) printf 'Aylık yedek denemesi %s gündür başarıyla bitmedi. Yedekler alınmaya devam ediyor; yalnız geri yüklenebildikleri bu süredir denenmedi.' "$2" ;;
    maintenance) printf 'Aylık sunucu bakımı %s gündür yapılmadı. Sunucunun güvenlik güncellemeleri bu süredir kurulmadı; panel çalışmaya devam ediyor.' "$2" ;;
    *) return 1 ;;
  esac
  printf '\n\nNe yapmalısın: Ravencia projesine "aylık %s çalışmadı" yaz; nedenine bakılır. Bu uyarı bir kez gelir, iş kendi saatinde (ayın ilk pazarı) yeniden denenir.' \
    "$([[ "$1" == maintenance ]] && printf 'bakım' || printf 'yedek denemesi')"
}

# drill_text "<Restore drill passed line>" "<Off-site record check line>" "<PITR drill line or empty>": the passed monthly drill. The
# lines themselves are in the drill's journal; a figure that is not in them is left out.
drill_text() {
  local set_time="" drive=""
  [[ ! "$1" =~ backup=([^ ]+) ]] || set_time=" ($(backup_time_tr "${BASH_REMATCH[1]}"))"
  printf 'Aylık yedek denemesi başarılı. Sunucudaki en yeni yedek%s ayrı bir ortama geri yüklendi ve panel onunla açıldı.' "$set_time"
  if [[ "$1" =~ secrets=([0-9]+)/([0-9]+) ]]; then
    if (( BASH_REMATCH[1] == BASH_REMATCH[2] )); then
      printf ' Mağaza anahtarları ve öteki şifreli kayıtlar da yedekteki anahtarla açıldı.'
    else
      printf ' Şifreli %s kayıttan %s tanesi açıldı; kalanı canlı panelde de açılmıyor, yani yedek sağlam. Hangileri olduğuna bakılması için Ravencia projesine yaz.' "${BASH_REMATCH[2]}" "${BASH_REMATCH[1]}"
    fi
  elif [[ "$1" == *secrets=unchecked* ]]; then
    printf ' Yedekteki şifreli kayıtların açıldığı bu kez denetlenemedi.'
  fi
  [[ ! "$2" =~ copiedHoursAgo=([0-9]+) ]] || drive=", son kopya ${BASH_REMATCH[1]} saat önce gitmiş"
  [[ ! "$2" =~ driveCopies=([0-9]+) ]] || drive+=", Drive'da ${BASH_REMATCH[1]} kopya var"
  [[ -z "$2" ]] || printf " Google Drive'a giden kopyanın kaydı da doğru%s." "$drive"
  [[ -z "$3" ]] || printf ' Veritabanı ara yedekten yarım saat öncesine de geri getirilebildi.'
  printf "\n\nNe yapmalısın: Bu deneme Drive'daki yedeği indirip şifresini açmaz. Onu ayda bir kendin dene: docs/RUNBOOK-GERI-ALMA.md, offsite-drill.sh restore."
}
