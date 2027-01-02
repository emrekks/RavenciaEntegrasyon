# Otomatik Deploy (GitHub Actions → Hostinger Ubuntu)

`main` dalına push → `Validate` workflow'u geçer → `Deploy` workflow'u sunucuda
`deploy/scripts/fast-deploy.sh` çalıştırır (imaj derleme, taze yedek, migration, health doğrulaması).
Geri alma: [RUNBOOK-GERI-ALMA.md](RUNBOOK-GERI-ALMA.md). Sunucunun kendisi kayıpsa (yeni makineye kurulum):
[RUNBOOK-FELAKET.md](RUNBOOK-FELAKET.md).

## Akış

1. `.github/workflows/ci.yml` (`Validate`) derleme, test, format, imaj derlemesi ve güvenlik denetimlerini çalıştırır.
2. Deploy iki yoldan tetiklenir (zamanlanmış çalıştırma yoktur):
   - `main` üzerindeki başarılı bir push'un Validate'i bittiğinde (`workflow_run`), o commit;
   - elle: Actions → Deploy → Run workflow (yalnızca `main`; isteğe bağlı `redeploy` kutusu).
   Elle çalıştırma **son yeşil Validate SHA'sını** (`main`'e push, `success`) çözer
   (`permissions: actions: read`).
3. Deploy işi sunucuya SSH ile bağlanır ve 40 karakterlik SHA'yı (gerekirse `"<sha> redeploy"`) gönderir.
4. Sunucuda `/usr/local/bin/ravencia-ci-deploy` (`deploy/scripts/ci-entrypoint.sh`) çalışır:
   kilit alır, aşağıdaki karar tablosunu uygular, gerekirse repoyu o commit'e fast-forward eder,
   `fast-deploy.sh`'ı SSH bağlantısından bağımsız çalıştırır ve logu `~/deploy-logs/` altına yazar. Actions'a akan kopyada
   PostgreSQL ve Npgsql'in satırdan alıntıladığı değerler (`DETAIL`, `CONTEXT`, `STATEMENT`, hata sonundaki tırnaklı değer)
   `[masked]` olur (Actions günlüğü herkese açıktır; provada canlı veri açılır); değerin devam satırları da tanınan bir günlük
   satırına kadar maskelenir, tam metin sunucudaki log dosyasındadır. Bu, sunucudaki root kopyasına bağlıdır: maskeleme
   `install-ci-deploy.sh` orada bu sürümle çalıştırıldıktan sonra geçerlidir (aşağıda "`ci-entrypoint.sh` değiştiğinde").
5. İş sonunda `https://panel.ravencia.com/health/live` kontrol edilir (ready/queues dışarıya kapalı,
   bkz. Kenar). Hazırlık (`/health/ready`) sunucu tarafında deploy betiği içinde doğrulanır.
6. Bağlantı kurulduktan sonra bir tur kırmızı olursa `notify-failure` sunucuya `alert <tür> <sha> <run id>` gönderir ve
   sunucu panelin alarm e-postasıyla bildirir ("Yayın hatası alarmı" bölümü).

Eşzamanlı çalışmalar `production-deploy` concurrency grubu ve sunucudaki `flock` ile sıraya girer.

### Yalnız-web sürüm (15 Kasım 2026)

Edge imajı derlenmeden önce `fast-deploy.sh`, `release-note-times.sh`’ı çalıştırır: sunucunun ilk kez derlediği sürüm notuna o deploy’un
saatini yazar (sunucu kopyasındaki, git’e girmeyen `release-notes/.times.json`; "Sürüm Notları" penceresi her notun yanında gösterir).
Kayıt yoksa (ilk çalışma, yeni sunucu) eldeki notlar saatsiz kaydedilir. Betik deploy’u hiçbir koşulda durdurmaz.

Çalışan sürümden bu yana yalnız `src/MarketplaceHub.Web/`, `deploy/caddy/`, `.claude/`, `docs/`, `mobile/`,
`.github/workflows/ios.yml`, `.github/live-checks/`, `.github/workflows/live-check.yml` ya da kökteki `*.md` değiştiyse (`deploy/scripts/release-scope.sh`) `fast-deploy.sh` yalnız edge imajını derler ve yalnız caddy'yi
yeniden oluşturur (`--no-deps caddy`). api ve worker yeniden başlamaz; taze yedek, `install-backup-timer.sh`, migration
provası ve migrate atlanır. Çalışan app imajı ek olarak `manual-<yeni sha>` etiketini alır, böylece app+edge yine tek
`manual-<rev>` çifti olur: `rollback.sh` ve otomatik geri alma aynı kurallarla çalışır. Çalışan sürüm,
`running_release_revision` (`lib.sh`) ile caddy etiketinden ve imaj kimliğinden (api ve worker'ın imajı =
`marketplacehub-app:manual-<caddy rev>`) bulunur. Şüphede tam deploy: çalışan sürüm bilinmiyorsa, elle çalıştırmada,
yazma ayarı geçersiz kılındığında, aynı sürümün `redeploy`'unda, `RAVENCIA_DEPLOY_MODE=full` ile ya da api/worker'ın
Compose yapılandırma özeti (`docker compose config --hash`, ör. `production.env` değişikliği) çalışan konteynerin
`com.docker.compose.config-hash` etiketinden farklıysa ya da istenenden az worker kopyası çalışıyorsa. Gizli dosya (`deploy/secrets/*.txt`) içeriği özete girmez:
onu api/worker'a uygulamak için Actions → Deploy → Run workflow `redeploy`. Log satırı: `Release scope: web-only.`
ya da `Release scope: full (<neden>).`; `releases.tsv`'de tür `deploy-web`. Bu durumda `ravencia-ro images` api ve
worker'da eski sha'yı gösterir; yayın (Ship iş akışı ya da `ship.sh`'ın yerel yolu) caddy yeni sha'dayken ve aradaki fark yalnız-web
ise "live" der.

### Tek yayın kuyruğu, yerel yedek yol ve tren (`ship.sh`)

`main`'e çıkan her yayın tek bir kuyrukta sıra bekler: Ship iş akışının GitHub kuyruğu (`.github/ship/queue.sh`; `ship-queue/*` biletleri,
`ship-lock/*` kilit dalları; ayrıntısı "Buluttan yayın ve canlı denetim"de). Oturumlar `.claude/skills/ship/ship.sh` ile yayınlar ve betik
varsayılan olarak kendisi `main`'e dokunmaz: `check:fast`'i koşar, `codex/<konu>`'yu iter, `ship.yml`'i o sha için başlatır
(`gh workflow run ship.yml --ref main -f topic=<konu> -f sha=<sha>`), çalışmayı bulur (gh adını vermezse Ship listesinde "Ship <konu>"
başlıklı, dispatch anına en yakın çalışma), sonuna kadar izler ve çalışmanın iş logundaki sonuç satırlarını zamanları atılmış olarak
yazar (yalnız bir sonuç satırının sözcükleriyle başlayan satırlar; GitHub'ın yankıladığı adım betikleri geçmez). Satırlar ve çıkış kodu
`SKILL.md`'nin söylediği gibidir; çalışma açıklayan bir satır yazmadan biterse betik `not pushed: ship run <id> ended <sonuç>` ya da
itmeden sonra `not live yet: …` ekler. Betiği durdurmak çalışmayı durdurmaz (`gh run cancel <id>`).

**Yerel yedek yol** yalnız dispatch reddedilince (gh GitHub'a ulaşamıyor, yetki yok) ya da `SHIP_LOCAL=1` ile çalışır (örneğin yalnız
üretilmiş dosyalarda çakışan bir birleşme: Ship orada durur, yerel yol onları yeniden üretir). Commit önce kendi `codex/*` dalında
doğrulanır, sonra bütün worktree'lerin paylaştığı kilitte (`<git-common-dir>/ship.lock`; kilidi tutan yayın her dakika tazeler, 60
dakika tazelenmeyen kilit devralınır) sıra beklenir. Kilidi tutan yayın `main`'e dokunmadan önce **GitHub kuyruğunun kilidini de** alır:
`queue.sh`'ı aynen kullanır, bileti `<ms>-0-<sayı>` (çalışma numarası 0) olan yerel bir bilettir. Yerel biletin bir iş akışı çalışması
olmadığı için canlılığını kalp atışı dallarıyla gösterir: `ship-beat/<bilet>/<epoch sn>`, ilk atış biletten önce açılır, her dakika
yenisi açılıp öncekisi silinir (`queue.sh beat`, betik yaşadıkça). Son atışı 10 dakikadan eski ya da hiç atışı olmayan yerel bilet ve
kilit dalı bayattır ve sonraki yayın tarafından silinir; atışları okunamayan bilet canlı sayılır. Böylece yerel yol da bir Ship
çalışmasıyla aynı anda `main`'e çıkmaz; GitHub bileti reddederse `not pushed: the ship ticket could not be taken (GitHub API)` ile durur,
kuyruk hiçbir zaman atlanmaz. İki kilidi tutarken `main` ilerlediyse `origin/main`'i birleştirir; tek başına giden
commit `codex/train-alone-<konu>-<zaman>` dalında bütün denetimlerle doğrulanır ve itilir.
Sınır: kalp atışı makinenin saatini kullanır; saati 10 dakikadan fazla geri olan bir bilgisayarın bileti canlıyken bayat görünebilir
(o durumda da `main`'e yalnız ata kontrolüyle itilir, force-push yoktur). Saati X dakika ileri olan bir bilgisayarın ölmüş bileti ise
kuyruğu 10 + X dakika bekletir. Yerel yol GitHub kuyruğuna girmeden önce kuyrukta ya da koşmakta olan Ship çalışması kalmayana kadar
bekler (`waiting for Ship runs to finish before the GitHub queue: <id>`; 350 dakikadan eski çalışmalar sayılmaz): eski bir `main`'den
başlamış bir çalışmanın `queue.sh`'ı yerel bileti tanımaz ve silerdi. `main`'e her itişten hemen önce kilit dalının hâlâ yerinde ve
kendisinin olduğuna bakar (`queue.sh held`); değilse ya da okunamazsa `not pushed: lost the ship lock (another ship took it)` ile durur.
Arka arkaya iki kalp atışı yazılamazsa `ship lock heartbeat failing: …` satırı çıkar. Kalp atışı bir durdurma dosyasıyla biter ve
durduktan sonra açtığı atışı geri siler; ardından `leave` bütün atış dallarını kaldırır.

**Tren:** Ship iş akışı birlikte bekleyen yayınları kendiliğinden tek trende gönderir ("Buluttan yayın ve canlı denetim" adım 4);
yerel yolun da aynı kurallarla kendi treni vardır. **Tren (yerel yol):** kilidi bekleyen yayın, doğrulanmış commit'i ve 15 saniyede bir yenilenen bir canlılık işaretiyle kilidin yanındaki kuyruğa
(`<git-common-dir>/ship.queue`) yazılır. Kilidi alan yayın bekleyenleri yanına alır (en çok `SHIP_TRAIN_MAX`, varsayılan 5; en eski önce):
`origin/main` ile hepsini sırayla birleştiren tek commit (ebeveynleri `main` ve her konunun commit'i; `git merge-tree` ile, çalışma
ağacına dokunmadan) kendi `codex/train-<konu>-<zaman>` dalında **bir kez** doğrulanır, `main`'e **bir kez** itilir ve **tek deploy**
hepsini canlıya çıkarır; her yayın kendi `pushed (train: …)` ve `live:` satırını yazar. Kurallar aynıdır: `main`'e force-push yok;
itme yalnız `git merge-base --is-ancestor origin/main <sha>` iken; birleşik sha Validate'ten geçmeden `main`'e gitmez. Birleştirmede
çakışma, kırmızı tren Validate'i, itmeden önce durdurulmuş bir yayın (canlılık işareti iki dakikadır yenilenmemiş), ship dışından ilerlemiş
`main` ya da başarısız itme treni dağıtır: her yayın bugünkü gibi tek başına devam eder (`main`'i kendisi birleştirir, bütün denetimleri kendi
`codex/train-alone-*` dalında koşar); kimse kaybolmaz, sonucu her yayının kendi satırlarında yazılıdır. Kırmızı bir tren, tek tek yayına göre bir Validate fazlasına mal
olur. Trenden düşen yayın bir daha trene alınmaz; `SHIP_TRAIN=0` ile başlayan yayın tek başına gider ve trene alınmaz. Deploy'un SSH
yeniden denemesini yalnız treni süren yayın ister. Bugünkü "main ilerledi → birleştir → yeniden doğrula" yolu tek başına giden her yayında
aynen durur. Satırların anlamı `.claude/skills/ship/SKILL.md`'de; davranışı sahte bir uzak depo, sahte `gh` ve sahte `ssh` ile
`tests/ops/test-ship-train.sh` sınar (iki konu tek trende, çakışma, kırmızı tren Validate'i); dispatch yolunu, sonuç satırlarının
eşlenmesini ve yerel yolun GitHub kuyruğunda bir Ship çalışmasını beklemesini `tests/ops/test-ship-dispatch.sh`, yerel biletin
canlılığını `tests/ops/test-ship-actions-queue.sh` sınar.

### Kesintisiz API değişimi (OPS-006, 19 Aralık 2026)

Tam deploy'da migrate bitince `release_up` (`deploy/scripts/api-rollover.sh`) üç adımı ayrı Compose çağrılarında yapar
(log satırı `Release path: rollover.`):

1. **api:** yeni kopya eskisinin yanında açılır (`--scale api=<çalışan+1> --no-recreate --no-deps`); Docker onu
   `healthy` bildirince eskisi `docker stop --time 45` ile (süren istekler biter) durdurulup silinir. Yeni kopya açılmaz,
   başka imaj çalıştırır ya da 120 sn içinde sağlıklı olmazsa silinir, eski sürüm (api, worker, Caddy) olduğu gibi
   hizmette kalır ve deploy başarısız olur. Caddy'nin `reverse_proxy api:8080`'ı her yeni bağlantıda adı çözer, Docker
   DNS'i çalışan bütün kopyaları verir ve bağlantıyı reddeden kopya beklemeden atlanır: API boşluğu yoktur.
   API kapanırken süren istekleri en çok 40 sn bekler (`ShutdownTimeout`). Anahtarlı bir yazma isteği 35 sn'de bitmezse yarıda kesilir: tekrar kaydı
   `UNKNOWN` olur ve aynı anahtarla ikinci kez çalışmaz (`IdempotencyMiddleware.cs` › `ShutdownGrace`). Pazaryerine istek içinde yazan uçlar
   (`WithServerBudget`) ile Fatura Kes bu 35 sn'yi almaz: kapanış başlar başlamaz iptal edilir (`InlineExecutionBudget.cs`,
   `InvoicingEndpoints.cs` › `ConfirmWorkspaceAsync`; ayrıntı `docs/kilavuz/06-altyapi-ve-islem-takibi.md` 6.7).
   Açılan kopya en çok kullanılan okumaları (sipariş, fatura, ürün ve Hakediş özetleri, Genel Bakış panelleri, bağlantılar, zil,
   Siparişler ile Ürünler'in ilk sayfası) arka planda bir kez çalıştırır; ilk kullanıcı derleme süresini beklemez. Yalnız okur,
   sağlık kontrolünü bekletmez; logda `Read warm-up` satırı, kapatmak için `ReadWarmup:Enabled=false` (`ReadPathWarmup.cs`).
2. **worker:** `--no-deps worker`; Compose her worker kopyasını (canlıda 2, "İkinci worker") durdurup sonra yenisini başlatır.
3. **caddy:** `--no-deps caddy`, kendi çağrısında (worker'ın kapanışını beklemez). `grace_period 2s` (Caddyfile) ile
   eski Caddy 2 sn içinde çıkar: kenarda ~2-3 sn'lik kısa bir boşluk kalır (80/443'ü tek konteyner tutabilir).

Eski tek çağrı (`up -d --no-build api worker caddy`) değişen her konteyneri önce durdurup sonra başlatır ve bitmiş migrate'i
yeniden koşturur (site ~25 sn kapalı kalır). Geri dönüş tek değişkendir: `production.env`'e `MARKETPLACEHUB_API_ROLLOVER=false` (elle çalıştırmada `RAVENCIA_API_ROLLOVER=false`) yazılınca tam
deploy önceki tek çağrıya döner (`Release path: stop-start.`). Ayrıntı, iki kopyanın birlikte çalıştığı birkaç saniyenin
etkileri, migration'lı sürüm ve doğrulama: [RUNBOOK-GERI-ALMA.md](RUNBOOK-GERI-ALMA.md) bölüm 10. Testler:
`tests/ops/test-api-rollover.sh`, `test-caddy-proxy.sh`, `test-fast-deploy-web-only.sh`, `test-service-container.sh`.

### ci-entrypoint karar tablosu (`~/deploy-logs/` durum dosyaları)

| Durum | Sonuç |
| --- | --- |
| SHA `origin/main`'in atası/aynısı değil (başka dal, force-push ile çıkarılmış commit) | **çıkış 1**, deploy yok |
| SHA, `.hold` içindeki SHA'nın atası/aynısı (geri alınmış sürüm) | deploy yok, `::warning::`, çıkış 0 |
| `.last-success` SHA'yı içeriyor (ve `redeploy` yok) | "already live", çıkış 0 |
| SHA, çalışma ağacındaki HEAD'in atası ama `.last-success` içermiyor (daha yeni deploy başarısız olmuş) | **çıkış 1** — ileri düzeltme ya da `rollback.sh` |
| İstek `alert <tür> <sha> <run id>` (yayın hatası alarmı) | deploy yok, deploy kilidi beklenmez; sabit şablonlu alarm e-postası (tür+sha başına bir kez), çıkış 0; gönderilemezse 1, biçim bozuksa 2 |
| Diğer | fast-forward + `fast-deploy.sh`; başarıda `.last-success` = SHA, daha yeni bir sürüm `.hold`'u kaldırır |

`.last-success` henüz yoksa (bu betiğin ilk kurulumu) eski kural geçerlidir: HEAD'in atası olan SHA için 0.

**Sunucu 7/24 açık** (27 Ekim 2026'dan beri gece 00:30–09:00 kapanışı yok); deploy saate bakılmadan başlatılır (23:45 ertelemesi 26 Ekim 2026'da kaldırıldı). Sunucu elle durdurulursa diye
`ravencia-deploy-guard.service` kurulur: açılışta bir şey yapmaz, kapanışta `ExecStop`
(`wait-for-deploy-lock.sh`) `~/deploy-logs/.lock` serbest kalana kadar en çok 23 dk bekler. Docker'dan
önce durdurulduğu için konteynerler bu sırada çalışır; deploy'un koştuğu SSH oturum kapsamları
`/etc/systemd/system/session-.scope.d/ravencia-deploy-guard.conf` ile bu birimden sonra durdurulur.
Sunucuda doğrulama: `systemctl show -p After session-<n>.scope` çıktısında `ravencia-deploy-guard.service`
görünmeli. Sağlayıcı (Hostinger) durdurmayı kendi süre sınırından sonra zorlarsa bekleme yarıda kalır; elle durdurma sırasında
süren bir deploy yarıda kesilebilir.
`releases.tsv` her deploy/geri alma için bir satır tutar (zaman, tür, SHA, imajlar).

**`ci-entrypoint.sh` değiştiğinde** sunucuda bir kez yeniden kurulmalıdır (root'a ait kopya). Anahtar değişmiyorsa
argümansız yeter: `cd ~/RavenciaEntegrasyon && bash deploy/scripts/install-ci-deploy.sh` (yalnız
`/usr/local/bin/ravencia-ci-deploy`'u yeniler); yeni anahtarla: `bash deploy/scripts/install-ci-deploy.sh "$(cat deploy_key.pub)"`.

## Deploy betikleri

- `fast-deploy.sh` (CI yolu, sunucuda yerel imaj derler) ve `deploy.sh` (ilk kurulum / registry digest)
  ortak fonksiyonları `deploy/scripts/lib.sh`'tan alır: gizli dosya kontrolü, `production.env` okuma,
  doğrulanmış yedek, readiness/worker/frontend doğrulaması, sürüm kaydı, yayın kilidi (`take_deploy_lock`: CI yayını kilidi
  `ci-entrypoint.sh`'tan devralır; elle çalıştırılan deploy ve geri alma `~/deploy-logs/.lock`'u kendisi alır, en çok 1 saat bekler).
- Pazaryeri yazma anahtarları (denetim OPS-012, 6 Aralık 2026): `compose.production.yaml`'da
  `MARKETPLACEHUB_EXTERNAL_WRITES_ENABLED` ve `MARKETPLACEHUB_INVOICE_MARKETPLACE_DELIVERY_WRITES_ENABLED` verilmezse
  **kapalı** (`false`); yeni bir sunucunun `production.env`'i (`initialize-deployment.sh`) ikisini `false` yazar. Deploy
  betikleri (`fast-deploy.sh`, `rollback.sh`, `deploy.sh`) ikisini her zaman Compose'a geçer: `production.env`'deki
  değeri, anahtar yoksa eskisi gibi `true` (`lib.sh` `read_write_switch`) ve Actions çalışmasında `::warning::`.
  Canlıda uyarı görünüyorsa sahibin adımı: iki satırı `production.env`'e açıkça yazmak
  (`MARKETPLACEHUB_EXTERNAL_WRITES_ENABLED=true`, `MARKETPLACEHUB_INVOICE_MARKETPLACE_DELIVERY_WRITES_ENABLED=true`).
- Migrate'in bağlantısı: `deploy/secrets/migrate_db_connection.txt` varsa onu (rol `marketplacehub_owner`), yoksa
  `app_db_connection.txt`'yi kullanır (`lib.sh` `resolve_migrate_connection`; RUNBOOK-GERI-ALMA bölüm 7).
- Deploy öncesi yedek **her zaman taze** alınır (`BACKUP_FORCE=true`); günün daha önceki seti yeniden
  kullanılmaz.
- `fast-deploy.sh` yeni sürümün, **bir önceki** sürümün (N-1) ve ondan öncekinin (N-2) `marketplacehub-{app,edge}:manual-<rev>`
  imajlarını tutar (`releases.tsv`'nin son üç satırı, `lib.sh` `recent_release_images`; denetim OPS-007), daha eskilerini
  siler: `rollback.sh` iki sürüm geriye yeniden derlemeden döner. Otomatik geri alma yalnız N-1'e döner.
- **Derleme önceliği** (denetim OPS-007): imajlar canlı PostgreSQL, API ve Worker ile aynı makinede derlenir. `fast-deploy.sh`
  `docker build`'i `nice -n 10` ve `ionice -c 2 -n 7` altında çalıştırır, ama bunlar yalnız `docker` istemcisini etkiler;
  derleme adımlarını dockerd çalıştırır. Gerçek sınır, adımların başladığı cgroup'tur: sahip `production.env`'e
  `MARKETPLACEHUB_BUILD_CGROUP_PARENT=<slice>` yazarsa `docker build --cgroup-parent <slice>` verilir. **Varsayılan boştur,
  canlıda hiçbir şey değişmez.** Kurulum ve doğrulama sahibin adımıdır (aşağıda "Derleme cgroup sınırı"). CI imajı
  GHCR'a iter ama deploy kullanmaz, sunucu kendi derler (bkz. "GHCR'a itme (F1)").
- Her deploy `install-backup-timer.sh` ile sunucudaki systemd birimlerini yeniler ve zamanlayıcıları
  etkinleştirir (bkz. İşletim).
- **Otomatik geri alma**: yeni sürüm başlamaz ya da doğrulanamazsa ve migration klasörü önceki sürümden
  beri değişmediyse `rollback.sh` önceki `manual-*` imajlarıyla otomatik çalışır (yedeksiz; şema aynı). Bir C# veri onarımı değiştiyse yine geri alır,
  ama onarımın yazdığı verinin kaldığını `::warning::` ile söyler.
  Deploy yine başarısız sayılır, alarm gider, sürüm `.hold`'a girer. Ayrıntı ve koşullar:
  [RUNBOOK-GERI-ALMA.md](RUNBOOK-GERI-ALMA.md) bölüm 2. Kapatmak: `RAVENCIA_AUTO_ROLLBACK=false`.
- **Sürüm doğrulaması** (`lib.sh` `verify_stack`: readiness → worker sağlığı → ön yüz; `fast-deploy.sh`, `deploy.sh` ve
  `rollback.sh`'ın kendi son kontrolü aynısını kullanır): tüm kenar istekleri sunucunun kendi DNS'ine değil loopback'e
  gider (`curl --resolve <host>:443:127.0.0.1`); URL, TLS SNI, Host başlığı ve sertifika doğrulaması gerçek sitenin
  aynısıdır. Ön yüz kontrolü (`<div id="root">` + ilk JS dosyası) yeniden oluşturulan caddy dinlemeye başlayana kadar
  2 sn arayla en çok 60 sn dener (`RAVENCIA_FRONTEND_RETRY_SECONDS`, `RAVENCIA_FRONTEND_WAIT_SECONDS`); süre dolunca
  eskisi gibi "Frontend root marker was not served." yazar ve otomatik geri alma + alarm çalışır. Neden: 21 Aralık 2026
  deploy'u (7057b82ea) caddy başladıktan 60 ms sonra bağlanamadı, ikinci denemede sunucu kendi adını çözemedi (DNS zaman
  aşımı) ve sağlam sürüm ~5 sn içinde gereksiz yere geri alındı.
- **Migration provası** (O12): CI migration'ları yalnız boş veritabanında dener. Deploy, taze yedekten
  sonra ve üretim migration'ından önce yeni imajın `migrate` komutunu o yedeğin izole bir geri yüklemesine
  karşı çalıştırır (`restore-drill.sh --migration-only`; ayrı ağ/volume, `marketplacehub_rehearsal_*`).
  Prova canlıdaki rol düzenini taklit eder (`deploy/secrets` içinde `migrate_db_connection.txt` varsa ya da
  `app_db_connection.txt` `marketplacehub_app` ise): geri yüklemeden sonra izole kümede
  `install-app-db-roles.sh --apply-isolated <prova konteyneri> <geçici dizin>` (canlı kümeye ya da canlı
  `deploy/secrets`'e bağlanmayı reddeder; parolalar rastgele ve geçici dizinde, iş bitince silinir) sahiplik, yetki ve
  varsayılan yetkileri kurar, migration `marketplacehub_owner` ile koşar, aylık tatbikatta API/Worker sağlığı
  `marketplacehub_app` ile denenir. Sıra: roller (`restore-roles.sql`) → `pg_restore` → rol kurulumu → migration (owner) → sağlık (app).
  Owner'ın yetkisiyle düşecek bir migration provada "prova: göç owner rolüyle düştü: <PostgreSQL hatası>" ile durur. Roller
  henüz kurulmamış sunucuda (sahip geçişi yapmadıysa) eski yol aynen sürer: her şey süper kullanıcıyla, son satırda
  `roles=superuser`. Geçen satırda `roles=owner+app` görünür (`Migration rehearsal passed: … roles=owner+app …`).
  Başarısız olursa ya da süre (`RAVENCIA_MIGRATION_REHEARSAL_TIMEOUT_SECONDS`, varsayılan 1200 sn) dolarsa
  deploy üretime dokunmadan durur. Bedeli tam bir `pg_restore` + migration süresidir (veritabanı boyutuna
  göre birkaç dakika); bu yüzden varsayılan `auto` yalnız `migrate` komutunun çalıştırdığı bir şey çalışan sürümden beri
  değiştiyse (ya da çalışan sürüm bilinmiyorsa) prova yapar: migration klasörü **ya da** migration'lardan sonra koşan C# veri
  onarımları. Onarımların dosyaları `src/MarketplaceHub.Infrastructure/Persistence/DatabaseMigrator.paths.txt` listesindedir; listeyi
  `DeployDataPathsArchitectureTests` derlenmiş koddan çıkarır (`DatabaseMigrator`'ın çağırdığı her metodun ve kullandığı sabitlerin dosyası), eksik ya da fazla
  satırda düşer ve eklenecek satırı yazar. Görmedikleri: Entity Framework'ün kendi kodu üzerinden çalışan model ayarı (kolon ya da tablo
  değişikliği zaten migration getirir; yalnız değer dönüşümünü değiştiren bir ayar görülmez), enum üyeleri, yansıma ve SQL'in çağırdığı
  veritabanı işlevleri. Kayıt kancaları kapsam dışıdır, çünkü hiçbir onarım `SaveChanges` çağırmaz (aynı sınıf bunu da denetler). Başka kod değişiklikleri provayı başlatmaz. Onarımların çoğu hatasını uyarıya çevirir: provada
  düşen bir onarım deploy'u ne `auto`'da ne `always`'te durdurur, adıyla `::warning::` olarak yazılır (canlıda da büyük olasılıkla atlanır, eski değerler kalır). Seçim:
  `RAVENCIA_MIGRATION_REHEARSAL` (elle) ya da `production.env` içinde
  `MARKETPLACEHUB_MIGRATION_REHEARSAL=auto|always|never`. Kök disk %80'in üstündeyse (ikinci bir veritabanı
  kopyası gerekir) ya da doluluk okunamıyorsa ve bunlardan biri değiştiyse (ya da çalışan sürüm bilinmiyorsa) deploy `auto`'da da
  `always`'te de üretime dokunmadan durur (yer açılır ya da migration kontrol edilip elle `RAVENCIA_MIGRATION_REHEARSAL=never` ile
  deploy edilir); hiçbiri değişmemişken (`always`) prova yalnız uyarıyla atlanır. Karar tablosunun testi: `tests/ops/test-migration-rehearsal-choice.sh`. Süre dolması üretimde de uzun sürecek bir migration demektir:
  bir pencere planlanıp elle `RAVENCIA_MIGRATION_REHEARSAL=never` ile deploy edilir.
- **Prova migration'dan önce düşerse** ("Migration rehearsal failed … production was not migrated"): canlı
  veritabanı ve çalışan api/worker/caddy değişmez, sürüm `.hold`'a girmez. Neden migration'ın kendisiyse düzeltme
  commit'i olağan yoldan gelir; neden geçiciyse (disk, ağ, kopma) aynı sha
  `gh workflow run deploy.yml --ref main` ile yeniden denenir: son başarılı deploy bu sha'yı içermediği için
  giriş betiği deploy'u yeniden çalıştırır.
- **Migration süresi**: `fast-deploy.sh` migrate konteynerini `docker wait` ile en çok 30 dakika bekler
  (`RAVENCIA_MIGRATION_TIMEOUT_SECONDS`, varsayılan 1800); süre dolarsa konteyneri durdurur (açık işlem geri
  alınır, eski yığın son tamamlanan migration'ın şemasıyla hizmete devam eder) ve deploy başarısız olur.
  `migrate` komutu (`DatabaseMigrator`) yalnız kendi oturumunda `lock_timeout=15s` ve
  `statement_timeout=20min` kullanır: eski API/Worker çalışırken `ALTER TABLE` kilit kuyruğunda bekleyip
  tüm yazmaları kilitlemez; kilit alınamazsa tüm çalıştırma 20 sn arayla 4 kez denenir. Uygulamanın normal
  sorguları bu ayarlardan etkilenmez. `CREATE INDEX CONCURRENTLY` yazmaları kilitlemediği için bu tür
  migration'lar kendi içinde `lock_timeout`'u kapatabilir. Deploy işinin GitHub süresi 90 dakikadır.

## GitHub Secrets

Deploy secret'ları 3 Kasım 2026'dan beri repo düzeyinde değil, **`production` environment'ında** (Settings →
Environments → production). Environment yalnız `main` dalından çalışan işlere açık; başka daldan tetiklenen bir iş
deploy anahtarını göremez. `main` ruleset'i ("main koruması") silmeyi ve force-push'u engeller ve commit'in
Validate `gate` kontrolünü geçmiş olmasını şart koşar (ship.sh sha'yı önce `codex/*` dalında doğruladığı için
bu kural ona engel olmaz).

| Secret (`production` environment) | Değer |
| --- | --- |
| `DEPLOY_HOST` | Sunucu IP/DNS adresi (Hostinger KVM 4) |
| `DEPLOY_USER` | `deploy` (3 Kasım 2026'dan beri; ayrı, kısıtlı kullanıcı, bkz. Güvenlik modeli) |
| `DEPLOY_SSH_KEY` | Deploy özel anahtarı (ed25519, tüm içerik) |
| `DEPLOY_KNOWN_HOSTS` | `ssh-keyscan` / sunucu host key satırı (`<host> ssh-ed25519 AAAA...`) |
| `ALERT_WEBHOOK_URL` | *(isteğe bağlı)* Validate (main) veya Deploy başarısız olunca sohbet webhook bildirimi; sunucudaki `alert_webhook_url.txt` ile aynı biçim. Validate `production` environment'ını kullanmadığından **repo düzeyinde** tanımlanır. Deploy hatası bu secret olmadan da sunucunun alarm e-postasıyla gelir ("Yayın hatası alarmı"); webhook yalnız SSH hiç bağlanamadığında tek ek kanaldır, yoksa orada GitHub'ın kendi e-postası kalır (denetim QA-003/OPS-008) |

Ship ve Live check iş akışlarının gizli değerleri (`SHIP_TOKEN`, `RAVENCIA_RO_SSH_KEY`, `RAVENCIA_RO_KNOWN_HOSTS`) ayrı bir `ship`
environment'ında durur: "Buluttan yayın ve canlı denetim".

Deploy, sunucuya hiç ulaşamayan SSH bağlantısını (TCP zaman aşımı/ret, SSH karşılama yok, DNS) yeniden
dener: ilk tur bir kez (10 sn) dener ve hemen yeni bir çalıştırıcıya devreder, sonraki iki tur en çok 3 kez dener (20 ve 40 sn
aralarla). Oturum açıldıktan sonraki bir hata yeniden denenmez (sunucudaki deploy
sürüyor olabilir), bu yüzden dağıtım iki kez koşmaz.

### SSH bağlantısı kurulamazsa: yeni çalıştırıcıda yeniden deneme (11 Aralık 2026)

GitHub çalıştırıcısından sunucuya SSH bazen hiç kurulamıyordu (aynı çalıştırıcıda tüm denemeler `Connection timed out`;
sunucu tarafında güvenlik duvarı açık, sshd'ye bağlantı girişimi bile ulaşmıyor: çalıştırıcının çıkış yolu sorunu).
`gh run rerun --failed` yeni bir çalıştırıcı aldığı için geçiyordu. İki katman bunu otomatikleştirir:

1. **`deploy.yml`: üç tur, her biri ayrı iş ve ayrı çalıştırıcı** (`deploy`, `deploy-retry-1`, `deploy-retry-2`; aynı "Deploy to
   server" betiği, üçü birebir aynı olmak zorunda). Her tur isteğini (`<sha>` ya da `<sha> redeploy`) `sha` çıktısı ile iş
   akışının tek `REQUEST_SUFFIX` kuralından kendisi kurar, çünkü GitHub sır değeri (`deploy`) içeren bir iş çıktısını aktarmaz;
   geçersiz ya da boş istekle sunucuya hiç bağlanılmaz. Bağlantı hiç kurulamayan tur (yalnız `status == 255` ve bağlantı öncesi
   hata kalıpları) yeşil biter ve `unreachable=true` çıktısı verir; sonraki iş yalnız buna bakarak (`needs` + `if`) başlar.
   Son işte (3) bu çıktı ayrı bir adımı kırar: `SSH never connected` (adı sabit, hiçbir sır değerini içermez). Bağlantı kurulduktan
   sonraki hata (oturum düşmesi, sunucudaki deploy hatası) hiçbir tur başlatmaz. `Verify production` yalnız gerçekten dağıtım
   yapmış turda koşar; `notify-failure` işi herhangi bir iş kırmızıysa bildirir. İzinler genişlemedi (`actions: write` yok),
   `concurrency` grubu (`production-deploy`) aynen duruyor.
2. **Yayın** (Ship iş akışı ve `ship.sh`'ın yerel yolu): "pushed" sonrası canlıya çıkışı beklerken commit'in Deploy koşusu `failure` olursa ve koşunun iş/adım listesinde (`gh run view <id> --attempt N --json jobs`) `SSH never connected` adımı
   kırmızıysa `gh run rerun <id> --failed`'i en çok **bir kez** dener (`deploy rerun: …` satırı); başka türde hatada yeniden
   denemez (`deploy failed: …`). Günlük metni bilerek okunmaz: GitHub günlükte sır değerlerini sözcük içinde bile maskeler
   (`redeploy` → `re***`, iş adı `***`; gerçek koşu 47663749603) ve `--log-failed` başarısız adımın betik kaynağını da basar,
   betiğe yazılmış bir işaret o adımın her hatasında eşleşirdi. Sonuç satırları `.claude/skills/ship/SKILL.md`'de.

**En çok bir gerçek dağıtım:** istek sunucuya yalnız bir bağlantı gerçekten kurulduğunda ulaşır. Bağlantı kurulamayan tur
sunucuda hiçbir şey çalıştırmaz; kurulan bağlantıdan sonraki tur başlamaz. Olmayacak bir yarış olsa bile sunucu girişi
(`ci-entrypoint.sh`) `~/deploy-logs/.lock` üzerinde `flock` ile sıraya girer ve son doğrulanmış deploy sha'yı zaten
içeriyorsa "already live" deyip çıkar. Testler: `tests/ops/test-deploy-ssh-retry.sh` (sahte `ssh`: üç tur zincirinde teslim
sayısı), `tests/ops/test-ship-deploy-rerun.sh` (sahte `gh`). Not: her iş `environment: production` kullanır; ortama onay
kuralı eklenirse her tur ayrı onay ister.


### Yayın hatası alarmı: sunucunun alarm e-postası (denetim QA-003/OPS-008, 21 Aralık 2026)

`ALERT_WEBHOOK_URL` hiç tanımlanmadığı için başarısız bir Deploy'u yalnız GitHub'ın kendi e-postası duyuruyordu. Sahibin kararı
("alarm bildirimleri ekli zaten ordan çek"): yeni bir GitHub secret'ı yok; alarm, host alarmlarının (yedek, disk, zamanlayıcılar)
kullandığı panel alarm e-postasından (`send-alert.sh`, Admin Paneli → Sunucu → Alarm E-postası; gönderen Gmail ve alıcılar) gider.

- **Ne zaman:** bir tur, SSH bağlantısı kurulduktan **sonra** kırmızı olduğunda: "Deploy to server" adımı başarısız (ya da
  zaman aşımıyla iptal) → `deploy-failed`; dağıtım bitti ama "Verify production" (`/health/live`) geçmedi → `verify-failed`.
  Her tur başarısız adımı `alert_kind` iş çıktısıyla bildirir (`ssh-step` / `verify-step`, üç turda aynı ifade; GitHub sır değeri
  `deploy`'u içeren bir çıktıyı aktarmaz, bu yüzden hiçbir çıktı değeri bu kelimeyi taşımaz); `notify-failure` işinin "Alert
  through the server" adımı bunu alarm türüne çevirir ve aynı deploy anahtarıyla aynı forced command'a bir SSH çağrısı daha yapar: `alert <tür> <40 hex sha> <run id>`
  (bağlanamazsa 15 sn sonra bir kez daha dener). Adım asla ikinci kez kırmızı olmaz; gönderilemezse `::warning::` yazar.
- **Sunucu tarafı** (`ci-entrypoint.sh`): istek tam olarak `^alert (deploy-failed|verify-failed|test) [0-9a-f]{40} [1-9][0-9]{0,19}$`
  olmalı ve en çok 100 karakter; başka her şey (fazla argüman, büyük harf/kısa sha, bilinmeyen tür, `;`, `$(...)`, satır sonu)
  **çıkış 2** ile reddedilir. Konu ve gövde sabit şablonlardır (Türkçe; tür, kısa/tam sha ve
  `https://github.com/emrekks/RavenciaEntegrasyon/actions/runs/<id>` bağlantısı); çalıştırıcıdan serbest metin gelmez.
  Alarm deploy kilidini beklemez (başarısız deploy onu hâlâ tutuyor olabilir), ayrı `~/deploy-logs/.alert-lock` kullanır.
  `send-alert.sh` önce root'a ait kopyadan (`/usr/local/lib/ravencia/deploy/scripts/`, her tam deploy yenilenir; yalnız-web yayını
  yenilemez, `deploy/scripts` değişince yayın zaten tam olur), yoksa repodan
  çalışır.
- **Tekrar yok:** tür+sha başına bir e-posta (`~/deploy-logs/alerts/<tür>-<sha>`, 30 günden eskiler silinir); aynı koşunun
  yeniden çalıştırılması "already sent; not sent again" der. Teslim edilemeyen alarm işaret bırakmaz, sonraki deneme gönderir.
  Sunucuda hiç alarm kanalı yoksa çıkış 1 ("No alarm channel is configured").
- **Açık günlük temiz:** Actions günlüğü herkese açıktır. Sunucu yalnız sabit satırlar basar; `send-alert.sh`'ın kendi çıktısı
  (alıcı, SMTP hatası) yalnız sunucuda `~/deploy-logs/alerts.log`'a yazılır. İş akışı ne alıcı ne posta ayarı görür.
- **SSH hiç bağlanamazsa** (üç tur da `SSH never connected`, ya da koşu SSH'tan önce düştüyse) alarm sunucudan geçemez:
  adım bunu `::warning::` ile söyler; bu durumu GitHub'ın kendi başarısız iş akışı e-postası karşılar. `ALERT_WEBHOOK_URL`
  tanımlıysa "Notify failure" adımı webhook'a da gönderir (değişmedi).
- **Kapsam dışı:** Ship iş akışının canlı denetimi `ship` environment'ında, yalnız salt okunur `ravencia-ro` anahtarıyla koşar;
  deploy anahtarı orada yoktur ve salt okunur giriş alarm göndermez. Deploy'un kendi "Verify production" hatası kapsanır.
- **Kurulum (bir kez, bu değişiklik sunucuya deploy edildikten sonra, `ubuntu` olarak):**
  `cd ~/RavenciaEntegrasyon && bash deploy/scripts/install-ci-deploy.sh` (argümansız: yalnız
  `/usr/local/bin/ravencia-ci-deploy` kopyasını yeniler; anahtar, kullanıcı ve sudoers değişmez). Kurulmadan önce eski kopya
  `alert ...` isteğini kullanım hatasıyla reddeder; adım yalnız uyarı yazar.
- **Canlıda güvenli deneme** (gerçek hata gerekmez; deploy etmez, depoya dokunmaz, `TEST:` konulu bir e-posta gönderir):
  sunucuda `ubuntu` olarak `/usr/local/bin/ravencia-ci-deploy "alert test $(git -C ~/RavenciaEntegrasyon rev-parse HEAD) 1"`.
  Beklenen satır `Alert test for <sha12> sent through the server's alarm channels.`; aynı komut ikinci kez "already sent" der.
  Yeniden denemek için başka bir sha verin (biçim yeterli, commit olması gerekmez). Tür `test`'i iş akışı asla göndermez.
- Testler: `tests/ops/test-ci-entrypoint.sh` (kabul edilen türler, reddedilen girdiler ve enjeksiyon denemeleri, tekrar
  engeli, çıktıda alıcı olmaması), `tests/ops/test-deploy-failure-alert.sh` (iş akışı adımı: yalnız bağlantı kurulmuş bir
  turun hatasında, sahte `ssh` ile istek biçimi).

## Güvenlik modeli

- Deploy anahtarı yalnız **`deploy`** kullanıcısında, `/home/deploy/.ssh/authorized_keys` içinde
  `restrict,command="/usr/local/bin/ravencia-ci-deploy"` ile kısıtlıdır: shell, port yönlendirme ve başka komut
  çalıştıramaz. Hem anahtar dosyası hem script root'a aittir; repo pull'u ya da `deploy` kullanıcısı bu yetkiyi
  değiştiremez. `deploy`'un şifresi kilitli ve tek `sudo` hakkı bu scripti repo sahibi olarak çalıştırmaktır
  (`/etc/sudoers.d/ravencia-deploy`: `deploy ALL=(ubuntu) NOPASSWD: /usr/local/bin/ravencia-ci-deploy`). Script
  `deploy` olarak başlayınca isteği doğrular ve `sudo -n -u ubuntu` ile kendini yeniden çalıştırır; repo,
  `~/deploy-logs` ve kilit `ubuntu`'da kalır. sshd `AllowUsers ubuntu deploy ravencia-ro`.
  Not: deploy zinciri (`fast-deploy.sh`) bugün `ubuntu`'nun şifresiz `sudo`'suyla Docker'ı yönetir; güvenlik
  planındaki A4 (`ubuntu`'dan `NOPASSWD` kaldırma) bu zincir root'a taşınmadan yapılamaz.
- **Salt okunur erişim (`ravencia-ro`)**: Claude'un `/prod-sql`, `/prod-logs` ve `ship.sh` kontrolleri ayrı bir
  kullanıcıyla ve parolasız ayrı bir anahtarla (`~/.ssh/ravencia_ro`, yalnız bu iş için) girer. Zorunlu komut
  `/usr/local/bin/ravencia-ro` (`deploy/scripts/readonly-entrypoint.sh`, root'a ait) yalnız şunları kabul eder:
  `sql [-x]`, `version` (kurulu dosyanın SHA-256 değeri), `status`, `images`, `host` (disk, `ravencia-*` zamanlayıcıları ve journal'ı, başarısız birimler, yedek
  setleri ve boyutları, CrowdSec durumu), `logs`, `errors`, `journal`, `top-queries`. Tek `sudo` hakkı bu scripti root olarak
  çalıştırmaktır (`/etc/sudoers.d/ravencia-ro`). Kurulum/yenileme:
  `bash deploy/scripts/install-readonly-access.sh ["$(cat ravencia_ro.pub)"]`.
  **`sql` sınırı veritabanı rolüdür:** psql `ravencia_ro` rolüyle bağlanır (`install-readonly-db-role.sh`, aynı
  kurulumda çalışır): süper kullanıcı değil, uygulama şemalarında `SELECT` hakkı var ama gizli sütunlar hariç (denetim
  SEC-005, 6 Aralık 2026: `iam.users."PasswordHash"`/`"SecurityStamp"`, `iam.user_security` TOTP sırları,
  `iam.recovery_codes."CodeDigest"`, `iam.user_sessions."TokenHash"`, `iam.user_tokens."Value"`,
  `integration.platform_credentials."ProtectedPayload"`, `integration.webhook_subscriptions."ProtectedVerifierSecret"`/
  `"RouteTokenHash"`; liste betikte, bu sütunları taşıyan tablolarda `SELECT *` reddedilir, sütun adı yazılır;
  sipariş, iade, fatura satırları ve alıcı bilgileri okunur kalır), `pg_read_all_stats`/`pg_read_all_settings`, rol ayarı olarak
  `default_transaction_read_only=on`, 60 sn `statement_timeout` (ifade başına) ve 120 sn `transaction_timeout` (isteğin tamamı), şifresiz (yalnız konteynerin unix soketinden,
  yani root gerektiren `docker exec` ile girer; ağdan scram şifresi gerekir). Yazma, `COPY … TO PROGRAM` ve sunucu
  dosyası okuma rol izniyle reddedilir. İkinci katman olarak betik SQL'i `BEGIN READ ONLY … ROLLBACK` içine alır ve
  metni psql'e `-c` ile verir (bu yolda psql komut, ters tırnak ya da `:değişken` aramaz); psql kapta root değil `nobody` olarak
  çalışır. Baştan reddedilenler: metnin herhangi bir yerinde ters bölü ya da ters tırnak (hiçbir psql komutu yok; genişletilmiş
  çıktı için `sql -x`, yani `run.sh -x`), sonunda `;` olmayan son ifade dahil SELECT/WITH/VALUES/TABLE/EXPLAIN/SHOW ile
  başlamayan ifade (COMMIT, ROLLBACK, SET, RESET, BEGIN ...), bunlardan başkasını açıklayan EXPLAIN, ifade içinde
  INSERT/UPDATE/DELETE/MERGE/INTO/CREATE/FOR SHARE sözcüğü, yan etkili ya da bekleten fonksiyonlar (`pg_` ile başlayanlardan
  yalnız betikteki `pg_read_functions` listesi geçer; `pg_sleep`, danışma kilitleri ve listede olmayan her `pg_` adı reddedilir; noktadan
  sonraki ad da çağrı sayılır, çünkü PostgreSQL `(50::float8).pg_sleep` yazımını `pg_sleep(50)` olarak çalıştırır, yalnız `pg_catalog` tablo ve görünümleri hariç),
  uygulama şemalarının fonksiyonları (`integration.take_rate_token`), blok yorum, tırnak dışında `$`, `U&` metinleri, kapanmamış tırnak, 100 KiB'ı aşan istek. 8 MiB'ı aşan yanıt orada kesilir (açık uyarı ve çıkış kodu 3). psql kabın içinde 130 saniyede bitirilir, yanıtı
  kimse okumasa da (PostgreSQL okumayan istemciyi beklerken kendi süre sınırlarını işletmez). Süzgeç sınır
  değildir: kabın yerel soketi parolasızdır (`trust`), yani kapta kabuk açabilen biri süper kullanıcı da olabilir.
  `logs` ve `journal` deseni en çok 500 bayttır ve en çok 60 saniye, 1 GiB bellekle çalışır; süresi dolan, bozuk ya da çok karmaşık desen "bulunamadı" gibi görünmez, hata verir.
  **Sunucudaki kopya deploy ile yenilenmez:** deploy yalnız `~/RavenciaEntegrasyon` klasörünü çeker, `/usr/local/bin/ravencia-ro`
  elle kurulur. `readonly-entrypoint.sh` değişince, değişiklik `main`'den deploy edildikten sonra sunucuda `ubuntu` olarak:
  ```bash
  cd ~/RavenciaEntegrasyon
  sudo cp -p /usr/local/bin/ravencia-ro "/root/ravencia-ro.$(date +%Y%m%d-%H%M%S)"   # tarihli ad: önceki yedeğin üzerine yazılmaz
  bash -n deploy/scripts/readonly-entrypoint.sh && sudo install -o root -g root -m 0755 deploy/scripts/readonly-entrypoint.sh /usr/local/bin/ravencia-ro
  bash deploy/scripts/install-readonly-db-role.sh
  ```
  Son satır her kurulumda çalıştırılır: `ravencia_ro` rolünün izinlerini ve süre sınırlarını (`statement_timeout`,
  `transaction_timeout`) yazar, tekrar çalıştırmak bir şey bozmaz. `install-readonly-access.sh` betiği ve rolü birlikte kurar, yedek almaz.
  Doğrulama (kendi bilgisayarınızdan): `ssh -i ~/.ssh/ravencia_ro ravencia-ro@<sunucu> version` ile
  `git show origin/main:deploy/scripts/readonly-entrypoint.sh | sha256sum` aynı değeri vermeli; ardından `/prod-sql -c "SELECT 1"`,
  `/prod-sql -x -c "SELECT 1"` ve `/prod-logs top-queries 5` yanıt vermeli. Geri alma
  (yedekler: `sudo ls -1 /root | grep ravencia-ro`): `sudo install -o root -g root -m 0755 /root/ravencia-ro.<tarih> /usr/local/bin/ravencia-ro`.
- Sunucu host key'i `StrictHostKeyChecking=yes` ile sabitlenir.
- Deploy işi repo kodunu çalıştırmaz; yalnızca SSH ile SHA gönderir.
- Actions'lar commit SHA ile sabitlenmiştir (yorumda sürüm). `.github/dependabot.yml` haftalık
  (Pazartesi 06:00 TR) actions, Docker (kök + `deploy/caddy`), compose (PostgreSQL), npm ve NuGet
  güncellemesi önerir; her PR Validate'ten geçer, hiçbiri otomatik birleşmez. PostgreSQL digest'i
  değişirse `deploy/backup/restore-drill.sh` elle eşitlenmelidir.
- Validate, Docker Hub imajlarını önce açık kopyalarından çeker: Dockerfile tabanları (`node`, `caddy`) `.github/scripts/docker-mirror.sh` →
  `mirror.gcr.io`; PostgreSQL ise `deploy/compose/compose.yaml` içindeki imajın aynı digest ile GHCR kopyasından
  (`ghcr.io/<sahip>/ci-mirror/postgres`; `image-mirror` işi yoksa kopyalar, `.github/scripts/pg-image.sh`), o olmazsa `public.ecr.aws`,
  ikisi de olmazsa Docker Hub. İlk koşuda kopya otomatik oluşur; GHCR paketi bir kez **public** yapılmalı (Packages → ci-mirror/postgres →
  Package settings → Change visibility), yoksa işler ECR kopyasına düşer. Digest sabit olduğu için içerik değişmez. Neden: 16 Aralık 2026'da
  Docker Hub GitHub koşucularını bir saat reddetti; 19 Aralıkta PostgreSQL servis imajı "Data limit exceeded" ile çekilemedi.

### Dependabot gözden geçirme rutini (haftalık, ~15 dk; OPS-014, 7 Aralık 2026)
PR'lar birikmesin diye her Pazartesi öğleden önce (öneriler 06:00'da açılır):
1. `gh pr list --author app/dependabot --state open` — her PR'ın Validate sonucu ve yaşı. 4 haftadan eski PR kalmaz:
   ya birleşir ya gerekçesiyle kapatılır (`gh pr close <n> --comment "<neden>"`).
2. **Minor/patch grupları** (actions, `web-minor-patch`, `nuget-minor-patch`, dotnet/edge imajları; `mobile-minor-patch`'te ayrıca `iOS`): Validate yeşilse
   ve değişiklik notunda kırıcı bir şey yoksa birleştirilir. Birleştirme normal ship yoludur: `main`'e giden her sha
   önce Validate'ten geçer, Deploy onu izler; birden çok grup aynı gün tek ship'te toplanır.
3. **Major sürümler** (ör. TypeScript 7, `ignore` altında olanlar) ve **güvenlik denetimine giren paketler**
   (HtmlSanitizer, Npgsql, ASP.NET) ayrı bir dalda, kendi testleriyle ele alınır; PR doğrudan birleştirilmez.
   Şimdilik gelemeyen majörler `dependabot.yml`'de nedenleriyle birlikte `ignore` altındadır (`typescript` 7: typescript-eslint desteklemiyor, bu yüzden `npm run typecheck` `typescript-7` takma adıyla (`npm:typescript@7.1.2`, yerel Go derleyicisi) koşar, eslint ve betikler `typescript` 6.0.3'te kalır; ESLint 10,
   SignalR istemcisi 11, jsdom 31, .NET 11 imajları ve `Microsoft.*`/Serilog.AspNetCore 11): PR listesi yalnız işlenebilir
   PR'ları tutar. Engel kalkınca ilgili `ignore` satırı silinir; Dependabot PR'ı o hafta yeniden açar.
4. **PostgreSQL imajı** (compose PR'ı): yalnız minör/yama (18.x). Digest dört dosyada aynı olmalı: `deploy/compose/compose.yaml`
   (dört servis), `deploy/backup/restore-drill.sh`,
   `deploy/backup/restore-drill-pitr.sh` ve `deploy/backup/offsite-drill.sh`. Sıra: (a) dalda dört yerin hepsini yeni
   digest'e çek; (b) Validate'in PostgreSQL şeritleri yeni imajla yeşil; (c) ship; deploy postgres konteynerini yeni
   imajla yeniden yaratır (veri dizini aynı, minör sürümde dump/restore gerekmez); (d) aynı gün
   `ravencia-restore-drill.service`'in bir sonraki koşusunu (ya da sahip onayıyla elle tetiklenen koşuyu) ve
   `/prod-logs status` ile postgres'in `healthy` olduğunu doğrula. Geri dönüş: eski digest'e dönen commit'i ship et
   (minör sürümler arası veri biçimi aynıdır). Şu an PostgreSQL 18.7; 21 Aralık 2026'da bu rutinle
   18.6'dan güncellendi.
5. Haftalık Trivy taraması (`image-scan.yml`) kırmızıysa önce onun önerdiği güncelleme ele alınır.

## Anahtarı yenileme / kurulum

```bash
ssh-keygen -t ed25519 -N "" -C github-actions-ravencia-deploy -f deploy_key
# sunucuda, ubuntu olarak repo kökünden (deploy kullanıcısını, sudoers kuralını ve AllowUsers'ı da kurar;
# /home/deploy/.ssh/authorized_keys'i bu tek anahtarla yeniden yazar):
bash deploy/scripts/install-ci-deploy.sh "$(cat deploy_key.pub)"
```

`DEPLOY_SSH_KEY` secret'ını güncelleyin (`DEPLOY_USER` = `deploy`). Anahtar `ubuntu`'nun `authorized_keys`'inde
durmamalıdır. Argümansız `install-ci-deploy.sh` yalnız `/usr/local/bin/ravencia-ci-deploy` kopyasını yeniler.

## Veritabanı bağlantısı ve PostgreSQL

- Test bağlantısı: Validate'in PostgreSQL şeritleri `MARKETPLACEHUB_TEST_CONNECTION` dizesine `Options=-c jit=off` ekler; üretim bağlantıları
  zaten `DependencyInjection.WithoutJit` ile JIT'siz açıldığından testler üretimle aynı ayarda koşar (JIT derlemesi büyük bir test sorgusunu
  30 sn komut zaman aşımının ötesine taşıyabiliyordu, 11 Aralık 2026).
- `app_db_connection.txt`: `...;Maximum Pool Size=25;Timeout=15;Command Timeout=120`.
  API ve Worker aynı dosyayı okur; dosyadaki 25 **API'nin** havuzudur. Worker 20 şerit yuvası çalıştırır ve
  kira yazımları ayrı havuzdan gittiği için ana havuzda `yuva + 10 = 30` bağlantıya ihtiyaç duyar (`WorkerLanes.RequiredPoolSize`); Worker'ın
  `appsettings.json`'undaki `Database:MaxPoolSize=55` yalnız Worker sürecinde dosyadaki değerin yerine geçer
  (ortam değişkeni `Database__MaxPoolSize` ile değiştirilebilir). Küçük havuzların sınırı koddadır: paylaşılan hız
  sınırlayıcı 5 ve devre deposu 3 (API'de ve Worker'da), kira yazımları 5 (yalnız Worker'da). Havuz dışında API bir `LISTEN`
  bağlantısı, Worker bir `LISTEN` ve bir lider kilidi bağlantısı tutar. Üst sınırlar: API 25 + 5 + 3 + 1 = 34, tek Worker
  55 + 5 + 5 + 3 + 1 + 1 = 70, toplam 104; `max_connections=150` altında migrate/yedek/psql için 46 kalır. Gizli dosyada değişiklik gerekmez;
  mevcut sunucular yeni değerleri bir sonraki deploy'la alır. Worker açılışta havuzu loglar
  (`database pool of 55 (needs at least 30)`), küçükse uyarır. Yeni kurulumda `initialize-deployment.sh`
  dosyayı yazar; **havuz sınırı hiç olmayan eski sunucuda elle eklenir** (bkz. "Eski bir sunucuda eksikse"). Eksikse deploy
  betikleri uyarı basar. Birden çok worker kopyasında (canlıda 2, "İkinci worker") her kopya havuzun ve yuvaların payını alır
  (`WorkerReplicas.cs` › `Overrides`: iki kopyada havuz 28, kopya başına 12 yuva); üst sınır 2 × 43 + 34 = 120 bağlantı
  (hesap: RUNBOOK-GERI-ALMA.md bölüm 17). Tam yayında iki API kopyası birlikteyken 34 daha eklenir: tek Worker'la 138, iki Worker'la
  **154, yani `max_connections=150`'nin üstünde** (RUNBOOK-GERI-ALMA.md bölüm 10, "İki kopya birlikteyken").
- PostgreSQL (`compose.yaml`, 16 GB sunucuya göre): `max_connections=150`, `shared_buffers=1536MB`,
  `effective_cache_size=8GB`, `work_mem=16MB`, `maintenance_work_mem=512MB`, `log_min_duration_statement=2000`
  (2 sn üstü sorgular loglanır), `shm_size: 1g`; konteyner sınırı 6 GB / 3 CPU. API, Worker ve migrate her biri
  1,5 GB / 2 CPU. Bu ayar değişikliği ilk deploy'da postgres konteynerini yeniden yaratır
  (birkaç saniyelik bağlantı kesintisi; API/Worker yeniden bağlanır).

### Migration kuralları

EF her migration'a o günkü modelin tamamını taşıyan bir `.Designer.cs` yazar (~440 kB) ve her derleme bunları okur. Canlıya çıkmış eski
migration'larda bu kopya gerekmez: `node .claude/scripts/trim-migration-models.mjs` en yeni 3'ü ve SQL'i bu kopyaya göre yazılan birkaçı dışındakileri
boşaltır (`Up` ve `Down` değişmez, üretilen SQL aynı kalır). 15'ten fazla kopya birikince `ops` işi kırmızı olur ve bu komutu söyler.

Deploy önce migration'ı uygular, yeni API/Worker ancak sonra başlar (`fast-deploy.sh`); arada **eski kod yeni şemayla**
çalışır (OPS-006'dan beri eski API, yeni kopya sağlıklı olana dek ~10-20 sn daha, yenisiyle yan yana) ve yeni sürüm
açılmazsa şema değiştiği için otomatik geri alma yapılmaz. Bu yüzden yeni bir migration'ın `Up()`'ı:

1. **Yalnız eklemeli** olur: yeni tablo, nullable ya da varsayılanlı sütun, index, veri doldurma. Sütun/tablo silme,
   yeniden adlandırma, sütunu NOT NULL yapma **iki sürümde** yapılır (genişlet-daralt): önce kod sütunu okumayı/yazmayı
   bırakır ve canlıya çıkar (migration'sız), sonraki sürümdeki migration silmeyi yapar ve dosyasında
   `// expand-contract: phase 2 of <önceki migration>` yorumunu taşır.
2. **Uzun kilit tutmaz**: satırı olan bir tabloya index `CREATE [UNIQUE] INDEX CONCURRENTLY` ile eklenir
   (`AddProductVariantModelCodeIndex` kalıbı: `SET lock_timeout = 0`, `DROP INDEX CONCURRENTLY IF EXISTS`, `CREATE ...
   CONCURRENTLY`, `RESET lock_timeout`, hepsi `suppressTransaction: true`; modelde `HasIndex` aynı adla kalır). Var olan
   tabloya FK ya da CHECK `... NOT VALID` ile eklenir, ardından ayrı ifadede `VALIDATE CONSTRAINT` (yazmaları bloke etmez);
   UNIQUE/PRIMARY KEY önce `CONCURRENTLY` index, sonra `ADD CONSTRAINT ... USING INDEX`. Sütun türü değişikliği
   (`ALTER COLUMN ... TYPE`) tabloyu ACCESS EXCLUSIVE altında baştan yazar: yeni sütun eklenip doldurulur (genişlet-daralt).
   Aynı migration'ın yarattığı tabloda düz `CreateIndex`/`AddForeignKey` serbesttir. Bilinçli istisna (birkaç satırlık
   tablo, yeniden yazmayan varchar genişletmesi): dosyaya `// migration-lock-ok: <neden>`.
3. **Bastırılmış komutlar önce gelir**: EF, ilk `suppressTransaction: true` komutunda açık transaction'ı commit eder; ondan
   önceki komutlar kalıcı olur, bastırılmış komut yarıda kalırsa yeniden çalıştırma var olan sütunda durur. Bu yüzden
   `suppressTransaction` komutları transactional komutlardan sonra gelemez (`CustomerSearchName` sırası); bu kurala
   `migration-lock-ok` istisna sağlamaz.

`tests/ops/migration-guard.sh` bu kuralları 20261115000000 ve sonrası migration'larda denetler (Validate `ops` işi,
`tests/ops/test-migration-guard.sh`); önceki migration'lar canlıda uygulanmış olduğundan denetlenmez.

## Loglar (journald)

Üretimde postgres, migrate, api, worker ve caddy `journald` sürücüsüyle loglar
(`compose.production.yaml`, `!override`); konteyner her deploy'da yeniden yaratılsa da loglar kalır.
Yerel pilot (`compose.yaml` tek başına) `json-file` kullanmaya devam eder.

```bash
journalctl CONTAINER_NAME=marketplacehub-api-1 + COM_DOCKER_COMPOSE_SERVICE=api --since -1h
journalctl CONTAINER_NAME=marketplacehub-worker-1 -f
journalctl CONTAINER_NAME=marketplacehub-caddy-1 --since today -o cat | jq .   # Caddy JSON erişim logu
docker logs $(sudo docker ps -q --filter label=com.docker.compose.service=api | head -n 1)      # journald sürücüsüyle de çalışır
```

Saklama host'un journald sınırlarına bağlıdır; önerilen `/etc/systemd/journald.conf.d/ravencia.conf`:

```ini
[Journal]
SystemMaxUse=2G
MaxRetentionSec=30day
```

(`sudo systemctl restart systemd-journald`.)

## Kenar (Caddy)

- `/health/live` herkese açık (yalnız süreç canlılığı; dış uptime izleyicisi ve Deploy doğrulaması).
- `/health/ready`, `/health/queues` yalnızca özel kaynak adreslerine (`remote_ip private_ranges`) yanıt
  verir; dışarıya `404`. Sunucu üstündeki betikler loopback'ten girer:
  `curl --resolve panel.ravencia.com:443:127.0.0.1 https://panel.ravencia.com/health/ready`.
- `Clear-Site-Data: "cache"` yalnızca `/api/v1/auth/*` 401 yanıtlarına eklenir.
- `/api/*` ve `/hubs/*` yanıtları sıkıştırılmaz (BREACH sınıfı); statik dosyalar ve SPA kabuğu
  zstd/gzip ile sıkıştırılmaya devam eder. `/assets/*` altındaki betik ve stil dosyalarının brotli (`.br`) ve
  zstd (`.zst`) kopyaları derlemede en yüksek seviyede üretilir (`scripts/precompress-assets.mjs`, `npm run build`
  ve `build:assets` içinde) ve Caddy `file_server { precompressed br zstd }` ile onları olduğu gibi gönderir (ana CSS
  89 KB zstd yerine ~57 KB brotli); ikisini de kabul etmeyen istemci `encode` ile sıkıştırılır.
  İstisna (9 Kasım 2026, hız planı P4; 10 Kasım genişletildi): `GET /api/v1/products`,
  `/api/v1/products/{id}`, `/api/v1/catalog/categories/{id}/attribute-requirements`, `/api/v1/catalog/attributes`,
  pazaryeri referans listeleri (`/api/v1/reference-data/categories…`, `…/attribute-values`,
  `/api/v1/mappings/attribute-values/batch`), raporlar (`/api/v1/reports/sales`, `order-profitability`, `stock`,
  `payouts`, `payouts/lines`, `ad-report`, `price-assumptions`), `/api/v1/jobs/page`, `/api/v1/jobs/counts`,
  `/api/v1/dashboard/performance` ve komisyon tarifesi satırları (`/api/v1/connections/{id}/commission-tariffs/{id}/rows`)
  yalnız panelin kendi isteklerinde (`Sec-Fetch-Site: same-origin`) sıkıştırılır. Gövdeler tek tek incelendi: jeton,
  oturum değeri ya da taşıyıcı bağlantı yok (görseller yalnız oturumla açılan `/files/` bağlantıları ya da pazaryeri
  CDN adresleri), arama terimi geri yansıtılmaz (imleç şifreli); başka sitenin başlattığı istek sıkıştırılmadığından
  saldırgan BREACH'in gerektirdiği istekleri yaptıramaz. Siparişler/faturalar ve fatura çalışma alanı (taşıyıcı fatura
  bağlantıları), `/public/*` (erişim jetonları), `/auth/*`, `/hubs/*` ve diğer tüm uçlar sıkıştırmasız kalır. Gerekçe
  Caddyfile.production yorumunda.
- HTTP/3 0-RTT kapalı (`servers { 0rtt off }`): `remote_ip` eşleyicisi TLS el sıkışması bitmemiş (early data)
  isteğe `425 Too Early` döndürüyordu (günde ~300, tarayıcı yeniden gönderiyordu).
- İstek sırları Caddy'nin hiçbir günlük satırına yazılmaz: sunucunun iç anahtarı (`X-Ravencia-Host-Token`,
  `alert-settings-sync.sh` gönderir), CSRF belirteci ve yineleme anahtarları düşürülür, sorgu dizgisi kesilir, webhook ve
  herkese açık fatura bağlantısı yolundaki jeton `***` olur (API günlüğündeki `SecretPathEnricher` kuralı). Erişim
  günlüğünde sitenin `log` bloğu, hata günlüğünde (`http.log.error`, API kapalıyken dönen 502'ler) genel ayarlardaki
  `log` bloğu aynı alanları süzer. `tests/ops/test-caddy-proxy.sh` metni, Validate'in `image-edge` işi
  (`tests/ops/edge-log-secrets.sh`) derlenmiş imajın günlüğünü sınar.
- Caddyfile her imaj derlemesinde `caddy adapt` ile doğrulanır (CI `image-edge` işi dahil).
- **IPv6 ziyaretçiler (G3):** `edge` ağı yalnız IPv4 olduğundan, sunucuya IPv6 ile gelen bağlantıyı
  Docker'ın `docker-proxy` süreci (userland-proxy) karşılar ve Caddy'ye köprü ağ geçidinin özel IPv4
  adresinden iletir. Bu durumda tüm IPv6 ziyaretçiler tek bir özel adres gibi görünür: hız sınırı ve
  giriş engelleri (`ClientNetwork`) hepsine ortak işler, `remote_ip private_ranges` ise `/health/ready`
  ve `/health/queues`'u onlara açar. Gerçek adresin Caddy'ye ulaşması için sunucuda `edge` ağında IPv6
  açılmalıdır (`daemon.json`: `"ipv6": true, "ip6tables": true` ve ağa `enable_ipv6`). Bunun yerine
  `"userland-proxy": false` seçilirse vekil devreden çıkar ama IPv6 bağlantılar hiç iletilmez; o zaman AAAA
  kaydı kaldırılmalıdır. Canlıda bir IPv6 istemciden istek atıp Caddy erişim
  kaydındaki `remote_ip` değerinin istemcinin adresi olduğu doğrulanmalıdır. Sunucunun AAAA kaydı yoksa
  bu durum oluşmaz. Bkz. `deploy/compose/compose.yaml` içindeki `caddy` notu.
  **Canlıda 3 Kasım 2026'dan beri `"userland-proxy": false`** (AAAA kaydı yok, ufw IPv6'da yalnız 22'yi açıyor):
  80/443 IPv6'da hiç dinlenmez; IPv4 istemcilerin adresi Caddy'de olduğu gibi görünür, sunucudaki loopback
  kontrolleri (`--resolve …:127.0.0.1`) köprü ağ geçidi adresiyle gelir ve `/health/ready` onlara 200 döner.
- `/.well-known/apple-app-site-association`: iPhone uygulamasının (`com.ravencia.panel`) panelin kayıtlı parolasını kullanabilmesi için
  Apple'ın okuduğu dosya; `application/json`, bir saat önbellek, içinde yalnız `webcredentials`. Team ID `production.env`'deki
  `MARKETPLACEHUB_APNS_TEAM_ID`'den gelir; değer yoksa ya da biçimi bozuksa adres 404 döner, panelin sayfası dönmez.
  `tests/ops/test-caddy-app-association.sh` metni, Validate'in `image-edge` işi derlenmiş imajın yanıtını sınar.
- `/.well-known/security.txt` (RFC 9116): `Contact: mailto:destek@ravencia.com`, `Preferred-Languages: tr, en`,
  `Canonical`, `Expires` bir yıl ileri. Süre dolmadan 30 gün önce CI `ops` işi kırmızıya döner; o zaman
  `Caddyfile.production`'daki `Expires` satırı bir yıl ileri alınır.

## Konteyner sertleştirme (güvenlik planı U3)

| Servis | Kullanıcı | Yetenekler | Kök dosya sistemi | `pids_limit` |
| --- | --- | --- | --- | --- |
| `api`, `worker`, `migrate` | imajın `APP_UID` 1654'ü | hiçbiri (`cap_drop: ALL`) | salt okunur; `/tmp` tmpfs 256 MB, iki veri volume'ü yazılabilir | 1024 |
| `caddy` | `10080:10080` (root değil) | sınır kümesinde yalnız `NET_BIND_SERVICE`; etkin küme boş | salt okunur; `/tmp` tmpfs, `/data` ve `/config` volume | 256 |
| `caddy-volumes` (tek seferlik) | root | `CHOWN`, `DAC_OVERRIDE`, `DAC_READ_SEARCH`, `FOWNER` | — (ağ yok) | 32 |
| `postgres` | entrypoint root, sonra `postgres` (gosu) | `CHOWN`, `DAC_OVERRIDE`, `FOWNER`, `SETGID`, `SETUID` | yazılabilir (soket ve kilit dosyaları) | 512 |
| `backup` (tek seferlik) | root | `DAC_READ_SEARCH` (1654'e ait özel dosyaları okumak için) | yazılabilir | 128 |

Hepsinde `no-new-privileges:true`. Notlar:

- **Caddy root olmadan 80/443'ü** `net.ipv4.ip_unprivileged_port_start=0` ile açar (konteynerin kendi ağ
  ad alanında; Docker 20.10'dan beri varsayılan, burada açıkça yazılı). `cap_add: NET_BIND_SERVICE` yine de
  durur: imajdaki `/usr/bin/caddy` dosyası `cap_net_bind_service+ep` dosya yeteneği taşır ve bu yetenek sınır
  kümesinde yoksa çekirdek dosyayı hiç çalıştırmaz (`exec caddy failed: Operation not permitted`).
  `no-new-privileges` ve root olmayan kullanıcı yüzünden süreç yeteneği almaz (`CapEff` 0).
- **`caddy-volumes`**, her Caddy başlangıcından önce `/data` ve `/config`'i 10080'e devreder. Caddy root
  çalışırken yazılan sertifikalar root'a ait ve 0600'dür; bu adım olmadan Caddy onları okuyamaz, yeni
  sertifika da yazamaz. İlk deploy'dan sonra bir şey değiştirmez. `rollback.sh` `--no-deps` kullanır;
  devir zaten yapılmış olduğundan etkilenmez.
- Bu servislerden birine yeni bir yazma yolu gerekirse (`/tmp` dışında) önce volume ya da tmpfs eklenir;
  aksi halde süreç `Read-only file system` hatası alır.
- CI `ops` işi birleştirilmiş Compose'da bu ayarların durduğunu denetler.

## İmaj güvenlik taraması (U4)

- Validate: `image-app` çalışma imajını (`docker build .`), `image-edge` kenar imajını derler ve
  Trivy ile tarar (`aquasecurity/trivy-action`, SHA sabitli; Trivy v0.70.0). **Yaması yayımlanmış
  CRITICAL** bir açık (taban imaj paketi ya da NuGet) Validate'i durdurur: digest'i ya da paketi güncelleyin.
  Yaması olmayanlar (`--ignore-unfixed`) durdurmaz.
- `Image Scan` iş akışı (`.github/workflows/image-scan.yml`) her Pazartesi 07:00 TR'de `main`'den aynı iki
  imajı derleyip tarar; bulgu varsa çalışma kırmızı olur ve "Image scan: fixable CRITICAL vulnerabilities
  in the … image" başlıklı bir issue açılır (açıksa yorum eklenir). Tarama rapor bırakmadan çökerse (ör. açık veritabanı inmedi)
  çalışma yine kırmızıdır, "did not finish" hatasını yazar ve issue açmaz. Elle: Actions → Image Scan → Run workflow.

## Panel MFA zorunluluğu (H2)

`Security__RequireMfaForElevatedRoles` açıkken doğrulama uygulaması kurulu olmayan OWNER/ADMINISTRATOR
hesabı giriş yapabilir, okuyabilir ve MFA kurabilir (`/api/v1/auth/*` açık) ama başka hiçbir değiştirme
isteği (POST/PUT/PATCH/DELETE `/api/v1/*`) yapamaz: `403 MFA_ENROLLMENT_REQUIRED`. Webhook'lar
(`/api/v1/hooks/*`) ve diğer roller etkilenmez. MFA durumu her istekte oturum sorgusundan okunur; TOTP
kurulunca kısıt hemen kalkar. Bugün **kapalı** (`compose.production.yaml`, varsayılan `false`).
Aynı kuralı sahip panelden de açabilir: Ayarlar › Güvenlik › Authenticator › "Sahip ve Yöneticiler İçin Zorunlu"
(`iam.tenant_settings` `security-policy`; yalnız kendi TOTP'si etkin sahip açar). İkisinden biri açıksa kural işler.

Açmak (yalnız sahip TOTP'yi kurduktan sonra):

1. Panelde sahip hesabıyla Güvenlik → iki adımlı doğrulamayı kurun, kurtarma kodlarını saklayın. Durum:
   `select "UserId", "TotpState" from iam.user_security` → sahip için `ENABLED`.
2. Diğer OWNER/ADMINISTRATOR hesapları da kurmuş olmalı (kurmayan değişiklik yapamaz).
3. Sunucuda: `echo 'MARKETPLACEHUB_REQUIRE_MFA_FOR_ELEVATED_ROLES=true' | sudo tee -a deploy/secrets/production.env`
   Sır emaneti açıksa ardından emaneti yenileyin: `sudo systemctl start ravencia-secrets-escrow.service` (RUNBOOK-GERI-ALMA.md bölüm 5).
4. Yeniden deploy (Actions → Deploy → Run workflow, `redeploy`) ya da bir sonraki deploy.
5. Doğrulama: `sudo docker exec $(sudo docker ps -q --filter label=com.docker.compose.service=api | head -n 1) printenv Security__RequireMfaForElevatedRoles` → `true`;
   panelde bir ayar kaydı çalışır (sahipte MFA açık).
6. Kapatmak: satırı `false` yapıp yeniden deploy. Sahip doğrulama cihazını kaybederse:
   `identity reset-mfa` (RUNBOOK-OLAY.md 2.2).

## Teklif yazma modeli aynası

Anahtar `MarketplaceSync:OfferWriteModel:Mirror`, compose değişkeni `MARKETPLACEHUB_OFFER_WRITE_MIRROR`: 19 Aralık 2026 (F3) itibarıyla compose'da ve kodda varsayılan `true` (`OfferWriteModel.InTransaction.cs`; canlıda 10 Aralık 2026'dan beri açıktı).
Kapatmak (acil geri dönüş): sunucuda `deploy/secrets/production.env` içine `MARKETPLACEHUB_OFFER_WRITE_MIRROR=false` yazıp yeniden deploy; kapalıyken hiçbir platform modelden karar vermez (`DecideFrom` aynayı ister). Doğrulama: `sudo docker exec $(sudo docker ps -q --filter label=com.docker.compose.service=worker | head -n 1) printenv MarketplaceSync__OfferWriteModel__Mirror`.

Platform başına karar anahtarı `MarketplaceSync:OfferWriteModel:DecideFrom:<PLATFORM>`, compose değişkeni `MARKETPLACEHUB_OFFER_WRITE_DECIDE_FROM_<PLATFORM>`: boşken kodun varsayılanı (`OfferWriteModel.Decision.cs` › `ModelByDefault`, 19 Aralık 2026'dan beri altı platformun hepsi), `LEGACY` o platformu eski karara döndürür. Değiştirmek sahibin onayladığı sunucu adımıdır: `production.env` satırı ve kapsayıcıların yeniden oluşturulması.

## Yazma kapıları anahtarları (F2)

Anahtar `MarketplaceSync:WriteGates:<Aile>:UseWritePermission` (`WriteGateDecision.cs`), compose değişkeni `MARKETPLACEHUB_WRITE_GATE_<AİLE>`:
`CHANGE_ENQUEUE`, `AUTOMATIC_DISPATCH`, `AUTOMATIC_SUBMIT`, `CATCH_UP_SCHEDULE`, `FULL_RECONCILE_START`, `PRICE_CHANGE_ENQUEUE`, `PANEL_SEND`, `PANEL_SUBMIT`,
`PUBLICATION`, `INVOICE_LINK`, `ORDER_ACTION`, `FULL_RECONCILE_SLOT`. 19 Aralık 2026'dan (ARC-012 F4) beri on iki ailenin hepsi boşken açıktır: yazma ancak
yolun kendi kapısı VE `WritePermission` izin verirse gider; `false` o aileyi yalnız kendi kapısına bırakır (acil geri dönüş).
Varsayılan boş = kodun varsayılanı; `true`/`false` onu ezer; başka bir değer yazım hatasıdır ve kapalı sayılır (açılışta Warning). Değiştirmek sahibin onayladığı sunucu adımıdır: `deploy/secrets/production.env` içine
satırı yazıp konteynerleri yeniden oluşturun (yeniden deploy ya da `docker compose up -d`); `docker restart` yetmez. Geri dönüş: satırı silip aynı adım.
Doğrulama: `sudo docker exec $(sudo docker ps -q --filter label=com.docker.compose.service=worker | head -n 1) printenv MarketplaceSync__WriteGates__ChangeEnqueue__UseWritePermission`;
etkin değerlerin hepsi açılışta api ve worker günlüğünde tek satırdadır: `/prod-logs logs worker --since 30m --grep "Write gates bound"`.

## Toplu fiyat gönderimi

Pazarama'nın anahtarı `MarketplaceSync:StockPush:GatherPazaramaPriceSends` (`PriceSendGathering.cs`), compose değişkeni `MARKETPLACEHUB_GATHER_PAZARAMA_PRICE_SENDS`, varsayılan `false`; yalnız `true`
açar. Öteki pazaryerleri `MarketplaceSync:StockPush:GatherPriceSendsOf`, compose değişkeni `MARKETPLACEHUB_GATHER_PRICE_SENDS_OF`: virgülle ayrılmış pazaryeri kodları
(`TRENDYOL,HEPSIBURADA,N11,SHOPIFY`), compose varsayılanı `TRENDYOL`; yazılmayan pazaryeri tek tek gönderir, hepsini kapatan değer `NONE`. Worker her gönderim hazırlığında okur. Açmak ya da kapatmak: `deploy/secrets/production.env` satırı ve konteynerlerin yeniden oluşturulması (yeniden deploy ya da `docker compose up -d`). Kapatınca
kuyrukta bekleyen toplu gönderimler yine tek istek olarak gider, yenisi açılmaz. Ne yaptığı: ISLEYIS-KILAVUZU 4. bölüm, "Toplu fiyat gönderimi".
Ölçmek (Pazarama): her toplu gönderim worker günlüğüne tek satır yazar (satır, istek, bölme, kendi gönderimine kalan, reddedilen, süre): `/prod-logs logs worker --since 2h --grep PAZARAMA_GATHERED_SEND`.
Satır istekler gidince yazılır; Pazarama'nın sonradan bildirdiği satır retleri İşlem Takibi'ndedir.

## İkinci worker

`MARKETPLACEHUB_WORKER_REPLICAS` (`production.env`, varsayılan 1, canlıda 2 21 Aralık 2026'dan beri): worker kopya sayısı (compose `scale`) ve her kopyanın havuz ve
yuva payı (`Worker:Replicas`, `WorkerReplicas.cs`). Değişince yayın tam yoldan gider. Açma, kontroller ve geri alma:
[RUNBOOK-GERI-ALMA.md](RUNBOOK-GERI-ALMA.md) bölüm 17.

## Hepsiburada ürün güncelleme kotası

Anahtar `Hepsiburada:ProductUpdateQuota`, compose değişkeni `MARKETPLACEHUB_HEPSIBURADA_PRODUCT_UPDATE_QUOTA`; compose varsayılanı `enforce`, kodun kendi varsayılanı `shadow`. `shadow` dakikada 100
istek sınırını yalnız sayar, `enforce` ürün güncellemeyi pay bırakarak 0,9 saniyede bir, dakikada en çok 67 izin verir, fazlasını bekletir; gönderilen istek hiçbir dakikada 100'ü geçmez (sınır, `shadow` çalışan son kopya kapandıktan bir dakika sonra tam geçerlidir). Geri almak: `deploy/secrets/production.env` içine `MARKETPLACEHUB_HEPSIBURADA_PRODUCT_UPDATE_QUOTA=shadow` yazıp
yeniden deploy (uygulama açılırken okunur) ya da compose varsayılanını `shadow` yapıp yayınlamak.

Anahtar `Hepsiburada:CatalogPacing`, compose değişkeni `MARKETPLACEHUB_HEPSIBURADA_CATALOG_PACING`; compose varsayılanı `even`, kodun kendi varsayılanı `burst`. `burst` katalog isteklerinin 36'ya kadarını birlikte, sonrasını dakikada 144 hızla gönderir; `even` 0,4 saniyede bir istek
gönderir (hiçbir 5 saniyede 13'ten, hiçbir dakikada 151'den çok değil). Geri almak: aynı yolla, `burst` (güvenli pay kalmaz: Hepsiburada'ya yol
tıkanıp açılınca ya da ortak sayaç kısmen yanıtsızken 180'in biraz üstüne çıkılabilir; `even` iken çıkılmaz).

Anahtar `Hepsiburada:CatalogSharing`, compose değişkeni `MARKETPLACEHUB_HEPSIBURADA_CATALOG_SHARING`; compose varsayılanı `on`, kodun kendi varsayılanı `off`. `on`: kurulumun kullanmadığı katalog payı bekleyen çalışma
alanlarına verilir, okunmuş kategori alanı ve değer listeleri 24 saat ötekilere de yeter, 429'dan sonra herkes 30 dakika yarı hızla gider (ISLEYIS-KILAVUZU 2. bölüm, "Hepsiburada"). Geri almak: aynı yolla, `off`.

## Kiracı filtresi gölgesi

Anahtar `Database:TenantFilterShadow:Enabled`, compose değişkeni `MARKETPLACEHUB_TENANT_FILTER_SHADOW` (varsayılan `true`; yalnız ölçer, hiçbir sorguyu değiştirmez).
Kapatmak: sunucuda `deploy/secrets/production.env` içine `MARKETPLACEHUB_TENANT_FILTER_SHADOW=false` yazıp yeniden deploy (anahtar uygulama açılırken okunur); açmak: satırı silin ya da `true` yapıp yeniden deploy.
Doğrulama: `sudo docker exec $(sudo docker ps -q --filter label=com.docker.compose.service=api | head -n 1) printenv Database__TenantFilterShadow__Enabled`.

## Kiracı filtresi (ARC-011 F2)

Anahtar `Database:TenantFilter:Enforce` (`TenantQueryFilter.cs` › `TenantQueryFilter`), compose değişkeni `MARKETPLACEHUB_TENANT_FILTER_ENFORCE` (**21 Aralık 2026'dan beri
varsayılan `true`, filtre açık**; kod varsayılanı da açık: `TenantQueryFilter.EnforcedByDefault`; sahibin 19 Aralık kararı). Tek satırlık geri dönüş:
`deploy/secrets/production.env` içine `MARKETPLACEHUB_TENANT_FILTER_ENFORCE=false` ve yeniden deploy (anahtar açılışta okunur; `false` modelden filtreyi çıkarır,
davranış F2 öncesiyle aynı). Açılış kanıtı, doğrulama ve izlenecekler: `docs/RUNBOOK-GERI-ALMA.md` §16.
Doğrulama: `sudo docker exec $(sudo docker ps -q --filter label=com.docker.compose.service=api | head -n 1) printenv Database__TenantFilter__Enforce`.

## Kiracı yazma koruması ve kapsam zorunluluğu (ARC-011 F5)

`Database:TenantWriteGuard` (compose `MARKETPLACEHUB_TENANT_WRITE_GUARD`) ve `Database:TenantScopeRequired` (compose
`MARKETPLACEHUB_TENANT_SCOPE_REQUIRED`); ikisinin de compose varsayılanı `enforce`; kodun kendi varsayılanı `shadow`, yalnız sayar. `enforce` başka kiracının satırını yazan kaydı ya da
kapsamsız sorguyu durdurur (`TENANT_WRITE_REFUSED`, `TENANT_SCOPE_MISSING`). Saymaya dönmek: `deploy/secrets/production.env` içine değeri `shadow`
olan satırı yazıp `gh workflow run deploy.yml --ref main -f redeploy=true` (canlıdaki sürüm `redeploy` olmadan yeniden kurulmaz), ya da compose
varsayılanını geri alan bir yayın. Sayım: api ve worker günlüğünde "Tenant isolation checks since start" satırı.
`enforce` bir işlemi durdurursa healthwatch yaklaşık 5 dakika içinde alarm gönderir ("Kiracı ayrımı bir işlemi durdurdu"), sürdükçe en çok saatte
bir; `last.txt`'e not düşer. Günlükteki "Tenant isolation: … refused" satırlarını okur (kaldırılmış kapsayıcılarınki de); günlük bir saat
okunamazsa bu da sorun olarak bildirilir. Hangi yolun durduğunu `journal api` ve `journal worker` okuması gösterir.

## Çalışma alanı sınırları

`Tenants:Quotas` (`TenantQuotas.cs`, compose `MARKETPLACEHUB_TENANT_QUOTAS`); compose varsayılanı `enforce`, kodun kendi varsayılanı `shadow`. `shadow`'da paketteki mağaza, ürün, kullanıcı ve dosya alanı sınırını aşan ekleme yalnız günlüğe yazılır ("Workspace limits"). `enforce` eklemeyi
`TENANT_QUOTA_REACHED` ile durdurur, çalışma alanının işini de kendi sınırında ve kurulumun payı dolduğunda sırada bekletir (`TenantJobShare.cs`; `shadow`'da yalnız günlüğe), ekranlarının isteklerini kendi sınırında sıraya alır, uzun ekran sorgusunu keser (`PanelRequestShare.cs`) öteki çalışma alanlarının webhook bildirimlerini ayrı havuza geçirir ve Hepsiburada katalog isteklerini kendi payında ve birlikte dakikada 60'ta tutar (`HepsiburadaCatalogShare.cs`); bir pazaryeri sunucunun adresini engellerse öteki çalışma alanlarının mağazalarını birlikte bekletir (`PlatformBlocks.cs`). Değiştirmek ve geri almak: yukarıdaki iki anahtar gibi. Kurallar: kılavuz 7. bölüm, "Sınırların sorulması".

## Sunucu doluluğu: yeni çalışma alanı alımı

`InstallationRoomPolicy.cs`: disk %70, Google Drive yedek alanı %70, kurulumun kendi işlerinin kuyruk beklemesi 5 saniye, veritabanı bağlantısı %80. Biri aşılınca yalnız yeni çalışma alanı açılmaz (409 `PLATFORM_TENANT_NO_ROOM`), değer inince kendiliğinden açılır.
Sınırı değiştirmek: compose'da api ve worker ortamına `Platform__Room__DISK` (`BACKUP`, `QUEUE`, `CONNECTIONS`) satırı eklenir. Değerler Admin Paneli'nin Sunucu sayfasında yazar.

## Mağaza dizini: aynı mağaza iki çalışma alanında olamaz

`Database:TenantStoreClaims` (`StoreClaims.cs`, compose `MARKETPLACEHUB_TENANT_STORE_CLAIMS`); compose varsayılanı `enforce`, kodun kendi varsayılanı `shadow`. `shadow`: canlı mağazalar dizine yazılır,
çakışma yalnız günlüğe düşer ("Store directory:" satırı). `enforce` sonradan bağlayan çalışma alanının bağlantı testini ve İşleme Al'ını
`CONNECTION_USED_ELSEWHERE` ile bitirir; saatlik temizlik açık kalmış olanı pasife alır. Değiştirmek ve geri almak: yukarıdaki iki anahtar gibi. Dizinin
durumu: Live check `store-claims` sorgusu (her sütun 1 ya da 0). `enforce`'a geçmeden önce `any_missing`, `any_n11_without_number` ve `any_clash` 0 olmalı; `any_number_from_zero` 1 ise numarası 0 ile başlayan mağaza bir kez elle test edilir: satıcı numarası bilinmeyen n11
bağlantısı bir kez elle test edilir (ikinci bir çalışma alanı açılınca günde bir kendiliğinden), çakışan bağlantı önce pasife alınır (geçiş onu ilk saatlik temizlikte kendisi kapatır).

## WAL artıklarının Drive'a kopyası

Tek anahtar: `OffsiteBackup:WalDelta:Enabled`, compose değişkeni `MARKETPLACEHUB_WAL_DELTA_DRIVE` (**21 Aralık 2026'dan beri
varsayılan `true`, akış açık**, OPS-004; worker yalnız `true`'yu açık sayar, boş ya da başka bir değer kapalıdır). Sunucunun
`ravencia-wal-delta` zamanlayıcısı her deploy'da kurulur ve her çalışmada bu değeri çalışan worker'dan okur; sunucuda ayrı bayrak
yoktur (`deploy/secrets/wal_delta.enabled` 19 Aralık 2026'dan beri okunmaz). Artıklar ancak Drive'da gece tam kopyasının payı (son
kopya + %10) boş kalıyorsa yüklenir. Kapatmak: `production.env`'de `MARKETPLACEHUB_WAL_DELTA_DRIVE=false` ve yeniden deploy (ya da
varsayılanı `false`'a döndüren bir sürüm); doğrulama, gözlenecekler ve sunucu dışı WAL tatbikatı (`offsite-drill.sh pitr`)
RUNBOOK-GERI-ALMA.md bölüm 9a'dadır.
Doğrulama: `sudo docker exec $(sudo docker ps -q --filter label=com.docker.compose.service=worker | head -n 1) printenv OffsiteBackup__WalDelta__Enabled`.

## Sunucu dışı yedek (Y3, Y4)

**Panelden yönetilir (13 Kasım 2026'dan beri):** Admin Paneli › Sunucu › **Yedek** (yalnız kurulumun
yöneticisi). Sunucuda kabuk adımı, `deploy/secrets` dosyası ya da ek program gerekmez. Worker en yeni **doğrulanmış**
yedek setini (`SHA256SUMS` tutan, sağlama toplamları tutan) sahibin **age açık anahtarıyla** şifreleyip sahibin
Google Drive'ına `<set>.tar.age` olarak yükler. Sunucu şifreleyebilir ama çözemez: özel anahtar sunucuda hiç yoktur.

Nasıl çalışır:

- **Zaman:** her gece bir kez tam 00:00 TR (21:00 UTC), 20:30 UTC (23:30 TR) yedeğinden yarım saat sonra (sahip, 18 Aralık
  2026; 08:59 seti yalnız sunucuda kalır, sunucu yerel seti yine günde iki kez alır). O akşamın seti 21:00'de henüz
  doğrulanmamışsa (yedek sürüyor ya da gecikti) zamanlanmış kopya dakikada bir bakarak onu en çok bir saat bekler
  (`OffsiteBackupRules.AwaitsTonightsSet`: set adı 20:30 UTC ya da sonrası); bir saatin sonunda eldeki en yeni seti gönderir
  (düşen yedek kendi alarmını verir). Başarısız bir deneme 15 dk, 30 dk, 1 sa, 2 sa, sonra 4 saatte bir yeniden denenir
  (ertesi gecenin zamanını geçmeden); worker gönderim sürerken çökerse deneme, başladıktan 2 saat 5 dakika sonra yeniden yapılır
  (`OffsiteBackupRules.DeadRunAfter`); panelde
  "Şimdi Gönder" bir dakika içinde başlatır. Aynı set ikinci kez yüklenmez; şifreleme anahtarı değiştiyse yeni anahtarla yeniden gönderilir,
  eski anahtarın açtığı kopya da saklama süresi dolana kadar kalır (`OffsiteBackupCopier.cs` › `PresentCopy`). Ürün görselleri yeniden
  yüklenmez: değişiklikten önce gönderilenleri yalnız eski anahtar açar, eski anahtar bu yüzden hep saklanır (`SyncMediaAsync`). Kaçan bir zaman worker açılınca yapılır.
- **Akış:** `OffsiteBackupCopier` (worker) seti yedek biriminden salt okunur okur (`backup_staging` →
  `/var/lib/marketplacehub/backups:ro`), dosyaları açıp sağlama toplamlarını doğrular, aynı açık dosyalardan tar →
  `age` (uygulama imajındaki dağıtım paketi, BSD-3) → Drive API'nin sürdürülebilir (resumable) yüklemesiyle akıtır;
  diske düz ya da şifreli kopya yazılmaz. Doğrulanmamış set asla yüklenmez.
- **Okuma izni:** `backup.sh` her yeni seti uygulamanın grubuna verir (`BACKUP_READER_GID=1654`, yedek konteyneri
  `group_add: 1654`; birim kökü ve set 0750, dosyalar 0640). 13 Kasım'dan önceki setler root'a aittir; worker onları
  okuyamaz ve atlar, ilk deploy'un yeni seti okunur.
- **Google bağlantısı:** sahibin kendi Google Cloud OAuth istemcisi (Web uygulaması), kapsamlar `openid email
  https://www.googleapis.com/auth/drive.file`. "Google ile Bağlan": yetki kodu + PKCE (S256) + tek kullanımlık,
  10 dakikalık, kullanıcıya bağlı state; `access_type=offline`, `prompt=consent`. Google kişiyi panel sayfası
  `https://panel.ravencia.com/settings/google-drive-callback`'e döndürür; sayfa kodu oturum ve CSRF ile
  `POST /api/v1/settings/offsite-backup/google/complete`'e iletir (API'de kimliksiz geri dönüş ucu yoktur).
- **Sırlar nerede:** `iam.tenant_settings` "offsite-backup" (age açık anahtarı, klasör, saklama, istemci kimliği, şifreli
  istemci gizli anahtarı) ve "offsite-backup-state" (şifreli refresh token, son gönderimler). Şifreleme uygulamanın Data
  Protection anahtarlarıyla (`dp_keys`), kiracıya bağlı (`BoundSecret`); API yanıtında gizli anahtar ve token hiç yoktur.
  "Bağlantıyı Kes" token'ı Google'da iptal eder ve siler. Paneli sıfırlama bu ayarları tutar (Sistem ayarları).
- **Klasör:** varsayılan "Uygulama Klasörü" (`Ravencia Yedek`): uygulama Drive kökünde klasörü bulur ya da oluşturur ve
  ID'sini saklar. Her gönderim ve **Bağlantıyı Test Et** klasörün hâlâ durduğuna bakar: silinmiş ya da Drive'ın çöp kutusuna
  atılmışsa aynı adla yeni klasör açılır, kopyalar oraya gider, tam yedek gece 00:00'ı beklemeden bir dakika içinde oraya gönderilir (Otomatik
  Gönderim açıksa) ve denetim kaydına `OFFSITE_BACKUP_FOLDER_GONE` yazılır; silinen
  klasördeki eski kopyalar geri gelmez (`OffsiteBackupSettingsService.cs` › `ResolveFolderAsync`). Klasör ID'siyle seçilmişse yenisi açılmaz: tam yedek hemen denenir,
  "klasör bulunamadı, yeniden seçin" hatası panelde görünür; denetim kaydı kayıp başına bir kez yazılır. "Klasör ID'si" yalnız uygulamanın oluşturduğu bir klasörde çalışır: `drive.file` başka uygulamanın ya
  da elle açılan klasörü göremez.
- **Saklama:** son N gün (varsayılan 7, `OffsiteBackupContracts.cs` › `DefaultKeepDays`; canlı değer panelde saklıdır) her kopya + son M ayın (varsayılan 12) her birinin ilk kopyası + her zaman en
  yeni kopya; yalnız uygulamanın yüklediği `YYYYMMDDTHHMMSSZ.tar.age` dosyaları kalıcı silinir (çöp kutusuna değil;
  Drive kotası şişmesin), başka dosyaya dokunulmaz. Silme yalnız o çalışmanın kopyası Drive'a çıktıktan sonra yapılır.
  Panel boş Aylık Saklama'yı kaydetmez (0 yazılır); istekte gelmeyen gün ya da ay kayıtlı değerinde kalır (`OffsiteBackupSettingsService.cs` › `SaveAsync`).
- **Hata:** geçici hatada (ağ, Drive 5xx, kota) artan bekleme ile tekrar (15 dk, 30 dk, 1 sa, 2 sa, sonra 4 sa; sıradaki
  zaman hiç atlanmaz). Google'ın bir saatlik oturum anahtarı gönderim sürerken bitmeden yenilenir (`GoogleAccessTokens.cs`),
  yani bir saati aşan gönderim kesilmez; Drive'ın bu anahtarı reddetmesi (401) de geçici hatadır. Google yetkisi geçersizse
  (yalnız Google'ın anahtar ucu söyler: `invalid_grant`, iptal, süre dolması, istemci silinmesi) gönderim durur, panel "Yeniden Bağlanın" der, bildirim merkezine arka plan uyarısı düşer ve sahibe **tek** alarm e-postası
  gider (alarm e-postası hesabıyla); 3 art arda başarısız denemede de tek e-posta. İlk başarılı gönderimde
  "düzeldi" bildirimi ve e-postası gelir.
- **OAuth izin ekranı "Üretimde" olmalı:** "Testing" durumundaki External uygulamada Google refresh token'ı 7 günde
  düşürür; kapsamlar hassas olmadığından yayınlamak Google doğrulaması istemez.

**Sahibin bir kerelik adımları:** Google Cloud Console'da proje → Google Drive API'yi etkinleştir → OAuth izin ekranı
(External; kapsamlar openid, email, `…/auth/drive.file`; kendini test kullanıcısı ekle; "Uygulamayı Yayınla") →
Kimlik Bilgileri › OAuth istemci kimliği (Web uygulaması), yönlendirme URI'si yukarıdaki adres → panelde istemci kimliği
ve gizli anahtarı kaydet → "Şifreleme Anahtarı Oluştur" (anahtar çifti tarayıcıda üretilir, özel anahtar yalnız
`ravencia-yedek-anahtari.txt` olarak iner; parola yöneticisi + çevrimdışı kopya) ya da var olan `age1…` açık anahtarını
yapıştır → Otomatik Gönderim açık, Kaydet (parola) → "Google ile Bağlan" → "Bağlantıyı Test Et" → "Şimdi Gönder".

**Geri açma (ek program gerekmez):** Drive'dan `<set>.tar.age` indir → panelde "Yedeği Aç": kopya ve anahtar dosyası
seçilir, tarayıcı çözüp `<set>.tar` olarak kaydeder (sunucuya bir şey gitmez). Komut satırıyla da olur:

```bash
age -d -i ravencia-yedek-anahtari.txt <set>.tar.age | tar -x     # <set>/database.dump, private-volumes.tar.gz
cd <set> && sha256sum -c SHA256SUMS                              # yollar /backup/<set>/… ise: yolları dosya adına indirin
```

Sonra RUNBOOK-GERI-ALMA.md bölüm 3. `deploy/secrets/` emaneti (Y4) aynı anahtarla şifrelenir: RUNBOOK-GERI-ALMA.md bölüm 5.

**Eski sunucu yolu (yedek, ikincil):** `deploy/backup/offsite-copy.sh` ve `ravencia-offsite-copy.timer` (gecede bir, 21:00
UTC) hâlâ çalışır (geçici nesneye yükler, uzaktan geri okunan SHA-256 tutarsa son adına taşır ve `<set>.tar.age.verified`
kaydı yazar), ama yalnız `deploy/secrets/backup_age_recipient.txt` ve `backup_offsite_remote.txt` (ve `rclone.conf`)
varsa kurulur; yoksa hiçbir şey yapmaz (13 Kasım ve 18 Aralık 2026: canlıda kurulu değil). **Öncelik panelde:** ikisini birlikte
kullanmayın; panel klasörde aynı adlı kopya varsa yeniden yüklemez, sunucu betiği ise yalnız kendi `.verified` kaydı
olan kopyayı sayar ve panelin kopyasını yeniden
yükler. Sunucu betiği kendi geçici nesnesi dışında silmez (saklamayı panel yapar). Panel çalıştıktan sonra bu dosyalar silinmeli
(o zaman zamanlayıcı bir sonraki deploy'da kurulmaz). Sınır: `drive.file` token'ı uygulamanın yüklediği kopyaları
silebilir; sunucuyu ele geçiren bu kopyaları da silebilir. Silinemez hedef gerekirse ileride Backblaze B2 Object Lock.

## İşletim: zamanlayıcılar, alarm, izleme

`install-backup-timer.sh` (her deploy'da çalışır) şu birimleri kurar ve zamanlayıcıları etkinleştirir:

| Birim | Ne zaman | Ne yapar |
| --- | --- | --- |
| `ravencia-backup.timer` | 08:59 ve 20:30 UTC (11:59 ve 23:30 TR; akşam seti 00:00 TR Drive kopyasına yetişir), `Persistent=true` | `daily-backup.sh`: api/caddy konteynerlerini 5 dk'ya kadar bekler, taze yedek + doğrulama |
| `ravencia-restore-drill.timer` | ayın ilk Pazar'ı 19:00 UTC (22:00 TR) | `monthly-restore-drill.sh`: en yeni seti izole konteynerlere geri yükler, canlıdaki rol düzenini kurup migration (owner) ve API/Worker sağlığını (app) doğrular, yedekteki anahtarlarla şifreli kayıtların açıldığını ve satır sayılarını canlıyla karşılaştırır (RUNBOOK-GERI-ALMA.md bölüm 6); geçince de alarm kanallarına tek satırlık rapor gönderir (denetim OPS-018) |
| `ravencia-healthwatch.timer` | 5 dakikada bir, günün her saati | `healthwatch.sh`: `/health/ready`, `/health/queues`, her Worker kopyasının sağlığı ve kopya sayısı (`MARKETPLACEHUB_WORKER_REPLICAS`), tek zamanlayıcı lideri, TLS sertifikasının kalan günü; sağlıksız API'yi yeniden başlatır |
| `ravencia-maintenance.timer` | ayın ilk Pazar'ı 01:00 UTC (04:00 TR), kaçan pencere sonradan yapılmaz | `monthly-maintenance.sh` (root'a ait kopyadan, `/usr/local/lib/ravencia`): deploy kilidini bekler ve tutar, `apt-get full-upgrade`; yalnız `/var/run/reboot-required` varsa yeniden başlatır; bitince (yeniden başlatmadan önce) çekirdek ve Docker sürümüyle birlikte alarm kanallarına başarı raporu gönderir (denetim OPS-018) |
| `ravencia-alert@.service` | `OnFailure=` (yedek, tatbikat, bakım) ve healthwatch | `send-alert.sh` ile tek satırlık bildirim |
| `ravencia-deploy-guard.service` | açılışta etkin, iş kapanışta | `wait-for-deploy-lock.sh`: süren deploy'un kilidini en çok 23 dk bekler |
| `ravencia-secrets-escrow.timer` | 08:40 UTC; yalnız `deploy/secrets/secrets_escrow.enabled` varsa kurulur | `deploy/backup/secrets-escrow.sh`: gizli dosyaların age ile şifreli emaneti, Drive kopyasına eklenir (RUNBOOK-GERI-ALMA.md bölüm 5) |
| `ravencia-wal-basebackup.timer`, `ravencia-wal-ship.timer` | 02:30 UTC; 08:45 ve 20:45 UTC; her deploy kurar (WAL arşivi compose'ta açık) | `deploy/backup/wal-archive.sh basebackup` / `ship` (RUNBOOK-GERI-ALMA.md bölüm 9a) |
| `ravencia-wal-delta.timer` | 15 dakikada bir (:07, :22, :37, :52); her deploy kurar, yalnız worker anahtarı `MARKETPLACEHUB_WAL_DELTA_DRIVE` açıkken yayımlar (21 Aralık 2026'dan beri varsayılan açık) | `deploy/backup/wal-archive.sh delta`: son artıktan beri arşive düşen WAL parçaları age ile şifreli `offsite-extra/wal-delta/` içine eklenir (anahtar kapalıyken sunucudaki klasör silinir); `basebackup`/`ship` ile tek kilit (RUNBOOK-GERI-ALMA.md bölüm 9a) |

Yedek, tatbikat, healthwatch, bakım ve alarm birimleri 3 Kasım 2026'dan beri `ubuntu` değil **root** olarak
çalışır (`sudo` kullanmazlar; `NoNewPrivileges`, `ProtectSystem=full`, `ProtectHome=read-only`, çekirdek
ayarlarına/modüllerine erişim kapalı vb.). Betikler root iken `sudo_cmd` boş kalır, elle (ubuntu) çalıştırılınca
`sudo -n` kullanır. Tatbikat biriminde `PrivateTmp` yoktur: `restore-drill.sh` geçici dizindeki dosyaları
konteynerlere bağlar. Yalnız deploy-guard `ubuntu` olarak kalır.
Root birimleri repodaki dosyaları değil, **root'a ait kopyayı** çalıştırır: `install-backup-timer.sh` her deploy'da
`deploy/{scripts,backup,compose}`'u `/usr/local/lib/ravencia/deploy/` altına bütün olarak yeniden kopyalar (root,
yazma yalnız root); `deploy/secrets` orada repodaki root'a ait gizli klasöre bir bağlantıdır. Böylece `ubuntu`
deploy'lar arasında repoyu değiştirse bile root'un çalıştırdığı kod değişmez. Kalan açık: deploy zincirinin kendisi
hâlâ `ubuntu`'nun şifresiz `sudo`'suyla çalışır (A4 için önce bu zincir taşınmalı).

**Aylık bakım (`/etc/default/ravencia-maintenance`):** `RAVENCIA_MAINTENANCE_DOCKER=hold` (varsayılan) Docker
Engine/containerd'yi apt hold'da tutar; bir sonraki pencerede güncellenmeleri için `allow` yazılır (daemon
`live-restore` ile çalıştığından konteynerler yeniden başlamaz; pencereden sonra yine `hold`'a çekilmesi önerilir).
`docker-compose-plugin` her durumda hold'da kalır (deploy davranışı ona bağlı). `RAVENCIA_MAINTENANCE_REBOOT=never`
yeniden başlatmayı kapatır. Elle deneme: `sudo systemctl start ravencia-maintenance.service`.

**Docker daemon (`deploy/docker/daemon.json` → `/etc/docker/daemon.json`, elle kurulur):** `live-restore`,
varsayılan `no-new-privileges`, `userland-proxy: false` (IPv6'da 80/443 artık dinlenmez; IPv4 istemci adresi
Caddy'ye olduğu gibi ulaşır, loopback'ten gelen sağlık kontrolü köprü ağ geçidi adresiyle özel aralıkta kalır),
varsayılan log sürücüsü journald (`tag {{.Name}}`, compose ile aynı).

## CrowdSec (güvenlik planı B1–B8)

`deploy/scripts/install-crowdsec.sh` (ubuntu olarak, bir kez; tekrar çalıştırılabilir): CrowdSec'in kendi apt
deposu (`noble` paketi), journald kaynakları (`deploy/crowdsec/acquis-ravencia.yaml`: sshd ve Caddy JSON erişim
logu), koleksiyonlar `linux`, `sshd`, `caddy`, `http-cve`, `base-http-scenarios` ve `whitelists` ayrıştırıcısı,
nftables firewall bouncer (IPv4 + IPv6, `input` ve `forward` kancaları, öncelik -10: Docker'a giden 80/443
trafiği `forward`'dan geçer, iptables'taki `DOCKER-USER` karşılığı). Muafiyetler (`ravencia-crowdsec-allowlist.timer`
her gün yeniler): GitHub Actions aralıkları (api.github.com/meta `actions`) **yalnız SSH senaryolarından**
(`crowdsecurity/ssh-*`) muaftır: postoverflow beyaz listesi
`/etc/crowdsec/postoverflows/s01-whitelist/ravencia-github-actions-ssh.yaml` (tarama raporu A-11, 26 Kasım 2026;
önceden `github-actions` izin listesiydi ve her senaryodan muaftı, HTTP taraması da görünmüyordu). Deploy anahtarı
zorunlu komutla sınırlı olsa da muafiyet kaldırılmadı: zorunlu komut anahtarın ne yapabileceğini sınırlar, banı
engellemez; paylaşımlı bir GitHub runner IP'si başkası yüzünden `ssh-bf` banı alırsa deploy durur. **Geçiş sahibin
elinde:** deploy yeni betiği ve birimi kursa da zamanlayıcı yalnız `/etc/ravencia/crowdsec-ssh-only-allowlist` işareti
varken (onu yalnız sahibin çalıştırdığı `install-crowdsec.sh` yazar) postoverflow dosyasını yazar ve eski izin listesini
siler; işaret yokken eski düzen aynen sürer (`github-actions` izin listesi her gün güncellenir, postoverflow dizinine
dokunulmaz). İşaretle: dosya yalnız `crowdsec -t` kabul edip CrowdSec yeniden yüklendikten sonra yerinde kalır (yoksa
önceki geri konur, izin listesi silinmez, birim hata verir, alarm gelir); eski `github-actions` izin listesi ancak
bundan sonra silinir. `ravencia-private` (loopback, özel ve
link-local aralıklar) izin listesi olarak kalır. Bilinen artık risk: postoverflow beyaz listesi topluluk blok listesi
kararlarını kapsamaz; `--enforce` sonrası bir GitHub runner IP'si blok listesindeyse o deploy SSH'ta zaman aşımına düşer
(yeniden çalıştırmak başka bir runner'a gider; `sudo cscli decisions list --ip <IP>`). Kontrol:
`sudo cscli metrics show acquisition parsers`, `sudo cscli alerts list`.

**Canlıda yürürlükte (21 Aralık 2026'dan beri, `--enforce`):** `/prod-logs host` "global simulation: disabled" gösterir; kararlar
nftables'a gider, topluluk blok listesi açıktır. `--simulate` ile dönülen simülasyon modunda uyarılar kaydedilir, hiçbir IP banlanmaz
ve topluluk blok listesi çekilmez (`/etc/crowdsec/config.yaml.local`).
**Panelin kendi istekleri (`deploy/crowdsec/ravencia-panel-whitelist.yaml`)**: sahibinin sabit IP'si yok (ev ve
mobil hat, dinamik), bu yüzden IP izin listesi kullanılmaz; ayrıştırıcı beyaz listesi
(`/etc/crowdsec/parsers/s02-enrich/ravencia-panel-whitelist.yaml`) isteği **şekline göre** senaryolardan düşürür.
12 Kasım 2026 18:20Z simülasyonda sahibin tarayıcısı (TurkNet) `crowdsecurity/http-probing` "(simul)ban" aldı: açık
bir ürün sayfası silinmiş bir ürünü yoklamaya devam etti (`GET /api/v1/products/{id}` 404) ve resimleri
(`GET /api/v1/files/product-media/{id}/content` 404); 10 sn sızıntılı kovada 10'dan fazla farklı 404 yolu ban
demektir. Beyaz liste kapsamı: panel API önekleri altındaki `GET`/`HEAD` okumaları (segmentler yalnız harf, rakam,
`-`, `_`), `/hubs/operations` (SignalR), `/assets`, `/fonts`, `/platforms`, `/pack` altındaki derlenmiş dosyalar
(deploy sonrası eski chunk 404'leri), simgeler/manifest/`robots.txt` ve SPA sayfaları. Görünür kalan: `.env`, `.git`,
`*.php`, `/wp-*`, `/phpmyadmin`, bilinmeyen `/api/*` önekleri, `/api/v1/hooks` ve `/api/v1/public`, segmentinde
nokta, `%`, tırnak geçen her yol ve API'ye her `POST`/`PUT`/`DELETE` (giriş denemeleri dahil). Caddy erişim logu
sorgu dizesini `?redacted` yaptığından sorgu ile kural atlatılamaz. **Kimden düşer (A-11, 26 Kasım 2026):** yalnız
`Cookie` başlığı taşıyan **ve** sunucudan 2xx/304 alan istek. Caddy logu çerezin yalnız varlığını yazar
(`"Cookie":["REDACTED"]`, ad ya da değer yok); bu istemcinin taklit edebileceği bir işarettir, belirleyici olan
sunucunun seçtiği durum kodudur: 401 (oturum yok/bitmiş), 403, 400 ve yönlendirme 404'ü hiç düşmez. Tek istisna API'nin
kendi "kayıt yok" 404'üdür (`Content-Type: application/problem+json`, oturum kabul edildikten sonra uç noktanın yazdığı;
bilinmeyen bir rota boş 404 döner): 25 Kasım'da canlıda sahibin telefonu 3 saniyede 7 farklı yolda bu 404'ü aldı.
User-Agent'sız ya da tarayıcı/kütüphane imzalı istek yine hiç düşmez. Eski sürümün 404 alan chunk'ları (statik dosya)
`http-probing` ve tarama senaryolarına zaten girmez. Çevrimdışı kontrol: `bash tests/ops/test-crowdsec-whitelist.sh`
ve `bash tests/ops/test-crowdsec-allowlist-refresh.sh` (CI `ops` işi de çalıştırır).
**Pazaryerlerinin görsel çekimleri (`deploy/crowdsec/ravencia-marketplace-pictures-whitelist.yaml`, 13 Aralık 2026)**:
Caddy `/api/v1/public/product-media/*` yolunu kayda yazar (Hepsiburada bir görseli iz bırakmadan reddetti). Trendyol,
Hepsiburada vb. bu görselleri çerezsiz ve toplu çeker; panel beyaz listesi (yalnız çerezli) onları kapsamaz. Bu ikinci
ayrıştırıcı beyaz listesi yalnız `GET`/`HEAD` + 2xx/304 + tam olarak `/api/v1/public/product-media/{küçük harf id}/content`
(isteğe bağlı `.jpg`/`.png`) isteğini düşürür; 404, başka durum ve başka `/api/v1/public` yolu (fatura linkleri) görünür
kalır. `install-crowdsec.sh` her çalışmada kurar; `--enforce` kurulu kopya repodakiyle aynı değilse simülasyonu
bitirmeden durur. Çevrimdışı kontrol: `bash tests/ops/test-crowdsec-marketplace-pictures.sh`.

Kurmak/güncellemek (sahibin adımı, simülasyonda da `--enforce`'ta da; deploy bunu yapmaz), sunucuda repo kökünde
`git pull` sonrası:

```bash
bash deploy/scripts/install-crowdsec.sh            # simülasyon sürerken (yürürlükteyse aynı komut, işaret korunur)
# ya da yalnız beyaz listeleri koymak için:
sudo install -m 0644 deploy/crowdsec/ravencia-panel-whitelist.yaml /etc/crowdsec/parsers/s02-enrich/ravencia-panel-whitelist.yaml
sudo install -m 0644 deploy/crowdsec/ravencia-marketplace-pictures-whitelist.yaml /etc/crowdsec/parsers/s02-enrich/ravencia-marketplace-pictures-whitelist.yaml
sudo systemctl reload crowdsec
```

Doğrulamak:

```bash
sudo cscli parsers list | grep ravencia/panel-whitelist          # "local" olarak görünür
# 1) Oturumlu panel okuması (çerez + 200): çıktıda "ravencia/panel-whitelist" satırı ve "whitelisted" beklenir
sudo cscli explain --type caddy -v --log '{"level":"info","ts":1794506610.3,"logger":"http.log.access.log0","msg":"handled request","request":{"remote_ip":"203.0.113.7","client_ip":"203.0.113.7","proto":"HTTP/2.0","method":"GET","host":"panel.ravencia.com","uri":"/api/v1/products/01a1cb3e-b2c9-7ff0-a46d-064b479b831c","headers":{"User-Agent":["Mozilla/5.0"],"Cookie":["REDACTED"]}},"status":200,"resp_headers":{"Content-Type":["application/json"]}}'
# 2) Silinmiş kayıt (çerez + API'nin problem+json 404'ü): "whitelisted" beklenir
sudo cscli explain --type caddy -v --log '{"level":"info","ts":1794506610.3,"logger":"http.log.access.log0","msg":"handled request","request":{"remote_ip":"203.0.113.7","client_ip":"203.0.113.7","proto":"HTTP/2.0","method":"GET","host":"panel.ravencia.com","uri":"/api/v1/products/01a1cb3e-b2c9-7ff0-a46d-064b479b831c","headers":{"User-Agent":["Mozilla/5.0"],"Cookie":["REDACTED"]}},"status":404,"resp_headers":{"Content-Type":["application/problem+json"]}}'
# 3) Aynı yol, çerezli ama 401 (oturum yok): beyaz listeden GEÇMEZ
sudo cscli explain --type caddy -v --log '{"level":"info","ts":1794506610.3,"logger":"http.log.access.log0","msg":"handled request","request":{"remote_ip":"203.0.113.7","client_ip":"203.0.113.7","proto":"HTTP/2.0","method":"GET","host":"panel.ravencia.com","uri":"/api/v1/products/01a1cb3e-b2c9-7ff0-a46d-064b479b831c","headers":{"User-Agent":["Mozilla/5.0"],"Cookie":["REDACTED"]}},"status":401,"resp_headers":{"Content-Type":["application/problem+json"]}}'
# 4) Çerezsiz 200: GEÇMEZ.  5) Tarayıcı imzalı tarama (/.env 404): GEÇMEZ, http-probing / http-sensitive-files kovalarına düşer
sudo cscli explain --type caddy -v --log '{"level":"info","ts":1794506610.3,"logger":"http.log.access.log0","msg":"handled request","request":{"remote_ip":"203.0.113.7","client_ip":"203.0.113.7","proto":"HTTP/2.0","method":"GET","host":"panel.ravencia.com","uri":"/api/v1/products/01a1cb3e-b2c9-7ff0-a46d-064b479b831c","headers":{"User-Agent":["Mozilla/5.0"]}},"status":200}'
sudo cscli explain --type caddy -v --log '{"level":"info","ts":1794506610.3,"logger":"http.log.access.log0","msg":"handled request","request":{"remote_ip":"203.0.113.7","client_ip":"203.0.113.7","proto":"HTTP/2.0","method":"GET","host":"panel.ravencia.com","uri":"/.env","headers":{"User-Agent":["Mozilla/5.0"],"Cookie":["REDACTED"]}},"status":404}'
# GitHub aralıkları: postoverflow dosyası yerinde, eski izin listesi yok
sudo head -n 8 /etc/crowdsec/postoverflows/s01-whitelist/ravencia-github-actions-ssh.yaml
sudo cscli allowlists list                         # yalnız ravencia-private kalır
sudo cscli metrics show acquisition whitelists     # Caddy satırında "Lines whitelisted" artar
sudo cscli alerts list                             # birkaç gün içinde kendi IP'nizle http-* uyarısı kalmamalı
```

**İzlenecekler:** rolü kısıtlı bir kullanıcının yetkisi olmayan sayfalarda aldığı **403**'ler ve süresi dolmuş oturumda
`/api/v1/auth/me`'nin **401**'leri beyaz listeden düşmez. 401 `http-probing`'e girmez ve tek yol olduğundan tarama kovasını
doldurmaz; 403 `http-probing`'e girer: kısıtlı bir kullanıcı 10 sn içinde 10'dan fazla farklı yolda 403 alırsa banlanır.
Görürseniz `sudo cscli alerts inspect <ID> -d` ile yolları bulun (beyaz listeye 403 problem+json istisnası eklenebilir).
**Geri almak:** GitHub aralıkları için `sudo rm /etc/ravencia/crowdsec-ssh-only-allowlist && sudo rm -f
/etc/crowdsec/postoverflows/s01-whitelist/ravencia-github-actions-ssh.yaml && sudo systemctl reload crowdsec && sudo
systemctl start ravencia-crowdsec-allowlist.service` (işaret yokken betik eski `github-actions` izin listesini yeniden
kurar ve günceller; `sudo cscli allowlists list` ile görün). Panel beyaz listesi için `git show <önceki
sha>:deploy/crowdsec/ravencia-panel-whitelist.yaml | sudo tee
/etc/crowdsec/parsers/s02-enrich/ravencia-panel-whitelist.yaml >/dev/null && sudo systemctl reload crowdsec`. Not:
`install-crowdsec.sh` her çalıştığında (`--enforce` dahil) işareti yeniden yazar; geri alınmış hâli korumak için
sonrasında işareti yeniden silin.

**Simülasyondan yeniden yürürlüğe almak (sahibin adımı; yalnız `--simulate` ile geri dönüldüyse)**: önce 2–3 gün normal
kullanımda `sudo cscli alerts list` içinde sahibin IP'siyle (TurkNet/mobil) yeni `http-*` uyarısı çıkmadığını görün; çıkarsa
`sudo cscli alerts inspect <ID> -d` ile tetikleyen yolları bulun ve beyaz listeye **yol kuralı** ekleyin (IP değil).
Geçiş iki adımdır. Önce SSH durumu (salt okur):

```bash
sudo sshd -T | grep -Ei '^(passwordauthentication|kbdinteractiveauthentication|permitrootlogin|pubkeyauthentication|allowusers) '
# beklenen: passwordauthentication no, kbdinteractiveauthentication no, permitrootlogin no (ya da prohibit-password),
# pubkeyauthentication yes, allowusers ubuntu deploy ravencia-ro
test -s /etc/crowdsec/postoverflows/s01-whitelist/ravencia-github-actions-ssh.yaml && echo "GitHub SSH muafiyeti yerinde"
```

**1. adım, yalnız SSH (sessiz bir saatte):** SSH senaryoları (`crowdsecurity/ssh-*`, kurulu olanlar betik çalışırken
okunur) banlar; HTTP senaryoları simülasyonda kalır, topluluk blok listesi kapalı kalır. GitHub runner aralıkları SSH
senaryolarından muaf (postoverflow), özel aralıklar her şeyden. Sahibin sabit bir IP'si varsa (bugün yok) ayrıca bir izin
listesi: `sudo cscli allowlists create ravencia-owner --description "owner"` ve
`sudo cscli allowlists add ravencia-owner <SAHIBIN_SABIT_IP_ADRESI>` (değer yalnız sahipten; zamanlayıcı bu listeye
dokunmaz).

```bash
bash deploy/scripts/install-crowdsec.sh --enforce-ssh  # simulation.yaml: global true + ssh-* istisna; işaret ravencia-enforced-ssh
sudo cscli simulation status                           # "global simulation: enabled" ve ssh-* senaryoları "not in simulation"
```

İlk bir saat izleyin: `sudo cscli decisions list` (yalnız `crowdsecurity/ssh-*` kararları, `(simul)` olmadan);
`sudo cscli alerts list --since 1h` (kendi IP'nizle ya da GitHub aralığıyla karar olmamalı); kendi bilgisayarınızdan
yeni bir SSH oturumu açın; GitHub'dan SSH yolunu deneyin: `gh workflow run deploy.yml --ref main` (canlı sürüm için
"already live" ile birkaç saniyede biter, bağlantı kuruluyorsa yeterli); panel normal açılmalı. Bir sorun görürseniz
hemen geri: `bash deploy/scripts/install-crowdsec.sh --simulate` ve yanlış banı `sudo cscli decisions delete --ip <IP>`.

**2. adım, her şey (1. adımdan en az birkaç sakin gün sonra):**

```bash
bash deploy/scripts/install-crowdsec.sh --enforce   # simülasyonu kapatır, topluluk blok listesini açar, işaret bırakır
sudo cscli simulation status                        # "global simulation: disabled" beklenir
sudo cscli decisions list                           # bundan sonra banlar nftables'a gider
sudo systemctl disable --now fail2ban               # CrowdSec banları doğrulandıktan sonra
```
İlk saat aynı kontroller, ayrıca panelde sayfalar arasında gezinip `sudo cscli decisions list`'te kendi IP'nizle
`http-*` kararı olmadığını görün.

**Kapatmak (her iki adımdan da geri):** `bash deploy/scripts/install-crowdsec.sh --simulate` (global simülasyon açık,
istisna yok, topluluk blok listesi kapalı, iki işaret de silinir), sonra `sudo cscli decisions list` ile kalan banları
görün ve gerekiyorsa `sudo cscli decisions delete --all`. fail2ban'ı kapattıysanız `sudo systemctl enable --now fail2ban`.

Kendinizi yine de banlarsanız (ör. mobil hattan): başka bir bağlantıdan (ya da Hostinger VNC konsolundan)
`sudo cscli decisions list` ile kararı bulun, `sudo cscli decisions delete --ip <IP>`; yerel senaryo banı 4 saattir.
Beyaz listeyi kaldırmak: `sudo rm /etc/crowdsec/parsers/s02-enrich/ravencia-panel-whitelist.yaml` ve
`sudo systemctl reload crowdsec`.

`--enforce` `/etc/crowdsec/ravencia-enforced`, `--enforce-ssh` `/etc/crowdsec/ravencia-enforced-ssh` işaretini bırakır;
betik sonra seçeneksiz çalışsa da işaretin modunu korur (seçeneksiz ve işaretsiz bir çalıştırma simülasyona ve blok
listesi ayarına dokunmaz). Deploy bu betiği çalıştırmaz. Geri dönmek: `bash deploy/scripts/install-crowdsec.sh --simulate`.

Yanlış ban: `sudo cscli decisions delete --ip <IP>` (gerekirse VNC konsolundan).

**Yedek saklama** (`deploy/backup/backup.sh`): son 72 saatin en yeni **5** seti + son **7 günün** her yarım
gününün en yeni seti + daha eski 4 haftanın her birinin ve bitmiş son 6 ayın her birinin en yeni seti (ayın seti,
günlük pencereden çıktığı günden başlayarak 6 ay kalır); en yeni set her koşulda kalır (`BACKUP_KEEP_RECENT`, `BACKUP_KEEP_DAILY`, `BACKUP_KEEP_WEEKLY`, `BACKUP_KEEP_MONTHLY`). Bir set ≈0,3–0,5 GB
(12 Kasım 2026); olağan durumda ~25 set ≈ 10 GB (Hostinger, 193 GB kök disk).

**Yalnız tam setler sayılır** (VERITABANI-DAGITIM-2): set önce `.incomplete-<zaman>` adıyla yazılır, kendi kontrolü
(sağlama toplamları + `pg_restore --list`) geçip `.verified` işaretini alınca zaman adına taşınır; yarıda kalan
çalıştırma klasörünü siler, ölmüş çalıştırmanın `.incomplete-*` klasörü 6 saat sonra silinir. `.verified`'sız zaman adlı
bir set (eski betikten kalma) saklamada yer tutmaz ve bir gün sonra silinir; 16 Kasım 2026 öncesi adlı setler
`SHA256SUMS` varsa tam sayılır. Saklama, disk koruması, healthwatch'ın "en yeni yedek" yaşı ve aylık tatbikat aynı kuralla
yalnız tam seti seçer.

**Disk koruması**: yeni set yazılmadan önce, en yeni setin boyutu kadar ekleme sonrası disk doluluğu
hesaplanır. %85'i (`BACKUP_DISK_LIMIT_PERCENT`) geçecekse önce **en eski haftalık setler**, yetmezse ayların setleri silinir
(günlük ve son 72 saatlik setlere dokunulmaz). Hâlâ %85 üstündeyse yedek yine alınır ama
`DISK_GUARD_WARNING` satırı basılır ve deploy/yedek betiği `send-alert.sh` ile alarm gönderir.
%95'i (`BACKUP_DISK_HARD_LIMIT_PERCENT`) geçecekse yedek **reddedilir** (dump PostgreSQL'in diskini
doldurmasın): gece yedeği başarısız olur (`OnFailure` alarmı), deploy yedeksiz ilerlemez.
Disk kullanımı: `df -h /` ve `sudo docker run --rm -v marketplacehub_backup_staging:/b alpine du -sh /b/*`.

**Alarm kanalları** (`send-alert.sh`; ikisi de varsa ikisine birden gönderilir, biri başarısızsa çıkış 1):

- **E-posta (güvenlik planı Y1)**: ayarlar panelde, **Admin Paneli → Sunucu → Alarm E-postası**
  (yalnız kurulumun yöneticisi; gönderen Gmail, 1–5 alıcı, uygulama şifresi, "Test E-postası Gönder"). Tasarım:
  - Panel doğruluk kaynağıdır: kiracı başına `tenant_settings` `alert-email` satırı; uygulama şifresi Data Protection
    ile şifreli (`MarketplaceHub.AlertEmail.v1`), tarayıcıya hiç dönmez (alan "Kayıtlı" + "Değiştir"), her kayıt ve
    test `audit_logs`'a yazılır (`ALERT_EMAIL_*`). Sunucu tek şirkete hizmet ettiği için host, en eski etkin kiracının
    (sahibin) ayarını kullanır.
  - Test düğmesi API'den Gmail'e `smtp.gmail.com:465` (örtük TLS) ile, host alarmlarıyla aynı sunucu, hesap ve ileti
    biçimiyle gönderir.
  - Host, API kapalıyken de gönderebilmek için kendi kopyasını tutar: `send-alert.sh` her alarmda
    `alert-settings-sync.sh --print` ile önce paneli sorar (`GET /internal/alert-settings`, loopback üzerinden;
    Caddy ve API bunu yalnız sunucunun kendi ağlarına ve `deploy/secrets/alert_sync_token.txt`'teki belirteçle
    açar), cevap gelirse `/var/lib/ravencia-alerts/alert_smtp.txt` önbelleğini yeniler; gelmezse önbelleği, o da yoksa
    `deploy/secrets/alert_smtp.txt`'i kullanır. Soru, cevap ve belirteç yalnız bellekte ve borudadır: disk dolu ya da salt okunurken
    de panel sorulur ve alarm gider, yalnız host kopyaları yenilenmez. Her deploy de eşitlemeyi çalıştırır ve secrets dosyasını panelle
    aynı yapar; kopyalar yazılamazsa uyarı basar. Panel boşsa ve secrets dosyası varsa (ör. `sudo ravencia-alarm-eposta` ile yazılmışsa) ilk eşitleme onu
    panele aktarır (`ALERT_EMAIL_SETTINGS_IMPORTED`); panel dolduktan sonra dosyayı elle değiştirmek kalıcı olmaz.
  - Belirteç (`alert_sync_token.txt`, root:1654 0640) yoksa `lib.sh` (`ensure_alert_sync_token`) ilk deploy'da üretir;
    API onu `Alerts__HostSyncToken_FILE` Compose secret'ıyla okur. Yenileme: RUNBOOK-OLAY.md bölüm 2.8.

  Host dosyası `deploy/secrets/alert_smtp.txt` (root:root 600), üç satır: gönderen Gmail adresi, alıcı adresleri
  (virgülle), 16 karakterlik Gmail uygulama şifresi (boşluksuz). Gönderen bir **@gmail.com** adresi
  olmalı (`@ravencia.com` adına gönderim SPF/DMARC yüzünden spama düşer). `curl --ssl-reqd` ile
  `smtps://smtp.gmail.com:465`'e RFC 5322 ileti (From, To, `[Ravencia] <ilk 80 karakter>` konusu, Date) gider.
  Gövde `multipart/alternative`'dir: düz metin ve HTML; HTML parçası logoyu iletinin içinde taşır (`multipart/related`, Content-ID),
  uzaktan hiçbir şey yüklemez. Şablon ve logo tek yerdedir, `deploy/scripts/alert-email/` (`template.html`; `logo.png`,
  `pack/brand/` altındaki koyu zemin sembolü ile yazısından üretildi): sunucu dosyadan okur, panel aynı dosyaları derlemede gömer
  (`AlertEmailContent.cs`), bu yüzden klasör `release-scope.sh`'ta backend girdisidir. Logo okunamazsa ileti logosuz, şablon da
  okunamazsa yalnız düz metin gider; tasarım dosyası bir alarmı durdurmaz. İletinin ilk cümlesi başlık olur, değişken metinler
  HTML için kaçışlanır. Şifre hiçbir zaman yazdırılmaz ve komut satırına girmez: curl'e bir boruyla
  verilir (`--config <(…)`; `ps`'te görünmez, diske yazılmaz, dolu diskte de çalışır). Test: `tests/ops/test-send-alert.sh` (sahte curl).
  Her alıcıya ayrı ileti gider (To başlığı hepsini sayar): sunucunun reddettiği bir adres ötekilerin alarmını durdurmaz. Ulaşmayan
  adres günlüğe gizlenerek yazılır (`a***@alan.com`); en az bir alıcıya ulaştıysa çıkış 0, hiçbirine ulaşmadıysa 1'dir.
  Posta sunucusuna ulaşılamaz, sunucu yanıt vermez ya da girişi reddederse (curl 6, 7, 28, 35, 67) öteki alıcılar denenmez;
  e-postanın toplamı en çok 50 sn sürer (`email_budget`). Sohbet webhook'u e-postadan önce gönderilir, e-postanın sonucuna bağlı değildir.
- **Sohbet webhook'u**: `deploy/secrets/alert_webhook_url.txt` (tek satır, root:root 600):
  Telegram `https://api.telegram.org/bot<TOKEN>/sendMessage?chat_id=<CHAT_ID>` ya da Slack (Slack uyumlu; Discord
  için webhook URL'sinin sonuna `/slack`) `https://hooks.slack.com/services/...`. Adres bot anahtarını taşıdığı için curl'e o da boruyla verilir, komut satırında görünmez.

Sohbet iletisi en çok 900 karakterdir; uzunsa son tam cümleden sonra kesilir. Hata veren birimin alarmı (`ravencia-alert@.service`)
birimin adını ikinci argüman olarak verir; `send-alert.sh` ona karşılık gelen metni yazar, metin okunamazsa ilk argümanı gönderir.

İkisi de yoksa alarm gönderilmez; `send-alert.sh` mesajı stderr'e (journal) yazar ve her deploy
`::warning::No alert channel is configured` uyarısı basar (Actions çalışmasında da görünür). Kanal
kurulmadan healthwatch, yedek ve otomatik geri alma alarmları kimseye ulaşmaz. Ayarın **okunamaması** kanal yokluğu
sayılmaz (dosya var ama okunamıyor, ya da panel kullanılabilir bir cevap vermiyor ve host'ta kopya da yok; panelin "ayar yok" cevabı
ya da belirteçsiz, kopyasız sunucu ise kanal yokluğudur): `send-alert.sh` `The alert e-mail
settings could not be read …` yazıp 1 ile çıkar, healthwatch alarmı gönderilmiş saymaz ve sonraki turda yeniden dener.

Deneme (gerçek birim yoluyla, root'a ait kopyadan): `sudo systemctl start ravencia-alert@deneme.service` ve
`journalctl -u ravencia-alert@deneme.service`; ya da `sudo bash deploy/scripts/send-alert.sh "test"`.

**Healthwatch**: bir sorun iki ardışık kontrolde (≈10 dk) sürerse alarm, sürdükçe saatte bir tekrar,
düzelince "Düzeldi" iletisi. Sunucunun bütün alarm ve rapor metinleri Türkçedir ve `alert-texts.sh`'tadır (yayın alarmlarınınki `fast-deploy.sh` ve `ci-entrypoint.sh` içinde); günlük ve `last.txt` satırları İngilizce kalır, Türkçesi
yazılmamış yeni bir satır alarmda olduğu gibi görünür. Hiçbir kanala ulaşmayan alarm "gönderildi" sayılmaz, sonraki turda yeniden denenir (iki kanaldan
biri aldıysa tekrarlanmaz). Durum klasörü yazılamıyorsa (dolu disk) betik durmaz: sayaçları bellekte
(`/run/ravencia-healthwatch`) tutar, alarm kuralları aynı kalır (iki tur, saatte bir, ulaşmayanı yeniden deneme) ve API'yi yeniden başlatmaz; disk
yeniden yazılınca değerler durum klasörüne döner. Uyarının yolu (healthwatch, `send-alert.sh`, `alert-settings-sync.sh`) hiçbir dosyaya yazmak zorunda değildir. Bellek de yazılamıyorsa ikinci turu beklemeden, her saatin ilk 5 dakikasındaki turda alarm gönderir. Docker'ın `unhealthy` dediği API konteyneri iki ardışık kontrolde öyle
kalırsa ve PostgreSQL sağlıklıysa `docker restart` edilir (en çok 30 dakikada bir) ve alarm gönderilir.
Açılıştan sonraki ilk 10 dakika atlanır. Durum: `/var/lib/ravencia-healthwatch/`.
**Her çalışma `last.txt` yazar; dolu diskte yazılabilen son kayıt kalır, zamanına bakın** (`/var/lib/ravencia-healthwatch/last.txt`: UTC zaman, `ok` ya da `PROBLEMS`, art arda başarısız
tur sayısı, alarm kanalı var mı, sorun satırları). Kanal tanımsızken alarm kimseye ulaşmaz; bu dosya ve `systemctl --failed` o zaman tek
kayıttır. Yönetici `ravencia-ro host` (`/prod-logs status` ailesi) çıktısında "== healthwatch (last run)" bölümünü her gün görür.
Healthwatch ayrıca `ravencia-*` başarısız systemd birimlerini, host'ta `offsite-extra/wal/.verified` yaşını
(`RAVENCIA_WAL_OFFSITE_MAX_AGE_HOURS`, varsayılan 13: ship günde iki kez) ve worker'ın Drive kopyasının yaşını ile taşıdığı WAL'ı
(`RAVENCIA_DRIVE_COPY_MAX_AGE_HOURS`, varsayılan 26: Drive kopyası gecede bir, 24 saat + taşıdığı 20:45 WAL paketinin 15 dakikası ve
geç akşam setini bekleme ya da yeniden deneme için bir saat; `offsite-backup-state` kaydındaki `lastSuccessAt` ve `lastWalShippedAt`) denetler.
WAL artık anahtarı açıkken iki denetim daha: arşivlenmiş bir parçanın 60 dakikadır bir artığa girmemesi
(`RAVENCIA_WAL_DELTA_MAX_WAIT_MINUTES`, varsayılan 60) ve worker'ın Drive tarafındaki bayatlık işareti (`walDeltaStaleSince`, 90 dk
tam tur yok; panelin zili de gösterir). Anahtardan bağımsız olarak Google Drive'ın boş alanı da denetlenir: worker'ın son okuduğu
`about.storageQuota` (her gece kopyadan sonra, son 26 saat) bir sonraki tam kopyanın payından (son kopya + %10) azsa sorun
satırı çıkar (RUNBOOK-GERI-ALMA.md bölüm 9a, "Drive alanı").
Sır emaneti açıksa son başarılı Drive kopyasının emaneti (`extra/escrow/`) gerçekten taşıdığı da denetlenir (`lastParts`; worker okuyamadığı bir
parçayı atlayıp kopyayı yine başarılı sayar). Yalnız emanet yayımlandıktan en az 150 dakika sonra biten kopya için hüküm verilir
(`RAVENCIA_ESCROW_COPY_GRACE_MINUTES`).
**Aylık işler:** tatbikat ve bakım her başarıda `/var/lib/ravencia-monthly/<restore-drill|maintenance>.last-success` dosyasına zamanı yazar.
Biri 40 gündür (`RAVENCIA_MONTHLY_MAX_AGE_DAYS`; iki ilk pazar arası en çok 35 gün) başarıyla bitmediyse bir kez uyarı gider ve sonraki başarıya
kadar `last.txt`'te not olarak durur: o saatte kapalı olan sunucu ya da yeniden başlatmayla unutulan bir hata başka yerde iz bırakmaz. Dosya
henüz yoksa süre healthwatch'ın ilk bakışından sayılır.
Aynı alarm akışıyla şunlar da denetlenir: kök disk doluluğu ≥ %85 (`RAVENCIA_DISK_ALERT_PERCENT`),
PostgreSQL istemci bağlantıları ≥ `max_connections`'ın %80'i (`RAVENCIA_DB_CONNECTION_ALERT_PERCENT`;
`pg_stat_activity`, postgres konteynerinde `psql`) ve `marketplacehub_backup_staging` içindeki en yeni
yedek setinin yaşı ≥ 30 saat (`RAVENCIA_BACKUP_MAX_AGE_HOURS`; kaçan bir yedek payı dahil) ya da hiç set
olmaması. Ayrıca Caddy'nin sunduğu **TLS sertifikasının** bitişine `RAVENCIA_CERT_ALERT_DAYS` (varsayılan 14) günden az
kalırsa aynı alarm gider (denetim OPS-017): Caddy sertifikayı bitişten 30 gün önce yeniler, yani 14 günün altı yenilemenin
iki haftadır başarısız olduğu (ACME sınırı, DNS) demektir. Sertifika sunucunun kendisinden okunur
(`openssl s_client -connect 127.0.0.1:443 -servername <site>`, `lib.sh` `tls_certificate_problem`); okunamayan sertifika
(kenar çökmüş, adres https değil) sertifika sorunu sayılmaz, onu `/health/ready` raporlar.

> Autoheal sidecar'ı (`willfarrell/autoheal`) bilinçli olarak kullanılmadı: Docker soketini
> (host'ta root eşdeğeri) üçüncü taraf bir imaja açmak gerekirdi; aynı işi sunucudaki healthwatch
> birimi, PostgreSQL kesintisinde gereksiz yeniden başlatma yapmadan görüyor.

**Dış izleme: kurulmayacak (sahip kararı, 6 Aralık 2026: "buna gerek yok").** Sunucu ya da Docker tamamen çökerse
healthwatch da çalışmaz; bunu yalnız dışarıdan bir izleyici (UptimeRobot/Better Stack ile
`https://panel.ravencia.com/health/live`) görürdü. Bilinen sonuç: tam kesintiyi ilk panel açılışında ya da pazaryeri
tarafında fark edersiniz. Ready/queues dışarıya kapalı olduğu için derin kontroller sunucudaki healthwatch'tadır;
sertifika bitişi de artık orada izlenir.

**Metrikler**: imaj yalnızca debugger/profiler eklemeyi kapatır
(`DOTNET_EnableDiagnostics_Debugger=0`, `DOTNET_EnableDiagnostics_Profiler=0`); tanılama IPC soketi
açıktır. Örnek: `dotnet-counters` aracını içeren geçici bir konteyneri aynı PID ad alanına bağlayıp
(`--pid container:$(sudo docker ps -q --filter label=com.docker.compose.service=api | head -n 1) --user 1654`, soket `/proc/1/root/tmp` altında; `/tmp` artık konteynere özel
bir tmpfs olduğu için volume olarak paylaşılamaz) `dotnet-counters monitor -p 1 --counters MarketplaceHub`
(araç imajda yoktur).

## fail2ban (sshd hapishanesi)

CrowdSec simülasyondayken SSH korumasını fail2ban yapar; CrowdSec yürürlükteyken (`--enforce`) kapatılması sahibin isteğe bağlı adımıdır
(yukarıda "2. adım"). Debian'ın varsayılan `journalmatch`'i yalnız `_COMM=sshd`'i dinler; OpenSSH 9.8 ve sonrası kayıtları `sshd-session`
süreciyle yazar, bu yüzden hapishane `active` görünüp hiçbir başarısız girişi saymayabilir. Düzeltme depodadır:

```bash
bash deploy/scripts/install-fail2ban-sshd.sh           # [sshd] altına journalmatch = _SYSTEMD_UNIT=ssh.service + _COMM=sshd + _COMM=sshd-session
                                                       # yazar (başka satırlara dokunmaz), fail2ban-client -t ile dener, reload eder
bash deploy/scripts/install-fail2ban-sshd.sh --check   # hiçbir şey değiştirmez; efektif journalmatch'te sshd-session yoksa ya da journal'da
                                                       # sshd-session başarısız giriş satırları varken Total failed 0 ise çıkış kodu 1
```

Betik tekrar çalıştırılabilir; değişen dosya `sshd.local.bak-<zaman>` olarak yedeklenir, test reddederse eskisi geri konur ve reload edilmez.
Yeni sunucuda RUNBOOK-FELAKET adım 12 çalıştırır. `healthwatch.sh` her 5 dakikada `--check` çalıştırır (okuma-yalnız): hapishane durmuş/yoksa ya da
hiçbir girişi görmüyorsa `last.txt`'te "fail2ban sshd jail: PROBLEM: ..." satırı çıkar (iki ardışık turdan sonra uyarı); fail2ban hiç kurulu değilse yalnız not
düşer. Başarısız-giriş deseni fail2ban süzgecinin kendisi değil bir yaklaşıktır; yanlış alarm görülürse sahibine sorulur.

## Eski bir sunucuda eksikse (bir kez)

Yeni sunucu bunları RUNBOOK-FELAKET.md ile alır. Eski bir sunucuda eksik çıkarsa (havuz sınırı eksikse deploy betikleri uyarır):

```bash
cd ~/RavenciaEntegrasyon
# 1) Bağlantı havuzu sınırı (dosya sonunda yeni satır yok; ';' ile eklenir)
sudo grep -q 'Maximum Pool Size' deploy/secrets/app_db_connection.txt || \
  sudo sh -c 'printf ";Maximum Pool Size=25;Timeout=15;Command Timeout=120" >> deploy/secrets/app_db_connection.txt'
# 2) ci-entrypoint (root'a ait kopya)
bash deploy/scripts/install-ci-deploy.sh "$(cat ~/deploy_key.pub)"   # ya da aynı public key satırı
# 3) İlk .last-success kaydı: o an canlı olan commit
git rev-parse HEAD > ~/deploy-logs/.last-success
```

Alarm kanalı panelden kurulur ("Alarm kanalları"). Birimler bir sonraki deploy'da otomatik kurulur; beklemeden kurmak için
`bash deploy/scripts/install-backup-timer.sh` (daemon-reload + enable --now dahil).

## Derleme cgroup sınırı (sahibin isteğe bağlı adımı, denetim OPS-007)

`fast-deploy.sh` varsayılan olarak derlemeyi cgroup'la sınırlamaz (yukarıda "Derleme önceliği"). Sınır isteniyorsa,
sunucuda, sessiz bir saatte, sırayla (deploy kilidini tutan bir deploy sürmüyorken):

1. Dilim: `ravencia-build.slice` adlı bir systemd dilimi (içine hiçbir şey koymadıkça kaynak tüketmez):
   ```bash
   sudo tee /etc/systemd/system/ravencia-build.slice >/dev/null <<'EOF'
   [Unit]
   Description=Ravencia image builds (docker build --cgroup-parent)
   [Slice]
   CPUWeight=20
   IOWeight=20
   CPUQuota=200%
   MemoryHigh=6G
   EOF
   sudo systemctl daemon-reload
   ```
   `CPUQuota=200%` derlemeyi 4 vCPU'nun ikisiyle sınırlar (derleme uzar, API/PostgreSQL gecikmez); `MemoryHigh` aşımda bellek
   geri kazanımını yavaşlatır, süreci öldürmez.
2. **Önce dockerd'nin parametreyi uyguladığını doğrulayın** (derleme adımlarının hangi cgroup'a girdiği dockerd/BuildKit
   sürümüne bağlıdır): bir derleme başlatıp çalışırken adımın cgroup'una bakın:
   ```bash
   printf 'FROM postgres:18.7@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328\nRUN sleep 40\n' \
     | sudo docker build --pull=false --no-cache --cgroup-parent ravencia-build.slice -t ravencia-cgroup-test -
   # derleme sürerken, ikinci kabukta:
   cat /proc/"$(pgrep -f 'sleep 40' | head -n 1)"/cgroup
   ```
   Çıktı `ravencia-build.slice` altında bir yol göstermeli. `system.slice/docker.service` ya da benzeri görünüyorsa dockerd
   parametreyi uygulamıyor: **etkinleştirmeyin**, dilimi silin. Sonra `sudo docker image rm ravencia-cgroup-test`.
3. Etkinleştirme: `printf '\n%s\n' 'MARKETPLACEHUB_BUILD_CGROUP_PARENT=ravencia-build.slice' | sudo tee -a deploy/secrets/production.env >/dev/null`
   (repo kökünde). Anahtarı yalnız `fast-deploy.sh` okur; Compose'a geçmez, yani konteynerler yeniden yaratılmaz. Sıradaki
   deploy'un logunda `docker build` satırı `--cgroup-parent` taşır (`~/deploy-logs/deploy-*.log`). Değer yalnız harf, rakam
   ve `_ . : / @ -` içerebilir; başka karakter deploy'u derlemeden önce durdurur. Sır emaneti açıksa ardından emaneti yenileyin
   (satırı silince de): `sudo systemctl start ravencia-secrets-escrow.service` (RUNBOOK-GERI-ALMA.md bölüm 5).
4. **Geri alma:** `production.env`'deki satırı silin
   (`sudo sed -i '/^MARKETPLACEHUB_BUILD_CGROUP_PARENT=/d' deploy/secrets/production.env`); dilim kalabilir ya da
   `sudo rm /etc/systemd/system/ravencia-build.slice && sudo systemctl daemon-reload`. Derleme dilimle başarısız olursa
   (ör. dilim yok) deploy derleme adımında, canlıya hiçbir şey dokunulmadan durur.

## GHCR'a itme (F1): imaj itilir, deploy kullanmaz

Validate'in `image-app` ve `image-edge` işleri, imaj denetimlerinden (Trivy
taraması, "imajda test/doc/kaynak/source map yok" denetimleri) geçtikten SONRA aynı imajı GitHub Container Registry'ye iter:
`ghcr.io/<depo sahibi, küçük harf>/ravencia-app:<sha>` ve `ravencia-edge:<sha>`. Digest iş çıktısına
(`image_digest`, `image_ref`) ve iş özetine (Actions çalışma sayfası) yazılır. Kaynak: `.github/workflows/ci.yml` › `image-app`.

- **Deploy bu imajı kullanmaz.** `deploy.yml`, `deploy/` betikleri ve sunucu aynıdır: imajlar sunucuda derlenir
  (`manual-<rev>` etiketleri); canlıya etkisi yoktur.
- **İzin:** `packages: write` yalnız bu iki işte (iş düzeyinde); workflow düzeyi `contents: read` kalır. Eylem eklenmedi:
  `docker login ghcr.io --password-stdin` (jeton `GITHUB_TOKEN`, ortam değişkeninden stdin'e; komut satırında ve günlükte
  görünmez) + `docker push`; böylece sabitlenecek yeni `uses:` yoktur (`tests/ops/workflow-guard.sh` geçer).
- **İtme koşulu:** yalnız `push` olayı, `main` ya da `codex/*` dalı VE `vars.GHCR_PUSH == 'true'` (depo değişkeni).
  **Değişken yoksa itme yoktur (varsayılan: kapalı)**; bu durumda iş özeti "GHCR itme kapalı (vars.GHCR_PUSH)" yazar.
  `pull_request` (fork ve Dependabot dahil) ve `workflow_dispatch` hiçbir zaman itmez. Neden kapalı: GHCR paketleri ilk
  itmede **herkese açık** oluştu (9 Aralık 2026, anonim jetonla `tags/list` 200 döndü); görünürlük sahibin hesap ayarıdır.
- **İmaj içeriği:** imaj depoda zaten açık olandan fazlasını içermez: yalnız yayınlanmış API/worker çıktısı (derlenmiş
  ikililer, `.pdb`, `appsettings.json`, gömülü `skills/` ve yazı tipleri) ve web `dist`'i (kaynak haritası yok); sır,
  `.env`, anahtar, müşteri verisi ve `appsettings.Development.json` (API'de yayına girmez, CI denetler) imajda yoktur.
  Bağlantı dizesi ve anahtarlar çalışma zamanında `production.env`'den gelir. Kaynak: `Dockerfile`,
  `src/MarketplaceHub.Api/MarketplaceHub.Api.csproj` › `appsettings.Development.json`.
- **Başarısızlık kapıyı düşürmez:** itme adımı `continue-on-error`; başarısız olursa sonraki adım `::warning` ve özet uyarısı
  yazar, Validate yeşil kalır (deploy imajı kullanmıyor).
- **Sınır:** iki iş, aynı içerik daha önce doğrulandıysa atlanır (`plan` çıktıları) ve yalnız-web
  sürümde app imajı hiç derlenmez; yani her sha için GHCR imajı olmayabilir. Deploy imajı sunucuda derler.
- **Sahibin sırası (depoda yapılmaz):** (1) ilk itmede oluşan paketlerin görünürlüğünü seç: özel yapmak için GitHub ›
  Packages › `ravencia-app` ve `ravencia-edge` › Package settings › Change visibility; ya da bilerek açık bırak
  (yayınlanmış ikililer, `.pdb` dahil, herkese açık olur; özel kalırsa deploy yine sunucuda derlediği için ek adım gerekmez). (2) Şu an GHCR'da duran açık sürümleri sil (paket sayfası › Versions; bu da sahibin
  adımı). (3) Ancak ondan sonra depo değişkenini aç: Settings › Secrets and variables › Actions › Variables ›
  `GHCR_PUSH` = `true`. Geri almak için değişkeni sil. (4) GitHub Actions "select actions" ayarı açılırsa yeni eylem
  gerekmediği için ek izin yok.

## Notlar

- Sunucu Hostinger KVM 4, sabit IPv4. Sunucu taşınırsa `DEPLOY_HOST` ve
  `DEPLOY_KNOWN_HOSTS` (`production`), `RAVENCIA_RO_KNOWN_HOSTS` (`ship` ve özel depo) secret'ları ve özel depodaki `ssh-host` dosyası güncellenir.
- **Sunucu adresi** herkese açık depoya yazılmaz; belgelerdeki `<sunucu>` onun yeridir. `/prod-logs`, `/prod-sql` ve `ship.sh` adresi
  `.claude/scripts/live-host.sh` ile bulur: `RAVENCIA_SSH_HOST`, GitHub Actions'ta `RAVENCIA_RO_KNOWN_HOSTS` satırındaki adres, bilgisayarda
  özel depo `emrekks/ravencia-ozel` içindeki `ssh-host` dosyasının ilk satırı. Dosya bilgisayardaki `gh` girişiyle okunur; bilgisayarda
  ayar gerekmez, yeni geliştirici o depoya davet edilir. `tests/ops/test-public-details.sh` depoya giren açık
  IP adresini ve kişisel klasör yolunu Validate'te durdurur.
- Hostinger güvenlik duvarı ve `ufw` 22. portu GitHub runner'larına açık tutmalıdır (IP aralığı değişkendir).
- `fast-deploy.sh` doğrulama veritabanının anonim volume'ünü `--volumes` ile siler.
- `appsettings.Development.json` (API) yayın çıktısına ve imaja girmez (`CopyToPublishDirectory=Never`);
  CI `image-app` işi bunu denetler.

## Uygulamanın gizli dosyaları

API ve Worker gizli değerlerini Compose secret dosyalarından okur: ortamda `Bölüm__Anahtar_FILE` dosyanın yolunu verir
(`/run/secrets/...`), uygulama açılırken dosyayı okuyup değeri `Bölüm:Anahtar`'a koyar
(`src/MarketplaceHub.Infrastructure/DependencyInjection.cs` › `ApplyFileBackedSecrets`). Yalnız uygulamanın kendi anahtarları
okunur: `ConnectionStrings:AppDb`, `Security:CredentialKey`, `DataProtection:CertificatePassword`, `Alerts:HostSyncToken`,
`Bootstrap:OwnerPassword` (`src/MarketplaceHub.Infrastructure/DependencyInjection.cs` › `FileBackedSecrets`). Adı verilen dosya
yoksa, boşsa ya da 64 KB'tan büyükse uygulama açılmaz. Ortamın öteki `*_FILE` değişkenleri (`SSL_CERT_FILE`,
`NIX_SSL_CERT_FILE`, `FONTCONFIG_FILE` gibi) gizli değer sayılmaz, okunmaz. `deploy/`'a yeni bir gizli dosya eklenirse liste de
aynı committe güncellenir: `tests/MarketplaceHub.Application.Tests/FileBackedSecretsTests.cs` ikisinin aynı olduğunu denetler.

### Telefon bildirimlerinin APNs anahtarı

Anahtar iOS uygulamasınındır (`com.ravencia.panel`): kurulumda bir tanedir, bütün çalışma alanlarının bildirimleri onunla imzalanır;
panelde girilmez ve görünmez. İsteğe bağlıdır: yokken deploy, açılış ve sağlık denetimleri aynıdır, yalnız telefon bildirimi gitmez.

- **Nerede durur:** özel anahtar `deploy/secrets/apns_key.txt` (root:1654 0640; API ve Worker'ın `apns_key` Compose secret'ı), Key ID ile
  Team ID `production.env`'de (`MARKETPLACEHUB_APNS_KEY_ID`, `MARKETPLACEHUB_APNS_TEAM_ID`; gizli değildir, Team ID'yi Caddy de
  uygulamanın kayıtlı parola dosyasında yayımlar), yanlarında anahtarın parmak
  izi (`MARKETPLACEHUB_APNS_KEY_FINGERPRINT`: açık anahtarın SHA-256'sı, o da gizli değildir; uygulama okumaz). Ortamda yalnız dosyanın yolu
  görünür (`Push__Apns__PrivateKeyPath`). Bu bir `*_FILE` ayarı değildir: dosyayı uygulama kendisi okur, okuyamazsa kapanmaz
  (`src/MarketplaceHub.Infrastructure/Push/ApnsKey.cs` › `ApnsKey`). Anahtarsız sunucuda dosyada `not-configured` yazar; yoksa
  `lib.sh` `ensure_apns_key_file` deploy'da oluşturur.
- **Kurma ve yenileme** (sunucuda, `ubuntu` olarak, repo kökünde):
  `bash deploy/scripts/install-apns-key.sh <.p8 dosyası> <Key ID> <Team ID>`; dosya yerine `-` yazılırsa anahtar stdin'den okunur. Betik
  anahtarı denetler (P-256, PKCS#8), geçersizse hiçbir şeyi değiştirmez, `installed <Key ID>` yazar. Sır emaneti
  açıksa (RUNBOOK-GERI-ALMA.md bölüm 5) `production.env` ve anahtar değiştiği için emaneti hemen yeniler; yenilenemezse yalnız uyarır, anahtar
  kurulmuştur (`--remove` da böyledir). Deploy sürerken
  çalışmaz (`~/deploy-logs/.lock`), bitince yeniden denenir. Sonra kopyalanan `.p8`
  dosyası sunucudan silinir. Yenilemede önce yeni anahtar kurulup yayına alınır, sonra eskisi Apple Developer'da iptal edilir.
- **Yedeği:** anahtar kuruluyken `apns_key.txt` şifreli sır emanetine girer (RUNBOOK-GERI-ALMA.md bölüm 5); betik kurmanın ve
  kaldırmanın sonunda emaneti yukarıdaki gibi yeniler.
- **Kaldırma:** `bash deploy/scripts/install-apns-key.sh --remove`. Team ID de silindiği için sonraki deploy'dan sonra uygulama panelin
  kayıtlı parolasını önermez.
- **Ne zaman geçerli olur:** API ve Worker anahtarı açılışta okur. Her değişiklik (yeni Key ID, aynı Key ID ile başka bir dosya, kaldırma)
  sonraki deploy'da geçerli olur: Compose gizli dosyanın içeriğine bakmaz, ama parmak izi bir ayar olduğu için API ve Worker yeniden
  oluşturulur (yalnız web sürümü bile tam deploy olur). Beklemeden uygulamak için Actions › Deploy › Run workflow, `redeploy`.
- **Kullanılamayan anahtar** (eksik kimlik, okunamayan ya da yanlış dosya) bildirimleri kapalı bırakır: açılışta bir uyarı, sonra 15 dakikada
  en çok bir (`Push notifications are off`); satırda hiçbir değer yazmaz.
- Testler: `tests/ops/test-install-apns-key.sh`, emanet için `tests/ops/test-offsite-extras.sh`.

## Bulut oturumları

Sahibin isteği sohbetten canlıya bilgisayarı kapalıyken gider: bulut oturumu kodlar, sınar, commit'ler ve tek komutla
(`.claude/scripts/cloud-ship.sh`) yayınlar. Kurallar: `CLAUDE.md` "Cloud sessions".

**Bir işin sırası.** Kurallar bu depoda, hafıza (bugünkü durum ve sahibin kararları) özel depo `emrekks/ravencia-ozel` içindedir; özel
depodaki hiçbir şey bu depoya, commit'e, dal adına ya da iş akışı günlüğüne girmez.

1. Oturum önce özel depodaki durum ve karar dosyalarını okur (`CLAUDE.md` "Memory"); okuyamazsa bunu ilk yanıtında söyler.
2. `codex/<konu>` dalında çalışır, biten her parçadan sonra ve uzun beklemelerden önce commit'leyip iter: boşta kalan makine geri alınır,
   itilmemiş iş kaybolur. Yarım kalan iş yeni bir oturumda `git fetch origin codex/<konu>:codex/<konu>` ve `git switch codex/<konu>` ile sürer. Yeni itme
   aynı dalın süren Validate'ini iptal eder. Commit mesajına `[skip ci]` yazılmaz: GitHub o commit için Validate başlatmaz, yayın onu
   doğrulayamaz.
3. Fatura, pazaryerine yazma, veritabanı (migration, canlı veri) ya da arka plan işi değiştiyse, kodu yazmamış ayrı bir ajan yayından önce
   inceler (migration için `migration-reviewer`); kanıtlanan bulgular düzeltilir.
4. Yayın komutundan sonra sahibine üç şey yazılır: canlı sürüm (`live:` satırı), canlı denetimin sonucu, ekranda bakacağı tek yer.
5. Özel depodaki durum dosyası güncellenir, yeni karar karar dosyasına yazılır, ikisi de itilir.

**Yeni oturum.** İş "Ravencia" projesinden yönetilir; hangi oturum olursa olsun önce neyin bağlı olduğuna bakar, sonra öğrendiğini ötekilerin
okuduğu yere yazar.

| Oturum | Bağlı olması gereken | İlk adım |
| --- | --- | --- |
| Sahibin bilgisayarı | `gh auth status` `emrekks` hesabını gösterir; `gh repo view emrekks/ravencia-ozel` yanıt verir | `.claude/worktrees/` altında çalışma kopyası, `link-web-deps.sh`; hafıza kancası `DURUM.md`'yi oturuma vermiş olmalı |
| Proje iş parçacığı | Projeye iki depo ve "Ravencia" bulut ortamı | `cloud-session-start.sh`, sonra özel depodan `DURUM.md` ve `KARARLAR.md` |
| Zamanlanmış görev | Projenin içinde kurulmuş olması | Talimatı özel depodaki `sabah-denetimi.md` |

Biri eksikse oturum ilk yanıtında hangisi olduğunu ve sahibin atacağı tek adımı söyler (kendi terminalinde `gh auth login`, ya da proje
ayarlarında depoyu bağlamak); jeton ya da şifre istemez, yazmaz. Bilginin gideceği yer: sahibin kararı `KARARLAR.md`'ye; canlıda ne olduğu,
açık iş ve sahipten beklenen `DURUM.md`'ye; her oturumu bağlayan kural `CLAUDE.md`'ye ya da bu kılavuza (yayınla); projeye ait iş, sahibin
projeye yazacağı tek cümle olarak kendisine ve açık satır olarak `DURUM.md`'ye. Yalnız bir konuşmada ya da tek oturumun yerel notunda kalan
bilgi öteki oturumlar için yoktur.

**Birlikte çalışma.** Proje iş parçacıkları ile sahibin bilgisayarındaki oturumlar aynı anda çalışır, birbirinin işini bozmaz. İşe başlamadan
`DURUM.md`'deki "Süren işler" okunur: işi ya da dosyalarını başka bir oturum tutuyorsa iş başlatılmaz, sahibine söylenir. Başlayan oturum kendi
satırını (iş, `codex/<konu>`, nerede çalıştığı) ekler ve iter. Bir iş tek dal ve tek oturumdur: başkasının dalı sürdürülmez, rebase edilmez,
yayınlanmaz. Kod `main`'e yalnız yayın kuyruğundan girer; kuyruk ötekinin yayınladığını birleştirip doğrular. Özel depoda herkes yalnız kendi
satırını değiştirir ve her itmeden önce `git pull --rebase` yapar. Kuralları `main`'den eski olan kopya işten önce güncellenir; açılış kancası
bunu bildirir.

**Proje.** Sahip işi claude.ai/code → Projects altındaki "Ravencia" projesine yazar. Projeye iki depo (bu depo ve `emrekks/ravencia-ozel`)
ve "Ravencia" bulut ortamı bağlıdır; proje talimatı `CLAUDE.md`'yi ve özel depoyu gösterir. İş parçacığı `codex/<konu>` dalını iter ve
yayını kendisi başlatır. İstediği onay proje konuşmasında değil, o iş parçacığının kendi konuşmasında yanıtlanır. Özel depoya kendi
dalını iter; o deponun `main`'ine yalnız sahibin onayıyla yazar (proje talimatı bu onayı `DURUM.md`, `KARARLAR.md` ve `canli-sorgular/`
altındaki sorgu dosyaları için verir). `planlar/` altındaki değişikliği önce onu yazmayan ayrı bir ajana inceletir: ajan onaylarsa `main`'e iter, itirazı varsa PR açar ve nedenini
sahibe söyler (plan işin kapılarını belirler; yazanın kendi kapısını tek başına değiştirmemesi içindir). O deponun başka bir dosyasını taslak
PR olarak açar; PR'ı sahip ya da sahibin bilgisayarındaki oturum, farkı okuyup sayıları kendi okumasıyla karşılaştırdıktan sonra birleştirir. Sahip bir planı
"sormadan yürüt" diye verdiğinde iş parçacığı planın kendi sırasını ve kapılarını izler; duracağı yerler `KARARLAR.md`'dedir.

**Makine.** Ortamın kurulum betiği depodadır: `.claude/scripts/cloud-setup.sh`. claude.ai/code'daki ortamın **Setup script** kutusunda
yalnız onu `main`'den indirip çalıştıran satırlar durur:

```bash
#!/bin/bash
curl -fsSL --retry 3 -o /tmp/cloud-setup.sh https://raw.githubusercontent.com/emrekks/RavenciaEntegrasyon/main/.claude/scripts/cloud-setup.sh && bash /tmp/cloud-setup.sh || echo "uyarı: kurulum betiği indirilemedi; oturum eksikleri kendisi indirir"
exit 0
```

Betik oturumdan önce root olarak koşar ve sürümleri `main`'deki dosyalardan okur; bir sürüm güncellenince kutu değişmez:

- .NET SDK (`global.json`) ve kilit dosyalarının NuGet paketleri;
- PostgreSQL imajı (`deploy/compose/compose.yaml`);
- web'in `node_modules`'ü (`package-lock.json`); oturum başı betiği onu klona taşır;
- web'in Playwright sürümünün Chromium'u ve sistem kütüphaneleri: web'in paketleri kurulunca, onların Playwright'ıyla, oturumun baktığı
  klasöre (`PLAYWRIGHT_BROWSERS_PATH`; verilmemişse makinedeki `/opt/pw-browsers`).

Adımlar yan yana (Chromium'unkiler sırayla) ve en iyi çabayla yürür, betik her durumda 0 ile çıkar. Claude makinenin diskini yalnız
kurulum yaklaşık 5 dakikada biterse saklar (yaklaşık iki gün; kutu ya da izinli adresler değişince de yeniden kurulur); bu yüzden 270
saniyede (`SETUP_LIMIT_SECONDS`) bitmeyen adım kesilir, geri kalanı saklanır, eksiği oturum kendisi indirir. Süreler ve hatalar `/opt/ravencia/summary` ile
`/opt/ravencia/logs` içindedir; oturum başı çıktısı özeti "Environment setup" satırında yazar. Ağ ayarı: Limited, paket yöneticileri
açık, ek adresler `builds.dotnet.microsoft.com`, `cdn.playwright.dev`, `playwright.download.prss.microsoft.com`.

**Hazırlık.** `.claude/scripts/cloud-session-start.sh` klonu derlemeye ve teste hazırlar; yerelde (`CLAUDE_CODE_REMOTE` `true` değilken)
ilk satırda çıkar. Tek başına açılan bulut oturumunda `.claude/settings.json` içindeki SessionStart kancası onu kendisi çalıştırır; proje
iş parçacığı depo kancalarını çalıştırmaz, orada oturum betiği elle çalıştırır ve değişkenleri
`source ~/.cache/ravencia-cloud/session-env.sh` ile alır. Betik:

- web için kurulumun hazırladığı `node_modules`'ü klona taşır; kilit dosyası farklıysa `npm ci` koşar (değişmediyse ikisi de atlanır);
- `deploy/compose/compose.yaml`'ın sabitlediği imajla PostgreSQL 18'i `127.0.0.1:55432`'de başlatır ve cevap verince
  `MARKETPLACEHUB_TEST_CONNECTION` değişkenini verir (yoksa PostgreSQL testleri atlanır). İmaj önce Docker Hub'dan istenir: Amazon'un
  kopyası katmanları bulut ağının izin vermediği bir adresten indirir;
- `dotnet restore --locked-mode` ve `dotnet tool restore` koşar;
- sığ klonun git geçmişini tamamlar (`main` ile karşılaştıran testler ortak atayı ister);
- klona `main`'e itmeyi reddeden bir pre-push kancası koyar;
- "Playwright" satırında web'in Playwright'ının istediği Chromium'un (başsız kabuğu dahil) kurulu olup olmadığını, eksikse kuran komutu
  yazar. Makinenin hazır Chromium'u başka bir sürüm olabilir; görsel denetimler eksikte ona geçer ve Validate'ten farklı ölçebilir.

Her adım en iyi çabayla yürür: hata çıktıda yazılır, oturumu durdurmaz. Bulut oturumu root olarak çalışır; klasör izni deneyen testler
root'ta atlanır (`UnprivilegedFact`), Validate onları koşar. API ana makinesi kuran testler bulutta da olduğu gibi koşar: proxy'nin
`SSL_CERT_FILE` ile verdiği CA paketi uygulamanın gizli dosyası sayılmaz (yukarıdaki bölüm).

**Yayından önce.** Yayın komutu itmeden önce `.claude/scripts/ready.sh --ship` koşar: yaklaşık 10 saniyelik, derleme istemeyen denetimler
(ölçüm kodu, saf taşıma ve taban yükseltme kapıları, belgelerin andığı yollar, boşluk biçimi, `check:fast`; süreye sığarsa tip denetimi, eslint ve
shellcheck). Validate'te kırmızı olan yayınların dörtte birini bunlar durdurur; daha uzun bir denetim her yayına, kurtardığından çok
zaman ekler.

Seçeneksiz `bash .claude/scripts/ready.sh` oturumun yerel test koşusudur (5 dakika, `--budget <dakika>`). `origin/main` ile ortak atadan beri
değişen dosyalara bakıp Validate'in bu değişiklikle en kolay kırılacak denetimlerini seçer, yan yana koşar, her biri için bir satır
(`ok`, `FAILED`, `skipped`) ve düşenin çıktısının sonunu basar; biri düşerse çıkış kodu 1'dir. `--plan` hiçbir şey koşmadan neyi neden
seçtiğini söyler. Yukarıdakilere ek olarak:

- değişen betiği anan `tests/ops` testleri;
- C# değişince derleme, değişikliğe yakın ya da kaynak okuyan birim testleri ve PostgreSQL sınıfları: değişenler, altın dosyası (golden) şekli
  değişen tabloyu okuyanlar, değişen türü anan az sayıdaki sınıf, sonra kalan altın dosya sınıfları;
- web değişince paket bütçesi ve değişen modülü yükleyen vitest dosyaları; `--browser` ile değişen ekranların yerleşim ve tasarım denetimleri.

Sığmayanı betik adıyla ve süresiyle yazar, `--all` onları da koşar; beklenenden çok uzun süren denetim durdurulur ve yazılır. Yeşil sonuç aynı
dosyalar için hatırlanır (git klasöründe `ready-green.json`): yayın onları yeniden koşmaz, yeni commit'te yalnız commit okuyan kapılar koşar.
Seçim kuralları `.claude/scripts/ready-rules.mjs` dosyasındadır; testleri, tabloları, altın dosyaları ve ekranları depodan, süreleri
`.github/scripts/ci-lanes.json` dosyasından okur; elle tutulan yalnız `.claude/scripts/ready.mjs` başındaki sıra ve birkaç süredir. Bulutta her PostgreSQL kolu kendi geçici sunucusunda koşar; sahibin
bilgisayarında aynı anda tek ağır komut çalışır ve PostgreSQL için `test-pg.sh` kullanılır. Son satır yalnız yayının Validate'inde
koşanları sayar: yeşil bir `ready.sh` bütün testlerin geçtiği anlamına gelmez.

**Yayın.** Değişiklik commit'lendikten sonra tek komut:

```bash
bash .claude/scripts/cloud-ship.sh <konu>              # yayınla ve sonucu bekle
bash .claude/scripts/cloud-ship.sh --follow <çalışma>  # yarıda kesilen beklemeyi sürdür
```

1. Commit'lenmemiş dosya varsa, dal `main` ya da `codex/<konu>`'dan başka bir dalsa durur. Sonra `.claude/scripts/ready.sh --ship`
   koşar (yukarıda); kırmızıysa durur (`--no-ready` onu atlar ve bunu yazar).
2. Dalı düz iter ve `ship.yml`'i `main` üzerinde tam bu commit için başlatır (yalnız REST; `gh workflow run` ve `gh run watch` bulutta çalışmaz).
3. Kendi çalışmasını izler: GitHub'ın dispatch cevabındaki numara; cevap yoksa aynı konunun, dispatch'ten önceki bütün çalışmalardan yeni
   olan ilk çalışması. Yarım dakikada bir tek istekle bakar, kısa ağ hatalarında bekler ve adım değiştikçe yazar.
4. Çalışma bitince sonuç satırlarını yazar (`validate=`, `train:`, `pushed`, `live:` ya da `not live yet`); kırmızıysa düşen işlerin adlarını
   ve loglarının hatalı bölümünü de.
5. `live:` satırından sonra `Live check`'i `status` ve `errors` seçimleriyle başlatır ve cevaplarını yazar. Bu okumaların hatası yayının
   sonucunu değiştirmez.

Komut yalnız `live:` ile 0 döner. Başlattığı çalışmayı `~/.cache/ravencia-cloud/ship/` altında tutar: komut yarıda kesilirse aynı komut
yeniden verilir, o çalışmayı izler ya da sonucunu yazar. Çalışması süren bir commit ikinci kez başlatılmaz; kayıt yoksa (yeni makine) aynı konunun
süren çalışması izlenir ve hangi commit'i yayınladığı logundan denetlenir. Dal GitHub'da ilerlediyse (tek başına giden yayın `main`'i dala
birleştirir) itme reddedilir ve gereken `git pull` yazılır. Oturum canlı sunucuya ssh ile bağlanmaz.

**Özel depo.** `emrekks/ravencia-ozel` projenin hafızasıdır: `DURUM.md` (canlıda ne var, açık işler, sahipten beklenenler, tarihli
bakılacaklar), `KARARLAR.md` (sahibin kararları), `planlar/`, `pazaryeri-belgeleri/` (pazaryerlerinin resmî API belgeleri),
`canli-sorgular/` ve `canli-oku.sh`. Bu deponun iki kancası onu kendiliğinden eşitler (`.claude/scripts/memory-sync.sh`): oturum açılırken klon
çekilir ve `DURUM.md` oturuma verilir, bulut dışında bu deponun kopyasındaki kurallar `main`'den eskiyse bu da yazılır; her yanıtın sonunda `DURUM.md` ile `KARARLAR.md` değiştiyse yalnız bu ikisi commit'lenir, klon `main`
dalındaysa itilir (itilemeyen commit sonraki açılışta bildirilir). Klon bulutta bu deponun yanında, sahibin bilgisayarında ana kopyadaki
`.local-docs/ravencia-ozel` klasöründedir. Proje iş parçacıkları kanca çalıştırmaz, proje talimatına uyar. Test: `tests/ops/test-memory-sync.sh`.

**Canlıyı okumak.** ssh'ı olmayan oturum gerçek değerleri özel deponun kökünden okur:

```bash
bash canli-oku.sh status                                      # konteynerlerin durumu
bash canli-oku.sh sql canli-sorgular/<dosya>.sql              # commit'lenip main'e itilmiş sorgu
bash canli-oku.sh logs <api|worker|caddy|postgres> [--since 2h] [--grep DESEN]     # konteynerin açılışından beri
bash canli-oku.sh journal <api|worker|caddy|postgres> [--since 24h] [--grep DESEN]  # yayından öncesi de
bash canli-oku.sh kolonlar <şema.tablo>                       # tablonun gerçek kolon adları
bash canli-oku.sh sunucu                                      # disk, bellek, zamanlayıcılar, sunucu denetimi, yedek setleri
bash canli-oku.sh izle <çalışma no>                           # yarıda kesilen beklemeyi sürdür
```

`--satir N` yazılacak en çok satırdır (1-2000, varsayılan 400). Betik özel deponun `canli-oku` iş akışını başlatır (yalnız REST) ve
cevabı yazar. İş akışı bu depoyu `main`'den alır ve `.claude/skills/prod-sql/run.sh` ile `.claude/skills/prod-logs/run.sh`'ı salt okunur
`ravencia-ro` girişiyle koşar, yani SQL `BEGIN READ ONLY … ROLLBACK` içinde çalışır; bu iki betikteki bir değişiklik canlı okumayı da
değiştirir. SQL yalnız özel deponun `main`'indeki `canli-sorgular/` dosyasından çalışır: klasörün git geçmişi her sorgunun kaydıdır.
Çalışma günlükleri özeldir ve 1 gün saklanır. İki gizli değer özel deponun repo gizli değerleridir, adları buradakilerle aynıdır
(`RAVENCIA_RO_SSH_KEY`, `RAVENCIA_RO_KNOWN_HOSTS`); anahtar yenilenince orada da güncellenir. Sunucunun 22. kapısına ulaşamayan makine
işi bir kez yeni bir makineye devreder. Müşteri verisi taşıyan sonuç bu depoya, bir commit'e, dal adına ya da herkese açık bir günlüğe
kopyalanmaz. `Live check` ayrıdır: onu yayın kullanır ve yalnız sayım yazar.

**Sabah denetimi.** "Ravencia Sabah Denetimi (Proje)" adlı zamanlanmış görev her gün 09:00'da (İstanbul) projenin içinde, bir iş parçacığı
olarak ve projenin model ayarıyla koşar; sahip onu projenin Zamanlanmış görevler görünümünden yönetir. Proje duraklatılır ya da arşivlenirse
görev de durur. Proje dışında kurulmuş bir görev projeye taşınamaz: görev projenin içinden istenerek kurulur. Talimatı özel depoda
`sabah-denetimi.md` dosyasında durur; talimat değişince o dosya da aynı işte güncellenir. Yalnız okur: konteynerlerin durumu, iki sayım sorgusu (özel depoda
`canli-sorgular/` altındaki `sabah-isler` ve `sabah-sorunlar` dosyaları), api ile worker'ın son 24 saatteki hata satırları (`journal`
ile: `logs` yayında yenilenen konteynerin yalnız açılışından sonrasını gösterir) ve `DURUM.md`'deki tarihli bakılacaklar. Sayıları
`DURUM.md`'deki dünkü sayılarla karşılaştırır; yalnız kötüleşeni, hata satırını ve çalışmayan okumayı bakılacak şey sayar ve yalnız o
zaman telefona bildirim ister. Sonucu `DURUM.md`'ye yazar, hiçbir şey yayınlamaz.

**Sahibin bilgisayarı ya da kendisi gereken işler.** Sunucuya bir şey yazan yönetim adımları (yük testi, kurtarma denemesi dahil); canlı panele tarayıcıda bakmak (girişi
sahip yapar, şifreyi ve kodu hiçbir oturum yazmaz); pazaryerlerinin satıcı panelleri; GitHub'da gizli değer eklemek ya da yenilemek.

**Ücret.** Bu düzen ek ücret istemez: herkese açık deponun Actions kullanımı ücretsizdir, özel depo yalnız bu kısa okumaları koşar.

## Buluttan yayın ve canlı denetim

**Kurulum (yapıldı; yeni bir depoda ya da environment silinirse yeniden, bu sırayla):**

1. `ship` environment'ını yalnız `main`'e açık olarak kur: Settings → Environments → New environment `ship` → Deployment branches
   and tags: Selected branches and tags → `main` (onay isteyen kural yok). Var olmayan bir environment'ı adlandıran ilk çalışma onu
   dal kuralı olmadan kendisi açar; bu yüzden önce bu adım.
2. Gizli değerleri bu environment'a ekle (aşağıdaki tablo).
3. İlk çalışmayı yap (önce kuru çalıştırma: aşağıdaki "İstemek").

`.github/workflows/ship.yml` (`Ship`) yayını bir GitHub çalıştırıcısında yapar, böylece sahibin bilgisayarı kapalıyken de yayın olur.
`ship.sh` de onu başlatıp izler; bulut oturumu doğrudan başlatır. `.github/workflows/live-check.yml` (`Live check`) canlı sunucuyu
salt okunur `ravencia-ro` girişiyle okur. Kuyruk tektir: `ship.sh`'ın yerel yedek yolu da (dispatch reddedilince ya da `SHIP_LOCAL=1`)
`main`'e dokunmadan önce aynı `ship-queue/*` / `ship-lock/*` dallarını alır (yukarıda "Tek yayın kuyruğu, yerel yedek yol ve tren"),
bu yüzden iki yol hiçbir zaman aynı anda `main`'e çıkmaz.

**İstemek.** Yalnız `main` üzerindeki iş akışı yayın yapar:

```bash
gh api -X POST repos/emrekks/RavenciaEntegrasyon/actions/workflows/ship.yml/dispatches -f ref=main -f 'inputs[topic]=<konu>'
```

`-f 'inputs[dry_run]=true'` kuru çalıştırma, `-f 'inputs[sha]=<sha>'` dalın ucu olması gereken commit'i verir; Actions → Ship → Run
workflow da aynıdır. Öteki yol `ship/<konu>` (kuru çalıştırma için `ship-dry/<konu>`) dalını `codex/<konu>` commit'ine itmektir:
push, itilen commit'teki iş akışı dosyasını çalıştırır (o commit `ship.yml`'i içermelidir); bu iş hiçbir gizli değer görmez,
yalnız `main` üzerindeki Ship'i o commit için başlatır ve istek dalını siler (`.github/ship/ship-actions.sh` › `forward`).

**Adımlar.** Satırlar `ship.sh`'ınkilerdir (`.claude/skills/ship/SKILL.md`); her biri iş loguna ve çalışmanın özet sayfasına yazılır.

1. İstek: `codex/<konu>` dalının ucu (`sha=… branch=…`); verilen sha uç değilse durur. Gizli değerler eksikse gerçek yayın durur,
   kuru çalıştırma hangisinin eksik olduğunu yazıp sürer. `-f 'inputs[train]=false'` (`SHIP_TRAIN=0 ship.sh`) yayını trensiz
   gönderir (`(no train)`).
2. Gerçek yayın Validate'ini beklemeden hemen kuyruğa girer; dalın Validate'i bu arada koşar ve yayın sıra beklerken her
   turda (iki dakikada bir, adım 3) ona bakar: kırmızıya dönerse `validate=1` ve başarısız işlerin adlarıyla durur, trene binmez. Yeşili
   beklemez: treni süren yayın onu trenle birlikte doğrular, tek başına giden yayın kilidi aldıktan sonra bekler (adım 5). Kuru
   çalıştırma kuyruğa girmez, dalın Validate'ini bekler.
3. Kuyruk (`.github/ship/queue.sh`): her yayın bir bilet alır, `ship-queue/<ms>-<çalışma>-<deneme>` dalı; en eski bilet `main`'e
   çıkar, sıradakiler bekler, her istek sırayla yayınlanır. Biletin zamanı çalıştırıcının saatidir ama kuyruktaki en yeni biletten
   eski olamaz (saati geri kalan bir çalıştırıcı öne geçmez). Önünde canlı bilet ve başka bir çalışmanın kilit dalı olmayan yayın bunu
   `SHIP_QUEUE_CONFIRM_SECONDS` (15 sn) arayla iki kez görür, `ship-lock/<bilet>` dalıyla kendini duyurur ve kilit dallarını yeniden
   listeler: yalnızsa kilit onundur. Aynı anda iki çalışma duyurduysa yenisi dalını geri alır, eskisi ötekinin dalı kalkana kadar
   bekler; geç gelen eski zamanlı bir bilet de kilidi tutan çalışmanın dalını görüp bekler. Böylece iki çalışma kilidi birlikte
   tutmaz. Cevabı kaybolan bir POST'tan sonra dalın kendisine bakılır (dal varsa POST işlemiştir). Biletler ve kilit dalları iş
   akışının kendi anahtarıyla açılır, hiçbir iş akışı başlatmaz ve yayınlanan commit'e değil `main`'in commit'ine işaret eder: bu
   anahtar `.github/workflows/` değişikliği getiren bir dal açamaz, `main`'deki bir commit ise hiçbir şey getirmez. Çalışması bitmiş
   (iptal, öldürülmüş), yeniden denenmiş ya da silinmiş bir çalışmanın bileti ve kilit dalı sonraki yayın tarafından silinir; durumu
   okunamayan çalışmanınki silinmez. `ship.sh`'ın yerel yolu aynı kuyruğa çalışma numarası 0 olan bir biletle girer; canlılığını
   `ship-beat/<bilet>/<epoch>` kalp atışı dallarıyla gösterir (yukarıda "Tek yayın kuyruğu, yerel yedek yol ve tren"). JSON
   `gh api --jq` ile okunur (gh'nin kendi jq'su): betik jq ikilisi gerektirmez, sahibin bilgisayarında jq yoktur. Bekleme, istekten
   170 dk sonra (`SHIP_QUEUE_BUDGET_MINUTES`; işin 350 dakikalık sınırının
   kalanı kilitten sonraki Validate, Deploy ve canlı denetim içindir) `not pushed: waited N min for the ship lock; ship again` ile
   biter; süre dolmuş olsa da bekleme kuyruğa bir kez bakar ve kimi beklediğini yazar. GitHub'ın `concurrency` grubu kullanılmaz: bir grupta yalnız bir bekleyen çalışma tutar, eskisini iptal eder; yani yayın
   kaybolurdu. Bekleyen yayın kuyruğa `SHIP_QUEUE_POLL_SECONDS` (120 sn) arayla bakar; sıranın geldiğini en çok o kadar geç görür.
   Önünde 2, 4 ya da 6 bilet olan yayın yalnız 2, 3 ya da 4 aralıkta bir tam bakar (en çok 8 dakika); aradaki her aralıkta tek istekle
   kuyruk dallarını okur, bu yüzden trenle `main`'e çıktığını ya da kuyruğun ilerlediğini yine en çok bir aralık geç görür. Bekleme süresi
   dolan yayın `not pushed` demeden önce bir trenin onu `main`'e çıkarıp çıkarmadığına bir kez daha bakar: önce tren işaretine, işaret
   yoksa `main`'in kendisine (`pushed (main already carries <sha>)`). Kilidi tutan yayın trenindeki
   yayınları, sayılarına göre, aynı katla seyrek denetler. Sıra ve kilit kuralı bundan etkilenmez. Saatte yaklaşık istek: önünde tek
   bilet olan yayın 130, en arkadaki 60, kilidi tutan 257 (iki yayınlı tren) ile 309 (dokuz yayınlı) arası; üç yayın birlikte 468, on
   yayın birlikte 993. Depodaki bütün çalışmalar iş akışı anahtarının tek saatlik sınırını (depo başına 1.000 istek) paylaşır. İstek
   sayısını `tests/ops/test-ship-actions-queue.sh` sabitler.
   Beklenen Validate'e 30 sn arayla, genellikle bittiği dakikalarda (3,5–7. dakika) 10 sn arayla bakılır; yayının kendi başlattığı koşuda
   her ikinci bakış koşunun yerine işlerini okur, bu yüzden bekleme fazladan istek harcamaz ("Erken kırmızı", adım 5'in altında). Deploy'a sahibin anahtarıyla 10 sn arayla.
4. **Tren** (`.github/ship/train.sh`, 21 Aralık 2026): kilidi alan yayın arkasında bekleyenleri yanına alır, en eski önce, en çok
   `SHIP_TRAIN_MAX` (repo değişkeni, varsayılan 10). Her yayın kuyruğa girerken kendini `ship-train/<bilet>/want/<sha>/<konu>`
   işaretiyle sunar; trene yalnız kendini sunan, tek başına gitmesi istenmemiş (`solo/…`) ve dal Validate'i yeşil, sürmekte ya da
   henüz bulunmamış olanlar alınır (kırmızı olan geride kalır). `origin/main` ile hepsini sırayla birleştiren tek commit (ebeveynleri
   `main` ve her yayının commit'i; `git merge-tree` ile, çalışma ağacına dokunmadan) `codex/train-<zaman>-<çalışma>-<tur>` dalına itilir ve **bir kez**
   doğrulanır (`train: …`, `train: sha=… branch=…`, `validate=…`). Bu sürerken dal Validate'i kırmızıya dönen ya da duran (işareti
   kalkan) yayın trenden düşer ve tren onsuz yeniden kurulur; çakışan yayın düşer ve tek başına gider (`train: codex/x dropped (…): it
   ships alone`). Birleşmesi bir `.github/workflows/` dosyasına ne `main`'de ne kendi commit'inde olan yeni bir içerik (ya da kip) veren yayın da
   düşer (`merging <sha> changes <dosya>, which the ship token may not push`): GitHub o içerik yüzünden bütün tren dalını reddederdi.
   Kilidi tutan yayının kendisi böyleyse ötekileri sıraya bırakır ve kilidi bırakmadan tek başına devam eder (`train: this ship's merge with
   main changes <dosya>; it goes on alone`): birleşmesini GitHub kabul ederse yayınlanır, reddederse adım 5'teki iletiyle durur.
   Kırmızı tren, kendi dal Validate'i kırmızı olan yayınları düşürüp yeniden dener; hiçbiri kırmızı değilse tren dağılır
   (`train disbanded (the train failed Validate): every ship goes on alone`). Tren, Validate'inin ilk kesin düşen işinde kırmızı sayılır ve
   koşusu iptal edilir ("Erken kırmızı", aşağıda); suçluyu trenin işleri değil yayınların kendi dal Validate'leri gösterdiği için aynı
   yayın bulunur. O sırada hâlâ süren dal Validate'leri beklenir (kilit bu arada treni süren yayındadır), uzun trende daha seyrek bakılır. Yalnız ağır denetimlerin yakaladığı hata dalda görünmez, bu
   yüzden onu taşıyan tren dağılır ve hatalı yayın tek başına giderken durur. Yeşil tren, yanına alınan yayınların hâlâ
   beklediği okunduktan sonra (GitHub birkaç denemede cevap vermezse itilmez, dağılır) `main`'e **bir kez** itilir (adım 6'daki
   kuralla) ve yanına alınan her yayına `pushed/<tren sha>` işareti bırakılır: o yayınlar `train: <dal> took this commit along`,
   `sha=<tren sha>`, `pushed (train: …)` yazar, yeniden doğrulanmadan aynı commit'in Deploy'unu ve canlı imajlarını bekler (SSH
   yeniden denemesini treni süren yayına bırakır). Ship dışından ilerlemiş `main`, kaybedilen kilit ya da başarısız itme treni dağıtır
   ve bu yayını durdurur; yeni bir tur için süre kalmadıysa (`SHIP_TRAIN_BUDGET_MINUTES`, istekten 175 dk) tren dağılır. Bu yayının
   kendi `main` çakışması ya da kırmızı Validate'i onu durdurur, yanına aldıklarını serbest bırakır (`train: released …`): onlar
   kilidi yeniden bekler ve sonraki trene binebilir. Dağılan trenden düşen yayın `train disbanded (…): shipping alone` yazar ve bir daha
   trene alınmaz. İşaretler biletler gibi `main`'in commit'ine işaret eder ve `queue.sh leave` ile kalkar; artık işe yaramayan tren
   Validate'i sahibin anahtarıyla iptal edilir, tren dalı silinir (yarıda kesilen bir çalışmanınki de: "Leave the queue" adımı,
   `train.sh drop`). Treni itildikten hemen sonra düşen yayın, GitHub'ın birkaç saniye sonra açtığı Validate'i 5 sn arayla dört kez arar.
   Silinemeyen son tren dalını aynı adım bir kez daha siler. Yeşil tren `main`'e itilince taşıdığı yayınların hâlâ bekleyen ya da süren dal Validate'leri de iptal edilir
   (`train: codex/x is on main; its own validate run … cancelled`): o commit'leri tren doğrulamıştır, koşu yalnız çalıştırıcı tutar; dala
   sonradan itilen commit'in koşusuna dokunulmaz. Davranışı `tests/ops/test-ship-actions-train.sh` sınar (üç yayın tek
   trende, çakışan yayın düşer, kırmızı tren tek başına gidişe döner, kırmızıya dönen yayın düşer ve tren yeniden koşar, `SHIP_TRAIN=0`).
5. Tek başına (bekleyen yok, tren dağıldı ya da `train=false`): `main` ilerlediyse ayrı bir worktree'de `origin/main` birleştirilir ve
   dala düz push edilir (dal bu arada ilerlediyse durur, üstüne yazılmaz). `main`'e gidecek commit (dalın ucu ya da birleşme)
   `codex/train-alone-<çalışma>-<deneme>` dalına itilir, orada bütün denetimlerle doğrulanır (adım "Validate the release",
   `validate: every check on …`); dal adım "Leave the queue"da silinir. Çakışma yayını durdurur: `not pushed: merge conflict with main (…)`.
   `SHIP_TOKEN`'ın Workflows izni yoksa GitHub iş akışı dosyası değiştiren birleşmeyi reddeder: `.github/workflows/` dosyasına dokunan dal,
   `main` o dosyayı değiştirdiyse yayından önce elle `main` ile birleştirilir (`not pushed: the merge with main changes <dosya>, which the
   ship token may not push; merge main into codex/<konu> by hand and ship again`). GitHub'ın itmeyi gerçekten reddetmesi (korumalı
   dal, kural, yetki, 403, geçersiz anahtar, bulunamayan depo) `not pushed: GitHub refused the push to codex/<konu>; its answer is in the log` ile durur; bağlantı hatası, zaman
   aşımı, 5xx, hız sınırı, kilitli dal ve tanınmayan her cevap `not pushed: the push to codex/<konu> failed; its answer is in the log; ship again` ile.
   **Tek Validate.** Tek başına giden yayında bütün denetimler başlayınca, konu dalının hâlâ süren kendi Validate'i iptal edilir
   (`spare_branch_run`): aynı denetimleri aynı commit'te koşar ve hesaptaki 40 işlik sınırı doldurup asıl koşuyu bekletir.
   **Erken kırmızı.** Yayın kendi başlattığı Validate'i (tek başına gidenin `codex/train-alone-*`, trenin `codex/train-*` koşusu) sonuna kadar
   beklemez: koşuyu kırmızı yapan ilk iş kesin düşünce ve logu okunabilince durur (`ship-actions.sh` › `validate_look`; üç bakışta gelmeyen
   log beklenmez, sıradaki düşen işe, o da yoksa koşunun sonuna bakılır): `validate=1 (failure)`,
   o ana kadar düşen işler `failed job: …`, sonra `validate: the rest of run … is not waited for`. Tek başına giden yayın "Leave the
   queue" adımında önce yerini bırakır, sonra koşunun kalanını iptal eder (`train.sh drop`); trenin koşusunu treni süren yayın hemen iptal
   eder. İptalin başarısız olması kuyruğu tutmaz.
   - Yeşil yalnız koşunun kendi sonucudur: bütün koşu `success` olmadan hiçbir şey `main`'e gitmez.
   - Sayılan iş, doğrulanan commit'in kendi `ci.yml`'inde `gate`'in beklediği ve iş düzeyinde `continue-on-error` taşımayan iştir
     (`image-mirror` ve `nuget-cache` sayılmaz). İptal edilen, atlanan ya da süresi dolan iş, süren bir işin içindeki yeniden deneme ve elle
     yeniden başlatılmış koşu (2. deneme) yayını erken durdurmaz; koşunun sonu beklenir. GitHub'ın hatalı ya da boş cevabı da hata sayılmaz.
   - Yalnız o ana kadar düşen işler yazılır: sonradan düşecek ikinci bir hata ancak sonraki yayında görünür.
   - Dalın kendi Validate'i (itmenin başlattığı) erken kesilmez ve kırmızı olduğu için iptal edilmez; sıra bekleyen yayın ile kuru çalıştırma onu eskisi gibi okur.
6. `main`'e yalnız `git merge-base --is-ancestor origin/main <sha>` iken itilir (`pushed`); force-push yoktur. Bilet ve kilit dalı
   itmeden hemen sonra (ya da çalışma durunca) bırakılır.
7. Commit'i taşıyan Deploy beklenir. GitHub bir Deploy çalışmasına deploy ettiği commit'in değil, Validate bittiği andaki `main` ucunun
   adını verir: arada bir sonraki yayın `main`'i ittiyse bu commit'in adını taşıyan çalışma hiç olmaz (21 Aralık 2026'da üç yayın kodu
   canlıyken 60 dk sonra "not live yet" yazdı). Bu yüzden Deploy çalışmasının başlığı deploy ettiği commit'i yazar
   (`Deploy <sha>`, `deploy.yml` › `run-name`; elle başlatılanda yoktur, `head_sha` sayılır) ve commit'i ya da onu taşıyan daha yeni
   bir `main` commit'ini adlandıran her Deploy çalışması sayılır (`deploy superseded: run … deploys …, which carries …`); en yenisi bitince karar verir, daha eski biri
   başarılıysa o da sayılır (canlı imajları adım 8 okur). Yalnız "SSH never connected" adımında düşen bir çalışma bir kez yeniden
   koşturulur (`deploy rerun: …`, sahibin anahtarıyla), başka her hata yayını durdurur; en yenisi iptal edilmiş ve başarılı bir çalışma
   yoksa `deploy cancelled: …` ile durur.
8. Canlı: `ravencia-ro images` (`.github/ship/live-check.sh` › `is_live`); üç imaj da `manual-<sha>` ya da yalnız-web sürümde caddy yeni
   sha'da, api ile worker'ın bütün kopyaları (canlıda iki worker) aynı eski sürümde ve aradaki fark yalnız-web (`deploy/scripts/release-scope.sh` › `web_only_change`): `live: …`.
   Canlıdaki sürüm bu commit'i taşıyan daha yeni bir `main` commit'iyse aynı kural o sürüme uygulanır
   (`the release <sha> carries <sha>`). Her okuma 60 sn'de kesilir (`LIVE_CHECK_READ_TIMEOUT`; kesilen okuma başarısız bir deneme
   sayılır), denemeler birlikte en çok deneme × aralık + bir okuma süresi (varsayılan 16 dk) sürer, adımın kendi sınırı 20 dk'dır;
   `prod-logs`/`prod-sql` ssh'ı `ConnectTimeout=15`, `ServerAliveInterval=10`, `ServerAliveCountMax=3` ile açar. 21 Aralık 2026'da
   asılı kalan tek bir ssh oturumu, sürüm canlıyken Live adımını 44 dk bekletmişti.
   Başarısız bir okuma çıkış kodunu ve ssh hatasının yalnız sınıfını yazar, metnini asla (`live check failed: the read-only request exited
   with 255 (connection timed out)`; sınıflar: `connection timed out`, `connection refused`, `no route to host`, `could not resolve`,
   `host key verification failed`, `permission denied (publickey)`, `other`). Bazı GitHub runner'ları sunucunun 22. portundan hiç TCP
   cevabı alamaz, aynı dakikada başkaları alır (Deploy böyle bir turu yeni bir runner'a devreder; 21 Aralık 2026'da bir Ship'in Live
   adımı sürüm canlıyken 30 denemenin hepsinde `connection timed out` aldı). Bu yüzden aynı sınıftan art arda 4 başarısız okumadan sonra
   (`LIVE_CHECK_GIVE_UP_AFTER`; `other`, okuma zaman aşımı ve uzak komutun kendi çıkış kodu hariç) bekleme durur. Hiçbir okuma cevap
   vermediyse ve commit'in Deploy çalışması başarılıysa (Live adımına `deploy-verified` girdisi: sunucu tarafı deploy ve sağlık kontrolü
   sürümü doğruladı) sonuç `live (deploy verified; read-only check unreachable: <sınıf>)` olur ve yayın canlı sayılır; Deploy
   doğrulanmadıysa `not live yet: no answer (read-only check unreachable: <sınıf>)`. Bir okuma cevap verip başka bir sürüm gösterdiyse
   Deploy onu geçersiz kılmaz: `not live yet`.

Kuru çalıştırma kuyruğa girmez (hiçbir şey itmez, gerçek bir yayını bekletmez), bütün kontrolleri yapar, birleşmeyi worktree'de dener
(itilmediği için doğrulanmaz), `main`'e itmeyi yalnız yazar, Deploy beklemez ve canlı imajları bir kez okur. Yalnız `ship.sh`'ın yerel yolunda olan: yalnız üretilmiş dosyalarda
(`openapi.v1.json`, servis anlık görüntüsü, `api-types.ts`) çakışan bir birleşmede onları yeniden üretmek: Ship o çakışmada durur;
dalda birleştirip yeniden istenir ya da `SHIP_LOCAL=1 ship.sh` ile yayınlanır. İtmeden önce `check:fast`'i `ship.sh` dispatch'ten önce
koşar (Validate de koşar).

**Gizli değerler: `ship` environment'ı** (kurulum sırası bölümün başında). Değerler repo düzeyinde değil burada durur, çünkü push itilen dalın iş akışı dosyasını çalıştırır ve repo
düzeyindeki bir gizli değere her daldan ulaşılabilir; `ship` yalnız `main`'den koşan işlere açıktır. Ship'in yayın işi yalnız
`main` üzerinde dispatch ile, Live check yalnız `main`'de koşar; gizli değeri yalnız bu iki iş adlandırır
(`tests/ops/test-ship-actions-refs.sh`). İstek adımı gizli değerlerin kendisini değil, yalnız ayarlı olup olmadıklarını görür.

| Secret (`ship` environment) | Değer |
| --- | --- |
| `SHIP_TOKEN` | Sahibin fine-grained personal access token'ı: Repository access → Only select repositories → `emrekks/RavenciaEntegrasyon`; Repository permissions → **Contents: Read and write** (`codex/<konu>` ve `main`'e push), **Workflows: Read and write** (yayınlanan commit `.github/workflows/` dosyası değiştirdiğinde push'un kabulü), **Actions: Read and write** (Deploy çalışmalarını okumak, SSH'ı bağlanamayan çalışmayı yeniden koşturmak); Metadata: Read-only kendiliğinden eklenir, başka izin yok. İş akışının kendi anahtarıyla yapılan push Validate ve Deploy başlatmadığı için gerekir; push sahibin adıyla olur. Süresi dolunca yenilenir. |
| `RAVENCIA_RO_SSH_KEY` | `ravencia-ro` girişinin özel anahtarı (tüm içerik). `deploy/scripts/install-readonly-access.sh` tek bir anahtar yazar; bu yüzden yerel `~/.ssh/ravencia_ro` ile aynı anahtardır. |
| `RAVENCIA_RO_KNOWN_HOSTS` | Sunucunun host key satırı (`<sunucu> ssh-ed25519 AAAA...`; adres düz yazılır, tek sunucu: canlı denetim adresi buradan okur, `DEPLOY_KNOWN_HOSTS` ile aynı biçim). |

**Herkese açık log kuralı.** Repo herkese açık, Actions logları ve özet sayfaları da öyle. Ship ve Live check yalnız durum, sha, dal adı,
imaj etiketi, sayı ve hata kategorisi yazar; bir log satırı, mesaj ya da satır değeri asla yazılmaz. `.github/ship/live-check.sh` sunucunun
cevabını bir dosyaya alır, katı kalıplara uyanı yazar, uymayanı yalnız sayar ("withheld"); okuma hata verirse yalnız çıkış kodunu ve
ssh hatasının sınıfını yazar.
`tests/ops/test-live-check.sh` sahte cevaplara bir müşteri adı, telefon, adres, sipariş numarası ve token koyar ve hiçbirinin yazılmadığını
denetler.

**Canlı denetim (`Live check`).** Hazır seçimler (Actions → Live check → Run workflow ya da
`gh api -X POST repos/emrekks/RavenciaEntegrasyon/actions/workflows/live-check.yml/dispatches -f ref=main -f 'inputs[preset]=errors' -f 'inputs[since]=2h'`):

- `status`: her konteyner için `container= image= state= health= restarts=`.
- `images`: caddy, api ve worker'ın imajı (`.claude/skills/prod-logs/run.sh images` ile aynı okuma).
- `errors` (`since`, varsayılan `30m`): api ve worker'ın Error/Fatal satır sayısı; düzey, logger sınıfı (`SourceContext`), istisna türü
  ve iş türüne göre gruplanmış en çok 20 satır; yakalanmamış istisnada isteğin yolu (`route`, içindeki değerler `{}`) ve panelin hatayı atan ilk metodu (`at`). Bu biçimlere uymayan değer `other` ya da `-` olur.
- `tenancy` (`since`; kapı okuması için `24h` ya da daha uzun): kiracı ayrımı denetimlerinin sayaçları (`TenantIsolationChecks`), api ve worker ayrı.
  Günlüğü `journal`'dan okur, yani pencere içindeki eski sürümlerin konteynerleri de sayılır. Her sayaç ve mağaza dizini çakışması
  (`StoreClashes`) için yalnız `none` ya da `seen`, kaç tane olduğu değil; bir de ilk ve son satırın saati (UTC) ve sayılan yolların adı yazılır. Süreç sayaçları kendi açılışından sayar; saatte bir ve
  kapanışta satır yazar, bu yüzden yeni açılmış bir sürümün satırı henüz olmayabilir.
- `sql`: yalnız `.github/live-checks/*.sql` dosyalarından biri (`hepsiburada-update-count`, `jobs-by-status`, `low-stock`, `missing-offers`, `new-store-first-reads`, `new-store-first-sends`, `new-store-match-reasons`, `new-store-order-cargo`, `new-store-product-match`, `new-store-read-progress`, `new-store-send-result`, `new-store-waiting-orders`, `new-store-waits`, `open-issues`, `own-refusals`, `own-shop-health`, `panel-use`, `platform-administrators`, `read-paces`, `shopify-payments`, `store-claims`, `tenant-links`, `tenant-names`, `trendyol-order-flow`, `trendyol-order-states`); keyfi SQL çalışmaz, cevaptaki her
  değer sayı olmalıdır, değilse cevap reddedilir. Yeni bir sorgu: yalnız `count(*) [FILTER (WHERE …)] AS <ad>` sütunlu tek bir
  `SELECT` dosyası ve adının `live-check.yml`'deki seçim listesine eklenmesi; `tests/ops/test-live-check.sh` ikisinin aynı olduğunu ve
  sorgunun yalnız saydığını denetler.

Bazı GitHub makineleri sunucunun 22. kapısına hiç ulaşamaz. Yalnız bu durumda (`unreachable`) iş yeşil biter ve sıradaki iş
(`check-retry-1`, `check-retry-2`) yeni bir makineden yeniden dener; başka her hata hemen kırmızıdır.

Sonuç çalışmanın özet sayfasında ve iş logundadır. Ship'in canlı adımı aynı denetimi `.github/actions/live-check/action.yml` (bileşik
eylem) ile çalıştırır.

## iOS Uygulaması

`mobile/` panelin iOS uygulamasıdır: Capacitor 9 kabuğu (`mobile/capacitor.config.ts`) canlı paneli kendi adresinden
(`https://panel.ravencia.com`) açar. Panel aynı kökende kaldığı için çerez, CSRF, Origin ve CSP kuralları değişmez.
**Web yayını uygulama sürümü gerektirmez:** panelin yeni sürümü uygulamada bir sonraki açılışta görünür. TestFlight'a yeni derleme
yalnız `mobile/` değişince (yerel eklenti, ikon, izin metni, Capacitor sürümü) gerekir. Başka adreslere giden bağlantıları iOS sistem
tarayıcısında açar; panel açılamazsa uygulamadaki `mobile/offline/offline.html` görünür.

Uygulamanın web'de olmayan parçaları: uygulama kilidi (`AppLock.swift`; Face ID, Touch ID ya da telefon parolası, ayarı telefonda durur;
açılışta ve en az 60 saniye arka planda kaldıktan sonra sorar), ürün aramasındaki barkod okuyucu, telefon bildirimleri (dokunuşu
`PushTaps.swift` alır, kilit açılınca panele verir) ve yazdırma. Saat ve pil yazısı sayfanın zemin rengine göre koyulaşır ya da açılır;
kaydırılan sayfa saatin altında aynı renge doğru solar (`RavenciaViewController.swift` › `matchScrollView`).
Klavyenin üstünde iOS'un ok ve onay çubuğu yoktur; klavye alanın dışında boş bir yere dokununca ya da sayfa
(açık pencerede pencerenin içi) klavyenin üstüne doğru aşağı çekilince kapanır; çekmek yalnız içeriği kayacak kadar uzun yerde işler. Fiyat,
stok ve desi gibi rakam alanlarının klavyesinde onay tuşu yoktur, orada bu iki yol geçerlidir. Alanın etiketine dokunmak klavyeyi kapatmaz. Kayıtlı parola önerisi klavyenin kendi satırındadır, çubukla ilgisi yoktur.

**Kayıtlı parola:** parolayı uygulama değil iOS saklar (Parolalar, Face ID arkasında); uygulama parola alanını ne okur ne doldurur.
Giriş kabul edilince panel e-postayı ve parolayı bir kez uygulamaya verir (`save-password.ts` › `offerPasswordToPhone`), uygulama da
saklamadan ve günlüğe yazmadan iOS'a iletir (`RavenciaShellPlugin.swift` › `savePassword`, `ASCredentialDataManager`, iOS 26.2 ve sonrası);
kaydedilsin mi diye iOS kendi penceresinde sorar. Uygulama bunu yalnız `https://panel.ravencia.com` sayfası isterse yapar. iOS verilen yanıtı
söylemediği için girişte aynı hesap için en çok 30 günde bir sorulur; parola
son sorudan sonra değiştiyse (başka cihazda da olsa) beklenmez, değişiklik zamanını girişin yanıtı söyler (`users.PasswordChangedAt`). "Oturum
Doldu" penceresindeki giriş de böyledir. Telefonda bunun için yalnız e-postanın tuzlanmış özeti ve tarih durur.
Değiştirilen parola her seferinde sorulur. Aynı anda tek soru
açılır ve bir soru kapandıktan sonra 30 saniye yenisi açılmaz; sayfadaki bir betik pencereyi üst üste açtıramaz. Tek kullanımlık parola sorulmaz, yerine konan sorulur. iOS 26.2'den eski telefonda sorulmaz:
Apple'ın belgesine göre oradaki eski çağrı (`SecAddSharedWebCredential`), kayıtlı hesap yoksa kullanıcıya sormadan tamamlanır. Hata ayıklama derlemesinde yöntem yoktur, çünkü Capacitor
orada çağrıların içeriğini günlüğe yazar. Bağ iki yönlüdür: uygulamada `webcredentials:panel.ravencia.com` yetkisi (`App.entitlements`), panelde
`/.well-known/apple-app-site-association` (yukarıda "Kenar"). Telefon dosyayı Apple'ın sunucusundan, uygulama kurulurken ve sonra haftada
yaklaşık bir okur; Apple değişikliği 24 saat içinde alır. Bu yüzden önce panel yayınlanır,
`https://app-site-association.cdn-apple.com/a/v1/panel.ravencia.com` dosyayı gösterince yeni derleme yüklenir. Apple Developer'da
Identifiers → `com.ravencia.panel` → **Associated Domains** işaretli olmalıdır.

Capacitor'un `CapacitorHttp` ve `CapacitorCookies` eklentileri kapalıdır: açık olsalar sayfadaki betik CSP'nin dışına çıkıp HttpOnly
çerezleri okuyabilirdi.

`.github/workflows/ios.yml` (`iOS`), Validate'ten ve Deploy'dan ayrıdır; Xcode 27'li `xcode-27` çalıştırıcısında üç işi vardır:

- `simulator`: `mobile/**` ya da iş akışı değişen `codex/ios-*` push'larında, Dependabot'un `mobile/` güncelleme dallarında ve elle. Uygulamayı imzasız derler, iPhone simülatöründe
  açar ve ekran görüntülerini (açılış, giriş sayfası, bağlantı yok sayfası, açık tema, iki temada kaydırılmış sayfa, yazdırma, kilit, uygulama değiştiricideki örtü) `ios-screenshots` artefaktı
  olarak 14 gün saklar. Gizli değer kullanmaz, oturum açmaz. Sayfa simülatörde kımıldamaz (`simulator-still.js`): ekran kartı olmayan
  çalıştırıcı, hareketli giriş sayfasının üstünde açık klavyeyi çizmeye yetişemez. Ekran görüntüsü bir dakikada gelmezse bir kez daha denenir.
- `archive`: aynı anda koşar. TestFlight'a gidecek sürüm arşivini gizli değer kullanmadan derler; bildirim ve kayıtlı parola
  yetkilerinin arşivde olduğunu, yetki denetiminin eksik yetkiyi yakaladığını, commit'teki paket listelerinin güncel olduğunu ve logo görsellerinin web'in
  bugünkü dosyalarından üretildiğini (`mobile/scripts/sync-brand.mjs`) gösterir.
  Dependabot yalnız `package.json` ile `package-lock.json`'u değiştirir; Capacitor sürümü değişince yalnız son adım
  (`The committed package files are current`) kırmızıysa derleme geçmiştir: `npx cap sync ios` çıktısı da commit edilmelidir.
  Aynı anda en çok 3 güncelleme PR'ı açık durur (`open-pull-requests-limit`); Dependabot'un her yeni push'u ve rebase'i iki mac işini
  yeniden başlatır, dalın süren çalışması iptal edilir.
- `testflight`: yalnız `main`'de, elle ve `upload` kutusu işaretliyken. Önce logo görsellerini `archive` gibi denetler (eskiyse durur). Arşivi imzalar (`mobile/scripts/sign-for-app-store.sh`), imzayı
  denetler ve yalnız denetimden geçen paketi TestFlight'a yükler. Öteki iki işi beklemez ve onlar bu çalışmada koşmaz: `xcode-27`
  çalıştırıcısı azdır. Anahtar dosyaları ve geçici anahtar zinciri her durumda silinir.

**İmza neden denetleniyor:** Apple hesabının adında ASCII dışı harf vardır. Xcode'un imzası bu adı kendi koşuluna ayrışık (NFD) yazar,
sertifika ise bileşik (NFC) tutar; baytlar tutmadığı için App Store Connect paketi 90035 ("Invalid Signature") ile reddeder. macOS'taki
`codesign --verify` bu farkı görmez, bu yüzden `mobile/scripts/check-distribution-signature.sh` baytları da karşılaştırır; ayrıca her parçanın
Apple Distribution sertifikası ve ekiple imzalandığına, profilin `com.ravencia.panel` App Store profili olduğuna, bildirim iznini ve imzalayan
sertifikayı içerdiğine bakar. `mobile/scripts/check-entitlements.sh` bildirim ve kayıtlı parola yetkilerini imzada, Associated Domains'i
profilde de arar. App ID'de Associated Domains kapalıysa iş, imzadan ve geçici sertifikadan önce nereden açılacağını söyleyip durur. Uygulama eklentisi (`PlugIns/*.appex`) varsa iş durur: betik eklenti imzalamaz.

**Geçici sertifika:** Xcode'un sertifikasının anahtarı Apple'da durduğu için o imza düzeltilemez. `temporary_certificate` işaretliyse ve
Xcode'un imzası denetimden geçmezse iş, Apple hesabında o çalışmaya özel bir dağıtım sertifikası ve profil oluşturur
(`mobile/scripts/temporary-certificate.mjs`), paketi adı değil ekibi anan bir koşulla yeniden imzalar, sonunda sertifikayı iptal edip profili
siler. **Her yükleme iki kutu da işaretli başlatılır** (`upload` ve `temporary_certificate`); sahip bunu 22 Aralık 2026'da kalıcı yol olarak
onayladı, her yüklemede yeniden sorulmaz. İkinci kutu boşsa iş kırmızı biter, işaretlenecek kutuyu söyler ve hiçbir şey yüklenmez. Apple hesap
adını ASCII harflerle yazarsa Xcode'un kendi imzası geçer ve geçici sertifika gerekmez.

**Elle temizlik:** İptal ya da silme başarısızsa "Revoke the certificate of this run" adımı kırmızı biter ve neyin kaldığını yazar.
Çalıştırıcı bu adımdan önce kapandıysa sonraki yükleme, hesapta bulduğu dağıtım sertifikalarının kimliklerini uyarı olarak gösterir. Kalanlar
developer.apple.com → Certificates, IDs & Profiles'ta silinir:

- Certificates: "Distribution" türünde, o çalışmanın saatinde oluşturulmuş sertifika → Revoke.
- Profiles: `Ravencia iOS <çalışma>-<deneme>` adlı profil → Delete.

Hesapta üç dağıtım sertifikası varsa iş yenisini oluşturmaz, kimliklerini listeleyip durur; başkasının sertifikasını iptal etmez. Kullanılmayanı
sahip aynı sayfada iptal eder ve yeni çalışma başlatılır.

**Günlük herkese açıktır:** `codesign`, `xcodebuild`, `security` ve `altool` çıktısı yalnız `mobile/scripts/apple-log.mjs` üzerinden yazılır; o, sertifika ve
ekip adlarını gizler. Validate'in `ops` işinde `tests/ops/test-ios-signing.sh` sahte Apple araçları, uydurma adlar ve kendi ürettiği
sertifikalarla şunları sınar: günlükte ad kalmadığını, imza denetiminin (`check-distribution-signature.sh`) ve yetki denetiminin neyi geri çevirdiğini, hangi
paketin yüklendiğini, ara sertifikanın imzalayanı gerçekten verdiğini ve sertifikanın iptalini. App Store'a dışa aktarma ve App Store Connect'in kendisi yalnız
`testflight` işinde koşar.

GitHub çalıştırıcı veremezse iş hiç adım koşmadan düşer ("The job was not acquired by Runner"): çalışmayı yeniden başlatmak yeter.

**TestFlight'a yükleme:** Actions → iOS → Run workflow, dal `main`, `upload` ve `temporary_certificate` işaretli. Derleme numarası çalışma numarasıdır ve App Store
Connect her numarayı bir kez alır: yeni yükleme için **yeni çalışma başlatılır, yüklemesi bitmiş çalışma yeniden koşulmaz**. Sürüm
numarası (`1.0.0`) `App.xcodeproj` içindeki `MARKETING_VERSION`'dır.

Yüklemeden sonra sahip, App Store Connect → Apps → Ravencia → TestFlight'ta derlemenin işlenmesini bekler, Internal Testing altında bir
grup açıp kendini ve derlemeyi ekler, telefona Apple'ın TestFlight uygulamasını kurup daveti kabul eder.

| Secret | Değer |
| --- | --- |
| `APP_STORE_CONNECT_KEY_ID` | App Store Connect API anahtarının kimliği (Users and Access → Integrations) |
| `APP_STORE_CONNECT_ISSUER_ID` | Aynı sayfadaki Issuer ID |
| `APP_STORE_CONNECT_PRIVATE_KEY` | İndirilen `.p8` dosyasının tüm içeriği; dağıtım sertifikasını Apple yönettiği için anahtarın rolü Admin olmalıdır |
| `APPLE_TEAM_ID` | Apple Developer üyeliğinin Team ID'si |

Dört değer depo secret'ıdır (Settings → Secrets and variables → Actions) ve sahibi kendisi girer. İş `testflight` environment'ını kullanır,
ama GitHub onu ilk çalışmada kısıtsız oluşturur: bu haliyle hiçbir şeyi korumaz. Koruma, sahip şu üç adımı yapınca başlar; kod değişmez:

1. Settings → Environments → `testflight` (yoksa New environment) → Deployment branches and tags → Selected branches: yalnız `main`.
2. Aynı sayfada Environment secrets altına dört değeri girer.
3. Settings → Secrets and variables → Actions'taki dört depo secret'ını siler.

## Hız

- `Validate` paralel çalışır: `plan`, `ops`, `backend-format`, `backend-analyze`, `backend-build`, `backend` (4 parça, 2 iş), `doc-tests`, `image-mirror` (PostgreSQL imajını GHCR'ye kopyalar, başarısızsa Validate'i durdurmaz), `backend-postgres`
  (38 şerit, 19 iş), `backup-chain`, `postgres-boot`, `image-app`, `image-edge`, `frontend`, `ui-layout` (2 parça: `rules`, `contracts`), `ui-design` (10 paralel dilim), sonda `gate`; bunlara yalnız `main` push'unda NuGet önbelleğini yazan `nuget-cache` eklenir (aşağıya bakın). Çözüm bir kez derlenir (`backend-build`,
  Release); bin/obj bir `tar.zst` artefaktı olarak (1 gün) `backend` parçalarına ve PostgreSQL şeritlerine geçer, onlar
  `--no-build` ile test eder. Bu derleme ve sunucudaki imaj derlemesi çözümleyicileri (analyzer) çalıştırmaz (`-p:RunAnalyzers=false`) ve
  derleyicinin kendi profil çıkarmasını kapatır (`DOTNET_TieredPGO=0`, derleme yaklaşık dörtte bir kısalır, çıktı aynıdır);
  aynı kaynağı çözümleyicilerle `backend-analyze` derler, bir uyarı onu kırmızı yapar ve `gate` onu da ister. Backend testleri
  tamamlayıcı filtrelerle bölünür:
  `backend` PostgreSQL'siz testleri (`Category!=PostgreSql`), `backend-postgres (main)` diğer PostgreSQL
  testlerini, `backend-postgres (load)` `[PostgreSqlFact(Lane = PostgreSqlLane.Load)]` ile işaretli uzun
  yük testini koşar; filtreler birlikte her testi kapsar. Her işin süre sınırı ci.yml'deki `timeout-minutes` satırındadır.
- **Test şeritleri süreyle dengelenir**: `backend-postgres` şeritlerinin ve `backend` parçalarının yalnız adları ci.yml'dedir
  (`# BEGIN ci-lanes …` / `# END ci-lanes …`, `.github/scripts/ci-lanes.mjs --write` yazar). Bir şeridin hangi testleri koşacağını işin kendisi
  hesaplar (`--filter <küme> <şerit>`): `.github/scripts/ci-lanes.json`'daki ölçülen sınıf süreleri ve o commit'in kaynaklarındaki test
  sınıfları; en ağırdan başlayarak her sınıf o an en hafif şeride gider. Tabloda olmayan yeni sınıf, yöntem sayısı kadar ortalama süreyle
  hesaba katılır ve en sona, en hafif şeritlere dağılır (ölçülmüş sınıfların şeridi değişmez: hangi testlerin aynı veritabanını paylaştığı yeni bir sınıfla oynamaz); `rest` ötekilerin adını vermediği her şeyi koşar, yani hiçbir test dışarıda kalmaz ya da iki kez koşmaz.
  Boş dönen bir filtre bütün testleri koşturacağı için işi durdurur. `main-1` (pano eşdeğerlik sınıfı), `load` ve `load-2` (birer yük testi) sabittir.
  Bir şerit makinenin 4 çekirdeğinin ~1,5'ini kullandığı için bir işte iki şerit yan yana koşar (tablodaki `pairs`; ci.yml'de `pair`): her birinin
  kendi PostgreSQL'i ve kendi test süreci vardır, biri kırmızıysa iş kırmızıdır. `splitClasses`'taki uzun sınıflar yöntem yöntem dağıtılır;
  2 saniyeden kısa yöntemleri tabloda yer almaz, `rest`'te koşar. `apart` birbirinin arkasında yavaşlayan sınıfları ayrı şeritte tutar
  (`WritePermissionPostgreSqlTests` ile `PostgreSqlEffectiveCatalogTests`; bölünen sınıfın her yöntemi için de geçerlidir); `moved` ise dengelemeden sonra tek bir
  birimi adı verilen şeride taşır, ötekilerin yeri değişmez. PostgreSQL'siz
  testler dört parçadır, iki işte ikişer ikişer koşar: süreyi yöntemlerini sırayla koşan `QueueReplayTests` belirler, yöntemleri parçalara
  dağıtılır; geri kalan bütün testler `unit-4`'tedir. Her iş TRX'ini `pg-lane-trx-<işin ilk şeridi>` / `backend-trx-<ilk parça>` adıyla 7 gün saklar ve
  sınıf sürelerini loguna yazar (`ci-lanes seconds …`). Yeniden ölçmek: yeşil koşuların bu artefaktlarını ya da iş loglarını (`.log`) indir,
  `node .github/scripts/ci-lanes.mjs --measure postgres|backend <klasörler>`; `--write` yalnız şerit eklenip çıkarılınca gerekir. Yeni ölçüm sınıfların
  şeridini, yani hangi sınıfların aynı veritabanını paylaştığını değiştirir: başka bir sınıfın satırlarına takılan bir test ilk kez o zaman
  kırılabilir (`ScheduledJobProducerLatestRowPostgreSqlTests` gibi). Bu yüzden ölçüm kendi başına bir yayın olarak gider ve kırılan test düzeltilir. Test adımı 8 dakikayı geçen
  şerit için uyarı yazar. Bölmeyi `tests/ops/test-ci-lanes.sh` sınar (kaynaklardaki her test yöntemi kendi
  kümesinin tam bir şeridinde mi: liste karşılaştırması, eksik ya da çift yok); `PostgreSqlLaneSplitArchitectureTests` aynı şeyi
  PostgreSQL için yansımayla yöntem yöntem yineler.
- **Ağır denetimler yayında koşar** (`plan` › `postgres_needed`, `design_needed`): `backend-postgres` ve `ui-design` bir koşunun makine süresinin
  yaklaşık dörtte üçüdür ve GitHub hesapta aynı anda en çok 40 iş çalıştırır. `codex/<konu>` push'u ikisini atlar; `main`'e gidecek her commit
  onları `codex/train-*` dalında koşar (tren ya da tek başına giden yayının `codex/train-alone-*` dalı). `main` push'u, pull request ve elle
  başlatılan koşu da her şeyi koşar: dalda yayından önce tam sonuç isteyen
  `gh workflow run ci.yml --ref codex/<konu>` der. Atlayan bir koşunun yeşili commit'i doğrulanmış saydırmaz: `prior-validate.sh`
  ve taban seçimi yalnız `main` ve `codex/train-*` koşularını sayar, işaret de yazılmaz; böyle bir commit `main`'e başka yoldan gelirse
  `main`'in kendi Validate'i her şeyi koşar ve Deploy onu bekler. `tests/ops/test-ci-prior-validate.sh`, `test-ci-gate.sh` ve
  `test-ship-actions-refs.sh` sınar.
- Ön yüz denetimleri (typecheck, lint, test, build, paket bütçesi) yalnız `frontend` işinde koşar; kenar imajı
  (`Dockerfile.production`, CI `image-edge` ve sunucu) yalnızca `npm run build:assets` ile paketi üretir
  (Validate her deploy'u kapıdan geçirdiği için tekrar gerekmez; yaklaşık 100 sn kazanç).
  `frontend` işi `age` paketini de kurar (`backup-chain` ile aynı adım): `features/settings/age-cli.test.ts`, `age`
  programının şifrelediği bir kopyayı panelin yedek çözme koduyla açar; `AGE_REQUIRED` ayarlıyken test atlanamaz.
- Backend ve frontend işleri, **aynı içerik** (git tree hash) daha önce geçtiyse atlanır; geçen içerik
  için Actions cache'ine `validated-backend-*` / `validated-frontend-*` işareti yazılır. Hash'ler
  Dockerfile'ları ve `deploy/caddy`'yi de kapsar; imaj işi de geçmeden işaret yazılmaz. Anahtarın ikinci yarısı, bir tarafın testlerinin kendi
  girdileri dışında okuduğu dosyalardır (`.github/scripts/validate-scope.sh` › `shared_files`, backend için ayrıca `backend_test_files`:
  `deploy/compose/` ve üç dağıtım betiği); bunlar değişince o tarafın işleri koşar. Yalnız-web yayını kararına girmezler.
- **Değişen yollara göre iş seçimi** (20 Aralık 2026; `plan` › "Choose the jobs from the changed paths",
  `.github/scripts/validate-scope.sh`): işaret aynı kararı ancak doğru önbellekte bulunduğunda verir (dal yalnız kendi ve `main`'in
  önbelleğini okur; `main`'in işareti main koşusu bitince yazılır), bu yüzden ship.sh'in main ile birleştirdiği commit çoğu kez her şeyi
  yeniden koşuyordu. Plan, Validate'i bir **push** koşusunda yeşil geçmiş bir tabana karşı değişen yolları okur (`codex/**`: `main` ile
  birleşme tabanı; `main` push'u: önceki `main`) ve karar verir:
  yalnız `src/MarketplaceHub.Web/`, `docs/`, `.claude/` ya da `*.md` (hiçbiri backend girdisi değilse; `skills/`, `src/`, `tests/` altındaki
  `.md` girdidir) değiştiyse `backend-format`, `backend-analyze`, `backend-build`, `backend`, `backend-postgres` ve `image-app` atlanır; yalnız
  `src/MarketplaceHub.{Api,Application,Domain,Infrastructure,Worker}/` altındaki `.cs` dosyaları ve `tests/**.cs` (hiçbiri ön yüz girdisi
  değilse) değiştiyse `frontend`, `image-edge`, `ui-layout` ve `ui-design` atlanır. API sözleşmesi (`openapi.v1.json`, `api-types.ts`) ve bir
  tarafın testlerinin öteki taraftan okuduğu dosyalar (`shared_files`: ör. web testlerinin okuduğu `ProductRequiredFields.cs`, C# testlerinin
  okuduğu `publication-value-rule.cases.json`) iki tarafı da koşturur; karışık, bilinmeyen ya da boş değişiklikte, taban yoksa, yeşil bir
  push koşusu bulunamazsa, pull request'te, elle çalıştırmada ve adım hata verirse (`continue-on-error`, çıktısı boş kalır) her şey koşar.
  Atlanan tarafın girdileri tabandakiyle bayt bayt aynıdır ve taban Validate'ten geçmiştir: kural hiçbir zaman girdisi değişmiş bir denetimi
  atlamaz, yalnız işaretin vereceği kararı işareti beklemeden verir. Backend atlandığında `doc-tests` bütün ağacı okuyan belge testlerini
  koşar (aşağıya bakın). `main`'e giden sha için kural aynıdır; aynı sha'nın dal sonucunu yeniden kullanma (`prior-run`) yalnız o sha içindir
  (sonraki madde). `gate` yalnız planın istemediği işin atlanmasını geçmiş sayar; planın istediği (ya da zorunlu olan: her koşuda `ops`,
  aynı sha daha önce geçmediyse `backup-chain` ve `postgres-boot`) iş, dayandığı iş bitmediği için atlandıysa kırmızıdır (`tests/ops/test-ci-gate.sh`). Mutasyon işleri ayrı workflow'dur ve yalnız kendi C# sınıflarının yollarıyla başlar; web
  tarafı değişikliği onları hiç başlatmaz. Kuralı örnek değişiklik listeleriyle `tests/ops/test-ci-validate-scope.sh` sınar; bir test öteki
  tarafın dosyasını okumaya başlarsa aynı test, dosya `shared_files`'a yazılana kadar kırmızıdır.
- **Aynı commit iki kez doğrulanmaz** (`plan` › "Look up an earlier green run of this commit", `.github/scripts/prior-validate.sh`): kuyruk
  `main`'i fast-forward iter, yani `main`'in yeni ucu Validate'i az önce yeşil biten trenin ya da tek başına giden yayının commit'inin kendisidir. `main`
  push'undaki koşu bu commit için yeşil bir koşu bulursa yalnız `plan`, `ops`'un anlık adımları (önceki `main`'le karşılaştıran kapılar dahil),
  `image-mirror`, `nuget-cache` ve `gate` koşar; `backup-chain`, `postgres-boot` ve `ops`'un uzun adımları (kabuk testleri, shellcheck,
  systemd, Compose) da atlanır. Koşu yine `main`'in kendi yeşil Validate'idir: Deploy aynı sinyali bekler, işaretler ve NuGet önbelleği yine
  `main`'in önbelleğine yazılır. Önceki koşu ancak şunların hepsi doğruysa sayılır: aynı `head_sha` (dolayısıyla aynı ağaç ve aynı `ci.yml`),
  bu deponun kendi `push` koşusu (`main` ya da `codex/train-*`; öteki `codex/**` dalları ağır denetimleri atlar; pull request, çatal ve elle başlatılan koşu sayılmaz), `success` ile bitmiş.
  Başka sha (birleştirme commit'i, değişen `ci.yml`), kırmızı ya da iptal edilmiş koşu ve üç denemede cevap vermeyen GitHub: her şey koşar.
  `ops` aynı soruyu kendisi sorar ve `plan`'ı beklemeden onunla birlikte başlar.
  `tests/ops/test-ci-prior-validate.sh` ve `test-ci-gate.sh` sınar.
- `ops` işi deploy, ship ve CI (`.github/scripts/`) betiklerini `bash -n` + `shellcheck` ile denetler ve `tests/ops/run.sh`'ı çalıştırır:
  çerçevesiz bash testleri (yedek saklama kuralları, `ci-entrypoint.sh` karar tablosu,
  kapanış kilidi beklemesi). Yerelde: `bash tests/ops/run.sh` (GNU coreutils, git, flock gerekir).
- `ops` işi ayrıca **gerçek systemd'de sandbox duman testi** koşar (`sudo bash tests/ops/systemd-sandbox-smoke.sh`): her
  `deploy/systemd/ravencia-*.service` biriminin `[Service]` sertleştirme ayarları (`Protect*`, `Restrict*`, `Private*`,
  `SystemCall*`, `NoNewPrivileges`, `LockPersonality`, `ReadWritePaths`, `StateDirectory` vb.) `systemd-run --wait --pipe --collect -p …`
  ile geçici bir birime verilir ve orada betiklerin kullandığı temel host komutları (tar oluşturma/açma, cp, install, chmod, sha256sum,
  gzip, find, flock, mktemp, state dizinine yazma, varsa age) zararsız dosyalarda çalışır (`systemd-sandbox-payload.sh`). Biri düşerse
  adım kırmızı olur ve ikili aramayla hangi ayarın bozduğunu yazar (10-11 Aralık 2026: `RestrictSUIDSGID=yes` → `tar: Function not
  implemented`; ilk gerçek koşuda 12 birimden 5'inde `tar extract` düştü, GitHub koşucusunda da: çekirdeğe özgü değil). Karar: hiçbir
  `ravencia-*` birimi `RestrictSUIDSGID` taşımaz (birimler `NoNewPrivileges=yes` ve diğer ayarlarla korunur; `test-unit-hardening.sh`
  denetler). `User=`/`Group=` kimliktir, sandbox ayarı değil: hesap bu makinede yoksa (CI koşucusunda `ubuntu` yok; deploy-guard birimi
  yalnız `User=ubuntu` taşır) o ayar "SKIP ... not tried" diye açıkça yazılır ve GitHub notu olur, birimin kalan ayarları yine denenir.
  `systemd-run` birim başlatamıyorsa (konteyner koşucusu) adım "SKIPPED" yazar ve GitHub uyarı notu bırakır, sessizce
  geçmez. Mantığı sahte `systemd-run` ile `tests/ops/test-systemd-sandbox-smoke.sh` sınar; gerçek doğrulama Validate'tedir. Yeni bir
  birim ya da ayar eklerken bu adım onu otomatik kapsar.
- `ops` işi, sunucudaki Docker Compose sürümünü (5.3.1; sunucuda apt'ten gelir ve hold'dadır, ikili dosyanın
  sha256'sı GitHub sürümüyle aynı) checksum'la kurup sürümü doğrular; `deploy.sh` ve `install-marketplacehub.sh`
  de 5.3.1 ister. Sunucuda Compose güncellenirse bu üç yer birlikte değişir. Ayrıca
  birleşik compose dosyalarını ve journald sürücüsünü, systemd takvim ifadelerini denetler.
- `backend` işi PostgreSQL'siz testlerle birlikte `DocReferenceTests`'i de koşar: bu belgede, `docs/ISLEYIS-KILAVUZU.md`'de ve kılavuzun
  `docs/kilavuz/` altındaki bölümlerinde geçen her dosya yolu depoda olmalı, `dosya` › `sembol` atfındaki sembol o dosyada geçmeli, `dosya.uzantı:satır` biçimi
  yasaktır (`DocReferenceTests.cs` › `DocReferenceTests`); atıf bozulursa Validate kırmızı olur.
- **Belge testleri yalnız-belge değişikliğinde de koşar** (`doc-tests` işi, zorunlu; 16 Aralık 2026, bağımsız denetim): `docs/` backend girdisi
  değildir ve öyle kalır (yalnız-belge değişikliği yalnız-web sürümdür), bu yüzden eskiden kılavuzu, bir bağlantıyı ya da atıf yapılan bir yolu bozan
  commit backend işleri atlanırken yeşil geçiyordu. `doc-tests` yalnız `GuideStructureTests`, `GuideBehaviourTests`, `DocReferenceTests`'i
  ve 20 Aralık 2026'dan beri `RunbookReferenceTests`'i (runbook'ları ve atıf yaptıkları her yolu okur) koşar
  (`dotnet test --filter`, PostgreSQL yok; test projesini kendisi derler). Ne zaman: backend işleri atlanıyorsa (backend işareti var ya da
  yalnız web tarafı yollar değişti) **ve** bu ağacın
  tamamı bu testlerden daha önce geçmediyse (`validated-docs-<ağaç hash'i>` işareti yok). Anahtar bütün ağaçtır (`release-scope.sh` ›
  `doc_inputs_hash`), çünkü bu testler `docs/` (`docs/GELISTIRME.md` dahil) yanında belgelerin atıf yaptığı her dosyayı okur: `deploy/`, `.claude/`, `.github/`,
  `tests/ops` ve web uygulaması (`App.tsx` menü ve rotaları, `job-presentation.ts`); yalnız-web ya da yalnız-deploy değişikliği de bir atfı bozabilir.
  Backend işleri koşuyorsa `doc-tests` atlanır (aynı testler `backend` işinde zaten koşar, iki kez koşmaz); `gate` ikisinden biri geçince işareti yazar.
  Süzgeç hiçbir test seçmezse `dotnet test` yeşil döner, bu yüzden adım koşan test sayısını TRX'ten okur ve 30'un altındaysa kırmızı olur (16 Aralık 2026'da 40 test) (sınıf adı
  değişirse belgeler denetimsiz kalmaz). İş `gate`'in `needs` listesindedir; kuralı `tests/ops/test-ci-doc-tests.sh` sınar.
  (`.github/workflows/ci.yml` › `doc-tests`)
- **Mutasyon testi** (`Mutation` workflow'u, `.github/workflows/mutation.yml`; 16 Aralık 2026): Stryker.NET, para ve yazma iznine karar veren beş
  küçük sınıfta (`InvoiceAmounts`, `OrderLineOrdering`, `MarketplaceInvoiceLinkPolicy`, `WritePermission`, `InvoiceLineArrangement`). Validate'in işi
  **değildir**: ayrı workflow'dur, `gate`'e girmez; Deploy yalnız Validate'i izlediği için yavaş ya da kırmızı bir mutasyon koşusu sürümü tutamaz.
  `main` ve `codex/**` push'unda, `application` ve `domain` yapılandırmalarının sınıflarından biri, onların test sınıflarından biri ya da
  `tests/mutation/` değiştiğinde (`paths`) bu iki yapılandırma koşar (yerelde 1,5 ve 2 dk). `infrastructure` (`WritePermission`,
  `InvoiceLineArrangement`) yerelde 23,7 dk sürdü, her push için fazla uzun: öteki ikisiyle birlikte haftada bir (pazar 05:00) ve elle koşar
  (Actions → Mutation → Run workflow). Yapılandırmalar ayrı koşucularda paralel koşar; Stryker adımı 50 dakikada kesilir (iş sınırı 60 dk). Her sınıfın puanı `tests/mutation/thresholds.json`'daki eşiğiyle karşılaştırılır
  (`check-scores.mjs` › `checkScores`): eşiğin altı koşuyu kırmızı yapar. Eşikler 16 Aralık 2026'da ölçülen puanın 0,5–4 puan altıdır
  (ölçüm ve eşik tablosu `tests/mutation/README.md`'de); test
  eklenip puan yükseldikçe eşik de yükseltilir, düşürmek için gerekçe gerekir. HTML ve JSON raporu `mutation-report-<yapılandırma>` adıyla 14 gün
  saklanır, puan tablosu koşu özetine yazılır. `paths` listesinin `stryker-*.yaml` dosyalarıyla uyumunu `tests/ops/test-ci-mutation.sh` sınar.
  Ayrıntı ve yerelde çalıştırma: `tests/mutation/README.md`.
- **Kaskad kâhini** (`Cascade oracle` workflow'u, `.github/workflows/cascade-oracle.yml`; 20 Aralık 2026): kaskad kontrolünün dayandığı
  işaretleme gerçeklerini (`cascade-markup.mjs`) gerçek sayfada sınar (`tests/visual/cascade-oracle.mjs`). Validate'in işi **değildir**,
  `gate`'e girmez ve yalnız rapor verir: çelişki koşu özetinde tablo ve uyarı olur, koşu kırmızı olmaz; yalnız rapor hiç yazılamazsa
  (çökme ya da 75 dakikada kesilme) iş kırmızı olur. Pazar 06:00'da, elle ve `tests/visual/cascade*.mjs` değişen `main`/`codex/**`
  push'unda koşar; stil anlık görüntülerinin her genişliği (1440, 1024, 390) ayrı koşucuda. JSON raporu ve günlük
  `cascade-oracle-<genişlik>` adıyla 14 gün saklanır. Kuralı `tests/ops/test-ci-cascade-oracle.sh` sınar.
- **Yedek zinciri** (`backup-chain` işi, zorunlu): `BackupChainEndToEndTests` gerçek `backup.sh` (pg_dump), Worker'ın set
  denetimi ve tar'ı, gerçek `age`, sahte Drive'a yükleme, `offsite-drill.sh` (indirme tarafı: şifre çözme, denetimler) ve `pg_restore` ile
  uçtan uca koşar, geri yüklenen veritabanını kaynakla karşılaştırır. Bozuk bir halka, yanlış anahtar ya da hasarlı kopya sesle kırar.
  İş `gate`'in `needs` listesindedir: kırmızıysa Validate ve Deploy durur. Backend karma işaretine bağlı değildir (`deploy/backup/` backend girdisi
  değildir), o klasördeki değişiklik de bu işi koşturur; `backend` işi bu testleri `Category!=BackupChain` ile dışarıda bırakır.
  Süzgeç hiçbir test seçmezse iş kırmızıdır (`TreatNoTestsAsError`).
  (`.github/workflows/ci.yml` › `backup-chain`)
- **PostgreSQL açılış kanıtı** (`postgres-boot` işi, zorunlu; 10 Aralık 2026): `tests/ops/postgres-boot.sh` Compose'un postgres servisini dosyadaki imaj
  özeti, `command`, volume'ler ve arşiv volume'ünü devreden tek seferlik servisle (dosyadan okunur, kopya yok) önce önceki komut satırıyla yapılmış
  bir veri dizininde, sonra yeni komut satırıyla aynı dizinde açar; her `-c ad=değer`'in uygulandığını, `pg_stat_statements`'ı, `pg_switch_wal()` ile
  arşivlenen geçerli bir parçayı (`failed_count = 0`) ve `wal-archive.sh basebackup` + `restore-drill.sh --pitr` ile zamana dönük kurtarmayı
  denetler. `gate`'in `needs` listesindedir: açılmayan bir postgres ayarı canlıya gitmez. (`.github/workflows/ci.yml` › `postgres-boot`)
- **Boyut kontrolleri** (9 Aralık 2026; yalnız azalır, büyüyemez): C# tarafında tek kilit `CodeSizeRatchetTests` (`backend` işinde,
  PostgreSQL'siz) src/ altını tarar ve tek tabanı `CodeSizeBaseline.txt`'tir. Tuttukları: 250 karakterden uzun satırlar
  (`long-lines`), 200 satır ve üstü yöntemler (`method`; aynı dosyada aynı adlı ikincisi `ad (2)` diye ayrıca), bütün partial dosyalarının toplamında 800 satırı aşan sınıflar
  (`class`) ve onların partial dosya sayısı (`class-files`), 800 satırı aşan dosyalar (`file`). Kayıtlı bir sayı artamaz, yeni bir
  kayıt başlayamaz; yani yeni bir yöntem, sınıf ya da dosya sınırı aşamaz ve büyük bir sınıf yeni bir partial dosyayla da büyüyemez.
  Ret iletisi yeri (uzun satırın numarası ve uzunluğu, yöntemin ilk satırı, sınıfın dosyaları ve her birindeki satır sayısı), kaç satır
  eksileceğini ve ne yapılacağını yazar. Göndermeden önce yerelde koşulur: `dotnet test tests/MarketplaceHub.Application.Tests --filter CodeSizeRatchet`;
  test `src/`'yi diskten okur, yani testler bir kez derlendikten sonra `--no-build` ile yeniden derlemeden saniyeler içinde yanıt verir.
  Bir büyüme bir kez sayılır: büyüyen büyük bir sınıfın dosyası ayrıca listelenmez. 20 Aralık 2026'ya kadar bu iş dört ayrı kilitteydi
  (CodeSize, CodeSizeTier, ClassSize, PartialClass) ve aynı büyüme iki kilidi birden düşürüyordu. Ön yüzde `frontend` işinin
  `npm run check:size` adımı aynı türden bir ölçü uygular: `src/`, `scripts/` ve `tests/visual/` altındaki `.ts`, `.tsx`, `.mts` ve `.mjs` dosyaları (`.d.ts`,
  `.d.mts` ve üretilen `api-types.ts` hariç); satır 250 karakter, işlev 300 satır, dosya 800 satır; taban `scripts/size-baseline.json`.
  Uzun satır iki sayıyla tutulur: dosyadaki sayısı (`longLines`) ve hepsinin 250'yi aşan toplam karakteri (`longLineChars`); uzun bir satırın yerine
  daha uzununu koymak ya da onu uzatmak ikinci sayıyı artırır ve reddedilir, aynı dosyada başka bir uzun satırı kısaltmak onu dengeler.
  İki tarafta da yalnız kod satırları sayılır: yorum ve boş satırlar ne boyuta ne uzun satıra girer; ön yüzde test dosyaları ve `tests/visual/fixtures/` verisi satır
  uzunluğuna bağlı değildir (işlev ve dosya sınırı onlarda da geçerlidir). Düşüş hata değildir (taban düşürülür); taban yalnız düşer,
  yükseltmek ancak `MARKETPLACEHUB_SIZE_ALLOW_RAISE=1` ile (ön yüzde `check-size.mjs --write-baseline --allow-raise`) ya da dosyada elle,
  gerekçesiyle birlikte olur (aşağıdaki kapı).
  (`CodeSizeRatchetTests.cs` › `CodeSizeRatchetTests`; `CodeSizeScan.cs` › `CodeLines`; `size-lib.mjs` › `limits`; `check-size.mjs`)
- **Taban yükselişi gerekçe ister** (`ops` işi, `.claude/scripts/baseline-raise-gate.sh`): bir kilidin taban dosyasında yükselen ya da yeni
  açılan her sayı için aynı gönderimde gerekçeli bir kayıt eklenir: dosya, ölçü, yeni sayı ve neden. Kayıt yoksa Validate kırmızıdır ve
  yazılacak satırı gösterir; düşüş kayıt istemez. Kapsadığı tabanlar: CSS büyümesi, ön yüz ve C# boyutu, golden boyutu, paket bütçesi, iki
  pazaryeri dalı tabanı, yerleşim, tasarım ve kaskad istisnaları (`baseline-raise-rules.mjs` › `baselines`). Her gönderim gerekçesini
  `.claude/scripts/baseline-raises/` altında kendi dosyasına yazar (biçimi oradaki `README.md`'de), böylece iki dal çakışmaz. Gerekçe en az 15
  karakter ve üç ayrı sözcüktür; taşınan ya da adı değişen dosya için bu yazılır. Paket tabanında yeni bir parçanın ilk
  kaydı yükseliş sayılmaz. Dal, `main` ile birleşme tabanına karşı ölçülür. Yeni bir taban dosyası listeye eklenir;
  `tests/ops/test-baseline-raise-gate.sh` eksik olanı kırmızı yapar.
- **Her şeyi yakalayan `catch` kilidi** (21 Aralık 2026; yalnız azalır): `BroadCatchRatchetTests` (`backend` işinde, PostgreSQL'siz)
  src/ altındaki kodda üç sayı tutar: bütün `catch (Exception` işleyicileri, bunlardan süzgeci bir istisna türü adlandırmayanlar
  (süzgeçsiz ya da yalnız `is not OperationCanceledException` / iptal kontrolü; `when (e is JsonException or …)` ya da türü okuyan
  bir yardımcı, ör. `DatabaseFaults.IsStoreFault`, dar sayılır) ve çıplak `catch { }`. Sayı artarsa test kırmızıdır; düşüş hata
  değildir, taban dosyada elle düşürülür. Yalnız veritabanı işi saran bir işleyici `DatabaseFaults.IsStoreFault`'a daralır; çökmemesi
  gereken üst düzey döngüler ve ara katmanlar geniş kalır ve günlüğe yazar. (`ArchitectureTests/BroadCatchRatchetTests.cs`)
- `frontend` işi typecheck ve lint'in yanında üretilmiş API tiplerinin güncelliğini (`npm run check:api-types`), CSS özgüllük
  büyümesini (`npm run check:css`) ve paketin test kodu taşımadığını (`npm run check:no-test-code`) denetler; ayrıca `npm run check:release-note`: `src/MarketplaceHub.Web/release-notes/*.md` dosyaları kurala uymalı
  (ad, bir ile üç satır, satır başına en çok 90 karakter, orta nokta yok; 26 Aralık 2026 ve sonrası tarihli notta ayrıca Kategori, Tür, Başlık ve Ayrıntı) ve panelde görünen kaynağı değiştiren her `codex/*` dalı yeni bir not dosyası
  ekler. İç yeniden düzenleme için commit mesajına `Release note: none` satırı yazılır; satır yalnız o commit'in değişikliklerini
  muaf tutar, dalın (ya da yayın treninin) başka bir commit'inin görünen değişikliği dosyada duruyorsa not yine gerekir; dalın geri aldığı değişiklik not istemez. Satırsız gönderilmiş bir commit'i
  sonraki bir commit adıyla muaf tutar: `Release note: none <sha>`. (`check-release-note.mjs` › `judgeBranch`) Notlar derlemede tek liste olur ("Sürüm Notları" penceresi): `dist/owner/release-notes.json`; Caddy onu `no-store` ile ve ancak API oturumun kurulumun kendi çalışma alanındaki yöneticiye ait olduğunu söyledikten sonra verir (`forward_auth`, `GET /api/v1/release-notes/owner`); başka kimse, başka bir firma da, hiçbir notu okuyamaz, girişsiz okunan bir liste yoktur. Validate’in `image-edge` işi (`tests/ops/edge-owner-notes.sh`) derlenmiş imajda notların oturumsuz ya da başka bir firmanın oturumuyla okunamadığını sınar.
- `ui-layout` (yerleşim duman testi, yerleşim kuralları `--baseline` kipinde, ölçülü CSS sözleşmeleri) **zorunludur** (11 Aralık 2026):
  `gate`'in `needs` listesindedir ve ön yüz işaretinin yazılması da onun başarısına bağlıdır; yeni bir yerleşim bulgusu
  (`layout-baseline.json` ve `layout-allow.mjs` dışında), kırık öz-test, duman hatası ya da bozulmuş CSS sözleşmesi Validate'i ve Deploy'u durdurur.
  Taban (`layout-baseline.json`) yalnız küçülür. Ölçüm: üç koşu aynı rapor, animasyonlar dondurulup işlemci 6 kat kısılınca da aynı;
  Linux'ta 4–5 dk (en çok 11 dk). Chromium sistem kitaplıklarının kurulumu (apt; `.claude/scripts/ci-chromium.sh`) üç kez denenir: ilk deneme
  60 saniyede biter, sonrakiler Azure'un bazen dakikalarca süren paket aynasını atlar;
  kurulumdan önce koşucudaki Ubuntu dışı paket kaynakları kapatılır (`.claude/scripts/ci-apt-ubuntu-only.sh`, `ui-design` için de), çünkü
  Playwright'ın çalıştırdığı `apt-get update` işin kullanmadığı tek bir kaynak düşünce de kırılır (15 Aralık 2026: `packages.microsoft.com`
  üç denemede de 403 verdi, koşu 49618962072).
  `ui-design` (tasarım taraması, telefon katmanları ve pencereleri, Genel Bakış ipucu katmanı, CSS basamak denetimi) de **zorunludur**
  (12 Aralık 2026; bağımsız denetim Test ve UX işlerinin önündeki engel saydı): `gate`'in `needs` listesindedir, ön yüz işareti ona da bağlıdır,
  `continue-on-error` yoktur. Tek iş olarak Linux'ta 22–30 dk sürüyordu (tarama 10,7 dk, telefon katmanları 12 dk, telefon pencereleri 5,3 dk;
  derleme 1–2 sn, kurulum yaklaşık 1 dk), bu yüzden `tests/visual/routes.mjs` rotaları ölçülen rota süresine göre 10 paralel dilime dağıtılır
  (`ui-design` matrisi, `tests/visual/route-shard.mjs <dilim> <sayı>`; dilim sayısı `strategy.job-total`'dır, ikinci bir sayı yok):
  her dilim kendi derlemesini yapar (1–2 sn, paylaşılan artefakt gerekmez) ve yalnız kendi rotalarında tarama, telefon katmanları ve telefon
  pencerelerini koşar (`--only`); dilim 0 ayrıca Genel Bakış ipucu katmanını ve CSS basamak denetimini koşar. Rota süreleri
  `route-shard.mjs` › `ROUTE_SECONDS`'tadır (20 Aralık 2026'da iki koşunun dilim süreleriyle yeniden ölçüldü; altı dilim 5,5–8,6 dk
  sürüyordu). Beklenen dilim süresi ~300 sn denetim, iş başına 5,5–6 dk (`timeout-minutes: 20`). `fail-fast: false`: kırmızı bir dilim ötekileri iptal etmez, bir koşu tüm bulguları listeler;
  her dilimin çıktısı `ui-design-out-<n>` adıyla 7 gün saklanır. Dilimlerin birleşiminin tüm rotalar olduğunu
  `route-shard.test.mjs` kanıtlar (vitest), kapı kuralını `tests/ops/test-ci-ui-gate.sh` sınar.
  Üç ön yüz işi de yalnız ön yüz içeriği değiştiyse koşar (`frontend_needed`); yalnız backend/ops/docs değişikliğinde `ui-layout` gibi atlanır
  (`gate` planın istemediği işi başarılı sayar). Yeni rota eklendiğinde dilimler kendiliğinden yeniden dağılır; `design-sweep-allow.mjs` kayıtları rota adıyla
  anahtarlıdır, bu yüzden dilimleme istisna listesini etkilemez.
  Pencere sözü veren ama iki denemede de açılmayan ve ölçümü hata veren açıcı bulgudur (`D0`, koşu kırmızı). Üstü örtülü olduğu için ya da
  ekran başına 14 pencere sınırı yüzünden basılmadığı için yargılanmayan açıcılar bulgu değildir: günlükte adlarıyla listelenir, son satır ölçülen katman ile
  basılmayan açıcı sayısını yazar. (`design-sweep.mjs`; `design-sweep-coverage.mjs` › `sweepCoverage`)
- Ön yüz `npm run lint` adımı her zaman, üç iş parçacığıyla çalışır (`--concurrency=3`; tek parçacıkta tip bilgili kural süreyi 1,5 katına
  çıkarıyordu). `src/` altında beklenmeyen bir Promise de hatadır
  (`@typescript-eslint/no-floating-promises`; tip bilgisini `tsconfig.app.json`'dan okur): `await` edilir, döndürülür ya da `.catch` alır;
  `void` yalnız hatası başka yerde karşılanan bir çağrıya yazılır. `navigate()` çağrıları muaftır. (`eslint.config.js`)
- CI'dan gelen deploy'da (`DEPLOY_REVISION`) sunucudaki test tekrarı atlanır; elle çalıştırılan
  `fast-deploy.sh` testleri yine koşar.
- Dockerfile yalnızca backend klasörlerini kopyalar, bu yüzden frontend değişikliği .NET katmanlarını
  yeniden derletmez. Build cache 7 gün korunur (disk 15 GB altına düşerse tamamı silinir).
- Paket bütçesi (`check-bundle-budget.mjs`): ilk açılışta indirilen JS+CSS'in brotli toplamı en çok 240 KiB. Diğer sınırlar
  sıkıştırılmamış boyuttur: ana JavaScript (`index.js`) en çok 450 KiB, ana CSS (`index.css`) en çok 460 KiB. Her JS ve CSS parçası
  (sayfalar, ortak kod, `vendor-*` ve `index` dahil) `scripts/bundle-budget-baseline.json`'daki boyutunu en çok %10 (en az 4 KiB) aşabilir;
  ana parçalar dışında hiçbiri, yeni bir parça da, 350 KiB'ı geçemez. Toplam JavaScript tabanı en çok %10 aşabilir ve hiçbir
  durumda 3670 KiB'ı geçemez. Taban `check-bundle-budget.mjs --write-baseline` ile yazılır: yalnız sınırını aşan parçanın sayısını yükseltir, ötekileri
  korur ya da düşürür; 240, 450, 460, 350 ve 3600 sınırları
  koddadır, onunla değişmez. Aşılırsa Validate kırmızı olur ve Deploy çalışmaz.
