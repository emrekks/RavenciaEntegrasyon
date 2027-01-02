# Felaket Kurtarma Runbook'u (sunucu kaybı: yeni makineye sıfırdan kurulum)

Sunucunun kendisi gittiğinde (disk, VPS, hesap) panelin yeni bir makinede nasıl ayağa kaldırılacağı, sırayla. Panel
çalışıyor ama bozuksa bu belge değil [RUNBOOK-GERI-ALMA.md](RUNBOOK-GERI-ALMA.md); sızıntı şüphesinde önce
[RUNBOOK-OLAY.md](RUNBOOK-OLAY.md). Deploy yolunun ayrıntıları: [CI-CD-DEPLOY.md](CI-CD-DEPLOY.md). Komutlar, aksi
söylenmedikçe yeni sunucuda `ubuntu` kullanıcısıyla, `~/RavenciaEntegrasyon` kökünden çalıştırılır.

**Bu belge başka bir makinede uçtan uca denenmedi; tam bir RTO ölçülmedi.** Ölçülenler parça parçadır: AYNI sunucuda geri yükleme
süresi (11 Aralık 2026) ve sahibin bilgisayarında Drive setinin açılıp veritabanının geri yüklenmesi (22 Aralık 2026); bkz.
"Tatbikat ve ölçüm kaydı". Komutlar
bugünkü betiklere göre yazıldı ve her betik/bayrak adı `tests/ops/test-disaster-runbook.sh` ile depoda var mı diye
denetlenir; ama bir adım uygulandığında farklı davranırsa belge düzeltilir.

## Neyin kaybolduğunu bil

- **Veri:** Drive'daki en yeni kopyanın zamanına kadar kayıp olur (eski sunucunun diski okunabiliyorsa onun yerel seti daha yenidir, adım 0). Sırayla:
  1. Drive kopyası gecede bir kez, tam 00:00 İstanbul'da (21:00 UTC) gönderilir ve o akşamın 20:30 UTC (23:30 İstanbul) setini taşır; set o saatte henüz doğrulanmamışsa kopya onu en çok bir saat bekler (sahip, 18 Aralık 2026; yerel setler yine günde iki kez, 08:59 ve 20:30 UTC, alınır ama sabah seti Drive'a gitmez). En kötü durumda yaklaşık 24-25 saatlik yazma kaybı olur. Gecenin kopyası düşüp yeniden denenirken (15 dk, 30 dk, 1 sa, 2 sa, sonra 4 saatte bir) kayıp o kadar uzar; healthwatch 26 saati geçen kopyayı alarm verir.
  2. Yerel WAL arşivi yalnız diski sağlam bir sunucuda kaybı dakikalara indirir.
  3. Sunucu dışındaki tek WAL, `ravencia-wal-ship` paketidir: her gün 08:45 ve 20:45 UTC'de en yeni taban yedeği (her gün 02:30 UTC'de alınır) age ile şifreleyip `extra/wal/wal-archive.tar.age` yapar; gecelik Drive kopyası (21:00) 20:45 paketini sete ekler (08:45 paketi sunucuda kalır).
  4. 15 dakikalık artıklar açıkken (madde 6) pakette yalnız tabanın tutarlı açılması için gereken WAL vardır (tabanın başından bitişine): tek başına paket 02:30'daki hâli verir, akşam setinden (20:30) ESKİDİR. Tabandan sonraki WAL yalnız `wal-delta` klasöründedir. Artıklar kapalıysa paket tabandan sonraki bütün WAL'ı taşır. İki durumda da sunucu dışı kurtarma noktası son Drive setidir ve en kötü kayıp yaklaşık 24-25 saattir (gecenin kopyası Drive'a yazılmadan hemen önce kayıp).
  5. Adım 8 yalnız `database.dump` ile geri yükler; Drive'daki WAL paketiyle zamana geri dönüş sunucu kaybı için tatbik EDİLMEDİ. Setin kendisi ise 22 Aralık 2026'da Drive'dan indirilip sahibin özel anahtarıyla açıldı ve `database.dump` geri yüklendi ("Tatbikat ve ölçüm kaydı").
  6. 15 dakikalık sürekli akış (`ravencia-wal-delta.timer` + worker'ın Drive kopyalayıcısı) 21 Aralık 2026'dan beri AÇIKTIR: tek anahtarı `MARKETPLACEHUB_WAL_DELTA_DRIVE` (varsayılan `true`; `production.env`'de `false` kapatır); sunucu zamanlayıcısı her deploy'da kurulur ve worker'ın anahtarını izler, sunucuda ayrı bayrak yoktur.
  7. Böylece Drive'da son setten sonraki WAL artıkları 15 dakikada bir durur (Drive'da gece kopyasının payı kaldıkça) ve sunucu dışı kayıp saatlerden ~15-30 dakikaya inebilir; ama artıklarla geri dönüş sahibin anahtarıyla provası yapılana kadar bu runbook'un kurtarma noktası yine son Drive setidir (aşağıda; RUNBOOK-GERI-ALMA bölüm 9a).
  8. 10-11 Aralık 2026'da `ravencia-wal-ship` `RestrictSUIDSGID=yes` yüzünden düştüğünden o günlerde paket üretilmedi; ayar 12 Aralık 2026'da tüm birimlerden çıkarıldı (commit 19ca90f2c).
  9. Düzeltmeden sonra 12 Aralık 2026 08:45 ve 20:45 UTC koşuları başarılı (20:45'te 9 sn) ve 09:31 UTC Drive seti WAL paketini taşıdı (canlıda salt okunur doğrulandı).
  10. Yeniden doğrulamak için: `journalctl -u ravencia-wal-ship -n 20 --no-pager` (RUNBOOK-GERI-ALMA bölüm 9a).
  11. Pazaryeri siparişleri sonraki senkronda yeniden çekilir.
  12. Yedekten sonra kesilen faturalar ve pazaryerine gönderilen durumlar **elle** karşılaştırılır (RUNBOOK-GERI-ALMA bölüm 3, adım 7).
- **15 dakikalık WAL artıkları: artıklarla geri dönüş sahibin anahtarıyla DENENMEDİ.** Yol CI'da her Validate'te gerçek
  PostgreSQL'e karşı sahte bir anahtarla sınanır (`deploy/backup/offsite-drill.sh pitr`, `tests/ops/postgres-boot.sh` adım 7) ve
  sahip gerçek anahtarıyla aynı komutu koşabilir (RUNBOOK-GERI-ALMA bölüm 9a, "Sunucu dışı WAL tatbikatı"); o prova yapılana kadar
  bu runbook'un kurtarma noktası yukarıdaki Drive setidir ve adım 8 aynen uygulanır. Bilgi olarak: anahtar açıksa Drive yedek
  klasörünün `wal-delta` alt klasöründe son setten sonraki WAL da durur; tatbikat betiği (`offsite-drill.sh pitr`) o set kopyası ve
  artıklarla zincirin deliksiz olduğunu denetleyip son işlemin zamanını (`lastReplayed`) verir. Yeni sunucuda gerçek geri yükleme
  adımları bu yolla henüz yazılmadı; süresi ölçülmedi.
- **Sır emaneti açıksa** (`deploy/secrets/secrets_escrow.enabled`; RUNBOOK-GERI-ALMA bölüm 5) kayıp yoktur. **Kapalıysa**
  Data Protection sertifikası ve `credential_key.txt` gitmiştir: kayıtlı pazaryeri kimlik bilgileri ve TOTP sırları
  çözülemez, herkes yeniden giriş yapar (adım 5'in "Emanet yoksa" kolu).

## Başlamadan önce elinizde olması gerekenler

| Ne | Neden |
| --- | --- |
| Yedek age **özel** anahtarı (`ravencia-yedek-anahtari.txt`) | Drive kopyasını ve emaneti açar; sunucuda hiç yoktur |
| Google hesabı (yedek klasörü `Ravencia Yedek`) | En yeni `<set>.tar.age` kopyasını indirmek için |
| GitHub: depo ve `production` environment'ı için yetki | `DEPLOY_*` secret'larını yenilemek için |
| DNS sağlayıcısı ve `panel.ravencia.com` kaydının **TTL**'i | Adım 7; yayılma süresi TTL kadardır |
| Hostinger paneli (yeni VPS, güvenlik duvarı, eski VPS'i kapatma) | Adım 1 ve 2 |
| Kendi bilgisayarınızda `age`, `ssh`, `scp`, `gh` | Drive kopyasını açmak, dosya taşımak, secret yazmak |
| Sahibin SSH açık anahtarı (`ssh-ed25519 …`) | Yeni sunucuya giriş |

TTL'i felaketten önce öğrenin: `dig +noall +answer panel.ravencia.com A` (ikinci sütun TTL saniyesidir; Windows'ta `nslookup -debug -type=A panel.ravencia.com`, yanıttaki "ttl"). Bilinmiyorsa kayıp anında
sağlayıcının DNS ekranına bakın.

## 0. Önce eski sunucuyu etkisiz bırakın

İki sunucu aynı anda **iki worker** demektir: ikisi de pazaryerine yazabilir. Eski VPS'in gerçekten kapalı ya da silinmiş
olduğundan emin olun (Hostinger paneli). Disk okunabiliyorsa, silmeden önce en yeni seti alın: Drive kopyasından daha
yenidir.

```bash
sudo docker run --rm -v marketplacehub_backup_staging:/b:ro alpine ls -1 /b        # eski sunucuda; en yeni <UTC zaman damgası> klasörü
```

## 1. Yeni VPS

Hostinger KVM 4 dengi (4 vCPU, 16 GB; canlıda disk 193 GB; betiklerin alt sınırı 2 vCPU, 8 GB, 80 GB:
`deploy/scripts/install-marketplacehub.sh`), **Ubuntu Server LTS x86_64**, canlıdakiyle aynı sürüm (o betik 26.04 ister), sabit IPv4.
AAAA kaydı eklemeyin (CI-CD-DEPLOY "IPv6 ziyaretçiler"). Hostinger güvenlik duvarında 22/tcp, 80/tcp, 443/tcp ve
443/udp (HTTP/3) açık olmalı; 22 GitHub runner'larına da açıktır (IP aralığı değişken).

## 2. Kullanıcı, SSH, güvenlik duvarı (yeni sunucuda root olarak, bir kez)

```bash
id ubuntu >/dev/null 2>&1 || adduser --disabled-password --gecos "" ubuntu
usermod -aG sudo ubuntu
echo 'ubuntu ALL=(ALL) NOPASSWD:ALL' > /etc/sudoers.d/90-ubuntu && chmod 0440 /etc/sudoers.d/90-ubuntu
install -d -m 0700 -o ubuntu -g ubuntu /home/ubuntu/.ssh
echo '<ssh-ed25519 AAAA... sahibin açık anahtarı>' > /home/ubuntu/.ssh/authorized_keys
chown ubuntu:ubuntu /home/ubuntu/.ssh/authorized_keys && chmod 0600 /home/ubuntu/.ssh/authorized_keys
```

Deploy zinciri `ubuntu`'nun şifresiz `sudo`'suyla çalışır (CI-CD-DEPLOY "Güvenlik modeli"). sshd ayarı, canlıda
beklenen `sshd -T` çıktısıyla aynı (CI-CD-DEPLOY, CrowdSec bölümü); **kapatmadan önce ikinci bir oturumda `ubuntu` ile
girebildiğinizi doğrulayın**:

```bash
cat > /etc/ssh/sshd_config.d/00-ravencia.conf <<'EOF'
PasswordAuthentication no
KbdInteractiveAuthentication no
PermitRootLogin no
PubkeyAuthentication yes
AllowUsers ubuntu
EOF
sshd -t && systemctl reload ssh
ufw default deny incoming && ufw default allow outgoing
ufw allow 22/tcp && ufw allow 80/tcp && ufw allow 443/tcp && ufw allow 443/udp
ufw --force enable
```

`deploy` ve `ravencia-ro` kullanıcıları `AllowUsers` satırına adım 11'deki betiklerle (`sshd-allow-user.sh`) eklenir.

## 3. Docker Engine ve Compose

Bundan sonrası `ubuntu` olarak (`ssh ubuntu@<yeni-ip>`).

```bash
sudo apt-get update && sudo apt-get install -y ca-certificates curl git openssl
sudo install -m 0755 -d /etc/apt/keyrings
sudo curl -fsSL https://download.docker.com/linux/ubuntu/gpg -o /etc/apt/keyrings/docker.asc && sudo chmod a+r /etc/apt/keyrings/docker.asc
echo "deb [arch=$(dpkg --print-architecture) signed-by=/etc/apt/keyrings/docker.asc] https://download.docker.com/linux/ubuntu $(. /etc/os-release && echo "${UBUNTU_CODENAME:-$VERSION_CODENAME}") stable" | sudo tee /etc/apt/sources.list.d/docker.list >/dev/null
sudo apt-get update && sudo apt-get install -y docker-ce docker-ce-cli containerd.io docker-buildx-plugin docker-compose-plugin
sudo docker compose version --short      # 5.3.1 olmalı (CI ops işi ve deploy.sh bunu ister)
```

5.3.1 değilse: `apt-cache madison docker-compose-plugin` ile 5.3.1 sürümünü bulup `sudo apt-get install -y
docker-compose-plugin=<sürüm>`. Aylık bakım Docker paketlerini apt hold'da tutar; yeni sunucuda da aynısı:
`sudo apt-mark hold docker-ce docker-ce-cli containerd.io docker-buildx-plugin docker-compose-plugin`.

## 4. Depo, Docker ve journald ayarları

```bash
cd ~ && git clone https://github.com/<sahip>/<depo>.git RavenciaEntegrasyon      # adres: `git remote get-url origin` (ana makinede)
cd ~/RavenciaEntegrasyon
sudo install -D -m 0644 deploy/docker/daemon.json /etc/docker/daemon.json && sudo systemctl restart docker
sudo install -d /etc/systemd/journald.conf.d
printf '[Journal]\nSystemMaxUse=2G\nMaxRetentionSec=30day\n' | sudo tee /etc/systemd/journald.conf.d/ravencia.conf >/dev/null
sudo systemctl restart systemd-journald
mkdir -p ~/deploy-logs
```

Depo herkese açıktır, kimlik bilgisi gerekmez. `daemon.json`: `live-restore`, journald log sürücüsü, `userland-proxy: false`.

## 5. Sırlar (`deploy/secrets/`)

Önce kendi bilgisayarınızda Drive'dan en yeni `<set>.tar.age`'yi indirip açın (adını değiştirmeyin; ayrıntı:
CI-CD-DEPLOY "Geri açma"):

```bash
age -d -i ravencia-yedek-anahtari.txt <set>.tar.age | tar -x              # <set>/database.dump, private-volumes.tar.gz, SHA256SUMS, extra/escrow/…
```

Bu zincir (yedek → age ile şifreleme → Drive'a yükleme → indirme → çözme → `pg_restore` → doğrulama) CI'da `tests/MarketplaceHub.Application.Tests/BackupChainEndToEndTests.cs` › `BackupChainEndToEndTests` ile sınanır (Validate'in `backup-chain` işi).

**Emanet varsa** (`<set>/extra/escrow/ravencia-secrets.tar.age`): açın; dört dosya çıkar (`deploy/backup/secrets-escrow.sh`
`escrow_files`: `credential_key.txt`, `dp_certificate.pfx`, `dp_certificate_password.txt`, `production.env`), telefon bildirimlerinin APNs
anahtarı kuruluysa beşinci olarak `apns_key.txt`:

```bash
mkdir secrets && age -d -i ravencia-yedek-anahtari.txt <set>/extra/escrow/ravencia-secrets.tar.age | tar -x -C secrets
scp -r secrets ubuntu@<yeni-ip>:~/escrow-secrets                           # sunucuya; iş bitince silinecek
```

Sunucuda, repo kökünde, **her iki durumda**: veritabanı parolası ve bağlantısı emanette yoktur, yeni sunucuda yeniden
üretilir (`restore-drill.sh --escrow` aynısını yapar). Aşağıdaki bağlantı veritabanının süper kullanıcısıdır (`marketplacehub`);
uygulama ondan adım 8'de, API ve Worker başlamadan, süper olmayan role geçer. Alarm eşitleme belirteci `lib.sh` `ensure_alert_sync_token`
biçimindedir.

Parola, bağlantı ve alarm belirteci:

```bash
cd ~/RavenciaEntegrasyon && install -d -m 0700 deploy/secrets
pw="$(openssl rand -hex 24)"
printf '%s' "$pw" | sudo install -o root -g root -m 0600 /dev/stdin deploy/secrets/postgres_password.txt
printf 'Host=postgres;Port=5432;Database=marketplacehub;Username=marketplacehub;Password=%s;Maximum Pool Size=25;Timeout=15;Command Timeout=120' "$pw" \
  | sudo install -o root -g 1654 -m 0640 /dev/stdin deploy/secrets/app_db_connection.txt
unset pw
od -An -N32 -tx1 /dev/urandom | tr -d ' \n' | sudo install -o root -g 1654 -m 0640 /dev/stdin deploy/secrets/alert_sync_token.txt
```

**5a. Emanet varsa** (kolay yol): dosyaları yerine koyun. `apns_key.txt` çıkmadıysa blok "APNs anahtarı yok" yazar ve
`production.env`'den anahtarı gelmeyen kimlikleri siler: panel normal çalışır, yalnız telefon bildirimi gitmez (`--remove` kimlikleri de sildiği için uygulama "anahtar kurulu
değil" sayar, uyarı çıkmaz; anahtarı kurmayı kendiniz hatırlayın). Anahtar sonra `.p8` dosyasıyla `deploy/scripts/install-apns-key.sh` ile kurulur (`docs/CI-CD-DEPLOY.md`), sonraki deploy'da
geçerli olur.

```bash
sudo install -o root -g root -m 0600 ~/escrow-secrets/production.env deploy/secrets/production.env
sudo install -o root -g 1654 -m 0640 ~/escrow-secrets/credential_key.txt ~/escrow-secrets/dp_certificate.pfx ~/escrow-secrets/dp_certificate_password.txt deploy/secrets/
if [ -s ~/escrow-secrets/apns_key.txt ]; then
  sudo install -o root -g 1654 -m 0640 ~/escrow-secrets/apns_key.txt deploy/secrets/
else
  echo "Emanette APNs anahtarı yok: telefon bildirimleri kapalı kalır, .p8 ile yeniden kurun."
  bash deploy/scripts/install-apns-key.sh --remove
fi
shred -u ~/escrow-secrets/* && rmdir ~/escrow-secrets
```

**5b. Emanet yoksa** (sette `extra/escrow/` bulunmaz): anahtar ve sertifika yeniden üretilir
(`deploy/scripts/initialize-deployment.sh` ile aynı komutlar). Eski sertifikayla şifrelenmiş her şey (pazaryeri API
anahtarları, TOTP sırları, Drive bağlantısının belirteci, alarm e-postası parolası) **çözülemez** ve panelde yeniden
girilir; oturumlar ve kurtarma kodları geçersiz olur.

```bash
umask 077
openssl rand -base64 32 | tr -d '\r\n' | sudo install -o root -g 1654 -m 0640 /dev/stdin deploy/secrets/credential_key.txt
cert_pw="$(openssl rand -base64 32 | tr -d '\r\n')"
printf '%s' "$cert_pw" | sudo install -o root -g 1654 -m 0640 /dev/stdin deploy/secrets/dp_certificate_password.txt
t="$(mktemp -d)"
openssl req -x509 -newkey rsa:3072 -sha256 -nodes -subj '/CN=MarketplaceHub Data Protection' -days 1095 -keyout "$t/private.key" -out "$t/certificate.crt"
printf '%s' "$cert_pw" | openssl pkcs12 -export -inkey "$t/private.key" -in "$t/certificate.crt" -out "$t/dp_certificate.pfx" -passout stdin
sudo install -o root -g 1654 -m 0640 "$t/dp_certificate.pfx" deploy/secrets/dp_certificate.pfx && rm -rf "$t"; unset cert_pw
printf '%s\n' 'MARKETPLACEHUB_SITE_ADDRESS=https://panel.ravencia.com' 'MARKETPLACEHUB_ALLOWED_HOSTS=panel.ravencia.com;127.0.0.1;localhost' \
  | sudo install -o root -g root -m 0600 /dev/stdin deploy/secrets/production.env
umask 022
```

**5c. Yazmaları kapatın (zorunlu, her iki kolda).** Emanetten gelen `production.env` büyük olasılıkla iki yazma anahtarını
`true` taşır; sonraki **her** deploy (GitHub Actions dahil) onu okur. Doğrulanana kadar `false` kalmalı (adım 13'te açılır):

```bash
sudo sed -i -E '/^MARKETPLACEHUB_(EXTERNAL_WRITES_ENABLED|INVOICE_MARKETPLACE_DELIVERY_WRITES_ENABLED)=/d' deploy/secrets/production.env
printf '\n%s\n%s\n' 'MARKETPLACEHUB_EXTERNAL_WRITES_ENABLED=false' 'MARKETPLACEHUB_INVOICE_MARKETPLACE_DELIVERY_WRITES_ENABLED=false' \
  | sudo tee -a deploy/secrets/production.env >/dev/null
```

Alarm kanalı: panelin alarm e-postası ayarı veritabanındadır ve API açılınca sunucuya eşitlenir; sohbet webhook'u
kullanıyorsanız `deploy/secrets/alert_webhook_url.txt` elle yazılır (root:root 0600, CI-CD-DEPLOY "Alarm kanalları").

## 6. Yedek setini sunucuya alın

Kendi bilgisayarınızda açılmış `<set>` klasörünü sunucuya kopyalayıp bütünlüğünü doğrulayın:

```bash
ssh ubuntu@<yeni-ip> mkdir -p ~/ravencia-restore                                  # bilgisayarınızdan
scp -r <set> ubuntu@<yeni-ip>:~/ravencia-restore/                          # bilgisayarınızdan
cd ~/ravencia-restore/<set> && sha256sum -c SHA256SUMS                     # yollar /backup/<set>/… ise: yolları dosya adına indirin
```

Görsel arşivi (`media-archive/`) bu setin içinde değildir; geri getirme RUNBOOK-GERI-ALMA bölüm 3a'dadır ve veritabanı
geri yüklendikten sonra yapılabilir; eksik görselleri arşiv işi kaynağından yeniden okur (açıksa).

## 7. DNS

`panel.ravencia.com` A kaydını yeni IP'ye çevirin. **İlk deploy'dan önce yapılmalı**: Caddy sertifikayı ACME ile
ancak alan adı bu makineye işaret edince alır ve `fast-deploy.sh` doğrulaması (`verify_stack`) geçerli sertifikayla
loopback'ten bakar; sertifika yokken ilk deploy "doğrulanamadı" der. Uygulama adım 9'a kadar başlamadığından bu arada
panel zaten kapalıdır.

## 8. Veritabanı ve dosya birimlerini geri yükleyin (uygulama başlamadan)

Yalnız PostgreSQL ayağa kalkar; veritabanı **API ve Worker başlamadan** geri yüklenir ve bekleyen işler karantinaya alınır.

```bash
cd ~/RavenciaEntegrasyon
rev="$(git rev-parse --short=12 HEAD)"
dc() { sudo env "MARKETPLACEHUB_APP_IMAGE=marketplacehub-app:manual-$rev" "MARKETPLACEHUB_EDGE_IMAGE=marketplacehub-edge:manual-$rev" \
  MARKETPLACEHUB_EXTERNAL_WRITES_ENABLED=false MARKETPLACEHUB_INVOICE_MARKETPLACE_DELIVERY_WRITES_ENABLED=false \
  docker compose --env-file deploy/secrets/production.env -f deploy/compose/compose.yaml -f deploy/compose/compose.production.yaml "$@"; }
pg_image="$(sed -nE 's/^[[:space:]]*image: (postgres:[^[:space:]]+@sha256:[0-9a-f]{64})[[:space:]]*$/\1/p' deploy/compose/compose.yaml | head -n 1)"
SET=<set>
dc up -d postgres
until [ "$(sudo docker inspect --format '{{.State.Health.Status}}' marketplacehub-postgres-1)" = healthy ]; do sleep 2; done
```

Roller küme içindedir, dökümde değildir; yoksa geri yükleme ilk `GRANT`'ta durur (`restore-drill.sh` de aynısını yapar). `deploy/backup/restore-roles.sql`
`marketplacehub_owner`, `marketplacehub_app` ve `ravencia_ro` rollerini NOLOGIN, parolasız yaratır (var olana dokunmaz):

```bash
sudo docker exec -i marketplacehub-postgres-1 psql -X -q -v ON_ERROR_STOP=1 -U marketplacehub -d marketplacehub -f - < deploy/backup/restore-roles.sql
sudo docker run --rm --network marketplacehub_backend -v "$HOME/ravencia-restore/$SET:/backup/$SET:ro" \
  -e PGHOST=postgres -e PGUSER=marketplacehub -e PGDATABASE=marketplacehub \
  -e PGPASSWORD="$(sudo cat deploy/secrets/postgres_password.txt)" \
  "$pg_image" pg_restore --exit-on-error --no-owner --dbname=marketplacehub "/backup/$SET/database.dump"
```

Geri yüklenen roller NOLOGIN ve parolasızdır; yetkileri dökümden gelir ama girişleri gelmez. Deploy'un migration provası ve aylık
tatbikat aynı sırayı izole kümede kendiliğinden yapar (roller → `pg_restore` → `install-app-db-roles.sh --apply-isolated` →
migration owner rolüyle → API/Worker app rolüyle); gerçek geri yüklemede bu adımı elle siz çalıştırırsınız.

**Uygulamayı süper kullanıcıdan ayırın (zorunlu, API ve Worker başlamadan).** `--apply` iki rolün girişini, parolasını ve nesne
sahipliğini kurar, `deploy/secrets/migrate_db_connection.txt` (owner) ile `deploy/secrets/app_db_connection.app-role.txt` (app)
dosyalarını yazar, ama `app_db_connection.txt`'yi **değiştirmez**: ikinci ve üçüncü satır atlanırsa API ve Worker adım 5'te yazılan
süper kullanıcıyla çalışır. Migrate owner dosyasını kendiliğinden kullanır (`deploy/scripts/lib.sh` `resolve_migrate_connection`):

```bash
bash deploy/scripts/install-app-db-roles.sh --apply
sudo test -e deploy/secrets/app_db_connection.superuser.txt || sudo cp -p deploy/secrets/app_db_connection.txt deploy/secrets/app_db_connection.superuser.txt   # geri dönüş için
sudo install -o root -g 1654 -m 0640 deploy/secrets/app_db_connection.app-role.txt deploy/secrets/app_db_connection.txt
sudo grep -o 'Username=[^;]*' deploy/secrets/app_db_connection.txt deploy/secrets/migrate_db_connection.txt   # marketplacehub_app, marketplacehub_owner
bash deploy/scripts/install-app-db-roles.sh --check                        # iki rolde rolsuper = f, nesnelerin sahibi marketplacehub_owner
```

Süper kullanıcıya geri dönüş ve rollerin ayrıntısı: RUNBOOK-GERI-ALMA bölüm 7. Salt okunur `ravencia_ro` rolünün girişi ayrıca
kurulur: `bash deploy/scripts/install-readonly-db-role.sh`, sonra `bash deploy/scripts/install-readonly-access.sh` ile `ravencia-ro`
komutu. Yoksa `/prod-sql` ve `ravencia-ro` çalışmaz.

Dosya ve Data Protection anahtar halkası (`private-volumes.tar.gz` içinde `files/` ve `dp-keys/`); halka olmadan veritabanındaki
şifreli değerler çözülemez:

```bash
sudo docker volume create marketplacehub_app_files >/dev/null && sudo docker volume create marketplacehub_dp_keys >/dev/null
sudo docker run --rm -v "$HOME/ravencia-restore/$SET:/set:ro" -v marketplacehub_app_files:/files -v marketplacehub_dp_keys:/dpkeys "$pg_image" sh -ceu '
  t="$(mktemp -d)"; tar -xzf /set/private-volumes.tar.gz -C "$t"; test -d "$t/files" && test -d "$t/dp-keys"
  cp -a "$t/files/." /files/; cp -a "$t/dp-keys/." /dpkeys/; chown -R 1654:1654 /files /dpkeys'
```

(Compose sonraki komutlarda bu iki birim için "already exists but was not created by Docker Compose" uyarısı basar; canlıda
da böyledir, zararsızdır.)

**Bekleyen işleri karantinaya alın (zorunlu, worker başlamadan).** Yedek anındaki bekleyen fatura gönderimi, kargo/iade
aksiyonu ve fiyat-stok yazımları yedekten sonra zaten gönderilmiş olabilir; worker onları yeniden çalıştırırsa çift fatura ya
da eski stok gider. RUNBOOK-GERI-ALMA bölüm 3, adım 6 ile aynı SQL:

```bash
sudo docker exec marketplacehub-postgres-1 psql -U marketplacehub -d marketplacehub -v ON_ERROR_STOP=1 -c "
  update integration.jobs set \"Status\" = 'MANUAL_REVIEW', \"LastErrorCode\" = 'RESTORE_QUARANTINE',
    \"LeaseTokenHash\" = null, \"LeaseExpiresAt\" = null, \"HeartbeatAt\" = null
  where \"Status\" in ('PENDING', 'LEASED', 'RETRY_SCHEDULED', 'BLOCKED');"
```

## 9. İmajları derleyin ve yığını başlatın (yazmalar kapalı)

Tek komut imajları derler, taze bir set alır (`install-backup-timer.sh` zamanlayıcıları kurar), bekleyen migration'ları
uygular ve api, worker, caddy'yi başlatıp doğrular. **`--disable-external-writes` zorunludur**: pazaryerine ve fatura
sağlayıcısına yazmayı bu çalıştırma için kapatır. Migration provası atlanır (`RAVENCIA_MIGRATION_REHEARSAL=never`):
geri yüklenen veritabanı zaten atılabilir bir kopyadır, migration hata verirse adım 8'i yeniden yapın.

```bash
cd ~/RavenciaEntegrasyon
RAVENCIA_MIGRATION_REHEARSAL=never DEPLOY_REVISION="$(git rev-parse HEAD)" \
  bash deploy/scripts/fast-deploy.sh --disable-external-writes 2>&1 | tee ~/deploy-logs/disaster-deploy.log
```

`Fast deploy completed: <sha>` görülmeli. Caddy sertifikayı ilk açılışta alır; doğrulama bundan önce biterse deploy
"başarısız" görünür (api/worker çalışır, geri alınacak önceki sürüm yoktur). Sertifika alındıktan sonra
(`journalctl CONTAINER_NAME=marketplacehub-caddy-1 --since -10min`) aynı komutu yeniden çalıştırın. Derleme birkaç dakika sürer (aynı Dockerfile'lar; RUNBOOK-GERI-ALMA bölüm 2'de
2 vCPU için ~10 dk yazılı, süre ölçülmedi). Takılırsa: `fast-deploy.sh`'ın hata satırı, `sudo docker logs`, `journalctl`.

## 10. Doğrulama (yazmalar hâlâ kapalı)

```bash
sudo docker ps --format '{{.Names}} {{.Status}}'                           # beş konteyner healthy: api, worker-1, worker-2, caddy, postgres (aşağıdaki not)
curl --resolve panel.ravencia.com:443:127.0.0.1 https://panel.ravencia.com/health/ready
curl -fsS https://panel.ravencia.com/health/live                           # DNS yayıldıktan sonra, dışarıdan
sudo docker exec $(sudo docker ps -q --filter label=com.docker.compose.service=api | head -n 1) printenv FeatureFlags__ExternalWrites   # false
for s in api worker; do for c in $(sudo docker ps -q --filter label=com.docker.compose.service=$s); do
  sudo docker logs "$c" 2>&1 | grep 'Database role check' | tail -n 1; done; done   # connected as marketplacehub_app (not a superuser)
sudo docker exec marketplacehub-postgres-1 psql -U marketplacehub -d marketplacehub -Atc 'select count(*) from public."__EFMigrationsHistory"'
sudo docker exec marketplacehub-postgres-1 psql -U marketplacehub -d marketplacehub -Atc "select \"Status\", \"LastErrorCode\", count(*) from integration.jobs where \"LastErrorCode\" = 'RESTORE_QUARANTINE' group by 1, 2"
sudo systemctl list-timers 'ravencia-*' --no-pager                         # backup, restore-drill, healthwatch, maintenance, wal-basebackup, wal-ship, wal-delta
sudo bash deploy/backup/wal-archive.sh basebackup                          # WAL arşivi yeni makinede boş başlar: ilk taban yedek (RUNBOOK-GERI-ALMA bölüm 9a)
```

Worker sayısını `production.env`'deki `MARKETPLACEHUB_WORKER_REPLICAS` belirler; satır emanetten gelen dosyayla
taşınır. Satır yoksa (adım 5b'nin yazdığı dosyada yoktur) tek worker çalışır ve toplam dört konteyner görünür; ikinci worker
RUNBOOK-GERI-ALMA bölüm 17.

Anahtarlar geri geldi mi: panel anahtarsız da açılır ve "sağlıklı" görünür, bu yüzden ayrıca sorun (yalnız sayı yazar):
`sudo docker exec $(sudo docker ps -q --filter label=com.docker.compose.service=api | head -n 1) dotnet api/MarketplaceHub.Api.dll secrets check`.
`readable` ile `total` eşit olmalı; 0 ise `dp-keys` ya da sertifika yanlıştır (adım 5 ve 8).

Panelde oturum açın (emanet yoksa kurtarma kodları geçersizdir; sahip hesabıyla `identity reset-mfa`, RUNBOOK-OLAY 2.2).
Entegrasyonlar'da bağlantıların durumuna bakın; emanet yoksa kimlik bilgileri okunamaz, her bağlantıya yeniden girilir.
İşlem Takibi'nde `RESTORE_QUARANTINE` kodlu işler karantinadadır: **her birini pazaryeri ve fatura sağlayıcısı panelinde
kontrol edin, yalnız gerçekten gönderilmemiş olanları yeniden çalıştırın.**

## 11. GitHub, CI ve salt okunur erişim

Yeni makineye Deploy'un girebilmesi için (CI-CD-DEPLOY "Anahtarı yenileme / kurulum"). Kendi bilgisayarınızda:

```bash
ssh-keygen -t ed25519 -N "" -C github-actions-ravencia-deploy -f deploy_key
scp deploy_key.pub ubuntu@<yeni-ip>:~/deploy_key.pub
ssh-keyscan -t ed25519 <yeni-ip> > known_hosts_line
gh secret set DEPLOY_HOST --env production --body '<yeni-ip>'
gh secret set DEPLOY_KNOWN_HOSTS --env production < known_hosts_line
gh secret set DEPLOY_SSH_KEY --env production < deploy_key
```

Sunucuda: `bash deploy/scripts/install-ci-deploy.sh "$(cat ~/deploy_key.pub)"` (`deploy` kullanıcısı, sudoers, sshd
`AllowUsers`). `DEPLOY_USER` secret'ı `deploy` olarak kalır; `ALERT_WEBHOOK_URL` repo secret'ı kullanılıyorsa değişmez.
Doğrulama: `gh workflow run deploy.yml --ref main` canlı sürüm için birkaç saniyede "already live" ile biter
(adım 9 `.last-success`'i yazdı); SSH yolu çalışıyor demektir. Sonra yerel `deploy_key*` dosyalarını silin.

Claude'un salt okunur kontrolleri (`/prod-sql`, `/prod-logs`) için yeni makinede:
`bash deploy/scripts/install-readonly-access.sh "$(cat ravencia_ro.pub)"`. Adresi **herkese açık depoya yazmayın** (`CLAUDE.md`,
belge, commit ya da dal adı); kontroller onu şu üç yerden okur, üçünü de güncelleyin (kendi bilgisayarınızda, `known_hosts_line`
yukarıdaki dosyadır):

```bash
gh secret set RAVENCIA_RO_KNOWN_HOSTS --env ship < known_hosts_line                       # yayının canlı denetimi
gh secret set RAVENCIA_RO_KNOWN_HOSTS -R emrekks/ravencia-ozel < known_hosts_line         # proje ve bulut oturumlarının canlı okuması
```

Üçüncüsü özel depo `emrekks/ravencia-ozel` içindeki `ssh-host` dosyasının ilk satırıdır (bilgisayardaki `/prod-logs`, `/prod-sql`,
`ship.sh`). `ravencia_ro` anahtarı da yenilendiyse özel anahtar aynı iki yere `RAVENCIA_RO_SSH_KEY` adıyla yazılır (CI-CD-DEPLOY
"Notlar" ve "Gizli değerler: `ship` environment'ı").

## 12. Zamanlayıcılar, emanet, CrowdSec

Zamanlayıcıları adım 9 kurdu. Sır emaneti eskiden açıksa (yeniden açılmazsa yeni sunucu emanetsiz kalır):

```bash
sudo touch deploy/secrets/secrets_escrow.enabled && bash deploy/scripts/install-backup-timer.sh
sudo systemctl start ravencia-secrets-escrow.service && journalctl -u ravencia-secrets-escrow -n 5          # "refreshed"
sudo systemctl start ravencia-alert@deneme.service && journalctl -u ravencia-alert@deneme.service -n 5     # alarm kanalı
sudo systemctl start ravencia-backup.service && journalctl -u ravencia-backup -n 5                          # "verified"
```

Panelde Admin Paneli › Sunucu › Yedek: "Bağlantıyı Test Et", sonra "Şimdi Gönder" (yeni sunucunun ilk seti Drive'a
çıksın). CrowdSec (simülasyonda kurulur; canlı gibi yürürlüğe almak birkaç sakin günden sonra `--enforce`, CI-CD-DEPLOY "CrowdSec"):
`bash deploy/scripts/install-crowdsec.sh`.
fail2ban'ın sshd hapishanesi `sshd-session` kayıtlarını da dinlemelidir (yeni OpenSSH sürümü kayıtları o süreçle yazar; Debian
varsayılanı yalnız `sshd`'i dinler ve hapishane hiçbir girişi saymaz): `bash deploy/scripts/install-fail2ban-sshd.sh`, ilk başarısız
girişlerden sonra `bash deploy/scripts/install-fail2ban-sshd.sh --check` (CI-CD-DEPLOY "fail2ban").
Aylık tatbikat ve bakım zamanlayıcıları kendiliğinden çalışır ve bitince rapor gönderir.

## 13. Yazmaları açın

Yalnız şunlardan sonra: sağlık yeşil, karantinadaki işler incelendi, kesilmiş faturalar ve pazaryeri durumları yedekten
sonraki zaman için elle karşılaştırıldı (RUNBOOK-GERI-ALMA bölüm 3, adım 7). Sunucuda `production.env`'deki iki anahtarı
`true` yapın ve Compose yapılandırmasını uygulayın:

```bash
sudo sed -i -E 's/^(MARKETPLACEHUB_EXTERNAL_WRITES_ENABLED|MARKETPLACEHUB_INVOICE_MARKETPLACE_DELIVERY_WRITES_ENABLED)=.*/\1=true/' deploy/secrets/production.env
sudo systemctl start ravencia-secrets-escrow.service                       # emanet açıksa: değişen production.env emanete girer
gh workflow run deploy.yml --ref main -f redeploy=true                      # kendi bilgisayarınızdan
```

Yazma anahtarları pazaryeri bağlantısı başına olan ayarlardan ayrıdır; hangi bağlantının otomatik fiyat/stok gönderdiği
panelde yedekle gelen ayardır, açılışta Entegrasyonlar'dan gözden geçirin.

## 14. Temizlik

Eski sunucuyu Hostinger'da silin (adım 0'daki iki-worker riski), geçici dosyaları silin (`~/ravencia-restore`,
`~/deploy_key.pub`, kendi bilgisayarınızdaki açılmış set ve `secrets/` klasörü). Bu belgeyi tatbikatla doğruladıysanız
"Tatbikat ve ölçüm kaydı"na süreleri yazın.

## Tatbikat ve ölçüm kaydı

Gerçek RTO ancak ayrı bir makinede, sahibin özel anahtarıyla yapılan bir tatbikatla bilinir (denetim OPS-005 ve ARC-018;
22 Aralık 2026'da yalnız setin açılması ve veritabanının geri yüklenmesi denendi, aşağıda). Üretimi etkilemeden yapılacak varyant:

1. Geçici bir VPS'te adım 1-4 ve 5 (emanet kolu); DNS'e **dokunmayın** (üretim paneli taşınmasın).
2. Adım 6, ardından yalnız adım 8'in roller, `pg_restore` ve dosya birimi komutları, sonra
   `sudo bash deploy/backup/restore-drill.sh --escrow <set>/extra/escrow/ravencia-secrets.tar.age /dev/shm/anahtar.txt <set> <app imajı>`
   (RUNBOOK-GERI-ALMA bölüm 5, "Emanetle açılış tatbikatı": emanetteki sertifikayla geçici bir yığını açıp API ve Worker
   sağlığını doğrular; anahtar yalnız bu sürede RAM'de durur, sonra `shred -u`).
3. Adım 7, 9, 11 tatbikatta yapılamaz (alan adı üretimde); süreleri parça parça ölçüp toplamı yazın.

| Adım | Süre | Tarih / not |
| --- | --- | --- |
| 1-4 VPS, kullanıcı, Docker, depo | ölçülmedi | |
| 5-6 Drive'dan indirme, açma, emanet, sunucuya alma | açma: `age -d` **1 sn**, `tar` 1 sn, `sha256sum -c` 1 sn; indirme, emanet, sunucuya alma ölçülmedi | 22 Aralık 2026, sahibin bilgisayarı, Docker'sız |
| 8 PostgreSQL geri yükleme ve dosya birimleri | **30 sn** (11 Aralık 2026 00:50 tatbikatı, AYNI sunucuda; ayrıca yerel tatbikat 6 Aralık 2026: 72 sn, izole ortam). Yalnız `pg_restore`: **8 sn** (22 Aralık 2026, sahibin bilgisayarı, Docker'sız; dosya birimleri orada geri yüklenmedi) | 232 migration geri yüklendi; PITR hedefe 20 sn yakınlıkta (11 Aralık). 22 Aralık: 248 migration |
| 9 imaj derleme ve yığın | ölçülmedi | |
| WAL'ın sunucu dışı kopyası (`wal-archive.sh ship`, gecelik Drive setinde `extra/wal/`) | **Düzeltildi (12 Aralık 2026, 19ca90f2c): 12 Aralık 2026 08:45 ve 20:45 UTC koşuları başarılı (20:45'te 9 sn) ve 09:31 UTC Drive seti WAL paketini taşıdı (canlıda salt okunur doğrulandı).** 10 Aralık 20:45 ve 11 Aralık 08:45 UTC çalışmaları düşmüştü (exit 2) | Kök neden `RestrictSUIDSGID=yes` (RUNBOOK-GERI-ALMA bölüm 9a). Paket yedekten ~15 dk önce kesildiğinden felaket kurtarma noktasını setten ileri götürmez (RPO ~24-25 saat: Drive kopyası 18 Aralık 2026'dan beri gecede bir); 15 dk'lık delta akışı o gün kapalıydı, 21 Aralık 2026'dan beri AÇIK ("Neyin kaybolduğunu bil" madde 6); artıklarla geri dönüş henüz denenmedi |
| 7, 11 DNS yayılması, GitHub secret'ları | ölçülmedi | |
| **Toplam (RTO)** | **ölçülmedi** (parçaların toplamı yok: 1-4, 7, 9, 11 ölçülmedi, 5-6 ve 8 yalnız kısmen) | |

**11 Aralık 2026 00:50 tatbikatı (ölçüm kaydı).** Ölçülen, AYNI sunucuda: geri yükleme 30 sn; 232 migration geri yüklendi; API ve
Worker sağlıklı döndü; PITR (zamana geri dönüş) geri yüklenen durumu hedef zamana 20 sn yakınlıkta verdi; Google Drive'daki
yedek kaydının denetimi geçti. **Ölçülmeyen:** başka bir makinede Drive'dan indirme + şifre çözme + kurulum (adım 1-6, 9);
bu, sahibin özel anahtarıyla yapılacak tatbikatı bekliyor, o zamana dek ölçülmüş bir RTO ve "yeni makinede açılır" iddiası yoktur.
Aynı sunucudaki 30 sn bir felaket süresi değildir.

**22 Aralık 2026 02:05-02:20 İstanbul tatbikatı (21 Aralık 23:05-23:20 UTC; ölçüm kaydı; sahibin bilgisayarı, Docker'sız).**
`ravencia-backup.service` elle başlatıldı: set `20261221T225322Z`, birim doğruladı. Sahip **Şimdi Gönder** ile Drive'a yolladı ve
`20261221T225322Z.tar.age` dosyasını (1.054.284.792 bayt) kendi Windows bilgisayarına indirdi. Sahibin age özel anahtarı
dosyasından okundu (kopyalanmadı, ekrana yazılmadı): başlık `age-encryption.org/v1`, `age -d` 1 sn. Arşivde 6 normal dosya ve
1 dizin: `manifest.json`, `database.dump` (177.248.406 bayt), `private-volumes.tar.gz` (219.913.683 bayt),
`media-archive.manifest` (0 bayt), `SHA256SUMS`, `extra/wal/wal-archive.tar.age` (656.851.720 bayt); açma 1 sn;
`sha256sum -c SHA256SUMS` 4/4 OK (1 sn). Atılacak yerel PostgreSQL 18.4 kümesine (döküm 18.7 ile alınmış) önce
`deploy/backup/restore-roles.sql`, ardından `pg_restore --exit-on-error --no-owner -j 4`: çıkış 0, 8 sn, veritabanı 1.043 MB.
Aynı anda canlıyla salt okunur SQL karşılaştırması: 248 migration (sonuncusu `20261221201623_AddJobLookupIndexes`), 168 tablo,
ürün, varyant, sipariş, teklif ve listeleme varyantı sayıları, stok toplamı ve satış fiyatı toplamı birebir aynı; iş sayısında
canlıda 70 fazla (yedekten sonra oluşan işler). `private-volumes.tar.gz` içinde `files` (509 kayıt) ve `dp-keys` (6 kayıt)
listelendi, bir uygulamaya açılmadı. Açılmış dosyalar ve geçici küme sonra silindi.
**Denenmeyen:** geri yüklenen Data Protection anahtar halkasıyla API ve Worker'ı başlatmak (o bilgisayarda Docker yok); WAL'ı
oynatmak (`extra/wal/wal-archive.tar.age` ve Drive'daki `wal-delta` klasörü; sahibin anahtarıyla `offsite-drill.sh pitr`); sır
emaneti (hâlâ kapalı); yeni sunucuda yeniden kurma süresi (adım 1-4, 7, 9, 11); indirme süresi (ölçülmedi). WAL oynatma
denenmediği için kurtarma noktası yine son Drive setidir.
