# Geri Alma Runbook'u

Bir deploy sonrası panel bozulduğunda ne yapılacağı. Komutlar sunucuda, `~/RavenciaEntegrasyon`
kökünden çalıştırılır. Genel deploy akışı: [CI-CD-DEPLOY.md](CI-CD-DEPLOY.md). Güvenlik olayı
(sızıntı, yetkisiz erişim) şüphesinde önce [RUNBOOK-OLAY.md](RUNBOOK-OLAY.md). **Sunucunun kendisi kayıpsa** (disk,
VPS, hesap) bu belge yetmez: [RUNBOOK-FELAKET.md](RUNBOOK-FELAKET.md) yeni makineye sıfırdan kurulumu uçtan uca anlatır.

## 0. Önce karar: yalnız kod mu, veritabanı da mı?

| Belirti | Yapılacak |
| --- | --- |
| Yeni sürümde hata var, veriler doğru (ekran çöküyor, bir uç 500 veriyor, iş kuyruğu takılıyor) | **Yalnız kodu geri al** (bölüm 2). Veri kaybı yok. |
| Hata küçük ve nedeni belli | Geri almak yerine **ileri düzelt**: düzeltmeyi `main`'e push et; Validate → Deploy olağan yoldan gider. |
| Migration yarıda kaldı / deploy "Database migration did not complete" ile durdu | Eski konteynerler hâlâ çalışıyor (deploy migration bitmeden onları değiştirmez). Panel çalışıyorsa acil iş yok: migration logunu incele, ileri düzelt. |
| Deploy "Migration rehearsal failed … production was not migrated" ile durdu | Canlıya hiçbir şey olmadı; eski sürüm çalışıyor, `.hold` yok. Neden geçiciyse `gh workflow run deploy.yml --ref main` aynı sha'yı yeniden dener; migration hatalıysa ileri düzelt ([CI-CD-DEPLOY.md](CI-CD-DEPLOY.md) "Migration provası"). |
| Deploy "Migration rehearsal is needed … production was not migrated" ile durdu | Canlıya hiçbir şey olmadı. Migration ya da veri onarımı değişti (ya da çalışan sürüm bilinmiyor) ama kök disk %80'in üstünde ya da doluluğu okunamadı (iletide `?%`), bu yüzden prova yapılamadı. Önce neyin yer tuttuğuna bak (`df -h /`, `sudo docker system df`), yer aç, sonra `gh workflow run deploy.yml --ref main` ([CI-CD-DEPLOY.md](CI-CD-DEPLOY.md) "Migration provası"). |
| Yeni migration veriyi **bozdu ya da sildi** (yanlış UPDATE/DELETE, kolon düşürüldü, veri dönüşümü hatalı) | **Veritabanını geri yükle** (bölüm 3). Yedekten sonraki tüm yazmalar kaybolur — son çare. |
| Eski kod yeni şemayla çalışamıyor (kolon adı değişti, NOT NULL kolon eklendi) | Kod geri alma tek başına yetmez: ya ileri düzelt ya da bölüm 3. |
| `20261127170948_ProductFamilyRestrict` (kart→model bağı `ON DELETE RESTRICT`, KATALOG-14 D5 B1 incelemesi) kilit zaman aşımıyla durdu ya da yarıda kaldı | Veri değişmedi. Her adım yeniden çalışabilir: `gh workflow run deploy.yml --ref main` tamamlar. Yarıda kalırsa eski `SET NULL` bağın yanında `FK_products_product_models_TenantId_FamilyId_restrict` adlı geçici bağ kalabilir; zararsızdır (kartı olan modeli ikisi de silmez). Kod geri alınırsa şema kalabilir: önceki sürüm kartı olan modeli zaten silmez; tek fark, eşzamanlı yarışta not_null_violation yerine restrict_violation almasıdır. Şemayı da geri çevirmek gerekirse migration'ın `Down`'ı aynı üç adımla `SET NULL ("FamilyId")`'e döner. |
| `20261127111010_ProductFamilyRequired` (kartta `FamilyId` NOT NULL, KATALOG-14 D5 B1) "modeli olmayan N ürün kartı var" diye durdu ya da yarıda kaldı | Veri değişmedi, geri yükleme gerekmez. Modelsiz kart yalnız B1 aşama 1'den eski kodla yazılmış olabilir; Worker açılış geçişi / gece taraması onları kendi modellerine bağlar, sonra `gh workflow run deploy.yml --ref main` migration'ı yeniden dener (her adım yeniden çalışabilir). Kalan `CK_products_FamilyId_NotNull` zararsızdır, yalnız NULL eklemeyi reddeder; yeniden çalıştırma onu doğrulayıp düşürür. Aşama 1'den **eski** bir koda dönülecekse önce şemayı geri çevir: `ALTER TABLE catalog.products ALTER COLUMN "FamilyId" DROP NOT NULL;` (migration'ın `Down`'ı; satır değişmez, model bağına dokunulmadı). |

Kural: **veri doğruysa veritabanına dokunma.** DB geri yüklemesi; yedekten sonra gelen siparişleri,
kesilen faturaları, webhook'ları ve pazaryerine yapılan yazmaların izini siler. Pazaryeri tarafındaki
değişiklikler (gönderilen fatura, onaylanan paket) geri alınmaz; DB onları "yapılmamış" sanır.

## 1. Durumu gör

```bash
tail -n 5 ~/deploy-logs/releases.tsv          # zaman, tür, SHA, imajlar
cat ~/deploy-logs/.last-success               # son doğrulanmış deploy
ls -t ~/deploy-logs/deploy-*.log | head -3    # son deploy logları
sudo docker image ls 'marketplacehub-*'       # mevcut ve N-1 manual-* imajları
journalctl CONTAINER_NAME=marketplacehub-api-1 + COM_DOCKER_COMPOSE_SERVICE=api --since -30min
journalctl CONTAINER_NAME=marketplacehub-worker-1 CONTAINER_NAME=marketplacehub-worker-2 --since -30min
curl --resolve panel.ravencia.com:443:127.0.0.1 https://panel.ravencia.com/health/ready
curl --resolve panel.ravencia.com:443:127.0.0.1 https://panel.ravencia.com/health/queues
```

## 2. Yalnız kodu geri al (`rollback.sh`)

```bash
bash deploy/scripts/rollback.sh <önceki-sürümün-SHA'sı>     # 12+ karakter, ör. releases.tsv'den
```

Betik önce yayın kilidini alır (`~/deploy-logs/.lock`): süren bir deploy ya da aylık bakım varsa bunu yazıp bitmesini bekler
(en çok 1 saat, `RAVENCIA_ROLLBACK_LOCK_WAIT_SECONDS`; dolarsa hiçbir şey değiştirmeden çıkış 75), o sırada gelen deploy da onu
bekler. Elle çalıştırılan `fast-deploy.sh` ve `deploy.sh` de aynı kilidi alır (`lib.sh` `take_deploy_lock`). Betiği `sudo`'suz, `ubuntu` olarak
çalıştırın: `sudo` ile başka bir kilit ve başka bir `.hold` kullanılırdı, bu yüzden betik durur (çıkış 2). Deploy gerçekten asılı kaldıysa (en yeni `~/deploy-logs/deploy-*.log` ilerlemiyor) betik kilidi zorla almaz, süre
dolunca 75 ile çıkar; beklemeden ilerlemek için kilidi tutan süreçleri bulun (`sudo fuser -v ~/deploy-logs/.lock`; `fuser` kurulu değilse
`sudo find /proc/[0-9]*/fd -lname '*/deploy-logs/.lock' 2>/dev/null`, yoldaki sayı süreç numarasıdır; kilit,
`fast-deploy.sh` ve başlattığı komutların hepsi bitince bırakılır), log'da migration'ın sürmediğini görün, o süreçleri `kill` ile
sonlandırıp betiği yeniden çalıştırın. Tutan aylık bakımsa (paket güncellemesi) sonlandırmayın, bekleyin. Sonra:

1. SHA'nın checkout edilmiş `main` geçmişinde olduğunu doğrular.
2. O sürümden bu yana `src/MarketplaceHub.Infrastructure/Persistence/Migrations` değiştiyse **durur**.
   Yeni migration'lar yalnızca ekleyici ise (yeni tablo, nullable kolon, index) eski kod sorunsuz
   çalışır → `--allow-schema-drift` ile tekrar çalıştır. Kolon silme/yeniden adlandırma, NOT NULL
   ekleme gibi değişikliklerde eski kod hata verir → ileri düzelt ya da bölüm 3.
   Var olan bir kolon boş bırakılabilir yapıldıysa da eski kod boş satırı okuyamaz: `inventory.channel_offers."VatRate"` tek bir
   boş satır tutuyorsa `20261223171433_MakeChannelOfferVatNullable` öncesi koda **dönülmez** (teklif listesi ve fiyat-stok
   gönderimi düşer), ileri düzeltilir. Önce say, sonuç 0 değilse dönme:
   `SELECT count(*) FROM inventory.channel_offers WHERE "VatRate" IS NULL`
   Migration'la koşan bir C# veri onarımı değiştiyse durmaz, `::warning::` yazar: onarımın yazdığı veri kod geri alınınca geri dönmez;
   yanlışsa ileri düzelt ya da bölüm 3. Aynısı otomatik geri almada da geçerlidir.
3. `marketplacehub-{app,edge}:manual-<sha12>` imajlarını kullanır. Sunucuda `releases.tsv`'nin son üç sürümünün
   imajı tutulur (çalışan, bir önceki ve ondan önceki; `fast-deploy.sh`, `lib.sh` `recent_release_images`, denetim
   OPS-007); daha eskisi için `--build` (yalnız eksik imajı o commit'in `git archive` çıktısından derler, checkout'a dokunmaz; ikisi birden 2 vCPU'da
   ~10 dk). Aradaki sürümler yalnız web ise uygulama imajı derlenmez, çalışan imaj o sürümün etiketini de alır. Otomatik geri alma yalnız bir öncekine döner.
4. Taze, doğrulanmış bir yedek alır (veritabanı kapalıysa `--skip-backup`).
5. `api`, `worker`, `caddy`'yi eski imajla yeniden yaratır — **migration çalıştırmaz** (`--no-deps`). Aradaki sürümler
   yalnız web ise (api ve worker zaten o imajı çalıştırıyorsa) yalnız `caddy` değişir, api ve worker durmaz;
   biri sağlıklı değilse ikisi de yeniden yaratılır.
6. Readiness, Worker sağlığı ve ön yüzü doğrular; `releases.tsv`'ye `rollback` satırı yazar,
   `.last-success`'i geri alınan SHA'ya çeker ve önceki HEAD'i `~/deploy-logs/.hold`'a yazar.

**`.hold` neden önemli**: Zamanlanmış sabah deploy'u 27 Ekim 2026'da kaldırıldı, ama elle başlatılan Deploy son
yeşil SHA'yı yeniden dener ve `main`'e gelen her push deploy edilir. `.hold`
dosyası, geri alınan sürümün (ve atalarının) otomatik olarak geri gelmesini engeller. `main`'e yeni bir
commit (düzeltme) geldiğinde o commit normal şekilde deploy olur ve `.hold` kalkar. Bozuk sürümü bilerek
yeniden açmak için: `rm ~/deploy-logs/.hold` ve Actions → Deploy → Run workflow (`redeploy` işaretli).

**Otomatik geri alma**: `fast-deploy.sh` yeni sürüm ayağa kalkmazsa ya da `verify_stack` (readiness,
Worker sağlığı, ön yüz) başarısız olursa, yukarıdaki betiği kendisi `rollback.sh <önceki-sha12>
--skip-backup` ile çalıştırır — yalnız şu durumlarda: önceki sürüm sunucuda tutulan bir
`manual-<sha12>` app+edge çiftidir, aradaki commit'lerde migration klasörü **değişmemiştir** ve deploy
`production.env`'in yazma ayarlarıyla çalışmıştır. Yedek, migration'dan dakikalar önce alındığı ve şema
değişmediği için atlanır. Sonuç `send-alert.sh` ile bildirilir; deploy her durumda başarısız (çıkış 1)
sayılır ve geri alınan SHA `.hold`'a yazılır. Şema değiştiyse otomatik geri alma yapılmaz, alarm gider;
karar bu belgeye göre elle verilir. Kapatmak için: `RAVENCIA_AUTO_ROLLBACK=false`.
Tam deploy'da yeni API kopyası sağlıklı olmazsa (bölüm 10) eski API, worker ve Caddy hiç değişmemiştir: eski sürüm
hizmettedir, yalnız şema yenidir. Otomatik geri alma o durumda değişen bir şey bulmaz; migration değiştiyse de stack
olduğu gibi kalır ve alarm gider.

**GitHub'dan gelen yayın hatası e-postası** (21 Aralık 2026, CI-CD-DEPLOY "Yayın hatası alarmı"): Deploy iş akışı SSH
bağlandıktan sonra kırmızı olursa panelin alarm e-postası tür+sha başına bir kez gelir. Konu `[Ravencia] Yayın BAŞARISIZ:
<sha12>` ise sunucudaki dağıtım hatayla bitmiştir: `~/deploy-logs/deploy-*-<sha12>.log`'a bakın, sonra yukarıdaki kurallarla
ileri düzeltme ya da geri alma. `Yayın doğrulaması BAŞARISIZ` ise dağıtım bitti ama dışarıdan `/health/live` geçmedi:
önce `/prod-logs status` ve Caddy/API günlükleri (RUNBOOK-OLAY). E-postadaki bağlantı GitHub koşusunu açar. Gönderim
kaydı sunucuda `~/deploy-logs/alerts.log`. SSH hiç bağlanamadıysa bu e-posta gelmez; o durumu GitHub'ın kendi e-postası
duyurur ve sunucuda hiçbir şey çalışmamıştır.

Not: Çalışma ağacı (git checkout) geri alınan sürümde kalmaz, son çekilen commit'te kalır; bu
bilinçlidir — sonraki düzeltme commit'i fast-forward ile gelir.

### 2a. Kuyruk Faz 1A anahtarları (işlerin ne zaman oluştuğu)

Faz 1A (27 Kas 2026) yalnız işlerin ne zaman oluştuğunu değiştirir; her davranış bir anahtarla kapatılır,
kapalı hali eski davranışın aynısıdır. Değerler `src/MarketplaceHub.Worker/appsettings.json` içinde
`Worker` altında açıkça yazılıdır. Üretim compose dosyası bunları ortam değişkeni olarak geçirmez (ve
o dosya bunun için değiştirilmez), yani **sunucuda deploy'suz kapatma yoktur**: değeri `false` yapıp
commit edin ve normal yayınlayın (`ship`). Worker yeni sürümle açılınca geçerli olur. Kod geri almak
gerekirse yukarıdaki `rollback.sh` de olur; veritabanı değişikliği yoktur.

| Anahtar | Açıkken | Kapatınca |
|---|---|---|
| `ReferenceReads:OneAtATime` | Bağlantının kategori ve marka listesi sırayla, kiracıda tek referans okuması | Bütün bayat listeler aynı geçişte |
| `ReferenceReads:Spread` (+ `WindowStartHour` 6, `WindowHours` 4) | Her bağlantının günlük referans okuması 06:00–10:00 İstanbul içinde kendi sabit dakikasında | Öğleden sonra günlük penceresi (14:00–17:00) |
| `StartupSpread:Enabled` (+ `Seconds` 180) | Worker açılışında vadesi gelmiş arka plan okumaları 3 dk'ya yayılır | Hepsi aynı anda |
| `HoldPollsWhileFailing:Enabled` | Zamanlanmış bir okuma pazaryeri kesintisiyle tekrar beklerken o bağlantıya yeni arka plan okuması açılmaz | Açılır (eski davranış) |
| `JobFailureAlerts:Enabled` | Ölü / incelemedeki / bir gündür engelli iş zile düşer (günde en çok 30 + bir özet; fatura kesimi ve fatura durumu işleri bundan ayrı en çok 10 + bir özet) | Uyarı yazılmaz |

### 2b. Şerit modeli: esnek, dağıtıcı, eski (Kuyruk Faz 2)

`Worker:LaneModel` hangi şerit modelinin çalıştığını seçer; değer **iki dosyada aynı** yazılıdır:
`src/MarketplaceHub.Worker/appsettings.json` (worker'ın çalıştırdığı model) ve `src/MarketplaceHub.Api/appsettings.json`
(Kuyruk ve Kota sayfasının hangi şeritleri gösterdiği). Bir test ikisinin aynı olmasını ister. Compose dosyası bu değeri
geçirmez; her geçiş bir yayındır (iki dosyada değeri değiştir, commit et, `ship`). Veritabanı değişikliği yoktur.

| Değer | Ne çalışır | Ne zaman |
|---|---|---|
| `flexible` | Önceki 11 şerit, 20 slot tek havuzda, şerit başına ödünç döngüleri (`LaneSlotPool`) | Dağıtıcıdan geri dönüş |
| `dispatcher` | Tek dağıtıcı, iş türüne göre 11 şerit (Kullanıcı, Webhook, Pazaryerine Yazma, Elle Başlatılan Okuma, Sipariş Okuma, Durum Taraması, İade, Toplu İşler, Katalog, Arka Plan, İlk Çekim), mağaza başına sınır | Varsayılan (geçiş: 28 Kas 2026) |
| `legacy` | Her şerit yalnız kendi slotlarında | İkinci geri dönüş |

Dağıtıcıdan geri dönmek: iki dosyada `flexible` yazıp yayınla. Worker yeniden açılınca bekleyen işler kaybolmaz (kuyruk
veritabanında); açık dağıtıcı şeridi uyarıları ilk değerlendirmede kendiliğinden kapanır. Dağıtıcı ayarları
(`Worker:Dispatcher:Reserved:<şerit>`, `Share:<şerit>`, `ConnectionCap`, `CappedLanes`, `SafetyTickSeconds`,
`LeaseTimeoutSeconds`, `DeferStatusScans`) yalnız `dispatcher` ile okunur; ayrıntı `docs/ISLEYIS-KILAVUZU.md` (İşlem Takibi › Şerit
modeli ve dağıtıcı).

Geçiş kontrol listesi, salt okunur doğrulama sorguları ve sayıyla yazılmış geri dönüş eşikleri:
`docs/RUNBOOK-KUYRUK-DAGITICI.md`.

## 3. Veritabanını geri yükle (son çare)

Yedekler `marketplacehub_backup_staging` volume'ündedir (`<UTC zaman damgası>/database.dump`,
`private-volumes.tar.gz`, `SHA256SUMS`). Her deploy ve geri alma öncesinde taze set alınır; saklama:
son 72 saatin en yeni 5 seti + son 7 günün her yarım gününün en yeni seti + daha eski 4 haftanın ve bitmiş son 6 ayın
her birinin en yeni seti; en yeni set her durumda kalır (`deploy/backup/backup.sh`, `BACKUP_KEEP_*`). Disk
%85'i geçecekse önce en eski haftalık setler, yetmezse ayların setleri silinir — yani bir haftadan eski bir noktaya dönüş her zaman garanti değildir.
Drive kopyasının en son yüklediği set bunların hiçbirinde silinmez: deploy betikleri adını worker'ın yükleme kaydından
okuyup yedek konteynerine `BACKUP_PROTECT_SETS` olarak verir; aylık Drive kayıt denetimi o seti yerelde arar. Bir gün
çok deploy olsa da set yerinde kalır; sonraki Drive yüklemesinde koruma yeni sete geçer.

1. **Hangi set?** Bozan deploy'un hemen öncesindeki set: `releases.tsv`'deki deploy zamanından hemen
   önceki zaman damgası (deploy logunda "Backup set created at /backup/<set>" satırı).
   ```bash
   sudo docker run --rm -v marketplacehub_backup_staging:/b:ro alpine ls -1 /b
   ```
2. **Önce tatbikat**: seti izole ortamda dene (üretime dokunmaz):
   ```bash
   sudo bash deploy/backup/restore-drill.sh <set> "$(sudo docker inspect --format '{{.Image}}' $(sudo docker ps -q --filter label=com.docker.compose.service=api | head -n 1))" deploy/secrets
   ```
3. **Yazmaları durdur** ve kodu da setle uyumlu sürüme al (eski şemayı bekleyen kod):
   ```bash
   bash deploy/scripts/rollback.sh <setle-uyumlu-SHA> --allow-schema-drift --skip-backup
   sudo docker stop $(sudo docker ps -q --filter label=com.docker.compose.service=worker) $(sudo docker ps -q --filter label=com.docker.compose.service=api)
   ```
4. **Mevcut durumun yedeğini al** (geri dönüş için; adli inceleme için de gerekir):
   ```bash
   sudo docker exec marketplacehub-postgres-1 sh -c 'pg_dump -U marketplacehub -Fc marketplacehub' > ~/pre-restore-$(date -u +%Y%m%dT%H%M%SZ).dump
   ```
5. **Geri yükle** (veritabanını bırakıp yeniden oluşturur):
   ```bash
   SET=<set>
   sudo docker exec marketplacehub-postgres-1 psql -U marketplacehub -d postgres -v ON_ERROR_STOP=1 \
     -c "select pg_terminate_backend(pid) from pg_stat_activity where datname='marketplacehub' and pid<>pg_backend_pid();" \
     -c "drop database marketplacehub;" -c "create database marketplacehub owner marketplacehub;"
   sudo docker run --rm --network marketplacehub_backend -v marketplacehub_backup_staging:/backup:ro \
     -e PGHOST=postgres -e PGUSER=marketplacehub -e PGDATABASE=marketplacehub \
     -e PGPASSWORD="$(sudo cat deploy/secrets/postgres_password.txt)" \
     postgres:18.7@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328 \
     pg_restore --exit-on-error --no-owner --dbname=marketplacehub "/backup/$SET/database.dump"
   ```
   Dosya/anahtar volume'leri (`app_files`, `dp_keys`) gerekiyorsa `private-volumes.tar.gz`'den aynı
   şekilde açılır; Data Protection anahtarları değişmediyse dokunmayın. **Görsel arşivi** (bölüm 3a) bu tar'da
   değildir: `app_files` açıldıktan sonra ayrıca geri getirilir.
   Uygulama rollerine geçildiyse (bölüm 7) `--no-owner` geri yükleme nesneleri yine `marketplacehub`'a yazar:
   API'yi başlatmadan önce `bash deploy/scripts/install-app-db-roles.sh --apply` sahipliği ve yetkileri yeniden kurar
   (parolalar `deploy/secrets/` içindeki dosyalardan korunur).
6. **Bekleyen işleri karantinaya al** (worker'ı başlatmadan önce, zorunlu). Yedek alındığı anda kuyrukta
   bekleyen ya da çalışan işler arasında fatura gönderimi, kargo/iade aksiyonu ve fiyat-stok yazımı
   olabilir. Bunlar yedekten sonra zaten gönderilmiş olabilir; worker onları yeniden çalıştırırsa
   çift fatura veya pazaryerine eski stok yazılır. Hepsini manuel incelemeye çek:
   ```bash
   sudo docker exec marketplacehub-postgres-1 psql -U marketplacehub -d marketplacehub -v ON_ERROR_STOP=1 -c "
     update integration.jobs set \"Status\" = 'MANUAL_REVIEW', \"LastErrorCode\" = 'RESTORE_QUARANTINE',
       \"LeaseTokenHash\" = null, \"LeaseExpiresAt\" = null, \"HeartbeatAt\" = null
     where \"Status\" in ('PENDING', 'LEASED', 'RETRY_SCHEDULED', 'BLOCKED');"
   ```
   Zamanlanmış okumalar (sipariş, iade, soru) worker açılınca kendiliğinden yeniden kuyruğa girer;
   karantina onları etkilemez. Karantinadaki yazma işleri İşlem Takibi'nde `RESTORE_QUARANTINE` koduyla
   görünür: her birini pazaryeri ve fatura sağlayıcısı panelinde kontrol et, yalnız **gerçekten
   gönderilmemiş** olanları yeniden çalıştır.
7. **Başlat ve doğrula**: `sudo docker start $(sudo docker ps -aq --filter label=com.docker.compose.service=api) $(sudo docker ps -aq --filter label=com.docker.compose.service=worker)`, sonra bölüm 1'deki
   kontroller. Yedek ile şimdi arasındaki pazaryeri siparişleri sonraki senkronda yeniden çekilir;
   kesilmiş faturalar ve pazaryerine gönderilmiş durumlar **elle** karşılaştırılmalıdır.

### 3a. Görsel arşivi yedekte (ürün görsellerinin asılları)

Görsel arşivi (`ProductMediaArchive`, `app_files` içinde `<tenant>/media-archive/<asset>-<sha256>.<ext>`) her setin
`private-volumes.tar.gz`'ine **girmez**: dosyalar hiç değişmediği için (adı baytlarının özetini taşır) setlerin yanında
`marketplacehub_backup_staging` volume'ünde `media-archive/` deposunda **bir kez** tutulur. Her set, kendisine ait
görselleri `media-archive.manifest` dosyasında listeler (`<sha256>  <boyut>  <yol>`, `SHA256SUMS` kapsamında). Depodaki
bir dosya ancak hiçbir saklanan set onu listelemiyor ve `app_files`'ta da yoksa silinir; bir setin listesi `SHA256SUMS`'ını
tutmuyorsa hiçbir dosya silinmez. Bozuk bir görsel depoya hiç yazılmaz ve depodaki sağlam kopyanın üstüne yazılmaz; her
yedek deponun bir dilimini (300 dosya) baştan sona okur, bozuk kopyayı `app_files`'taki sağlam dosyadan yeniler. Görsel
kısmındaki hiçbir sorun yedeği başarısız yapmaz: `MEDIA_ARCHIVE_WARNING:` satırı olarak yazılır ve disk uyarısı gibi
operatöre alarm gider (yedek başına bir alarm, aylık tatbikatta da). Disk sınırı (`BACKUP_DISK_LIMIT_PERCENT`) aşılacaksa
yeni görseller o sefer kopyalanmaz. Bu düzenden önce yazılmış setlerde manifest yoktur; onlar eskisi gibi açılır.

- **Sunucudaki setten geri getirme** (`app_files` açıldıktan sonra; dosya dosya doğrular, eksik ya da bozuk her dosyayı
  `MEDIA_RESTORE_MISSING` / `MEDIA_RESTORE_CORRUPT` satırında adıyla yazar, veritabanı geri yüklemesini asla durdurmaz;
  yeniden çalıştırmak güvenlidir):
  ```bash
  sudo docker run --rm -v marketplacehub_backup_staging:/backup:ro -v marketplacehub_app_files:/files \
    -v "$PWD/deploy/backup/media-archive-restore.sh:/r.sh:ro" \
    postgres:18.7@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328 \
    sh -c "sh /r.sh /backup/$SET /backup/media-archive /files && chown -R 1654:1654 /files"
  ```
  Eksik/bozuk görselleri arşiv işi kaynağından yeniden okur (açıksa).
- **Drive'dan geri getirme:** her görsel Drive'da yedek klasörünün `media-archive` alt klasöründe ayrı, şifreli bir nesnedir:
  `media-archive__<tenant>__<asset>-<sha256>.<ext>.age` (Drive kopyası önce seti, sonra yeni görselleri gönderir; ilk
  tam gönderim birkaç çalışmaya yayılır). Setin `.tar.age`'ini çözüp açtıktan sonra görselleri indirip çözün ve
  `<depo>/<tenant>/media-archive/<dosya>` düzenine koyun, sonra yukarıdaki betiği o depoyla çalıştırın:
  ```bash
  for f in media-archive__*.age; do n="${f#media-archive__}"; n="${n%.age}"; t="${n%%__*}"; d="depo/$t/media-archive"
    mkdir -p "$d" && age -d -i anahtar.txt -o "$d/${n#*__}" "$f"; done
  sh deploy/backup/media-archive-restore.sh <çözülmüş-set> depo <files-dizini>
  ```
- **Tatbikat:** `restore-drill.sh` görselleri depodan geri getirir ve sonucu tek satırda verir (`Media archive restore:
  ... missing=0 corrupt=0`); eksik bir görsel tatbikatı başarısız saymaz, satırda görünür. `offsite-drill.sh restore`
  yalnız seti çözer; Drive'daki görsel nesneleri onun kapsamında değildir (yukarıdaki elle adım). Bu düzenin geldiği
  deploy sırasında eski worker'ın gönderdiği bir kopyada `media-archive.manifest` yoksa drill bunu yazar, öbür dosyaları
  denetler ve geçer.
- **Gönderilemeyen görsel:** setin kopyası başarılı sayılır; son hata Admin Paneli › Sunucu › Yedek'te "Ürün görselleri
  Drive'a gönderilemedi" satırında yazar ve sorunsuz geçen ilk gönderimde kalkar (`OffsiteBackupCopier.cs` › `SyncMediaAsync`).
- **Saklama (Drive):** setin manifestinde artık olmayan bir görsel nesnesi, onu listeleyebilecek bütün set kopyaları Drive
  saklamasıyla silinene kadar kalır (Admin Paneli › Sunucu › Yedek'in gün/ay ayarı); sonra silinir.

### 3b. Tek firmanın verisini geri getir

Bir çalışma alanının (kiracı) verisi zarar gördüyse öteki firmalar çalışırken yalnız onunki yedekten geri yazılır (`deploy/backup/extract-tenant.sh`). Kurulumun kendi çalışma alanında kullanılamaz, onun yolu bölüm 3'tür. Sunucuda çalışır ve canlıya yazar:
`apply` ve `files` adımları sahibin onayıyla çalıştırılır.

1. **Firmayı kapat:** Admin Paneli › Firmalar › Yönet. Kapalı değilse yazma adımları reddeder.
2. **Yeni bir yedek al** (`sudo bash deploy/scripts/daily-backup.sh`; şimdiki hale dönmenin tek yolu), sonra zarardan önceki seti yan veritabanına aç. Set, çalışan sürümün şemasına yükseltilir; dışarı çıkışı olmayan bir ağda durur, API ve Worker açılmaz:
   ```bash
   sudo bash deploy/backup/restore-drill.sh --keep-open <set> "$(sudo docker inspect --format '{{.Image}}' $(sudo docker ps -q --filter label=com.docker.compose.service=api | head -n 1))" deploy/secrets
   ```
3. **Farkı say** (hiçbir şey yazmaz). Her tablo için eksik, değişmiş ve yedekten sonra gelen satır sayısını verir; listelenmeyen tablo aynıdır:
   ```bash
   sudo bash deploy/backup/extract-tenant.sh report <set> <firma kodu>
   ```
4. **Yalnız zarar gören tabloları geri yaz**, tek işlemde. Yedekten sonra gelen satırlar kalır. Bağlı olduğu satırı eksik kalan tablo varsa hiçbir şey yazılmaz ve eksik tablonun adı söylenir. Yalnız silinen satırlar dönecekse sona `--only-missing` eklenir:
   ```bash
   sudo bash deploy/backup/extract-tenant.sh apply <set> <firma kodu> sales.orders,sales.order_lines
   sudo bash deploy/backup/extract-tenant.sh files <set> <firma kodu>     # yalnız eksik dosyalar
   ```
5. **Yan veritabanını kaldır:** `sudo bash deploy/backup/restore-drill.sh --discard <set>`
6. **Firmayı yeniden aç** (Admin Paneli). Geri yazılan mağaza pasif durur; açılış mağazaları sınar, siparişleri ve iadeleri pazaryerinden okur, gönderimi ondan sonra bırakır. Stoğu pazaryerinden okumaz, panelin sayısını gönderir. Bu yüzden ürün,
   stok, fiyat ya da mağaza bölümünden (`catalog`, `inventory`, `integration`) bir tablo geri yazıldıysa **otomatik fiyat-stok gönderimi kapalı kalır** (`apply` söyler): geri gelen stok yedek günündedir, sonraki satışlar ondan düşülmemiştir. Firma stoğunu ve fiyatını gözden geçirir,
   sonra Entegrasyonlar › mağaza › Pazaryerine Yazma'dan açar. Mağaza ya da ayar tablosu geri yazıldıysa öteki yazma anahtarları (dış yazma, kargo, iade) yedekteki hâline dönmüştür. Yedekten sonra iptal edilmiş bir fatura geri geldiyse panelde onaylı görünür; açmadan önce bak.

**Kalıcı olarak silinmiş firma** da aynı adımlarla döner: `report` bütün tablolarını eksik gösterir, `apply` ile hepsi ve `iam.users`, `iam.user_security`, `iam.tenant_memberships` geri yazılır, `files` dosyalarını getirir. `apply` silinmiş işaretini kaldırır, firma yeniden kapalı görünür ve
açılabilir. Silinmeyi bekleyen ya da silinmekte olan firmaya `apply` yazmaz. Silmeden önceki set, silmenin başladığı an sunucuda olan yedektir; saklama süresi bitince geri dönüş de biter. Pazaryerindeki webhook kayıtları silindiği için mağazada yeniden açılır.

Hangi tablonun firmaya ait olduğu ve nasıl geri yazıldığı `deploy/backup/tenant-tables.txt` dosyasındadır (`TenantTablesFilePostgreSqlTests` veritabanıyla karşılaştırır). **Hiç yazılmayanlar:** işler ve denemeleri, iç olaylar, gelen bildirimler, pazaryerine gönderim
kayıtları, oturumlar, davetler ve telefonlar: eski bir iş uyanıp eski fiyatı, stoğu ya da faturayı gönderebilir. **Faturalar, kullanıcılar ve denetim kaydı** yalnız eksik satır kazanır, var olan satırları değişmez.

## 4. Sağlıksız API (elle müdahale)

`ravencia-healthwatch` iki ardışık kontrolde `unhealthy` kalan API'yi (PostgreSQL sağlıklıysa)
kendisi yeniden başlatır ve alarm gönderir (en çok 30 dakikada bir). Döngüye girerse:

```bash
sudo docker inspect --format '{{json .State.Health}}' $(sudo docker ps -q --filter label=com.docker.compose.service=api | head -n 1) | jq '.Log[-3:]'
journalctl CONTAINER_NAME=marketplacehub-api-1 + COM_DOCKER_COMPOSE_SERVICE=api --since -15min
sudo docker inspect --format '{{.State.Health.Status}}' marketplacehub-postgres-1
sudo docker restart $(sudo docker ps -aq --filter label=com.docker.compose.service=api)      # elle
journalctl -u ravencia-healthwatch --since -1h
```

PostgreSQL de sağlıksızsa önce onu çöz (disk dolu mu: `df -h /`, bağlantı sayısı:
`sudo docker exec marketplacehub-postgres-1 psql -U marketplacehub -d marketplacehub -c "select count(*) from pg_stat_activity"`).

## 5. Gizli bilgilerin emaneti (yedekler bunlarsız açılmaz)

Yedek setleri veritabanını ve volume'leri içerir ama **`deploy/secrets/` içermez**. Sunucu kaybolursa
aşağıdakiler olmadan pazaryeri kimlik bilgileri ve Data Protection ile korunan veriler çözülemez:

| Dosya | Neden |
| --- | --- |
| `credential_key.txt` | Oturum, kurtarma kodu ve webhook rota belirteçlerinin HMAC anahtarı (kaybolursa herkes yeniden giriş yapar, kurtarma kodları ve webhook adresleri yenilenir) |
| `dp_certificate.pfx`, `dp_certificate_password.txt`, `dp_certificate_metadata.txt` | Data Protection anahtar halkasının sertifikası; pazaryeri kimlik bilgileri ve TOTP sırları bu halkayla şifreli, sertifika olmadan **çözülemez** |
| `postgres_password.txt`, `app_db_connection.txt`, `migrate_db_connection.txt` | Veritabanı erişimi; otomatik emanete girmez, yeni sunucuda yeniden üretilir (RUNBOOK-FELAKET adım 5 ve 8; döküm `--no-owner` ile geri yüklenir) |
| `apns_key.txt` | iOS uygulamasının APNs anahtarı (kuruluysa). Apple `.p8` dosyasını yalnız bir kez indirtir; kaybolursa telefon bildirimleri yeni bir anahtar üretilene kadar gitmez |
| `production.env`, `alert_smtp.txt`, `alert_webhook_url.txt` | Yapılandırma |

Emanet kuralı (dosyaları **bu repoya, sohbete ya da şifresiz bir yere koymayın**):

1. Anahtar çifti panelde, Admin Paneli › Sunucu › Yedek › "Şifreleme Anahtarı Oluştur" ile sahibin tarayıcısında
   üretilir; özel anahtar (`ravencia-yedek-anahtari.txt`) parola yöneticisinde ve sunucu dışında kalır, sunucu yalnız açık
   anahtarı bilir (panel ayarı; [CI-CD-DEPLOY.md](CI-CD-DEPLOY.md) "Sunucu dışı yedek").
2. Sahibin bilgisayarında (sunucuda `age` ve `backup_age_recipient.txt` kurulu olmasa da çalışır; arşiv SSH içinde
   gelir, diske yalnız şifreli hali yazılır). `age1…` açık anahtarı panelde Admin Paneli › Sunucu › Yedek'te
   kayıtlı olandır (özel anahtarı `ravencia-yedek-anahtari.txt`):
   ```bash
   ssh ubuntu@<sunucu> 'cd <deploy checkout> && sudo tar -C deploy -czf - secrets' \
     | age -r age1... > ravencia-secrets-$(date +%F).tar.gz.age
   age -d -i ravencia-yedek-anahtari.txt ravencia-secrets-*.tar.gz.age | tar -tzf - | head   # açılıyor mu
   ```
   Sunucuda `deploy/secrets/backup_age_recipient.txt` kuruluysa eski yol da olur:
   `sudo tar -C deploy -czf - secrets | age -R deploy/secrets/backup_age_recipient.txt > ~/ravencia-secrets-$(date +%F).tar.gz.age`.
3. Şifreli dosyayı parola yöneticisine ve Drive'a koy (sunucuda yazdıysan `scp` ile al ve sunucudan `rm`).
4. Her anahtar/sertifika değişiminde tekrarla; yılda bir kez açıp `restore-drill.sh` ile dene.

**Otomatik emanet (VERITABANI-DAGITIM-9, sahibin tek adımı):** `deploy/backup/secrets-escrow.sh` dört dosyayı
(`credential_key.txt`, `dp_certificate.pfx`, `dp_certificate_password.txt`, `production.env`) ve kuruluysa telefon bildirimlerinin
APNs anahtarını (`apns_key.txt`; anahtarsız sunucudaki `not-configured` yer tutucusu girmez) panelin Google Drive
yedeğindeki age **açık** anahtarına şifreler (sunucu açamaz; düz kopya hiçbir yere yazılmaz) ve yedek biriminde
`offsite-extra/escrow/ravencia-secrets.tar.age` olarak bırakır. Worker'ın Drive kopyası bunu her sete
`<set>/extra/escrow/` olarak ekler (yalnız age başlıklı `.age` dosyaları alınır). Emanet, dosyaların ya da age anahtarının
parmak izini tutar; dosyalardan biri değişir (`production.env`'deki tek satır da), APNs anahtarı kurulur, değişir ya da kaldırılır,
age anahtarı değişir ya da emanet yoksa "bayat" sayılır ve günlük zamanlayıcı yeniden üretir. `install-apns-key.sh` emaneti kendisi
yeniler, tam yayın (deploy) de sonunda yeniler (`lib.sh` `refresh_secrets_escrow`); bir dosyayı elle (ör. `production.env`'e satır eklemek) ya da age anahtarını panelde değiştirdikten
sonra health watch alarmını beklemeden `sudo systemctl start ravencia-secrets-escrow.service` çalıştırın. Açmak, sunucuda repo kökünde:
```bash
sudo touch deploy/secrets/secrets_escrow.enabled && bash deploy/scripts/install-backup-timer.sh
sudo systemctl start ravencia-secrets-escrow.service && journalctl -u ravencia-secrets-escrow -n 5   # "refreshed"
```
Sonra `ravencia-secrets-escrow.timer` her gün 08:40 UTC'de (08:59 setinden önce) çalışır, başarısızlıkta alarm gelir;
health watch `secrets-escrow.sh --check` ile emanet bayatsa uyarır. Doğrulama: bir sonraki Drive kopyasının worker logunda
`extras: extra/escrow/ravencia-secrets.tar.age` (`/prod-logs logs worker --grep "Off-site backup"`).
**Emanetle açılış tatbikatı:** Drive kopyasını sahibin bilgisayarında açıp (`age -d -i ravencia-yedek-anahtari.txt
<set>.tar.age | tar -x`) sunucuya ya da Docker'lı bir makineye getirin; özel anahtar yalnız tatbikat süresince orada
(tercihen `/dev/shm`) durur:
`sudo bash deploy/backup/restore-drill.sh --escrow <set>/extra/escrow/ravencia-secrets.tar.age /dev/shm/anahtar.txt <set> <app imajı>`
(canlı `deploy/secrets` yerine emanetteki sertifika ve anahtarla, yeni bir veritabanı parolasıyla açar; bitince
`shred -u /dev/shm/anahtar.txt`). Emanette APNs anahtarı olup olmadığını yazar, yoksa da düşmez; anahtarı tatbikatta kullanmaz.
Yılda bir kez yapın.

Yedek setlerinin kendisi de sunucu dışına şifreli kopyalanır: worker en yeni doğrulanmış seti aynı açık anahtarla
şifreleyip Google Drive'a yükler (`src/MarketplaceHub.Infrastructure/Backups/OffsiteBackupCopier.cs`; panel: Admin Paneli ›
Sunucu › Yedek). `deploy/backup/offsite-copy.sh` (rclone) ikincil sunucu yoludur: `backup_age_recipient.txt` ve
`backup_offsite_remote.txt` yoksa "not configured" yazıp hiçbir şey yapmaz. Kurulum ve geri açma: [CI-CD-DEPLOY.md](CI-CD-DEPLOY.md)
"Sunucu dışı yedek". Sunucu kaybında geri yükleme için hem sunucu dışı set hem bu emanet gerekir.

## 6. Aylık tatbikat

`ravencia-restore-drill.timer` her ayın ilk Pazar'ı 22:00 TR'de en yeni seti izole konteynerlere geri
yükler; başarısızlıkta alarm gelir, **başarıda da** alarm kanallarına (panelin e-postası ve/veya webhook) tek satırlık
rapor gider ("Aylık yedek denemesi başarılı. …": hangi yedek, Drive kopyasının durumu; ham sonuç satırları günlüktedir;
`monthly-restore-drill.sh`): ayın ilk Pazar gecesinden sonra bu mesaj gelmediyse tatbikat çalışmamıştır; 40 gün başarı yoksa
healthwatch uyarır (CI-CD-DEPLOY.md "Healthwatch").
Konteynerlerin sağlıklı açılması yetmez (panel anahtarsız ve boş veritabanıyla da açılır), bu yüzden tatbikat ayrıca denetler:
- **Anahtarlar:** sette en az bir Data Protection anahtarı olmalı ve geri yüklenen anahtar halkası + sertifika, geri yüklenen şifreli kayıtları
  açmalı (API imajının `secrets check` komutu: mağaza anahtarları, webhook ve doğrulayıcı sırları, faturalarda kullanılmış her anahtardan bir alıcı kaydı;
  yalnız sayı yazar: `Secrets check: readable=… total=…`). Hiçbiri açılmazsa tatbikat düşer. Bir kısmı açılmazsa aynı kayıtlar canlı anahtar
  halkasıyla (salt okunur) yeniden denenir: canlı daha çoğunu açıyorsa yedekte anahtar eksiktir ve tatbikat düşer, canlı da açamıyorsa kusur
  yedekte değildir, rapor bunu söyler. Komutu tanımayan eski bir imajda satır `secrets=unchecked` der, tatbikat düşmez.
- **Satırlar:** geri yüklenen sipariş, ürün ve fatura sayısı, canlıda setten bir saat önce var olanların %95'inden azsa tatbikat düşer
  (canlıda salt okunur sayım; canlı okunamazsa yalnız yazılır).
Sonucu görmek: `journalctl -u ravencia-restore-drill -n 50`. Elle çalıştırmak: `sudo systemctl start ravencia-restore-drill.service`.
Zamanlayıcının ilk gerçek çalışması 6 Aralık 2026'da geçti (set `20261206T161244Z`, 72 sn).
WAL arşivi açıkken (`archive_mode=on`, bölüm 9a) aynı çalışma ayrıca `restore-drill.sh --pitr` ile 30 dk öncesine
zamana dönük bir kurtarma dener ve raporuna "Veritabanı ara yedekten yarım saat öncesine de geri getirilebildi." cümlesini ekler (günlükte `PITR drill passed: … durationSeconds=`); arşiv kapalıysa atlar. En eski taban yedek 30 dk'dan gençse
(arşivin açıldığı gün) adım ATLANIR ve başarısız sayılmaz; arşiv açıkken hiç taban yedek yoksa başarısız olur (gerçek alarm).
Aynı mantıkla aylık bakım (`ravencia-maintenance.timer`, ayın ilk Pazar'ı 01:00 UTC) bittiğinde de rapor gönderir
(`monthly-maintenance.sh`); zamanlayıcı `Persistent` olmadığı için kaçan pencere sonradan yapılmaz. Mesajın gelmemesi bunu gösterir, 40 gün sonra healthwatch da uyarır.

**Drive kopyası (zamanlı kısım, anahtarsız):** aynı tatbikat sonunda `deploy/backup/offsite-drill.sh record` çalışır.
Sunucuda ne Google yetkisi (yenileme belirteci veritabanında şifreli, yalnız uygulama kullanır) ne de age **özel** anahtarı
vardır; bu yüzden zamanlı kısım Drive'dan **indirmez ve çözmez**. Yaptığı: worker'ın yükleme kaydını (Admin Paneli ›
Sunucu › Yedek durumu, salt okunur) okur; kopya kapalıysa, son başarılı yükleme 36 saatten eskiyse, uygulamanın alarm eşiği kadar (3) art arda hata ya
da geçersiz yetki varsa, kaydın boyutu/MD5'i yoksa ya da kopyadaki set burada yoksa veya sağlama toplamları tutmuyorsa
tatbikat başarısız olur (alarm gelir). Başarılı satır `Off-site record check passed: set=... NOT tested: download from
Drive and decryption ...` der: indirme ve çözme bu satırla kanıtlanmış **değildir**.

**Drive kopyası tatbikatı (sahibin aylık elle adımı, özel anahtarla):** zamanlı tatbikatın ardından, ayda bir:
1. Kendi bilgisayarınızda Google Drive'daki yedek klasöründen en yeni `<set>.tar.age` dosyasını indirin (adını
   değiştirmeyin) ve sunucuya kopyalayın: `scp 20261125T213011Z.tar.age ubuntu@<sunucu>:/dev/shm/`.
2. Özel anahtarı yalnız tatbikat süresince RAM'deki bir dosyaya koyun (diske yazılmaz, hiçbir yere kopyalanmaz):
   `scp ravencia-yedek-anahtari.txt ubuntu@<sunucu>:/dev/shm/anahtar.txt`.
3. Sunucuda repo kökünde:
   ```bash
   sudo bash deploy/backup/offsite-drill.sh restore /dev/shm/20261125T213011Z.tar.age /dev/shm/anahtar.txt
   ```
   Betik age başlığını, boyut ve MD5'i worker'ın kaydıyla (set son gönderilen setse), çözmeyi (uygulama imajındaki
   `age`, ağsız konteyner, anahtar salt okunur bağlanır), arşivdeki yolları, `SHA256SUMS`'u, sunucudaki aynı setle
   aynılığı denetler ve seti geçici bir volume'den `restore-drill.sh` ile atılacak konteynerlere geri yükler (şemalar,
   migration'lar, API ve Worker sağlığı). Arşivde normal dosya ve dizin dışında bir üye (sembolik/sert bağlantı, aygıt)
   varsa açmadan durur; dosyalar `--no-same-owner` ile açılır. **Çözülmüş set diske yazılır:** `mktemp -d` ile
   `$TMPDIR`'ın (verilmezse `/tmp`) altında yalnız root'un okuyabildiği (0700) bir dizine. **Gereken boş yer** (K =
   `<set>.tar.age` boyutu; betikler boş yeri denetlemez, önce siz bakın):
   - `$TMPDIR`: 2 × K (çözülmüş tar ile açılmış set kısa süre yan yana durur).
   - `/var/lib/docker`: K (setin geçici volume'ü) + `private-volumes.tar.gz`'nin açılmış hâli + geri yüklenen veritabanının
     tam boyutu ve WAL'ı (döküm sıkıştırılmıştır, veritabanı ondan büyüktür).
   - İkisi aynı diskteyse iki satırın toplamı kadar yer güvenlidir. Kopyanın kendisi `/dev/shm`'dedir: RAM'den K kadar yer alır.

   Ölçmek için: `ls -lh /dev/shm/*.tar.age`, `df -h /tmp /var/lib/docker /dev/shm` ve veritabanı boyutu
   `sudo docker exec marketplacehub-postgres-1 psql -U marketplacehub -d marketplacehub -Atc "select pg_size_pretty(pg_database_size('marketplacehub'))"`.
   Çözülmüş seti başka bir diske almak için: `sudo TMPDIR=/mnt/bos-disk bash deploy/backup/offsite-drill.sh restore …`.
   Çözülmüş dosyalar, geçici volume ve konteynerler her durumda silinir.
   Beklenen son satır: `Off-site restore drill passed: set=... decrypted=yes checksums=ok restore=ok`.
4. Ne çıkarsa çıksın anahtarı ve kopyayı silin: `shred -u /dev/shm/anahtar.txt && rm -f /dev/shm/*.tar.age`.
Başarısızlık "wrong key or a damaged copy", "does not match the worker's upload record" ya da bir sağlama hatası
diyorsa Drive kopyasına güvenilemez: Admin Paneli › Sunucu › Yedek'te **Şimdi Gönder** ile yeni kopya alın ve
adımı yeni kopyayla tekrarlayın; yine başarısızsa age açık anahtarının sizdeki özel anahtarla eşleştiğini kontrol edin.

**22 Aralık 2026 notu (sunucusuz, Docker'sız varyant; yukarıdaki sunucu adımlarının yerine geçmez):** set `20261221T225322Z`
Drive'dan sahibin Windows bilgisayarına indirildi, özel anahtarla açıldı, `SHA256SUMS` tuttu ve `database.dump` atılacak bir
yerel PostgreSQL kümesine geri yüklendi; canlıyla karşılaştırılan sayılar aynıydı (iş sayısındaki fark yedekten sonra oluşan
işlerdi). `offsite-drill.sh restore` koşulmadı; API ve Worker başlatılmadı, WAL oynatılmadı. Ayrıntı ve süreler:
[RUNBOOK-FELAKET.md](RUNBOOK-FELAKET.md) "Tatbikat ve ölçüm kaydı".

## 7. Uygulama veritabanı rolleri (VERITABANI-DAGITIM-1)

**Düzen:** migrate `marketplacehub_owner`, API ve Worker `marketplacehub_app` ile bağlanır; ikisi de süper kullanıcı değildir.
`marketplacehub` **SUPERUSER**'dır ve yalnız yedek, healthwatch, tatbikat ve rol betikleri içindir: uygulama onunla bağlanırsa bir SQL
enjeksiyonu `COPY ... TO PROGRAM` ile konteynerde komut çalıştırabilir. Migration provası ve aylık tatbikat canlıyı bu düzende
taklit eder (`deploy/backup/restore-drill.sh`; geçen satırda `roles=owner+app`). Sunucunun o an hangi rolle çalıştığını API ve
Worker açılışta loga yazar: `Database role check: connected as marketplacehub_app (not a superuser)`, süper kullanıcıysa
`... a SUPERUSER` uyarısı (`/prod-logs logs api --since 2h --grep "Database role check"`). Bağlantılar sunucudaki dosyalardandır:
Compose migrate'e ayrı bir sır (`migrate_db_connection`) verir; `deploy/secrets/migrate_db_connection.txt` yoksa bu sır
`app_db_connection.txt`'nin kendisidir.
Uygulama rolünün yetkisi yeter: API/Worker çalışma anında yalnız satır okuyup yazar (DML), `TRUNCATE` ve
`CREATE TEMP TABLE` yalnız kendi geçici tablolarında, danışma kilitleri (`pg_advisory_*`), `LISTEN`, `SET LOCAL`,
`FOR UPDATE` (UPDATE yetkisi verilir), `pg_stat_user_tables` ve `information_schema`/`pg_constraint` okuması
(fabrika sıfırlamasının planı) her role açıktır; fabrika sıfırlaması `DELETE` ile siler. DDL yalnız migrate'te.
Deploy rolleri **kurmaz**. Aşağıdaki adımlar çalışan ama hâlâ süper kullanıcıyla bağlanan bir sunucuyu bu düzene geçirir (yeni
sunucuda aynısı uygulama başlamadan yapılır: RUNBOOK-FELAKET adım 8); sessiz bir saatte, deploy yokken, sırayla.
Komutlar sunucuda `ubuntu` olarak deploy checkout'unun kökünde (`git pull` ile `main`'de) çalışır.

0. Ön koşullar (hepsi sağlanmadan adım 3'e geçmeyin):
   - Süren deploy yok: kendi bilgisayarınızda `gh run list --workflow deploy.yml --limit 3` → hiçbiri `in_progress`
     değil; adımlar bitene kadar `main`'e gönderim yapılmasın (oturumlara söyleyin).
   - Canlı sürüm, izole tatbikatta iki rolü `NOLOGIN` önceden yaratan `restore-drill.sh`'ı taşıyor (repo'da var;
     sunucudaki kök kopyada kontrol: `grep -c marketplacehub_app /usr/local/lib/ravencia/deploy/backup/restore-drill.sh`
     → 1'den büyük). Değilse önce bir deploy.
   - Disk ve sağlık: `df -h /` (%80'in altı), `sudo docker ps` (beş konteyner `healthy`: api, worker-1, worker-2, caddy,
     postgres), `sudo systemctl --failed` (ravencia-* yok).
1. Durumu gör (salt okur): `bash deploy/scripts/install-app-db-roles.sh --check`; çalışacak SQL:
   `bash deploy/scripts/install-app-db-roles.sh --print-sql`. Beklenen: `marketplacehub` `rolsuper = t`, nesnelerin
   sahibi `marketplacehub`, oturumlar `marketplacehub` (ve `ravencia_ro`).
2. Yedek: `sudo systemctl start ravencia-backup.service` ve `journalctl -u ravencia-backup -n 5` ("verified").
3. Rolleri kur: `bash deploy/scripts/install-app-db-roles.sh --apply`. Tek işlem: iki rol, veritabanı/şema/tablo/
   dizi/fonksiyon sahipliği `marketplacehub_owner`'a, satır yetkileri `marketplacehub_app`'e, sonraki migration'lar
   için varsayılan yetkiler. Her tablo için kısa ACCESS EXCLUSIVE kilit alır (birkaç saniye API yazmaları bekler);
   `lock_timeout 5s` dolarsa hiçbir şey değişmez, tekrar çalıştırın. `deploy/secrets/migrate_db_connection.txt` ve
   `deploy/secrets/app_db_connection.app-role.txt` (root:1654 0640) yazılır. Bu adımdan sonra API ve Worker eskisi gibi
   `marketplacehub` ile çalışır (o rol süper olduğundan sahiplik değişimi onu etkilemez); bir sonraki deploy'dan
   itibaren migrate `marketplacehub_owner` ile bağlanır (deploy betikleri `migrate_db_connection.txt`'yi görünce Compose'a
   verir, `deploy/scripts/lib.sh` `resolve_migrate_connection`). Bu adımdan sonraki yedekler
   iki role `GRANT` taşır; migration provası ve aylık tatbikat izole veritabanında iki rolü `NOLOGIN` olarak önceden
   yaratır (`restore-drill.sh`; bu değişiklik adım 3'ten önce canlıda olmalı), yoksa geri yükleme ilk `GRANT`'ta durur
   ve migration'lı her deploy provada kalır.
   Varsayılan yetkiler `marketplacehub`'ın yarattığı tabloları da kapsar; elle ya da eski bir yoldan `marketplacehub`
   ile yaratılmış bir nesnenin sahipliği için `--apply`'ı bir kez daha çalıştırın. Rol ayarı: `marketplacehub_app` için
   `idle_in_transaction_session_timeout = 5min`. Salt-okunur rolün yeni sahip rolünün tablolarını da görmesi için
   ardından `bash deploy/scripts/install-readonly-db-role.sh` (bölüm 7'nin sonu, SEC-005).
4. Migrate'in yeni rolle çalıştığını görün: sıradaki deploy'u bekleyin ya da `gh workflow run deploy.yml --ref main -f
   redeploy=true`; deploy logunda (`~/deploy-logs/deploy-*.log`) migrate başarılı olmalı. Kod değişikliği gerekmez
   (Compose ve deploy betikleri dosyayı kendileri bulur). `migrate_db_connection.txt` varken `--check`'te yeni tabloların sahibi `marketplacehub_owner` olur.
5. Sunucuda geçiş (adım 4'ten sonra, sessiz bir saatte):
   ```bash
   sudo cp -p deploy/secrets/app_db_connection.txt deploy/secrets/app_db_connection.superuser.txt   # geri dönüş için
   sudo install -o root -g 1654 -m 0640 deploy/secrets/app_db_connection.app-role.txt deploy/secrets/app_db_connection.txt
   sudo docker restart -t 45 $(sudo docker ps -aq --filter label=com.docker.compose.service=worker) $(sudo docker ps -aq --filter label=com.docker.compose.service=api)
   ```
   Compose'un dosya sırları bağlama (bind mount) olarak her başlatmada dosyanın o anki hâlini alır; `docker restart`
   yeni bağlantıyı okutur (birkaç saniye API cevap vermez). `gh workflow run deploy.yml` tek başına yetmez: canlıdaki
   sürüm için deploy "already live" deyip çıkar, `redeploy=true` ile de Compose yapılandırması değişmediğinden
   konteynerler yeniden yaratılmayabilir. Sonra API ve Worker'ın yeni bağlantıyla açıldığını görün: `sudo docker ps`
   (api ve iki worker `healthy`), `curl -fsS https://panel.ravencia.com/health/live`, açılış logunda
   `Database role check: connected as marketplacehub_app` (`/prod-logs logs api --since 10m --grep "Database role check"`,
   aynısı `worker` için); `SUPERUSER` uyarısı görünmemeli.
6. Doğrula (salt okur). Sunucuda: `bash deploy/scripts/install-app-db-roles.sh --check` → `marketplacehub_app` ve
   `marketplacehub_owner` için `rolsuper = f`, nesnelerin sahibi `marketplacehub_owner` (pg_trgm'in birkaç nesnesi
   `marketplacehub`'ta kalır), oturumlar `marketplacehub_app`. Ya da kendi bilgisayarınızda `/prod-sql` ile şu dosya:
   ```sql
   SELECT rolname, rolsuper FROM pg_roles WHERE rolname LIKE 'marketplacehub%' ORDER BY 1;
   SELECT usename, application_name, count(*) FROM pg_stat_activity WHERE datname = 'marketplacehub' GROUP BY 1, 2 ORDER BY 1, 2;
   SELECT has_table_privilege('marketplacehub_app', 'ops.audit_logs', 'UPDATE') AS audit_update,
          has_table_privilege('marketplacehub_app', 'public."__EFMigrationsHistory"', 'DELETE') AS history_delete;
   ```
   → `_app` ve `_owner` `f`; API/Worker oturumları `marketplacehub_app`; iki yetki `f`. Sonra
   `/prod-logs errors --since 30m` boş olmalı (özellikle `42501 permission denied`). Bir sonraki migration'lı deploy'da
   migrate `marketplacehub_owner` ile çalışır: o deploy'un logunda migrate'in başarılı olduğunu ve `--check`'te yeni
   tabloların sahibinin `marketplacehub_owner` olduğunu görün.

**Geri dönüş** (adım 5'ten sonra herhangi bir anda; `42501` hataları ya da sağlıksız API/Worker):
1. `sudo install -o root -g 1654 -m 0640 deploy/secrets/app_db_connection.superuser.txt deploy/secrets/app_db_connection.txt`
2. `sudo docker restart -t 45 $(sudo docker ps -aq --filter label=com.docker.compose.service=worker) $(sudo docker ps -aq --filter label=com.docker.compose.service=api)` (API/Worker süper kullanıcıyla yeniden
   açılır; süper kullanıcı her nesneye erişir, sahipliği geri almak gerekmez).
3. Doğrula: `--check`'te oturumlar yeniden `marketplacehub`, `/prod-logs errors --since 30m` boş.
Migrate de geri alınacaksa: `sudo mv deploy/secrets/migrate_db_connection.txt deploy/secrets/migrate_db_connection.off.txt`
(dosya yokken deploy betikleri migrate'e yine `app_db_connection.txt`'yi verir; kod geri alınmaz). Uygulama rolündeyken
migrate dosyası silinirse deploy hiçbir şeyi durdurmadan reddeder (`resolve_migrate_connection`). Adım 3 ile 5 arasında
API/Worker zaten `marketplacehub` ile çalışır; yalnız migrate etkilenir.
Rolleri tamamen kaldırmak gerekmez ve önerilmez (yedekler onlara `GRANT` taşır).
**Riskler:** (a) kodda bugün görülmeyen süper kullanıcı gerektiren bir yol (ör. `ALTER`, `TRUNCATE` gerçek tabloda)
`42501` ile düşer, hata loglarında görünür — geri dönüşle kapanır; (b) yeni şema/tablo açan migration'lar
varsayılan yetkilerle kapsanır (`marketplacehub_owner`'ın ve `marketplacehub`'ın yarattıkları), ama `marketplacehub`
ile yaratılan bir nesnenin sahibi o kalır: `--apply`'ı yeniden çalıştırın (geçişten sonra da güvenli; kullanılan
parolaları değiştirmez); (c) geri yükleme sonrası bölüm 3'teki not; (d) `idle_in_transaction_session_timeout=5min`
5 dakikadan uzun boşta bekleyen bir uygulama işlemini keser (bugün bilinen yok; kesilen iş hata alıp yeniden dener).

## 8. PostgreSQL ayar paketi (uygulandı, VERITABANI-DAGITIM-6 ve -7; WAL arşiviyle tek pakette, 10 Aralık 2026)

Önceki canlı durum (15 Kasım 2026): `log_lock_waits=off`, `track_io_timing=off`, `max_wal_size=1GB`, `pg_stat_statements` yüklü
değil, uygulama rollerinde `idle_in_transaction_session_timeout` yok, postgres kapanma süresi Docker varsayılanı 10 sn.
Ayarlar artık `deploy/compose/compose.yaml` › `postgres` servisinin `command` listesindedir (her `-c` ile değer ayrı satır):
her deploy ve her felaket kurulumu aynı ayarlarla açılır, sunucuda elle ayar kalmaz. `shared_preload_libraries` ve
`archive_mode` **yeniden başlatma** ister; paketi taşıyan ilk deploy postgres'i yeniden yaratır (bölüm 9a: beklenen kesinti).

1. **Ayarlar** (`ad = değer`): `idle_in_transaction_session_timeout = 10min`, `log_lock_waits = on`, `deadlock_timeout = 1s`,
   `log_autovacuum_min_duration = 10s`, `log_temp_files = 65536` (kB), `track_io_timing = on`,
   `shared_preload_libraries = pg_stat_statements`, `pg_stat_statements.track = top`, `max_wal_size = 4GB`,
   `log_parameter_max_length = 0`, `log_parameter_max_length_on_error = 0`; WAL arşivi için `archive_mode = on`,
   `archive_timeout = 300`, `archive_command` (bölüm 9a); servis için `stop_grace_period: 120s` (1,5 GiB `shared_buffers`
   kapanışta yazılır; 10 sn'de öldürülürse sonraki açılış çökme kurtarması yapar) ve `cap_add`'e `KILL`: init süreci
   (`init: true`, tini) `docker stop`'un SIGINT'ini uid 999'daki postgres'e iletemezse ("Operation not permitted") konteyner
   ölür ve her yeniden başlatmada çökme kurtarması olur; `postgres-boot` işi bunu yakaladı. `ci.yml` › `Validate merged Compose
   manifests` adımı bu ayarların, `stop_grace_period`'ın ve arşiv volume'ünün kaybolmadığını denetler.
2. **Açılış kanıtı (yayından önce, CI):** `ci.yml` › `postgres-boot` işi (betik `tests/ops/postgres-boot.sh`) Compose'un
   postgres servisini dosyadaki imaj özeti, `command`, volume'ler ve volume sahibi tek seferlik servisiyle (okunur, kopya
   değil) önce **eski komut satırıyla yapılmış bir veri dizininde** açar, durdurur, **yeni komut satırıyla aynı veri dizinini
   yeniden açar** (canlıdaki geçişin aynısı: satırlar kalır), her `-c ad=değer`'in `pg_settings`'te `command line` kaynağıyla,
   yeniden başlatma beklemeden ve dosyadaki değerle uygulandığını, `SHOW shared_preload_libraries` / `archive_mode`'u,
   `pg_stat_statements`'ın yüklendiğini, `pg_switch_wal()` sonrası arşiv dizininde geçerli (`gzip -t`) dosyanın belirdiğini ve
   `pg_stat_archiver.failed_count = 0` olduğunu, sonra `wal-archive.sh basebackup` ile `restore-drill.sh --pitr`'in iki
   işlem arasındaki bir ana dönüp sonrakinden önce durduğunu denetler. Bu iş `gate`'in `needs` listesindedir: kırmızıysa
   Validate ve Deploy durur; **postgres açılmayacak bir paket canlıya hiç gitmez.**
3. **Var olan veri dizini ve ayarlar:** `wal_level` değişmez (varsayılan `replica`, arşiv için yeterli); `max_wal_size`
   1GB → 4GB ve `max_connections` yalnız bellek/kontrol noktası boyutunu etkiler, dizin biçimi değişmez; `shared_preload_libraries`
   kütüphane dosyası yoksa postgres açılmaz (resmî imajda var, CI kanıtlar); `archive_mode=on` ile arşiv dizini yazılamazsa
   postgres AÇILIR, yalnız arşiv hata verir (alarm, bölüm 9a). **Ama** arşiv dizinini hazırlayan tek seferlik
   `pg-wal-archive-volume` servisi başarısız olursa (volume bağlanamadı, `chown` hata verdi) `depends_on` yüzünden postgres
   HİÇ başlamaz: belirtisi deploy'un `up` adımında "dependency failed to start: container marketplacehub-pg-wal-archive-volume-1
   exited (1)" ve `postgres` konteynerinin hiç yaratılmamasıdır (`sudo docker logs marketplacehub-pg-wal-archive-volume-1`).
   Çözüm: nedeni düzeltin; acil durumda bölüm 9a'nın sonundaki ACİL dönüş komutlarıyla eski compose'tan postgres'i başlatın. `ALTER SYSTEM` ile yazılan
   `postgresql.auto.conf` değerleri (`log_parameter_max_length = 0`, 10 Aralık) `pg_data` içinde kalır; komut satırı `-c`
   ayarı auto.conf'tan **önceliklidir**, ikisi çelişmez (değerler aynı). İsteğe bağlı temizlik: `ALTER SYSTEM RESET
   log_parameter_max_length` + `SELECT pg_reload_conf()`.
4. Uzantıyı **süper kullanıcıyla** kurun: `pg_stat_statements` "trusted" bir uzantı değildir, `CREATE EXTENSION`
   süper kullanıcı ister. Migrate `marketplacehub_owner` ile çalıştığından (bölüm 7) bunu migration'a koymayın
   (migration orada `permission denied to create extension` ile düşer ve deploy durur). Deploy canlıya çıktıktan sonra
   sunucuda bir kez:
   `sudo docker exec marketplacehub-postgres-1 psql -X -v ON_ERROR_STOP=1 -U marketplacehub -d marketplacehub -c "CREATE EXTENSION IF NOT EXISTS pg_stat_statements"`
   (yedek ve geri yükleme `marketplacehub` ile çalıştığı için uzantı yedekten de geri gelir).
5. Sık güncellenen tabloların autovacuum ayarı **migration ile geliyor**: `20261116090200_HotTableAutovacuum`
   (`integration.jobs`, `job_attempts`, `rate_limit_usage`, `inbox_messages`, `inventory.inventory_items`,
   `channel_offers` için `autovacuum_vacuum_scale_factor` ve `autovacuum_analyze_scale_factor` 0.02; yazmaları bloke etmez,
   postgres yeniden başlamaz). Doğrulama: `/prod-sql "select relname, reloptions from pg_class where relname in ('jobs','channel_offers') and relkind='r'"`.
6. Salt-okunur rol: `GRANT pg_read_all_stats, pg_read_all_settings TO ravencia_ro` `deploy/scripts/install-readonly-db-role.sh`
   içinde; `bash deploy/scripts/install-readonly-access.sh` hem rolü yeniler hem güncel `ravencia-ro` komutunu kurar.
   `/prod-logs top-queries 20` uzantı yokken bunu söyler, varken en çok süren 20 sorguyu listeler. `pg_read_all_settings`
   doğrulamadaki `show shared_preload_libraries` için gerekir (süper kullanıcıya özel ayar; o olmadan "permission denied").
7. **Doğrula (deploy sonrası):** `/prod-sql "show idle_in_transaction_session_timeout"` → `10min`; `show shared_preload_libraries`
   → `pg_stat_statements`; `select count(*) from pg_stat_statements` > 0 (uzantıyı kurduktan sonra); `show log_parameter_max_length`
   → `0`; `show max_wal_size` → `4GB`; `docker inspect -f '{{.Config.StopTimeout}}' marketplacehub-postgres-1` → `120`;
   `/prod-logs logs postgres --grep "shut down"` → bir sonraki yeniden başlatmada "database system is shut down".
8. **Parametre değerleri loga yazılmasın (denetim OPS-016):** `log_min_duration_statement=2000` 2 sn'den uzun sorgunun metnini
   yazar; parametreli sorguda PostgreSQL ayrıca `DETAIL: parameters: $1 = '…'` satırını ekler (varsayılan
   `log_parameter_max_length=-1`: değerin tamamı) ve müşteri adı, adres, telefon gibi değerler journald'a (30 gün) düşebilir.
   Paket iki ayarı komut satırında taşır: `log_parameter_max_length=0` (hiç parametre yazılmaz; yeniden başlatma istemez)
   ve `log_parameter_max_length_on_error=0` (varsayılanı zaten 0, açıkça yazılı). Paket canlıya çıkmadan önce yeniden
   başlatmasız açmak için (10 Aralık'ta yapıldı) sunucuda bir kez:
   ```bash
   sudo docker exec marketplacehub-postgres-1 psql -X -v ON_ERROR_STOP=1 -U marketplacehub -d marketplacehub \
     -c "ALTER SYSTEM SET log_parameter_max_length = 0" -c "SELECT pg_reload_conf()"
   ```
   Doğrulama: 2 sn'den uzun parametreli yeni bir sorgudan sonra `/prod-logs logs postgres --grep "parameters"` yeni satır
   göstermemeli; önceki satırlar journald saklamasıyla (30 gün) kendiliğinden silinir.
**Risk:** `idle_in_transaction_session_timeout=10min` 10 dakikadan uzun boşta bekleyen bir uygulama işlemini keser (bugün
bilinen yok; kesilirse ilgili iş hata alıp yeniden dener). Paketin geri alınışı bölüm 9a'nın sonundadır.

## 9. WAL arşivi ve zamana dönük geri yükleme (VERITABANI-DAGITIM-8)

`pg_dump` setleri (günde iki kez + her tam deploy'da) yalnız alındıkları ana döner. Aradaki ana dönmek için WAL iki yerde durur
(ayrıntı bölüm 9a):

1. **Sunucuda:** `marketplacehub_pg_wal_archive` volume'ü; `archive_mode=on` ve `archive_timeout=300` ile her WAL parçası, günlük
   taban yedekle birlikte. Sunucunun diski sağken kurtarma noktası en çok ~5 dk geridedir (`restore-drill.sh --pitr`).
2. **Google Drive'da:** gece set kopyasının içindeki `extra/wal/wal-archive.tar.age` (en yeni taban yedek ve tutarlı olması için
   gereken WAL) ile `wal-delta` klasöründeki 15 dakikalık artıklar (`MARKETPLACEHUB_WAL_DELTA_DRIVE`, varsayılan `true`). İkisi
   birlikte `offsite-drill.sh pitr` ile oynatılır.

### 9a. Yerel WAL arşivi + Drive kopyası (canlı düzenek)

**Yayından ÖNCE canlıda salt okunur doğrulananlar** (hepsi `~/RavenciaEntegrasyon` kökünde; biri tutmuyorsa deploy etmeyin):
```bash
PSQL='sudo docker exec marketplacehub-postgres-1 psql -X -U marketplacehub -d marketplacehub -Atc'
$PSQL "show wal_level"                                    # replica (arşiv için yeterli; minimal olsaydı postgres açılmazdı)
$PSQL "select name, setting, sourcefile from pg_file_settings where sourcefile like '%postgresql.auto.conf'"   # yalnız log_parameter_max_length=0
df -h /                                                   # %70'in altında
$PSQL "select pg_size_pretty(sum(size)) from pg_ls_waldir()"   # pg_wal boyutu: beklenen 1-2 GB civarı; çok büyükse önce nedenini bulun
sudo test -s deploy/secrets/alert_webhook_url.txt && echo alarm-kanali-var   # yoksa healthwatch/arşiv alarmı DIŞARI gitmez (panel e-postası ayrıca)
sudo docker inspect -f '{{.Config.Image}}' marketplacehub-postgres-1          # compose.yaml'daki postgres:18.7@sha256:64c8... ile AYNI
$PSQL "select count(*) from pg_stat_activity where state like 'idle in transaction%' and now() - state_change > interval '5 min'"   # 0
sudo systemctl list-timers 'ravencia-*' --no-pager        # yedek (08:59/20:30) ve Drive kopyası (21:00-22:00) pencerelerinin dışındasınız
```
Validate'in `postgres-boot` işi o sha için yeşil olmalıdır (kırmızıysa gönderme).

**Uçtan uca:**

- **Arşivleme:** `archive_mode=on`, `archive_timeout=300`, `archive_command` her biten WAL parçasını gzip'leyip
  `/var/lib/postgresql/wal-archive/wal/<parça>.gz` dosyasına yazar (önce `.part`, dosya ve dizin `sync` ile diske zorlanır, sonra `mv`). Hedefte aynı ad varsa: içerik AYNIYSA başarı (PostgreSQL
  parçayı arşivlemişken `.done` yapamadan çökerse yeniden dener), FARKLIYSA hata ve üstüne yazılmaz. Hedef ayrı Docker volume'ü `marketplacehub_pg_wal_archive`
  (`pg_data` içinde değil: `pg_basebackup` ve veri dizini onu içermez). Sahipliği her deploy'da `pg-wal-archive-volume`
  tek seferlik servisi postgres'ten önce verir (`wal/` ve `base/` oluşturur, `postgres` sahibi, 0700): **sunucuda elle
  dizin ya da izin adımı yoktur.** Parça en geç 5 dk'da bir arşivlenir (yazma varsa), yani sunucu sağken kurtarma noktası
  en çok ~5 dk geridedir.
- **Arşiv hata verirse:** PostgreSQL parçayı `pg_wal`'da tutmaya devam eder, silmez ve **sınırlamaz**: disk dolabilir.
  Sınırlayan mekanizma yoktur, alarm vardır: `healthwatch.sh` arşivleme hatası (son başarıdan sonra hata) ya da 20 dk'dır
  arşivlenmeyen parça için alarm verir (`RAVENCIA_WAL_ARCHIVE_MAX_AGE_MINUTES`), ayrıca kök disk ≥ %85 alarmı. Alarm gelince: `sudo bash deploy/backup/wal-archive.sh status` ve `/prod-logs logs postgres --grep archive`.
  **Arşiv takıldıysa** (`failed_count` artıyor): önce hangi parça: `/prod-sql "select last_failed_wal, last_failed_time, last_archived_wal from pg_stat_archiver"`
  ve `/prod-logs logs postgres --grep "archive command failed"`. Yaygın nedenler: disk dolu (`df -h /`), volume yazılamıyor, aynı adla
  FARKLI içerikli bir dosya (yeni küme sonrası eski arşiv; aşağıdaki "Yeni küme, eski arşiv"). Neden giderilince PostgreSQL aynı
  parçayı kendiliğinden yeniden dener, elle bir şey gerekmez; `archived_count` artmaya başlayınca alarm bir sonraki turda kapanır.
  Fark eden dosya: `sudo ls -l $(sudo docker volume inspect -f '{{.Mountpoint}}' marketplacehub_pg_wal_archive)/wal/<last_failed_wal>.gz*`;
  içerik gerçekten eskiyse (başka kümeden) o dosya taşınır/silinir, sonra PostgreSQL arşivlemeyi yeniden dener.
  **Beklenen alarm:** ilk taban yedek alınmadan `ravencia-wal-ship.timer` (08:45/20:45 UTC) çalışırsa "No base backup yet" ile
  düşer ve alarm gelir; bu beklenendir, `wal-archive.sh basebackup` bir kez çalışınca kendiliğinden biter.
- **Taban yedek:** `ravencia-wal-basebackup.timer` her gün 02:30 UTC (+≤15 dk): `pg_basebackup -Ft -z -X none
  --checkpoint=fast` ile `base/<UTC zaman>/base.tar.gz`. Son 2 taban kalır (`KEEP_BASE`); sonra `pg_archivecleanup -b -x .gz`
  en eski tutulan tabanın başlangıç parçasından önceki WAL'ı ve eski yedek-geçmiş dosyalarını siler. Yani arşivde en çok
  ~2 günlük WAL ve 2 taban durur. Başarısız taban yedeği alarm verir (`OnFailure`); o zaman temizlik de olmaz.
- **Drive'a çıkış (ölçüm, 11 Aralık 2026: o güne dek hiç başarılı olmadı; düzeltme 12 Aralık 2026, 19ca90f2c; 12 Aralık 2026 08:45 ve 20:45 UTC koşuları başarılı (20:45'te 9 sn) ve 09:31 UTC Drive seti WAL paketini taşıdı (canlıda salt okunur doğrulandı)):** `ravencia-wal-ship.service` kurulduğundan beri her çalışmada
  (10 Aralık 20:45, 11 Aralık 08:45 UTC) `tar: wal/<parça>.gz: Cannot stat: Function not implemented` ile exit 2 verdi; yani WAL'ın
  sunucu dışı kopyası 10-11 Aralık'ta ÜRETİLEMEDİ ve PITR'nin sunucu dışı ayağı bu düzeltmeye kadar yoktu. Kök neden (sunucuda tek tek
  ölçüldü: Ubuntu, çekirdek 7.0.0-44, GNU tar 1.35): systemd'nin `RestrictSUIDSGID=yes` için kurduğu seccomp süzgeci bu çekirdek/glibc'de
  tar'ın dosya stat ve açma çağrılarına ENOSYS döndürüyor (CI'daki duman testi aynısını GitHub koşucusunda da üretti: çekirdek 7.0'a özgü
  değil); diğer sandbox ayarları sorunsuz. Çözüm: ayar önce host'ta tar çalıştıran birimlerden, sonra duman testi `tar extract` düştüğü için
  **TÜM `ravencia-*` birimlerinden** çıkarıldı (alert, backup, crowdsec-allowlist, healthwatch, restore-drill dahil); birimler
  `NoNewPrivileges=yes` ve diğer sertleştirmelerle korunmaya devam eder, `tests/ops/test-unit-hardening.sh` yeniden eklenmesini engeller.
  Canlıya etkisi: `restore-drill` aylık koşuda host tar'ı ÇALIŞTIRMAZ (yalnız elle `restore-drill.sh --escrow` ve `offsite-drill.sh restore`
  host'ta tar açar, onlar birim değil kabuk oturumunda koşar), yani aylık birim bu yüzden düşmemişti; yalnız birim içinden `--escrow` kipi
  çalıştırılsaydı bozuktu. Neden fark edilmedi: `OnFailure` alarmı yalnız tanımlı bir kanala gider (webhook/SMTP sahipte tanımsızdı),
  `healthwatch` başarısız birimlere bakmıyordu; artık `failed_units_problem` ile `ravencia-*` başarısız birimleri alarm listesine girer.
  Kayıt yerleri: `systemctl --failed`, `journalctl -u ravencia-wal-ship`. Doğrulama: düzeltme deploy'dan sonra
  `sudo systemctl start ravencia-wal-ship.service && journalctl -u ravencia-wal-ship -n 20 --no-pager` ve `offsite-extra/wal/wal-archive.tar.age` oluşmalı.
  **Zamanlama:** `ravencia-wal-ship.timer` (08:45 ve 20:45 UTC): en yeni taban + sonrası WAL, panelin age açık anahtarına
  şifrelenip `offsite-extra/wal/wal-archive.tar.age` olur; gecelik Drive kopyası (21:00 UTC = 00:00 TR) 20:45 paketini sete `<set>/extra/wal/` olarak
  ekler. **Sınır (artık akışı kapalıyken):** sunucu tümüyle kaybolursa kurtarma noktası yine son Drive kopyasıdır (~24-25 saat, kopya 18 Aralık 2026'dan beri gecede bir; akşam WAL yayını setten yalnız
  ~15 dk sonradır ve o WAL'la geri dönüş sunucu kaybı için tatbik edilmedi); dakikalar yalnız sunucunun diski sağken (kötü deploy, bozulan veri, operatör hatası) geçerlidir. Sunucu
  dışına sürekli akış aşağıdaki 15 dakikalık artık akışıdır (açıkken kurtarma noktası son artık, ~15-30 dk).
  **Kısaltılmış ek paket (21 Aralık 2026, sahip kararı):** `wal-archive.sh ship`, artık akışı AÇIKKEN ek pakete en yeni taban yedeği ve yalnız
  tabanın tutarlı olması için gereken WAL'ı koyar (başlangıç parçasından, taban yedeğin geçmiş dosyasındaki `STOP WAL LOCATION` parçasına kadar);
  tabandan sonraki WAL setle gitmez, 15 dakikalık artıklarla Drive'dadır. Durum ve işaretler değişmedi (`lastWalShippedAt`, yüksek su işareti,
  artık saklaması dosyanın yazılma zamanına bakar, içeriğine değil). Artık akışı kapalıysa ya da geçmiş dosyasında STOP satırı yoksa tüm WAL
  eskisi gibi pakette kalır (stderr'de uyarı); `RAVENCIA_WAL_SHIP_FULL=1` eski tam arşivi zorlar. **Geri yükleme etkisi:** `database.dump`
  yolu (bölüm 3) hiç değişmedi, set tek başına yeter. Taban yedekten sonrasına zamana dönük kurtarma (PITR) artık set kopyası + Drive
  `wal-delta` klasörünün TAMAMI ister (aşağıdaki "Sunucu dışı WAL tatbikatı" adımları); klasör eksikse tatbikat "WAL gap" ile durur,
  klasör hiç yoksa kurtarma yalnız tabanın kendi durma noktasına (02:30 UTC dolayı) varır. Yalnız EN YENİ set artıklarla tam zincir kurar:
  eski setler (yedi günlük pencerede) taban anına ya da dökümüne döner, çünkü eski tabanları aşan artıklar Drive'dan yeni set gidince silinir.
  Saklama 14 günden 7 güne indi (kod varsayılanı `DefaultKeepDays = 7`; canlı değer panelde saklı, Admin Paneli › Sunucu › Yedek › Günlük
  Saklama); ayların ilk kopyaları (12 ay) ve en yeni kopya her zaman kalır, silme yalnız her iki kuralın da dışındakileri alır.
- **15 dakikalık artık akışı (`wal-archive.sh delta`; tek anahtar, sunucuda ayar yok; 21 Aralık 2026'dan beri AÇIK, compose varsayılanı `true`):** `ravencia-wal-delta.timer`
  (`OnCalendar=*:07/15`: :07, :22, :37 ve :52; `Persistent=true`) 19 Aralık 2026'dan beri her deploy'da kurulur. Her çalışma önce
  çalışan worker'ın anahtarını okur (`OffsiteBackup__WalDelta__Enabled`, compose `MARKETPLACEHUB_WAL_DELTA_DRIVE`; `.NET` gibi: yalnız
  `true` açar, `OffsiteBackup__Enabled=false` her sunucu dışı kopyayı kapatır). **Kapalıysa** hiçbir şey yayımlamaz ve sunucudaki
  eski `offsite-extra/wal-delta` klasörünü siler (Drive'daki kopyalar kalır); **okunamıyorsa** (deploy anında worker yok ya da
  anahtarı tanımayan eski sürüm) turu alarmsız atlar, hiçbir şey silmez. Böylece iki yarı (sunucu yayını ve worker'ın Drive'a
  gönderimi) aynı değeri izler; eski bayrak dosyası `deploy/secrets/wal_delta.enabled` artık okunmaz. **Açıkken** her çalışma
  `.last-shipped`'ten sonra arşive düşen TÜM WAL parçalarını (ilk artık, `.last-shipped` yokken, en yeni tabanın başlangıç
  parçasından başlar) artı yeni zaman çizelgesi `.history` dosyalarını age açık anahtarına şifreleyip
  `offsite-extra/wal-delta/<UTC yyyyMMddTHHmmssZ>-<ilk parça>-<son parça>.tar.age` olarak EKLER; aynı klasörde `SHA256SUMS` (klasördeki
  her `.tar.age` için), en son yazılan `.verified` ve gönderilen son parçanın adı `.last-shipped` durur (`.shipped-history`: gönderilmiş
  `.history` dosyaları). Yeni parça yoksa dosya üretilmez. **Zincirde delik yok (düzeltme 19 Aralık 2026, OPS-004):** önceden artık,
  yeni taban yedek gelince yeni tabanın başlangıç parçasından ÖNCEKİ ama son artıktan SONRA arşivlenen 1-3 parçayı atlıyordu. O gece
  21:00 kopyası yeni tabanı taşıyana kadar (02:30-21:00 arası) sunucu kaybında geri yükleme önceki gecenin set kopyasından başlar ve
  o parçalara muhtaçtır: o saatlerde zincir 02:30 civarında kopuyordu. Artık her parça gider. Son parçası en yeni tabanın başlangıç
  parçasından önce biten bir artık, adındaki zamana göre 6 saatten eskiyse (`RAVENCIA_WAL_DELTA_DROP_GRACE_HOURS`) sunucuda silinir:
  worker'ın o kadar turu olur, başarısız bir tur onu kaybettirmez; Drive'daki kopyası aşağıdaki saklama kuralıyla gider.
  Özel anahtar sunucuda yoktur, düz WAL hiçbir zaman `offsite-extra`'ya yazılmaz. `basebackup`, `ship` ve `delta` tek kilidi paylaşır
  (`/run/lock/ravencia-wal-archive.lock`): `delta` kilit doluysa sırasını atlar ve journal'a yazar, `basebackup`/`ship` bekler.
  **Dakikalar bilerek :07/:22/:37/:52:** :00/:15/:30/:45 olsaydı, worker'ın Drive kopyası (21:00 UTC) bir artığın yayımlandığı
  birkaç saniyeye (`.verified` o sırada yoktur) denk gelip o artığı atlayabilirdi; bu dakikalar taban yedek (02:30), WAL yayını
  (08:45, 20:45) ve yedek (08:59, 20:30) ile de çakışmaz. Yine de kilit doluysa tur atlanır, sonraki tur telafi eder.
  Şifrelemeyi çalışan worker konteyneri yapar; konteyner adla değil compose etiketiyle bulunur (ikinci worker kopyası için hazır).
  Şifreleme ya da disk hatası çalışmayı düşürür ve alarm verir (`OnFailure`, healthwatch'ın başarısız birim denetimi).
- **Artıkların Drive'a çıkışı (worker, `OffsiteWalDeltaCopier`):** ayar `OffsiteBackup:WalDelta:Enabled`, compose değişkeni
  `MARKETPLACEHUB_WAL_DELTA_DRIVE` (varsayılan 21 Aralık 2026'dan beri `true`; `false` ile kapalıyken worker hiçbir çağrı yapmaz). Açıkken worker her 15 dakikada
  (:10, :25, :40, :55 UTC: sunucu zamanlayıcısından 3 dk sonra) `offsite-extra/wal-delta/` klasörüne bakar: `.verified` yoksa
  (yayın sürüyor) tur alarmsız atlanır, sonraki tur dener. `SHA256SUMS`'ta olan, adı kalıba uyan, age başlıklı
  ve sağlaması tutan, Drive'da henüz olmayan her `.tar.age` dosyası olduğu gibi (zaten şifreli; düz dosya asla) panelin Drive yedek
  klasörünün `wal-delta` alt klasörüne yüklenir; Drive'ın sakladığı boyut ve MD5 yerel dosyayla tutmazsa kopya silinir ve sonraki
  turda yeniden gönderilir. Sağlaması tutmayan dosya gönderilmez, hata olarak kaydedilir. Tur tam set kopyasıyla aynı `OFFSITE1`
  kilidini alır (iki worker kopyasında da tek gönderim). Kilit doluysa tur 30 saniye bekler (2 sn arayla dener); hâlâ doluysa
  (tam set kopyası sürüyor) atlanır ve worker logu "WAL delta turn skipped: the off-site copy lock stayed held for 30 s" yazar.
  Tam set kopyasının dakikalık denetimi kopya zamanı gelmediyse kilide hiç dokunmaz, yalnız gerçek kopya için alır ve kilit
  altında zamanı yeniden sorar (21 Aralık 2026'ya kadar her denetim kilidi tutuyor, aynı saniyede düşen artık turları
  atlanıyordu). Kilit bağlantısı havuzdan alınmaz, kapanınca kilit hemen düşer; bir turda 10 dakikadan sonra yeni yükleme
  başlamaz, kalan dosyalar sonraki turu bekler; başlamış tek bir dosyanın süresi 60 dakikadır. Yani **bir artık turu kilidi en
  çok 70 dakika tutabilir (10 dk bütçe + 60 dk tek dosya) ve tam set kopyası o kadar gecikebilir** (ilk açılışta en yeni tabandan
  beri biriken WAL tek dosyada gelir; süresi ölçülmedi). Hangi artığın gönderildiği
  `iam.tenant_settings` › `offsite-backup-state` satırında tutulur (`walDeltaSent`; ayrıca `walDeltaLastSuccessAt`: Drive'ın
  sunucuyla son kez tam eşit olduğu an, `walDeltaLastError`, `walDeltaOnDrive`); yeni tablo ya da göç yoktur. **Tam set kopyası
  `wal-delta` klasörünü artık eklemez** (12 Aralık 2026'dan beri; `wal` ve `escrow` ekleri aynen gider). **Drive saklaması:**
  sunucunun sildiği bir artık (yeni taban yedek geldi) ilk görüldüğü an kaydedilir; Drive'daki en yeni set kopyası o andan SONRA
  yayımlanmış bir `wal` arşivi (yani en az o kadar yeni bir taban) taşıyınca ve o kopya Drive'da duruyorsa silinir. Yalnız worker'ın
  kendi yüklediği ve ad kalıbına uyan dosyalar silinir; klasördeki başka hiçbir şeye dokunulmaz. **Silme kararının (T < S: artığın
  sunucudan kalktığının görüldüğü an T, set kopyasındaki `wal-archive.tar.age`'in değiştirilme zamanı S) dayandığı varsayımlar;
  biri bozulursa silme güvenli değildir:** (1) `wal-archive.sh` `ship` ve `delta` aynı `flock` kilidini kullanır, kilit doluyken
  `delta` hiçbir artığı silmez; (2) `ship` arşivi kilit altındayken şifreleyip yerine kopyalar, dolayısıyla dosyanın değiştirilme
  zamanı arşivin okuduğu en yeni tabandan sonradır (`cp` zamanı); (3) sunucu saati yalnız ileri gider (worker aynı makinenin saatini
  okur). Bu üçü tutarsa T < S olan bir silme o `ship`'ten önce olmuştur ve set kopyası en az o kadar yeni bir taban taşır. Saat geri
  alınırsa güvenli tarafta kalınır: geleceğe düşen bir S ya da T varken hiçbir artık silinmez, ve tam kopya daha önce kaydettiğinden
  eski bir S'yi kaydetmez (yeni bir `ship` onu geçene kadar silme olmaz). Drive klasörü listelenemezse de silme olmaz. Drive'da
  tutulan artıklar en çok ~1,8 günlük WAL'dır (bir tabanın 02:30'u ile onu taşıyan kopyanın ertesi gece 21:00'i arası).
  **Boyut (19 Aralık 2026 ölçümü, salt okunur):** WAL parçaları arşive düşerken zaten gzip'lenir (`archive_command`); artık bu `.gz`
  dosyaları taşır, age boyutu değiştirmez, yeniden sıkıştırmak bir şey kazandırmaz. `pg_stat_wal` 10-19 Aralık arası ham WAL'ı
  günde ~1,35 GB gösterir; aynı günün 08:45 ve 20:45 WAL paketlerinin farkı (worker'ın "uploaded to Google Drive … from … plain
  bytes" satırları, set boyutu düşülerek) 12 gündüz saatinde 200-240 MB gzip'li WAL verir: günde ~0,45-0,5 GB, Drive'da artıklar
  için en çok ~0,8-0,9 GB. Ham WAL'ın çoğu tam sayfa görüntüsüdür (`wal_fpi` 1,7 milyon, `wal_compression=off`,
  `checkpoint_timeout=5min`); WAL'ı daha da küçültmek bu iki PostgreSQL ayarının (bölüm 8) işidir, ayrı karardır.
  **Drive alanı (gece tam yedeği önce gelir):** bir artık ancak yüklendikten sonra Drive'da gece tam yedeğinin payı kalıyorsa
  gider: son set kopyasının boyutu + %10 (`OffsiteBackupRules.SetCopyReserve`; yeni kopya eskisi silinmeden yüklenir). Worker bunu
  her turda yüklemeden önce Drive'ın `about.storageQuota` değeriyle (sınır, kullanım; `drive.file` izni yeter) ölçer; sınır yoksa
  (sınırsız alan) her şey gider. Sığmayan artık ve sonrakiler sırayla bekler, tur "Google Drive alanı yetmiyor: …" hatasıyla
  biter ve panelin zilinde hemen **"Drive Alanı Yetmiyor"** bildirimi çıkar (`walDeltaSpaceHeldSince`); yer açılınca sonraki tur
  gönderir ve bildirim kalkar. Kota okunamazsa o tur hiçbir şey yüklemez. Tam set kopyası kotaya bakmadan her gece gider ve
  bittikten sonra kotayı okuyup kaydeder (`driveQuotaLimit`, `driveQuotaUsage`, `driveQuotaUsageInDrive`, `driveQuotaUsageInTrash`,
  `driveQuotaCheckedAt`); boş alan bir sonraki kopyanın payından azsa aynı bildirim ("gece tam yedeği yaklaşık … istiyor") ve
  healthwatch alarmı ("Google Drive'da … MB boş yer kaldı, sonraki yedek için yaklaşık … MB gerekiyor") çıkar: anahtar kapalıyken de.
  Okumak: `/prod-sql "select \"ValueJson\"::jsonb->>'driveQuotaLimit' sinir, \"ValueJson\"::jsonb->>'driveQuotaUsage' kullanim, \"ValueJson\"::jsonb->>'driveQuotaUsageInTrash' cop, \"ValueJson\"::jsonb->>'lastSize' son_kopya, \"ValueJson\"::jsonb->>'driveQuotaCheckedAt' okundu from iam.tenant_settings where \"Key\" = 'offsite-backup-state'"`
  (sınır boşsa ve `okundu` doluysa alan sınırsızdır). Yedek sayfasının durum kartı bugün kotayı göstermez (Son Gönderim, Set ve
  Boyut, Sonraki Gönderim, Drive'daki Kopya). **Açılış anındaki rakamlar (20 Aralık 2026 21:02 UTC okuması, salt okunur):** sınır
  15 GiB (16 106 127 360 bayt), kullanım 12 505 117 760 bayt (çöp 0), boş ~3,35 GiB; son kopya 1 889 870 504 bayt, pay (+%10)
  2 078 857 555 bayt (~1,94 GiB). Artıklara kalan yer ~1,42 GiB: beklenen en çok ~0,8-0,9 GB'ın üstünde. Eşik
  `boş − bu turda gönderilen − dosya < pay` olunca tur durur; yani Drive hiçbir zaman artıklar yüzünden gece kopyasının payının
  altına inmez (Gmail ve Fotoğraflar da aynı 15 GiB'ı kullanır; onlar büyürse artıklar bekler, gece kopyası yine gider).
  **Set büyümesi ve "N gecede dolar" uyarısı (21 Aralık 2026):** gece seti = `database.dump` + `private-volumes.tar.gz` + resim listesi +
  `extra/wal/wal-archive.tar.age` (en yeni taban yedek + o tabandan sonraki tüm WAL; sunucudaki set klasörünün ~460 MB'ı yalnız dökümle
  dosya arşividir, geri kalanı bu ek paket). 18-20 Aralık'ta set 1,22 → 1,49 → 1,89 GB oldu; set klasörü 375 → 461 MB, ek paket ~0,63 → ~1,43 GB:
  büyüme ek paketten (WAL hacmi, gece 02:30 tabanından 20:45 yayınına kadar birikir). Worker artık her kopyada setin her dosyasının düz
  boyutunu "Off-site backup … uploaded" satırına (`parts: …`) yazar ve durumda tutar (`lastParts`, son 4 setin boyu `recentSets`).
  Her set kopyasından ve her artık turundan sonra son setlerin bileşik büyüme hızıyla (`OffsiteBackupRules.NightsUntilFull`; en çok +%50/gece,
  saklama silmeleri sayılmaz) Drive'ın kaç geceye yeteceği hesaplanır (`driveNightsLeft`); `OffsiteBackupRules.FullWarningNights` (2)
  veya daha azsa (`driveFullSoonSince`) aynı "Drive Alanı Yetmiyor" bildirimi ("… N gece içinde dolacak") çıkar. Okumak:
  `/prod-sql "select \"ValueJson\"::jsonb->'lastParts' parcalar, \"ValueJson\"::jsonb->'recentSets' son_setler, \"ValueJson\"::jsonb->>'driveNightsLeft' gece from iam.tenant_settings where \"Key\" = 'offsite-backup-state'"`.
  **Alarm:** ayar açıkken 90 dakika boyunca tam başarılı bir tur olmazsa (Drive sunucuyla eşit değil) worker logunda
  tek bir Error satırı ("WAL deltas on Google Drive are stale", sonra saatte bir) ve panelin zilinde "WAL Artıkları Drive'a Gitmiyor"
  bildirimi çıkar; ilk tam turda kalkar. Aynı işaret healthwatch ile alarm kanalına da gider ("15 dakikalık yedekler Google Drive'a
  gitmiyor …"); healthwatch ayrıca sunucu yarısını izler: `.last-shipped`'ten sonra arşivlenmiş bir parça 60
  dakikadır (`RAVENCIA_WAL_DELTA_MAX_WAIT_MINUTES`) bir artığa girmediyse ("Veritabanının 15 dakikalık yedeği … dakikadır
  bekliyor": age anahtarı kayboldu, kilit saatlerce dolu gibi birimi düşürmeyen durumlar). Google yetkisi geçersizse tur, tam set
  kopyasının koyduğu aynı "yeniden bağlanın" işaretini koyar ve Google ile yeniden bağlanılana kadar hiçbir tur Google'ı çağırmaz.
  Ayar kapalıyken bunların hiçbiri çalışmaz.
  **Durum: AÇIK (21 Aralık 2026, OPS-004; sahip Drive alanını çözdüğünü bildirdi).** Bir sürümle açıldı:
  `deploy/compose/compose.production.yaml`'da `OffsiteBackup__WalDelta__Enabled: "${MARKETPLACEHUB_WAL_DELTA_DRIVE:-true}"`
  (`tests/ops/test-wal-delta-drive-env.sh` bu varsayılanı ister). Sunucuda `production.env`'e `MARKETPLACEHUB_WAL_DELTA_DRIVE=…` yazılırsa
  o değer varsayılanı her iki yönde ezer. Sunucu zamanlayıcısı zaten kuruludur, ayrıca bir şey yapılmaz. Doğrulama (salt okunur):
  `/prod-logs logs worker --since 30m --grep "WAL delta"` ("WAL delta copy to Google Drive is on", sonra "WAL delta turn: … on Drive …"),
  `/prod-logs host --since 30m` (bölüm "ravencia unit journal": `ravencia-wal-delta` satırları "WAL delta published" ya da
  "nothing new"; "WAL delta off" anahtarın kapalı kaldığını söyler; `journal` alt komutu yalnız konteynerleri okur) ve
  `/prod-sql "select \"ValueJson\"::jsonb->>'walDeltaLastSuccessAt', \"ValueJson\"::jsonb->>'walDeltaLastError', \"ValueJson\"::jsonb->>'walDeltaOnDrive' from iam.tenant_settings where \"Key\" = 'offsite-backup-state'"`.
  **Açtıktan sonra gözlenecekler:** (a) ilk turda yüklenen artık (log satırında "sent now" ve bayt; ilk dosya en büyüğüdür);
  (b) `walDeltaLastSuccessAt` her 15 dakikada ilerliyor, `walDeltaLastError` boş; (c) ilk silme: ertesi taban yedek (02:30) + 6 saat
  ve sonraki Drive kopyasından (21:00) sonraki turda "removed by retention" > 0 ve `walDeltaOnDrive` düşer; (d) tam set kopyasının
  gecikmesi: `/prod-logs logs worker --grep "Off-site backup"` ile kopyanın 21:00'den ne kadar sonra bittiği (kilit artık
  turundaysa en çok 70 dk); (e) worker logunda "stale" Error satırı ve healthwatch'ta WAL delta satırı yok.
  **Kapatmak:** değeri `false` yapan bir sürüm ya da `production.env`'de `MARKETPLACEHUB_WAL_DELTA_DRIVE=false` ve yeniden deploy.
  Worker hemen durur; sunucunun sonraki turu "WAL delta off" yazar ve `offsite-extra/wal-delta` klasörünü siler. Drive'daki
  `wal-delta` alt klasörü kendiliğinden silinmez, kayıtsız kalır: elle silinir (drive.google.com › yedek klasörü (varsayılan
  "Ravencia Yedek") › `wal-delta` › sağ tık › Çöp kutusuna taşı; set kopyalarına ve `media-archive` klasörüne dokunmayın).
  **Bu sürümden önceki bir sürüme dönülürse** sunucuda kurulu kalan `ravencia-wal-delta.timer` eski betiği koşar: eski betik
  anahtara bakmaz, worker kapalıyken de artık yayımlar (zararsız, yalnız disk; taban yedekte budanır). Dönüş kalıcıysa
  `sudo systemctl disable --now ravencia-wal-delta.timer`.
- **Sunucu dışı WAL tatbikatı (`offsite-drill.sh pitr`, sunucu kaybının provası):** Drive'dan en yeni set kopyası
  (`<set>.tar.age`) ve `wal-delta` klasörünün tamamı indirilir (Drive klasörü zip olarak indirir: açın). Sonra, Docker ve bu depo
  olan bir makinede ya da sunucuda, özel anahtar geçici bir dosyada (sunucuda `/dev/shm`, iş bitince silin):
  `sudo bash deploy/backup/offsite-drill.sh pitr <set>.tar.age <wal-delta klasörü> /dev/shm/age-key.txt [latest|'<zaman, saat dilimiyle>']`.
  Betik set kopyasının çözülmüş akışından yalnız `extra/wal/wal-archive.tar.age`'i alır (veritabanı dökümü diske inmez), onu ve her
  artığı uygulama imajının içindeki age ile çözer (ağsız konteyner, anahtar salt okunur; başka makinede
  `RAVENCIA_OFFSITE_DRILL_APP_IMAGE=<imaj>`), her arşivin üyelerini denetler (yalnız düz dosya ve dizin, beklenen yollar), artıkları
  arşivin üstüne serer (iki dosyada aynı adlı parça bayt bayt aynı olmalı; tabandan önce biten eski artıklar ve klasördeki başka
  dosyalar atlanır), tabanın ilk parçasından son parçaya zincirde delik olmadığını denetler (delik varsa "WAL gap" ile durur:
  sessizce yarım kurtarma yapılmaz) ve sonucu geçici bir volume'den `restore-drill.sh --pitr latest` (ya da verilen zaman) ile
  izole, ağsız bir PostgreSQL'e oynatır. Çıktı: `Off-site PITR drill passed: copy=… deltas=… walFrom=… walTo=… newestDelta=…
  base=… target=latest lastReplayed=… ageSeconds=…`. **`lastReplayed`, sunucu indirme anında kaybolsaydı kalacak son işlemdir**
  (RPO ölçüsü); `durationSeconds` geri yükleme süresidir (RTO girdisi). Çözülmüş dosyalar ve geçici volume'ler her yolda silinir.
  CI bu yolu her Validate'te gerçek PostgreSQL'e karşı sahte bir age ile koşar (`tests/ops/postgres-boot.sh` adım 7: yeni taban
  yedeği aşan bir zincirle, eksik artığın "WAL gap" ile reddiyle); sahibin gerçek anahtarıyla provası yapılana kadar bu yol canlı
  kurtarma planına (RUNBOOK-FELAKET adım 8) yazılmaz.
- **Saklama/boyut:** arşiv günde yüzlerce MB ile birkaç GB arasıdır (yazma yoğunluğuna bağlı; ilk gün sonunda
  `wal-archive.sh status` ile ölçün; Drive kopyasındaki ek paket ise 21 Aralık 2026'dan beri yalnız tabanı ve kendi WAL'ını taşır) + 2 taban (sıkıştırılmış, veritabanının bir kısmı; veritabanı 1,35 GB). Drive'da her kopya
  bir taban taşır: saklama gün sayısını buna göre seçin.
- **Zaman damgalı kurtarma tatbikatı:** `sudo bash deploy/backup/restore-drill.sh --pitr "<zaman>"` izole, ağsız konteynerde
  hedef zamandan önceki en yeni tabanı açar, arşivdeki WAL'ı hedef zamana kadar oynatır, öne alır ve verileri denetler
  (`PITR drill passed: ... durationSeconds=`: süre RTO girdisidir). Aylık tatbikat (`monthly-restore-drill.sh`, bölüm 6)
  arşiv açıkken bunu 30 dk öncesine otomatik koşar ve raporuna ekler; başarısızlığı birimi düşürür. CI de aynısını her
  Validate'te gerçek postgres'e karşı koşar (`postgres-boot`).

**Sunucuda yapılacaklar (bir kerelik).** Deploy kendisi hallerini yapar: volume ve sahipliği, systemd birimleri ve
zamanlayıcılar (`install-backup-timer.sh`), healthwatch denetimi (`archive_mode=on` olunca devreye girer). Elle yalnız
şunlar kalır; hepsi `~/RavenciaEntegrasyon` kökünde:

*Deploy bittikten SONRA (deploy kilidini kendin tutma; sırayla):*
```bash
# 1) açıldı mı, ayarlar canlı mı
sudo docker inspect -f '{{.State.Health.Status}} {{.Config.StopTimeout}} {{.Config.Image}}' marketplacehub-postgres-1   # healthy 120 postgres:18.7@sha256:64c8...
sudo docker exec marketplacehub-postgres-1 psql -X -U marketplacehub -d marketplacehub -Atc \
  "show shared_preload_libraries; show archive_mode; show archive_timeout; show idle_in_transaction_session_timeout; show max_wal_size; show log_parameter_max_length"
# 2) uzantı (bölüm 8, madde 4)
sudo docker exec marketplacehub-postgres-1 psql -X -v ON_ERROR_STOP=1 -U marketplacehub -d marketplacehub -c "CREATE EXTENSION IF NOT EXISTS pg_stat_statements"
# 3) ilk taban yedek: bu olmadan zamana dönük kurtarma yok; sonra arşiv sayaçları (failed_count 0, archived_count artıyor)
sudo bash deploy/backup/wal-archive.sh basebackup
sudo bash deploy/backup/wal-archive.sh status
# 4) zamanlayıcılar kuruldu mu
systemctl list-timers 'ravencia-wal-*' --no-pager
# 5) ~15 dk sonra: zamana dönük tatbikat ("PITR drill passed", durationSeconds = RTO)
sudo bash deploy/backup/restore-drill.sh --pitr "$(date -d '-10 min' '+%F %T%z')"
# 6) Drive'a çıkış (bir sonraki Drive kopyasının worker logunda: extras: ... extra/wal/wal-archive.tar.age)
sudo bash deploy/backup/wal-archive.sh ship
# 7) yedek zinciri (uzantı artık dump'ta): "passed" beklenir
sudo systemctl start ravencia-restore-drill.service; journalctl -u ravencia-restore-drill -n 30 --no-pager
# 8) healthwatch alarm üretmedi mi
journalctl -u ravencia-healthwatch -n 20 --no-pager
```
`/prod-sql "select archived_count, failed_count, last_archived_time from pg_stat_archiver"` ve `/prod-logs errors --since 30m`
de aynı şeyi görmeli. **Beklenen kesinti:** postgres yeniden yaratılır (kapanış `stop_grace_period` ≤ 120 sn, tipik
birkaç sn; açılış + sağlık ~10-30 sn); api/worker yeniden bağlanır, panel ~20-60 sn yanıt vermeyebilir (ölçülmedi; deploy
10-20 dk sürer, taze yedek ve gerekirse migration provası dahil).

**Canlıyı bir ana döndürmek** (gerçek olay; veritabanı o ana döner, sonrası kaybolur: bölüm 3'ün karantina ve kontrol
adımları aynen geçerli). Önce `restore-drill.sh --pitr` ile hedef zamanı deneyin (`PITR drill passed`, `gapToTargetSeconds`
küçük). Bu adımlar canlı hacimde denenmedi; izole tatbikat aynı `tar` + `restore_command` + `recovery_target_time` düzenini
sınar. Gerekirse birkaç tatbikat sonrası (BASE: `sudo ls $(sudo docker volume inspect -f '{{.Mountpoint}}' marketplacehub_pg_wal_archive)/base`,
HEDEF: `'2026-12-10 14:37:00+03'`):
```bash
IMG=postgres:18.7@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328
BASE=<taban adı>; HEDEF='<zaman, saat dilimiyle>'; STAMP=$(date -u +%Y%m%dT%H%M%SZ)
sudo docker stop $(sudo docker ps -q --filter label=com.docker.compose.service=worker) $(sudo docker ps -q --filter label=com.docker.compose.service=api)
sudo docker stop marketplacehub-postgres-1
sudo docker run --rm -v marketplacehub_pg_data:/var/lib/postgresql -v marketplacehub_pg_wal_archive:/wal-archive:ro "$IMG" sh -ceu "
  mv /var/lib/postgresql/18/docker /var/lib/postgresql/18/docker.onceki-$STAMP
  mkdir -p /var/lib/postgresql/18/docker
  tar -xzf /wal-archive/base/$BASE/base.tar.gz -C /var/lib/postgresql/18/docker
  cat >> /var/lib/postgresql/18/docker/postgresql.auto.conf <<'CONF'
restore_command = 'gunzip -c /var/lib/postgresql/wal-archive/wal/%f.gz > %p'
recovery_target_time = '$HEDEF'
recovery_target_action = 'promote'
CONF
  touch /var/lib/postgresql/18/docker/recovery.signal
  chown -R postgres:postgres /var/lib/postgresql/18/docker
  chmod 0700 /var/lib/postgresql/18/docker"
sudo docker start marketplacehub-postgres-1 && sudo docker logs -f marketplacehub-postgres-1   # "recovery stopping before ...", sonra "ready to accept connections"
```
Açıldıktan sonra: `ALTER SYSTEM RESET restore_command`, `RESET recovery_target_time`, `RESET recovery_target_action` (ayrı
`-c` ile), hemen `sudo bash deploy/backup/wal-archive.sh basebackup` (yeni zaman çizgisinde taban), sonra bölüm 3, adım 6-7
(karantina, başlatma). Eski veri `18/docker.onceki-<STAMP>` içinde kalır; her şey doğrulanınca silin. Aynı tabandan ikinci kez
başka bir ana dönülecekse `recovery_target_timeline = 'current'` da ekleyin (yoksa PostgreSQL en son zaman çizgisini izler).

**Yeni küme, eski arşiv:** `pg_data` volume'ü silinip yeni bir küme kurulursa (aynı sunucuda), eski `pg_wal_archive` içeriği
yeni kümeyle uyumsuzdur ve parça adları çakışır (`archive_command` aynı adlı FARKLI dosyanın üstüne yazmaz: arşiv hata verir, alarm
gelir). O zaman postgres ve tek seferlik servisin konteynerlerini silip volume'ü kaldırın (compose yeniden yaratır):
`sudo docker rm -f marketplacehub-postgres-1 marketplacehub-pg-wal-archive-volume-1 && sudo docker volume rm marketplacehub_pg_wal_archive`,
sonra deploy/`up` ve ilk taban yedeğini yeniden alın. Aynı kümede mantıksal geri yükleme (bölüm 3: `drop database` + `pg_restore`) arşivi etkilemez.

**Geri alma (paketi kaldırmak):** paketi getiren commit'i geri alan commit'i ship edin (`git revert <sha>`): postgres eski
komut satırıyla açılır, aynı veri dizinini sorunsuz okur (`archive_mode=off`; `pg_stat_statements` uzantısı veri tabanında
kalır ama kütüphane yüklenmediği için yalnız görünümü sorgulanamaz: zararsız; `pg_wal` içindeki `.ready` kalıntıları
kendiliğinden temizlenir). `pg_wal_archive` volume'ü ve içindeki arşiv elle silinene kadar durur (disk yer kaplar:
`sudo docker rm marketplacehub-pg-wal-archive-volume-1 && sudo docker volume rm marketplacehub_pg_wal_archive`). Birimler kalır: `sudo systemctl disable --now ravencia-wal-basebackup.timer ravencia-wal-ship.timer`
(yoksa her gün "archive_mode is off" alarmı gelir). `restore-drill.sh --pitr` ve aylık tatbikattaki PITR adımı arşiv kapalıyken
kendiliğinden atlanır.

**ACİL (postgres açılmıyor ve bir deploy'u beklemek olmaz):** önce `sudo docker logs marketplacehub-postgres-1 --tail 50`.
Tek kerelik elle dönüş, paketten önceki sürümün compose dosyalarıyla (`<ÖNCEKİ>` = paketten önceki sha, `releases.tsv`'de
bir üst satır; compose dosyaları aynı dizinde olmalı, secret yolları buna göredir):
```bash
cd ~/RavenciaEntegrasyon
git show <ÖNCEKİ>:deploy/compose/compose.yaml > deploy/compose/compose.eski.yaml
git show <ÖNCEKİ>:deploy/compose/compose.production.yaml > deploy/compose/compose.production.eski.yaml
APP=$(sudo docker inspect -f '{{.Config.Image}}' "$(sudo docker ps -q --filter label=com.docker.compose.service=api | head -n 1)"); EDGE=$(sudo docker inspect -f '{{.Config.Image}}' marketplacehub-caddy-1)
sudo env MARKETPLACEHUB_APP_IMAGE="$APP" MARKETPLACEHUB_EDGE_IMAGE="$EDGE" \
  MARKETPLACEHUB_EXTERNAL_WRITES_ENABLED=true MARKETPLACEHUB_INVOICE_MARKETPLACE_DELIVERY_WRITES_ENABLED=true \
  docker compose --env-file deploy/secrets/production.env -f deploy/compose/compose.eski.yaml \
  -f deploy/compose/compose.production.eski.yaml up -d --no-deps postgres
rm -f deploy/compose/compose.eski.yaml deploy/compose/compose.production.eski.yaml
```
Veri dizini değişmeden eski ayarlarla açılır. Hemen ardından geri alma commit'ini ship edin (yoksa bir sonraki deploy paketi
geri getirir); sunucudaki checkout'a başka bir dosya değişikliği bırakmayın (`ci-entrypoint.sh` `git merge --ff-only` yapar).
Elle yazma anahtarı değerlerini `production.env`'deki gerçek değerlere göre düzeltin; yalnız postgres yeniden yaratılır
(`--no-deps`), api/worker'a dokunulmaz.

## 10. Kesintisiz deploy: iki API kopyası (OPS-006, VERITABANI-DAGITIM-4; uygulandı 19 Aralık 2026)

**Önceki akış ve ölçüm (canlı, salt okuma, 19 Aralık 2026 14:12:50Z tam deploy):** tek
`compose up -d --no-build api worker caddy` çağrısı. Compose bir `up`'ta değişen bütün konteynerleri önce durdurur, sonra
başlatır. Eski Caddy "eternal grace period" ile açık bağlantıları bekledi, Docker onu 10 sn sonra öldürdü; ardından
bağımlılık olarak bitmiş `migrate` yeniden koştu (~6 sn); yeni API 14:13:09,8'de dinledi (**API boşluğu 19,6 sn**), yeni
Caddy 14:13:14,98'de hizmete girdi: **bütün site 24,5 sn kapalı**. Yalnız-web sürümde de Caddy değişimi ~10,4 sn
sürüyordu (13:42:39 → 13:42:49). Ölçüm: `/prod-logs journal caddy --since <deploy> --grep 'exiting|serving initial'` ve
`/prod-logs journal api --since <deploy> --grep 'shutting down|Now listening'`.

**Şimdiki akış** (`deploy/scripts/api-rollover.sh`, `fast-deploy.sh` yükler; log satırı `Release path: rollover.`):
migrate bugünkü gibi önce ve ayrı çalışır (eski API/worker bu sırada hizmet verir). Ardından `release_up`:

1. `api_rollover`: durmuş (çalışmayan) api konteyneri varsa önce silinir (Compose onu ölçeğe sayıp yeni kopya yerine
   eskisini başlatırdı). `compose up -d --no-build --no-deps --no-recreate --scale api=<çalışan+1> api` çalışan kopyaya
   dokunmadan yeni imajla bir kopya daha açar; `--no-deps` bitmiş migrate'i yeniden koşturmaz. Yeni kopya açılmazsa, bu
   sürümün imajını çalıştırmıyorsa, `unhealthy` olursa ya da 60 × 2 sn içinde `healthy` olmazsa son 40 log satırı deploy
   loguna yazılır, kopya silinir, **eski kopya hizmette kalır**, worker ve Caddy'ye dokunulmaz ve sürüm başarısız sayılır
   (uyarı ve otomatik geri alma kuralları aynı; migration değiştiyse geri alma yapılmaz ve eski sürüm olduğu gibi kalır).
   Yeni kopya sağlıklıysa 1 sn sonra eski kopya `docker stop --time 45` ile durdurulur (süren istekler biter; süre
   `compose.yaml`'daki `stop_grace_period` ile aynı) ve silinir.
2. `compose up -d --no-build --no-deps worker`: worker kopyaları (`MARKETPLACEHUB_WORKER_REPLICAS`, canlıda 2); Compose her
   kopyayı durdurur (işleri kuyruğa bırakması için 45 sn), sonra yenisini başlatır. Geçiş ölçeği değiştirmez; kopyalar aynı işi
   iki kez kiralamaz (§17).
3. `compose up -d --no-build --no-deps caddy`: kendi çağrısında, worker'ın kapanışını beklemez. Caddyfile'daki
   `grace_period 2s` ile eski Caddy SIGTERM'den en çok 2 sn sonra çıkar, yenisi 80/443'ü alır. **Kalan kenar kesintisi
   ~2-3 sn** (80/443'ü tek konteyner tutabilir; iki Caddy aynı anda dinleyemez). Yalnız-web sürüm de ~10 sn yerine buna
   iner. O 2 sn'yi aşan istek (uzun indirme, yavaş yükleme) kesilir; eskiden 10 sn'de kesiliyordu.

**Caddy'nin upstream'i değişmedi (hazır yamadaki `dynamic a api 8080` + `fail_duration 10s` uygulanmadı):**
`reverse_proxy api:8080` her yeni upstream bağlantısında `api` adını yeniden çözer (önbellek yok). Docker DNS'i çalışan
bütün api kopyalarını verir, çıkan kopya o an listeden düşer; Go adresleri sırayla dener, bağlantıyı reddeden kopya
(açılmakta ya da kapanmakta) beklemeden atlanır. Böylece ölü konteynere hiç istek gitmez, eşik yoktur. Yamanın pasif
sağlık denetimi tek api'nin olduğu her an için zararlıydı: tek başarısız istek tek api'yi 10 sn "kapalı" sayar ve o
sürede bütün istekler bekler. Etkin sağlık denetimi dinamik upstream'lerde çalışmaz (Caddy belgesi). İlk geçiş eski
Caddy'yle olur, Caddyfile'a bağlı değildir. `tests/ops/test-caddy-proxy.sh` iki dosyada `api:8080`, `fail_duration`
yokluğu ve `grace_period 2s`'i arar.

**Migration'lı sürüm: iki sürüm aynı anda çalışabilir, eski yola düşmeye gerek yok.** Eski API ve worker zaten migration
boyunca yeni şemayla çalışıyor (`DatabaseMigrator`, `migrate` tek seferlik ve api'den önce biter). Validate'teki
`tests/ops/migration-guard.sh` `Up()`'ı eklemeli tutar: silme, yeniden adlandırma ya da NOT NULL yalnız önceki sürümün
artık kullanmadığı şeyde, `// expand-contract: phase 2` işaretiyle (docs/CI-CD-DEPLOY.md "Migration kuralları"). Yeni kod
hiçbir zaman eski şemayla çalışmaz. Değişen tek şey eski kodun yeni şemadaki süresi: eski API yeni kopya sağlıklı olana
dek (~10-20 sn), eski worker da o kadar daha uzun çalışır.

**İki kopya birlikteyken (~5-10 sn) bilinen küçük etkiler:**

- Bellek sınırı 2 × 1,5 GB. İkinci API kopyası kendi havuzlarını getirir (ana 25 + hız sınırlayıcı 5 + devre deposu 3 + `LISTEN` 1
  = 34): bağlantı üst sınırlarının toplamı tek worker'la 104'ten 138'e, iki worker'la 120'den (§17) 154'e çıkar. `max_connections`
  150'dir, yani iki worker'la üst sınır onu 4 aşar. Havuzlar üst sınırdır: aşım ancak hepsi aynı anda dolarsa olur; o zaman yeni
  bağlantı "too many clients" hatası alır.
- Bellek içi sayaçlar kopya başınadır (giriş kısıtı, hız sınırı, yapay zekâ eşzamanlılık kapısı): birkaç saniye iki katı.
- Canlı yayın (SignalR) ortak yayıncısızdır: outbox'ı her saniye kilidi alan kopya kendi istemcilerine gönderir. Geçişte
  yeni kopyaya bağlanan bir sekme eski kopyanın gönderdiği olayları kaçırabilir; liste sonraki olayda ya da yedek
  yoklamada düzelir. Eski kopyaya bağlı sekmeler kopya kapanınca yeniden bağlanır ve listelerini tazeler. `negotiate` ile
  WebSocket ayrı kopyalara düşerse bağlantı 404 alır, istemci yeniden dener.
- Kapanış anında eski kopyaya açık bir keep-alive bağlantısında giden, yeniden gönderilemeyen bir istek (gövdeli POST)
  nadiren 502 alabilir (eski stop-start akışında da vardı). API'nin arka plan işleri (idempotency ve dosya süpürmesi 1-2
  dk sonra başlar, outbox kilitle tek kopyada) çakışmaz.

**Geri dönüş (tek değişken):** `production.env`'e `MARKETPLACEHUB_API_ROLLOVER=false` (elle çalıştırmada
`RAVENCIA_API_ROLLOVER=false`): bir sonraki tam deploy önceki tek çağrıya döner (`compose up -d --no-build api worker
caddy`, log satırı `Release path: stop-start.`). `true|false` dışındaki değer deploy'u hiçbir şey derlemeden durdurur.
Değişken compose'a geçmez, api/worker'ın Compose özetini değiştirmez (yalnız-web kararı etkilenmez). Caddy'nin
`grace_period 2s`'i bu anahtardan bağımsızdır; onu geri almak bir commit revert'üdür.

**Konteyner adı:** api artık `marketplacehub-api-2`, `-3`... olur (Compose her yeni kopyaya bir sonraki numarayı verir;
yeniden yaratma numarayı korur). Hiçbir betik api'yi numarasıyla aramaz (`tests/ops/test-service-container.sh` denetler).
Tek konteyner seçen betikler (`lib.sh` `running_service_container`: deploy ve geri alma, günlük yedek, aylık tatbikat;
`healthwatch.sh` denetim ve kendi kendine yeniden başlatma) iki kopya birlikteyken oluşturma zamanına göre **en yeni
çalışan** kopyayı alır, kalacak olanı. Salt okunur `ravencia-ro` (`/prod-logs`, `/prod-sql`, `ship.sh`) yalnız servis adı
alır: `logs`/`errors` iki kopyanın logunu zamana göre birleştirir, `images` ikisinin imajını virgülle verir, `journal`
iki adı ve servis alanını birlikte sorar. `journalctl` örnekleri `CONTAINER_NAME=marketplacehub-api-1 +
COM_DOCKER_COMPOSE_SERVICE=api` ile ikisini birlikte sorar; belgelerdeki `docker ps -q --filter
label=com.docker.compose.service=api | head -n 1` komutları da en yeniyi alır (`docker ps` en yeni oluşturulanı önce yazar).
`-1` adına dönmek gerekirse (birkaç saniye kesinti): `... up -d --no-build --no-deps --scale api=0 api`, ardından
`... up -d --no-build --no-deps api` (`...` = `fast-deploy.sh`'daki `compose` dizisinin komutu).

**Hazırlık (9 Aralık 2026, davranış değişmedi):** konteynerleri adla değil Compose etiketiyle bulmak:
`readonly-entrypoint.sh` (`images`, `logs`, `errors`, `journal`; `tests/ops/test-readonly-entrypoint.sh`),
`compose.production.yaml` (api'nin journald kayıtları `COM_DOCKER_COMPOSE_SERVICE` alanını taşır), `healthwatch.sh`,
`.claude/skills/prod-logs/SKILL.md` ve runbook'lardaki `docker ... $(sudo docker ps -q --filter
label=com.docker.compose.service=<servis>)` komutları. Sunucudaki `ravencia-ro` bu hazırlıkla kuruldu.

**Canlıda doğrulama (ilk tam deploy'dan sonra, salt okuma):**

1. Deploy logunda `Release path: rollover.` ve `The api now runs as <id>`.
2. `/prod-logs status`: tek `marketplacehub-api-<n>` (n ≥ 2), api/worker/caddy yeni sha'da.
3. `/prod-logs journal api --since <deploy> --grep 'shutting down|Now listening'`: yeni kopyanın `Now listening`'i eski
   kopyanın `Application is shutting down`'ından önce.
4. `/prod-logs journal caddy --since <deploy> --grep '"status":502|connection refused'` boş.
5. Caddy `exiting` → `serving initial configuration` arası: bu ilk deploy'da hâlâ ~10 sn (eski Caddy eski ayarıyla
   kapanır), sonraki her sürümde ~2-3 sn.

**Geri almada:** `rollback.sh` api, worker ve Caddy'yi tek çağrıda (`--no-deps api worker caddy`) değiştirir:
site eski worker kapanana dek kapalı kalabilir.

## 11. Marka listesi fark yazımı (Kuyruk Faz 1B, `References:BrandDiffWrites`)

Günlük marka okuması (Trendyol, Pazarama) güncel listeyi yerinde, yalnız farkı yazarak günceller
(`ReferenceSyncService.BrandDiff`). Eski yol (her farkta tüm listeyi yeni snapshot olarak yazmak) iki hafta yedek olarak
kodda kalır.

**Geri dönüş (eski tam kopya yoluna):** anahtar compose'tan geçmez; `production.env` yalnız compose'un `${...}`
değerlerini doldurur, oraya yazılan `References__BrandDiffWrites=false` worker'a ulaşmaz. Geri dönüş bir sürümdür:
`src/MarketplaceHub.Worker/appsettings.json` içinde `"References": { "BrandDiffWrites": false }` yapıp gönderin (tam
deploy, worker yeniden başlar). Tablo iki yolda da aynı biçimde kalır; geçiş istenen anda güvenlidir. Eski yolun ilk
okuması listeyi bir kez baştan yazar (fark yolundan sonra sıra numaraları ardışık değildir), sonrası eskisi gibidir.

**Küçülme kuralı:** bir okuma güncel listeden en çok `max(50 kayıt, 100.000'e kadar: min(%20, 2.000 kayıt), daha büyük
listelerde %2)` eksik olabilir (`ReferenceListShrink.AllowedDrop`; Trendyol ~820 bin markada ~16 bin, Pazarama
~103 bin markada ~2 bin). Fazlası güvenilmez okumadır: hiçbir şey yazılmaz ve silinmez, iş `Blocked REFERENCE_LIST_SHRANK`
olur, `reference-list-shrank:<bağlantı>:BRANDS` anahtarlı sorun açılır. Aynı kural kategori, özellik ve değer listelerinde de geçerlidir
(anahtar `reference-list-shrank:<bağlantı>:<liste türü>[:<kapsam>]`); onları onaylama yeri Eşleştirmeler › Kategori Eşleme'dir.

**Gerçek büyük küçülme (sahibin adımı, sürüm gerekmez):** önce pazaryerinin panelinde marka sayısının gerçekten düştüğünü
doğrulayın. Gerçekse Eşleştirmeler › Marka Eşleme'de o platformun kartındaki uyarıda **Küçülmeyi Onayla** (yalnız sahip ve
yönetici; denetim kaydına `REFERENCE_LIST_SHRINK_APPROVED` yazılır). Onay 48 saat geçerlidir ve bağlantının bir sonraki
marka okumasında bir kez kullanılır; beklemek istemezseniz aynı ekranda Senkronize Et. Kaybolan eşli markaların eşlemesi
küçük bir `RETIRED-` snapshot'ta kalır, yeniden eşlenmeleri gerekir. Onayın süresi dolarsa uyarı yeniden açılır.

**Ölçülen değerler (özel PG18, 27 Kas 2026, fsync kapalı):** 1 milyon satır, %0,1 değişiklik (400 ad, 300 yeni, 301
kaybolan):

| Yol | Süre | Eklenen / güncellenen / silinen | WAL |
| --- | --- | --- | --- |
| Eski, değişiklik yok | 1,9 s | 0 / 0 / 0 | 0 |
| Eski, %0,1 değişiklik | 62,9 s | 999.999 / 0 / 0 (+ ertesi gün 1 M silme) | 1.454 MiB |
| Yeni, değişiklik yok | 2,5 s | 0 / 0 / 0 | 0 |
| Yeni, %0,1 değişiklik | 3,3 s (tüm çalışma) | 300 / 400 / 301 | 12,5 MiB |

Uygulama sırasında arama beklemez: 60 bin satırda 30 bin değişiklik 1,0 s, en yavaş arama 23 ms; arama ya eski ya yeni
listenin tamamını görür. Taze 993 bin satırlık tablo 530 MB (canlıda 1.067 MB); tablo artık büyümez.

Boşalan alanın geri kazanılması (VACUUM FULL / pg_repack / REINDEX CONCURRENTLY, ~500 MB) sahibin ayrı kararıdır, otomatik yapılmaz.

## 12. Model alanları yalnız modelde (KATALOG-14 D5 C; birinci sürüm 29 Kas 2026)

Açıklama, KDV oranı, KDV dahil mi, kategori, garanti, teslimat süresi ve desi modelin (`catalog.product_models`)
alanlarıdır. Sahip kararı (29 Kas 2026, "Yeniden yaz, sil"): kartlar ve varyantlar bunların kopyasını tutmaz.

**Birinci sürüm (yalnız kod + küçük ek migration `20261129171525_ModelFieldCopiesUnmapped`):**
- Kartın altı sütunu (`Description`, `CategoryId`, `VatRate`, `VatInclusion`, `WarrantyMonths`, `DeliveryDays`) EF'de eşlenmez;
  veritabanında durur. Hiçbir kod onları okumaz ya da yazmaz. Yeni kartın `"Description"` sütunu varsayılan `''` alır (NOT NULL
  kalır, önceki sürüm okumaya devam eder). Kart→kategori bağı ve dizini kaldırıldı (eski kopya kategori silmeyi engellemesin).
- Yazıcılar (düzenleyici, Toplu Değer Ata, Excel, pazaryeri içe aktarımı, yeni renk) değeri kart
  özelliğine değil `AppDbContext.GiveModel*` ile modele verir. Kayıt model satırlarını kimlik sırasıyla kilitler, modeli işlem
  içinde yazar (`ModelMirror.ApplyAsync`), renkler arası fark, pazaryeri bağlarının işaretlenmesi ve Ürün Hareketleri eskisi gibi
  çalışır. Kayıt bir alanı yalnız modelin bugünkü değerinden farklıysa verir. Düzenleyici formun açıldığı andaki değerleri
  gönderir; arada başka bir kayıt modelin bir alanını değiştirdiyse (o rengin sürümü artar) düzenleyicinin kaydı
  `FAMILY_CHANGED` ile reddedilir, yazılmaz (`LoadedFamilyVersions`); kullanıcı formu yenileyip yeniden kaydeder. Aile
  sürümlerini göndermeyen bir API çağrısı bu korumayı almaz: gönderdiği değer, arada yazılanın üstüne yazılır.
- Verilen değer, verildiği izlenen karta/varyanta aittir: `ChangeTracker.Clear`, ayırma (detach) ya da aynı satırın yeniden
  yüklenmesi onu düşürür; içe aktarmada her model (ve her denemesi) boş kayıtla başlar. Başarısız bir kayıt onu aynı iş
  biriminin yeniden denemesi için tutar, başarılı kayıt temizler.
- Okuyucular `EffectiveCatalog` (`CatalogCard`, `CatalogVariant`) okur. Varyantın `Desi` sütunu birinci sürümde yalnız
  modelin desisi boşken okunur, yazılmaz; 2a'dan beri hiç okunmaz.
- **Marka kartta kalır** (`products.BrandId`): kopya değil, kartın modele bağı (marka + model kodu, uzlaştırma kuralları).

**Geri alma (birinci sürüm):** yalnız kod (§2, `rollback.sh`). Migration geri alınmaz: önceki sürüm `"Description"`
varsayılanını ve eksik kategori bağını fark etmez. Bu sürümde kaydedilen kartların eski sütunları boş/eski kalır; önceki sürüm
de onları okumaz (B2a/B2b). Yeni kartların `"Description"` sütunu `''` olur.

**İkinci sürüm:**
- **2a (yalnız kod + şema değiştirmeyen migration `20261129194413_VariantDesiUnmapped`):** varyantın `Desi` sütunu EF'de
  eşlenmez, hiç okunmaz; desi yalnız modelindir, desisi olmayan model "bilinmiyor" (null, asla 0) okunur. Yeni varyantın
  getirdiği desi kayıtta modele verilir (`ModelMirror`). Geri alma: yalnız kod (§2); sütun yerinde, birinci sürüm çalışır.
- **Sütunlar veritabanında durur:** kartın altı sütununu ve varyantın `Desi` sütununu düşüren bir migration depoda yoktur; bu
  yüzden kod geri dönüşü bunlar için veritabanı geri yüklemesi istemez.

## 13. Silinen kullanılmayan tablolar (ARC-016 adım 2 ve 3, ARC-001 çıkışı; migration `20261209181530_DropUnusedReconciliationTables`, `20261219010945_DropUnusedFeatureFlagsTable` ve `20261221010004_DropOfferWriteShadowDiffs`)

`integration.reconciliation_runs` ve `integration.reconciliation_differences` hiç yazılmamış eski tasarım tablolarıydı
(canlıda 0 satır, 9 Aralık 2026 salt okuma kontrolü; kod, sıfırlama envanteri, yedek ve rol betikleri onlara dokunmuyordu).
Sahip onayıyla (9 Aralık 2026) `src/MarketplaceHub.Infrastructure/Persistence/Migrations/20261209181530_DropUnusedReconciliationTables.cs`
düşürür; `Down` ikisini boş ve aynı şemayla yeniden yaratır, veri geri getirmez (veri yoktu).

`ops.feature_flags` aynı eski tasarımdandı (sunucu geneli anahtarlar `FeatureFlags` ayar bölümündedir, bu tablo değil); hiçbir kod
onu okumuyor ya da yazmıyordu. Canlıda tek bayat satırı vardı (`external-writes`, false, 2 Ağustos 2026; 19 Aralık 2026 salt okuma
kontrolü). Sahip onayıyla (19 Aralık 2026, satırıyla birlikte)
`src/MarketplaceHub.Infrastructure/Persistence/Migrations/20261219010945_DropUnusedFeatureFlagsTable.cs` düşürür; `Down` tabloyu boş
ve aynı şemayla yeniden yaratır, satır geri gelmez (hiçbir kod okumuyordu).

`integration.offer_write_shadow_diffs` teklif yazma modelinin eski gönderim kuralına karşı ölçümüydü (kılavuz §2.11 "Çıkış"; sahibin 21 Aralık
2026 kararıyla, koşulun en erken tarihi 26 Aralık beklenmeden kaldırıldı). Önce bir sürüm hiçbir kodun onu okumadığı ya da yazmadığı haliyle yayına çıkar (saklama
adımı, sıfırlamalar ve bağlantı silme dahil); ardından `src/MarketplaceHub.Infrastructure/Persistence/Migrations/20261221010004_DropOfferWriteShadowDiffs.cs`
düşürür. `Down` tabloyu boş ve aynı şemayla (sütunlar, birincil anahtar, iki dizin) yeniden yaratır; ölçüm satırları geri gelmez (hiçbir
karar onları okumuyordu).

**Yedek durumu.** Gece yedeği tüm veritabanının tek `pg_dump`'ıdır (`deploy/backup/backup.sh` › `pg_dump`; şema ya da tablo süzgeci
yok), yani her set tabloları şemalarıyla içerir. Tabloların son bulunduğu set, migration'ı taşıyan deploy'un migration'dan önce aldığı
taze settir (§3: "Backup set created at …" satırı, deploy zamanı `releases.tsv`'de); ondan önceki setler ve o set tabloları içerir, ondan
sonraki setler içermez. Bir setin hangi tarafta olduğu: `pg_restore --list database.dump | grep -E 'reconciliation_|feature_flags|offer_write_shadow_diffs'` (tablolar
listeleniyorsa içerir) ya da geri yüklenmiş kopyada `public."__EFMigrationsHistory"` içinde ilgili migration'ın satırı
yoksa içerir.

**Eski bir seti bu sürüme geri yüklerken** tablolar geri gelir (`ops.feature_flags` bayat satırıyla, `integration.offer_write_shadow_diffs` ölçüm satırlarıyla, diğerleri boş) ve bekleyen migration'ı bir sonraki `migrate` (deploy) yeniden
düşürür; o zamana kadar Ayarlar › Veri sıfırlaması "Sınıflandırılmamış tablo" diyerek hiçbir şey silmeden durur
(`src/MarketplaceHub.Infrastructure/Persistence/PanelFactoryResetService.cs` › `BuildPlan`). Kod geri alma (§2) bu tablolara dokunmaz.

**Eski İçe Aktarımlar tabloları (migration `20261223180545_DropImportsPageTables`).** Yedi tabloyu düşürür: `catalog.import_sessions`,
`catalog.import_column_profiles`, `catalog.import_column_mappings`, `catalog.import_staging_records`, `catalog.import_match_candidates`,
`catalog.import_decisions`, `catalog.field_provenance`. Birinde satır varsa hiçbir şey düşürmeden durur; `Down` yedisini boş ve aynı
şemayla yeniden yaratır. Bu tabloları kullanmayı bırakan sürümden ESKİ bir sürüme elle dönülecekse önce tablolar geri kurulur
(`Down`'un yaptığı; canlı imajlarda `dotnet ef` yoktur, sunucuda elle): o eski kod ürün silmede, beden silmede ve sıfırlamalarda bu
tablolardan siler, tablolar yokken hata verir. Tabloları kullanmayan sürümler arasında kod geri alma (§2) bunlara dokunmaz.
Bu migration'ı taşıyan sürümden bir önceki sürüme dönerken `rollback.sh` şema farkında durur; `--allow-schema-drift` ile sürer.
Yedi tablo açısından bu güvenlidir: bir önceki sürüm de bu tabloları okumaz ve yazmaz, sıfırlamaları yalnız var olan tablolara bakar.

**Dokuz boş tablo (migration `20261226150000_DropUnusedEmptyTables`).** Sahip onayıyla (25 Aralık 2026) düşürür: `catalog.channel_media_order`,
`catalog.external_identifier_aliases`, `catalog.channel_listing_attributes`, `sales.cargo_provider_mappings`,
`inventory.connection_location_mappings`, `inventory.channel_inventory_observations`, `dashboard.revenue_daily`, `dashboard.low_stock`,
`dashboard.sync_status`. Birinde satır varsa hiçbir şey düşürmeden durur. Bir kilidi en çok 2 saniye bekler; alamazsa hiçbir şey
düşürmeden biter ve `DatabaseMigrator` 20 saniye arayla yeniden dener (en çok dört deneme). `Down` dokuzunu boş ve aynı şemayla yeniden
yaratır. Bir önceki
sürüme kod geri alma (§2; `rollback.sh` şema farkında durur, `--allow-schema-drift` ile sürer) güvenlidir: o sürüm tabloları okumaz ve
yazmaz, Ayarlar › Veri onları saymaz, sıfırlamaları yalnız var olan tablolara bakar. Daha ESKİ bir sürüme dönülecekse önce tablolar geri
kurulur: o kod ürün silmede, beden silmede, bağlantı sıfırlama ve silmede bu tablolardan siler, ürün çekiminde birini okur ve birine
yazar, Ayarlar › Veri de onları sayar; tablolar yokken hata verir.

## 14. Ortak referans deposu (ARC-010; migrations `20261214145023_AddSharedReferenceStore`, `20261219123000_AddSharedReferenceBrandSearchIndexes`, D7 `20261220160014_DropConnectionCopiesOfSharedReferenceLists`)

Kopya (Writes) 19 Aralık 2026'dan, marka okuyucusu (Reads) 20 Aralık'tan beri kodda varsayılan **açık**; D6'dan (20 Aralık) beri ortak
listeler yalnız depoya yazılır (aşağıda), D7 bağlantıların eski kopyalarını ve iki marka indeksini kaldırdı (kılavuz §2.13). Okuyucuların
hepsi listeyi depodan okur (`ReferenceEntries.cs`); marka seçicinin kararları API günlüğünde beş dakikada bir:
`/prod-logs logs api --since 24h --grep "Shared reference reads"`.

**Açmak / kapatmak (sahibin adımı):** `deploy/secrets/production.env` içine `MARKETPLACEHUB_SHARED_REFERENCE_WRITES`,
`_READS`, `_CONNECTION_WRITES` ya da `_ONE_BRAND_LIST` = `true` / `false` ve yeniden deploy; satırı silmek kodun varsayılanına döndürür. Compose dördünü de boş
geçirir; boş ya da okunamayan değer varsayılandır. Doğrulama:
`sudo docker exec $(sudo docker ps -q --filter label=com.docker.compose.service=worker | head -n 1) printenv References__SharedStore__Writes`.
Bir yazım sorununda ilk adım `MARKETPLACEHUB_SHARED_REFERENCE_CONNECTION_WRITES=true` ve yeniden deploy'dur (aşağıda D6, 1. adım):
okumalar listeyi bağlantıya da yazar; veri silinmez. Reads kapatılırsa yalnız kendi satırı olan bir bağlantının marka seçicisi o satırları okur;
satırı olmayan (D6'dan beri hepsi) yine depodan okur. Günlük karşılaştırma (Verify) D7 ile kalktı.
Tek marka okuması (`MARKETPLACEHUB_SHARED_REFERENCE_ONE_BRAND_LIST`, varsayılan açık; kılavuz §2.13) sorun çıkarırsa `false` ve yeniden deploy:
öteki çalışma alanları bir sonraki okumalarında listeyi pazaryerinden okur, veri geri yazmak gerekmez.
**Tabloları kaldırmak:** kod geri alma (§2) tabloları bırakır; kimse okumaz, ama geri alınmış kodda "Paneli Sıfırla" hiçbir
şey silmeden durur ("Sınıflandırılmamış tablo: integration.shared_reference_items …"; `PanelFactoryResetService` canlı şemayı
okur ve eski kodun envanterinde bu iki tablo yoktur). Bu durum migration'ın `Down`'u çalıştırılana ya da yeni kod geri gelene
kadar sürer; bir deploy'un eski ve yeni kodun birlikte çalıştığı birkaç dakikasında da aynısı olur. `Down` iki tabloyu düşürür;
bağlantı başına listeler bundan etkilenmez.

**D6: bağlantı başına yazım durdu (20 Aralık 2026) ve geri dönüşü.** D6'dan beri Trendyol, Hepsiburada, n11, Pazarama ve PTT AVM'nin
kategori, alan, değer ve marka listesini okuyan iş listeyi yalnız ortak depoya yazar
(`src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/SharedReferenceWriter.cs`); bağlantıda yalnız anlık görüntü satırı
(`integration.reference_snapshots`: karma, sayı, okuma zamanı, güncel mi) kalır, `integration.reference_items` satırı yazılmaz
(Shopify'ın kendi tipleri ve eşlemenin tuttuğu `RETIRED-` satırları dışında). Okuyucular listeyi ortak depodan okur (`ReferenceEntries.cs`).
Tek yönlü olan şu: D6'dan sonra okunan bir listenin bağlantıda satırı yoktur; D6 öncesi kod (bağlantı satırını okuyan) o listeyi boş görür.
Geri dönüş, en hafifinden başlayarak:

1. **Tek ayar (kod aynı kalır, önerilen).** `deploy/secrets/production.env` içine `MARKETPLACEHUB_SHARED_REFERENCE_CONNECTION_WRITES=true`
   ve yeniden deploy (`gh workflow run deploy.yml --ref main`). Ne yapar, tam olarak: o andan sonra okunan her ortak liste bağlantıya D6
   öncesindeki gibi yazılır ve ortak depoya kopyalanır; satırı olmayan bir anlık görüntü, liste değişmemiş olsa da, bir sonraki okumasında
   satırlarını geri alır (kategori ağacı ve markalar her gün okunur). Yeni listeye taşınamayan bir eşleme, kopya depoyu değiştirmeden önce
   okunan kaydını `RETIRED-` anlık görüntüsünde tutar; başka bir etkin bağlantının hâlâ okuduğu sürüm depoda değişmez, etkin olmayanınki depo değişmeden önce o bağlantının satırlarına yazılır (`SharedReferenceHolders`).
   Ne yapmaz: okunmayan listeler (alan ve değer listeleri yalnız açıldıklarında okunur) satırsız kalır ve depodan okunmaya devam eder; hiçbir
   liste boş görünmez, ama satırları geri gelmez. Hepsinin satırını hemen geri yazmak için 2. adımdaki SQL'i çalıştırın (kod geri alınmasa da
   güvenlidir). Doğrulama: `sudo docker exec $(sudo docker ps -q --filter label=com.docker.compose.service=worker | head -n 1) printenv References__SharedStore__ConnectionWrites`
   `true` vermeli; `/prod-sql` ile satırı olmayan güncel ortak liste sayısı her okumayla azalır (2. adımdan sonra 0):
   `SELECT count(*) FROM integration.reference_snapshots s JOIN integration.platform_connections c ON c."TenantId" = s."TenantId" AND c."Id" = s."ConnectionId" WHERE s."IsCurrent" AND c."PlatformCode" <> 'SHOPIFY' AND NOT EXISTS (SELECT 1 FROM integration.reference_items r WHERE r."TenantId" = s."TenantId" AND r."SnapshotId" = s."Id")`.
2. **D6 öncesi koda dönmek (kod geri alma, §2).** Önce bağlantı satırlarını ortak depodan geri yazın, sonra kodu geri alın; aksi halde D6'dan
   sonra okunan listeler eski kodda boş görünür. Sunucuda, sahibin adımı, tek işlem (yalnız depodaki sürümü tutan ve satırı olmayan anlık
   görüntüleri doldurur; güncel olanlar ve eşlemelerin durduğu eskiler hep böyledir;
   tekrar çalıştırmak bir şey eklemez):

   ```sql
   BEGIN;
   INSERT INTO integration.reference_items ("Id", "TenantId", "ConnectionId", "SnapshotId", "ResourceType", "ExternalId", "ParentExternalId",
       "Name", "NormalizedName", "Path", "Depth", "IsLeaf", "IsActive", "IsRequired", "AllowsCustomValue", "AllowsMultipleValues", "PayloadHash", "SortOrder")
   SELECT gen_random_uuid(), s."TenantId", s."ConnectionId", s."Id", s."ResourceType", i."ExternalId", i."ParentExternalId", i."Name",
          i."NormalizedName", i."Path", i."Depth", i."IsLeaf", i."IsActive", i."IsRequired", i."AllowsCustomValue", i."AllowsMultipleValues",
          i."PayloadHash", i."SortOrder"
   FROM integration.reference_snapshots s
   JOIN integration.platform_connections c ON c."TenantId" = s."TenantId" AND c."Id" = s."ConnectionId"
   JOIN integration.shared_reference_lists l ON l."PlatformCode" = c."PlatformCode" AND l."Environment" = c."Environment" AND l."Region" = ''
        AND l."ResourceType" = s."ResourceType" AND l."ScopeExternalId" = s."ScopeExternalId" AND l."ContentHash" = s."ContentHash" AND l."ItemCount" = s."ItemCount"
   JOIN integration.shared_reference_items i ON i."ListId" = l."Id"
   WHERE NOT EXISTS (SELECT 1 FROM integration.reference_items r WHERE r."TenantId" = s."TenantId" AND r."SnapshotId" = s."Id");
   COMMIT;
   ```

   (Canlıda 969 liste, ~1.040.707 satır, birkaç dakika; marka indeksleri D7'ye kadar durduğu için en uzun kısım Trendyol markalarıdır.)
   Ardından gerekirse `MARKETPLACEHUB_SHARED_REFERENCE_CONNECTION_WRITES=true` (yeni yazılar da bağlantıya gitsin) ve kod geri alma.
3. **Satırları SQL yerine okumayla geri getirmek.** Kategori ağacı her gün kendi saatinde (06:00-10:00 İstanbul) yeniden okunur; elle:
   Eşleştirmeler › Kategori Eşleme › (pazaryeri sekmesi) › Senkronize Et, markalar için Eşleştirmeler › Marka Eşleme › Senkronize Et (Trendyol ~1 saat). Alan ve değer
   listeleri yalnız açıldıklarında okunur, bu yüzden kod geri almadan önce 2. adımdaki SQL daha güvenlidir.

**D7: bağlantıların eski kopyaları silindi (migration `20261220160014_DropConnectionCopiesOfSharedReferenceLists`).** D7 yalnız
ortak deponun **kayıt kayıt aynen** tuttuğu güncel listelerin bağlantı satırlarını siler: aynı pazaryeri, ortam, tür, kapsam, içerik
karması ve kayıt sayısı, kayıtların hepsi depoda, bağlantıda sayısı kadar satır ve hiçbiri depodakinden hiçbir sütunda
(`NormalizedName`, `PayloadHash`, `SortOrder` dahil) farklı değil; bir anlık görüntüde tek kayıt tutmazsa o listenin hiçbir satırı
silinmez. Güncel olmayan anlık görüntüler, Shopify, `RETIRED-`, `PENDING-`, `SUPERSEDED-` kalır. Silmeden önce aynı işlemde
`integration.shared_reference_lists` SHARE kipinde kilitlenir: o sırada listeyi değiştirecek bir D6 okuması silme bitene kadar bekler.
Ayrıca `integration.reference_items` üzerindeki iki marka indeksi (`IX_reference_items_brand_name_prefix`, `_trigram`) düşer. 1. ve
2. adım D7'den sonra da çalışır. D6 kodu satırlı da satırsız da çalışır: kod aynı kalırken D7'yi geri almak gerekmez. D6 öncesi koda
dönülecekse migration'ın `Down`'unun yaptığını elle yapın (canlı imajlarda `dotnet ef` yoktur), sahibin adımı, sunucuda.

`Down` silinen satırları **değil**, deponun **o anki** sürümünü geri yazar, **yeni kimliklerle** (`gen_random_uuid()`): deponun hâlâ
anahtar, karma ve sayıyla tuttuğu ve satırı olmayan her güncel anlık görüntüye. D7'den sonra deposundaki listesi değişmiş (başka bir
okuma onu değiştirmiş) bir anlık görüntü bir şey geri almaz; satırları D7 ile gitmiştir (böyle bir
anlık görüntü artık güncel değildir: D6 depoda satırsız güncel bir anlık görüntünün okuduğu sürümü değiştirmez); eski kod için o
listeler bir sonraki okumalarında yeniden yazılır (3. adım).

1. Satırlar: migration dosyasındaki `RestoreCopiesSql` (tekrar çalıştırmak bir şey eklemez) ya da yukarıdaki 2. adımın SQL'i (aynı
   kural; güncel olmayan, eşlemelerin durduğu anlık görüntüleri de doldurur).
2. İndeksler: `20261028212555_AddBrandReferenceSearchIndexes.cs` içindeki iki `CREATE INDEX CONCURRENTLY` ifadesi, her biri ayrı ve işlem
   dışında (`BEGIN` yok); Trendyol'un 825 bin markasıyla birkaç dakika, okuma ve yazmaları bekletmez.

**Silinen yerin diske dönmesi (isteğe bağlı, sahibin adımı).** D7'den sonra `integration.reference_items` ~1 milyon ölü satır tutar
(canlı 20 Ara: yığın 436 MB, kalan indeksler ~360 MB); autovacuum yeri yeniden kullanılır yapar ama dosya küçülmez. Diske geri vermek için
sakin bir saatte `VACUUM (FULL, ANALYZE) integration.reference_items;` (tabloda yalnız Shopify ve `RETIRED-` satırları kalır, birkaç
saniye sürer; o sırada tablo kilitlidir, Eşleştirmeler ve yayın besteleyicileri bekler). Silme ~1 milyon satırlık WAL üretir; WAL
yedeği (§9a) o saatte büyür.

## 15. Ürün etiketleri (migration `20261214225637_AddProductTags`)

İki tablo: `catalog.product_tags` (kiracının etiket adları) ve `catalog.product_model_tags` (etiketin bağlı olduğu modeller).
Etiketler yalnız panelde ürünleri gruplamak içindir; pazaryerine gitmez, modelin alanlarına dokunmaz. Migration veri yazmaz,
yalnız bu iki tabloyu açar.

**Kod geri alınırsa:** kod geri alma (§2) tabloları ve içindeki etiketleri bırakır; eski kod onları okumaz ve yazmaz (Ürünler
listesinde etiket görünmez, etiketler yerinde durur). Geri alınmış kodda "Paneli Sıfırla" hiçbir şey silmeden durur
("Sınıflandırılmamış tablo: catalog.product_model_tags, catalog.product_tags"; `PanelFactoryResetService` canlı şemayı okur ve
eski kodun envanterinde bu iki tablo yoktur). Bu durum migration'ın `Down`'u çalıştırılana ya da yeni kod geri gelene kadar
sürer; bir deploy'un eski ve yeni kodun birlikte çalıştığı birkaç dakikasında da aynısı olur. Bir ürünün model kodu ya da markası değişirse etiketi yeni modeline hiçbir sürümde taşınmaz (sahip kararı 16 Ara 2026); modeli
silinen bağ da modelle birlikte gider.

**Etiket anahtarı (migration `20261215232103_ProductTagNameKeyExact`):** yalnız veri: var olan etiketlerin `NameKey` değeri
yeni kurala göre yeniden yazılır ("Şal" ve "Sal" ayrı etiket; yalnız büyük/küçük harf, boşluk ve Unicode biçimi birleştirir).
Şema değişmez, `Down` hiçbir şey yazmaz. Kod geri alınırsa eski kod yeni anahtarlarla çalışır: eski kuralına göre aynı saydığı
bir adı ("Sal" varken "Şal") yine reddeder ya da benzersizlik indeksine takılıp "zaten var" der; etiket ve bağ kaybolmaz. Eski
kodun o sırada açtığı etiket eski anahtarla yazılır; yeni kod onu adından tanır, anahtarını etiket kaydedildiğinde ya da o
anahtara denk gelen başka bir ad açılırken kendiliğinden düzeltir (`ProductTagService.cs` › `FreeStaleKeyAsync`).
**İmaj geri alınırsa** eski kod yalnız büyük/küçük harfle ayrılan bir adı da kabul edebilir ("Şal" varken "şal": eski
anahtarı `SAL`, saklı yeni anahtar `ŞAL` olduğu için ikisini ayrı görür). Veri kaybı olmaz; yeni kod geri gelince iki etiket
yan yana görünür, sahip birini Etiketleri Yönet'ten siler.
**Tabloları kaldırmak:** `Down` iki tabloyu düşürür; etiket adları ve ürünlere verilmiş bütün etiketler kaybolur, geri
getirmenin yolu yedekten dönmektir (§3). Yeni kod geri gelecekse `Down` çalıştırılmaz.

## 16. Kiracı filtresi (ARC-011 F2, `Database:TenantFilter:Enforce`)

**Durum: AÇIK (21 Aralık 2026).** Global kiracı filtresi (`TenantQueryFilter.cs` › `TenantQueryFilter`) 19 Aralık'tan beri kodda,
21 Aralık'tan beri kod varsayılanıyla açıktır (`TenantQueryFilter.EnforcedByDefault = true`; compose
`Database__TenantFilter__Enforce: "${MARKETPLACEHUB_TENANT_FILTER_ENFORCE:-true}"`; sahibin 19 Aralık kararı: temiz pencereden sonra
kod varsayılanıyla). Kiracılı her varlığın sorgusuna tek bir adlı filtre eklenir: API isteği oturumdaki kiracının, worker işi kendi
kiracısının satırlarını görür; zamanlayıcı, bakım döngüleri, açılış işleri, kira yazımları ve migrator kapsamsızdır, her şeyi eskisi
gibi görür. Bilerek kiracılar arası okuyan yollar `AcrossTenants("Varlık@Tür.Yöntem")` ile işaretlidir (kılavuz §2.12). Göç yoktur,
veri yazılmaz. Kapalıyken modelde hiçbir sorgu filtresi yoktur: SQL ve sonuçlar F2'den öncekiyle aynıdır (`TenantQueryFilterTests`).

**Açılış kanıtı (21 Aralık 2026, salt okunur):**
1. Gölge: 20 Aralık 02:19Z'den 21 Aralık 07:12Z'ye journald'da api 97, worker 274 "Tenant filter shadow" özet satırı; hiçbirinde
   bilinmeyen çift, `Unknown` ya da `Failed` sıfırdan büyük değil; "compiled without a TenantId condition" uyarısı yok (önceki uyarı
   19 Aralık 21:07Z, düzeltildi). Resmî 3 günlük pencere 23 Aralık 12:01Z'de bitecekti; sahip beklememeyi söyledi.
2. Veri: canlıda tek kiracı (`iam.tenants` 1 satır); `TenantId` sütunlu 147 tablonun hiçbirinde boş, sıfır GUID'li ya da var
   olmayan kiracıya ait satır yok, her tabloda en çok bir kiracı. Kapsamlı bir sorgu bugün hiçbir satırı gizleyemez: filtre canlıda
   ikinci savunma hattıdır, görünür fark beklenmez.
3. Testler: bütün test bağlamları canlıdaki gibi filtreli modelle kurulur (`TestDb.cs` › `TenantFilterOn`,
   kod varsayılanı); API test sunucuları da öyle. Kapalı hâlini denemek için:
   `Database__TenantFilter__Enforce=false bash .claude/scripts/test-pg.sh <Sınıf>` (SQL metnini sabitleyen altınlar o koşuda farklı çıkar).

**Doğrulama (ship'ten sonra, salt okunur):** `/prod-logs status` api ve worker'da yeni sha; `/prod-logs errors --since 30m` yeni hata
yok (özellikle `FromSql`, "non-composable", `InvalidOperationException ... another tenant`); `/prod-logs logs worker --since 30m --grep "Tenant filter shadow"`
satırları sürüyor (`unknown pairs: none`). Ortam değeri: `sudo docker exec $(sudo docker ps -q --filter label=com.docker.compose.service=api | head -n 1) printenv Database__TenantFilter__Enforce`
(worker için `service=worker`) `true` döner.

**İlk 24 saat izlenecekler:** `/prod-logs errors` ve api/worker günlüğünde yeni hata yok; `/health/queues` ve `/health/order-reads`
yeşil; Genel Bakış ve Raporlar rakamları önceki günle uyumlu (`live-number-verifier`); panelde oturum listesi (Ayarlar › Güvenlik),
davet kabulü ve İşlem Takibi açılıyor; iş kuyruğunda `DEAD`/`FAILED` sayısı artmıyor; gece uzlaştırması (Tam Stok ve Fiyat
Uzlaştırma) ve saatlik tur her zamanki sayılarla bitiyor; gece yedek kopyası (21:00 UTC) ve 02:30 taban yedeği her zamanki gibi.

**Geri dönüş (tek satır; veri değişmediği için anında ve kayıpsız):** sunucuda `deploy/secrets/production.env` içine
`MARKETPLACEHUB_TENANT_FILTER_ENFORCE=false` yazıp yeniden deploy (`gh workflow run deploy.yml --ref main`) ya da `docker compose up -d`
ile konteynerleri yeniden oluşturun; anahtar açılışta okunur, `docker restart` yetmez. Filtrenin yazdığı bir şey yoktur. Kod geri
alma (§2) tek başına yetmeyebilir: 19-21 Aralık arası bir imaj compose'un verdiği `true` değeriyle yine açık çalışır; yalnız
19 Aralık'tan eski bir imaj anahtarı tanımaz. Emin olmak için `production.env` satırı.

## 17. İkinci worker (`MARKETPLACEHUB_WORKER_REPLICAS`)

Canlıda `MARKETPLACEHUB_WORKER_REPLICAS=2` yazılıdır (21 Aralık 2026'dan beri): iki worker kopyası çalışır
(`marketplacehub-worker-1`, `marketplacehub-worker-2`). Satır yoksa ya da `1` ise tek worker çalışır ve aşağıdaki paylaşımların
hiçbiri devreye girmez. Kopyalar arasında ne paylaşılır, ne bilerek süreç içinde kalır:
kılavuz §6.1 "İkinci worker". İki kopya aynı işi iki kez kiralamaz, aynı yazmayı ya da faturayı iki kez göndermez
(`MultiWorkerWriteSafetyPostgreSqlTests`, `PostgreSqlInvoicingDeepAuditTests.TwoWorkers*`, `SecondWorkerReadinessPostgreSqlTests`).

**Bağlantı hesabı (üst sınırlar):** tek worker ana havuz 55 + kira yazımları 5 + hız sınırlayıcı 5 + devre deposu 3 + `LISTEN` 1 +
lider kilidi 1 = 70 (lider olmayan kopya da kilit bağlantısını açık tutar); API 25 + 5 + 3 + `LISTEN` 1 = 34; toplam 104. Havuz
bölünmeseydi iki kopya toplamı 174'e çıkarırdı (`max_connections` 150). Bu yüzden her kopya ana havuzun ve dağıtıcı
yuvalarının payını alır (`WorkerReplicas.cs`): iki kopyada havuz 28 + 28, yuvalar şerit şerit yarıya, yukarı yuvarlanır
(kopya başına 12). Toplam 2 × 43 + 34 = 120 bağlantı; healthwatch %80'de (120) uyarır. Tam yayında ikinci API kopyası 34 daha
ekler: 154, `max_connections`'ın 4 üstü (bölüm 10, "İki kopya birlikteyken"). Hesaba girmeyenler: tek kopya geçişlerinin ve Drive
kopyasının iş süresince tuttuğu birer havuz dışı kilit bağlantısı, migrate, `pg_dump`, `psql` ve salt okunur rol (en çok 3). İki kopyanın birlikte çalıştırdığı iş yine
en çok 20'dir, şerit şerit tek worker'daki gibi: her kiralama bütün kopyaların şeritlerini veritabanından sayar (G1, kılavuz §6.1
"Yuvalar kopyalar arası"). Bir kopyanın dolu bulduğu kota kovası öbür kopyanın arka plan işlerini de tutar (G3, "Dolu kova bilgisi
kopyalar arası"). Yakın sınırdaki kovaların arka plan payı (0,8) kopyalar arasında bölünmez, PostgreSQL'de tek hesaptır ("Arka plan
payı kopyalar arası tek hesap").

**Yeniden açmadan önce (örneğin bir geri almadan sonra; salt okunur, bir kez):** `/prod-sql` ile son 24 saatin taban değerlerini not edin (aşağıdaki 3. ve 4. sorgu) ve
`/prod-logs logs worker --since 24h --grep ' 429 '` satır sayısını.

**Açma (gündüz, İstanbul 10:00–17:00):**
1. Sunucuda `deploy/secrets/production.env` içine `MARKETPLACEHUB_WORKER_REPLICAS=2` yazın.
2. Yeniden deploy: `gh workflow run deploy.yml --ref main` (worker'ın compose ayarı değiştiği için yayın tam yoldan gider; yalnız-web
   yolu seçilmez). Elle: `docker compose ... up -d --no-build --no-deps worker`.

**Kontroller (açtıktan sonra; 1-2 ilk 15 dakikada, 3-5 24 saat sonra):**
1. İki worker sağlıklı, aynı sha: `/prod-logs status` iki worker satırı `healthy`; her birinin günlüğünde
   `This worker is one of 2 copies (Worker:Replicas): ... database pool (28) ... dispatcher slots (12)`, ardından
   `Dispatcher slots are counted over every worker copy: the copies together run at most 20 jobs` ve
   `Quota-aware leasing is shared between the worker copies`.
2. Tek lider: `SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND granted AND objsubid = 1 AND ((classid::bigint << 32) | objid::bigint) = 5933021107547620437`
   = 1; bir kopyada `Scheduler leadership acquired`, diğerinde `Another worker leads the scheduler`. healthwatch de bakar
   (`scheduler leaders N (expected 1)`, `worker copies running N of 2`).
3. 24 saatte çift iş 0: aynı işin iki denemesi üst üste binmemeli
   `SELECT count(*) FROM integration.job_attempts a JOIN integration.job_attempts b ON b."JobId" = a."JobId" AND b."AttemptNumber" > a."AttemptNumber" AND b."StartedAt" < coalesce(a."CompletedAt", now()) WHERE a."StartedAt" > now() - interval '24 hours'`
   = 0 (kira süresi dolup geri alınan iş de önce kapanır); aynı dakikada aynı bağlantıya aynı iş iki kez konmamalı
   `SELECT count(*) FROM (SELECT 1 FROM integration.jobs WHERE "CreatedAt" > now() - interval '24 hours' GROUP BY "TenantId", "ConnectionId", "JobType", "PayloadJson", date_trunc('minute', "CreatedAt") HAVING count(*) > 1) d`
   açmadan önceki taban değerinden büyük değil.
4. Bağlantı < 130: `SELECT count(*) FROM pg_stat_activity WHERE backend_type = 'client backend'` (dağılım için
   `GROUP BY application_name`).
5. 429 sayısı taban değerle aynı düzeyde; `/health/queues` ve `/health/order-reads` yeşil; `/prod-logs errors --since 24h` yeni hata yok.
6. Filo yuvası (G1), istenen anda: çalışan iş 20'yi geçmez
   `SELECT a."Lane", count(*) FROM integration.jobs j JOIN integration.job_attempts a ON a."JobId" = j."Id" AND a."AttemptNumber" = j."AttemptCount" WHERE j."Status" = 'LEASED' AND j."LeaseExpiresAt" > now() GROUP BY a."Lane"`
   (toplam ≤ 20; bir şerit en çok kendi ayrılmış yuvası + ortak yuvalar). Paylaşılan dolu kovalar (G3):
   `SELECT "Key", "Copy", "ExpiresAt" FROM integration.quota_full_buckets WHERE "ExpiresAt" > now()` yalnız o an dolu kovaları gösterir;
   `/prod-logs logs worker --since 1h --grep 'Sharing the full quota buckets'` boş.
7. Okuma hızı tek kopyadaki gibi (arka plan payı boşa gitmiyor): saatlik okumalar Hepsiburada ~67, Pazarama ~21 sayfa/dakika
   `SELECT c."PlatformCode", r."StartedAt", r."PagesRead", round((60 * r."PagesRead" / extract(epoch FROM r."CompletedAt" - r."StartedAt"))::numeric, 1) FROM catalog.marketplace_comparison_runs r JOIN integration.platform_connections c ON c."Id" = r."ConnectionId" WHERE r."StartedAt" > now() - interval '6 hours' AND r."CompletedAt" > r."StartedAt" AND c."PlatformCode" IN ('HEPSIBURADA', 'PAZARAMA') ORDER BY 1, 2`;
   yarıya inmişse pay kopyalara bölünüyordur. Pay ve kova dakika dakika:
   `SELECT "Key", "Minute", "Requests" FROM integration.rate_limit_usage WHERE "Minute" > now() - interval '1 hour' AND ("Key" LIKE 'pazarama:%:reads%' OR "Key" LIKE 'hepsiburada:%:listing%') ORDER BY 1, 2`
   (`:background-share` satırı Pazarama'da dakikada en çok 23, Hepsiburada'da 80; kovanın kendisi 30 ve 100).

**Göç:** `20261221140000_AddJobQuotaParks` (A3) yalnız ekler: boş `integration.job_quota_parks` tablosu ve dizini (yeni tablo, var olan
hiçbir tablo kilitlenmez). Tek worker'da tabloya yazılmaz; geri almak gerekmez. Göçün `Down`'ı (tabloyu siler) yalnız
`46de1a376`'dan eski kod çalışırken güvenlidir: o sürümden beri kiralama sorgusu ve şerit bekleme sorgusu tek kopyada da tabloyu adıyla
anar, tablo yoksa her kiralama hata verir. İki kopyada içinde yalnız süren ve son biten parklar
durur (`SELECT count(*) FROM integration.job_quota_parks WHERE "ParkedUntil" > now()`).
`20261221180000_AddQuotaFullBuckets` (G3) de yalnız ekler: boş `integration.quota_full_buckets` tablosu ve dizini. Tek worker'da
tabloya yazılmaz, okunmaz; kiralama sorgusu onu hiç anmaz. Yalnız iş saklama turu her saat bir günden eski satırları siler, bu yüzden
`Down`'ı (tabloyu siler) yalnız bu sürümden eski kod çalışırken güvenlidir.

**Geri alma (veri değişmez, anında):** `production.env`'de `MARKETPLACEHUB_WORKER_REPLICAS=1` (ya da satırı silin) ve yeniden deploy.
Compose `worker-2`'yi durdurur; elindeki işleri kapanışta kuyruğa geri verir (`stop_grace_period` 45 sn, kapanış devri), kalanını
lider kopyanın kira toplayıcısı toplar. Kalan kopya yeniden başlar ve havuzun ve yuvaların tamamını alır. Göç geri alınmaz.
