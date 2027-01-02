[İşleyiş Kılavuzu](../ISLEYIS-KILAVUZU.md) › Bölüm 6

# 6. Altyapı, Arka Plan İşleri ve İşlem Takibi

## 6.1 Bileşenler
_Son doğrulama: 9 Aralık 2026._

| Bileşen | Ne yapar | Kaynak |
|---|---|---|
| **Sunucu** | Hostinger KVM 4, gece gündüz açık. Kök disk 193 GB (canlı: %15 dolu, 8 Aralık 2026 `/prod-logs host`). | canlı |
| **Caddy** (`marketplacehub-caddy-1`) | HTTPS ucu (`panel.ravencia.com`), TLS, sıkıştırma, güvenlik başlıkları. `/health/live` herkese açık; `/health/ready` ve `/health/queues` yalnız sunucunun kendi ağından. Webhook ve herkese açık fatura bağlantıları erişim günlüğüne yazılmaz. | `deploy/caddy/Caddyfile.production` › `@webhook`, `@public_documents`, `@health_private_only` |
| **API** (`marketplacehub-api-<n>`) | Panelin arka ucu; webhook alır; ekranları anında yeniler (SignalR); saatlik kalıntı temizliği burada çalışır. Tam deploy yeni kopyayı eskisinin yanında açar, eskisini yeni kopya sağlıklı olunca durdurur (OPS-006); her deploy numarayı bir artırır. | `OperationsRealtimeBroadcaster.cs` › `OperationsRealtimeBroadcaster`; `PurgedFileRetentionService.cs` › `PurgedFileRetentionService` |
| **Worker** (`marketplacehub-worker-1`, `-worker-2`) | İşleri kiralar ve çalıştırır; zamanlayıcı, kira toplayıcı, saklama döngüleri (zamanlayıcı, kira toplayıcı ve bakım döngüleri yalnız zamanlayıcı liderinde, aşağıya bakın). | `Worker.cs` › `ExecuteAsync`, `AddSupportLoops`; `Worker.Scheduler.cs` › `AddSchedulerLoops` |
| **PostgreSQL 18.7** (`marketplacehub-postgres-1`) | Tek veritabanı; en çok 150 bağlantı. İş kilitleri ve kota kovaları da burada. | `deploy/compose/compose.yaml` › `postgres` servisi, `max_connections=150` |
| **migrate** / **backup** | Her deploy'da bir kez çalışan şema göçü konteyneri; yalnız yedek alırken çalışan konteyner. | `deploy/scripts/fast-deploy.sh` › `migrate`; `deploy/compose/compose.yaml` › `migrate` ve `backup` servisleri |

Kaynak sınırları: API ve Worker 1,5 GB bellek / 2 CPU; PostgreSQL 6 GB / 3 CPU. Konteynerler kendiliğinden yeniden başlar.
Worker'ın veritabanı kalp atışı 120 sn'den eski kalırsa Worker kendini durdurur ve Docker yeniden başlatır; bu bilinçli bir
kendini kurtarmadır (`LaneRuntime.cs` › `RunHealthWatchdogAsync`; eşik `Worker:HealthStaleAfterSeconds`, varsayılan 120).

**Zamanlayıcı liderliği** (9 Aralık 2026, tek worker'da davranış değişmez): aynı veritabanına birden çok worker bağlanırsa
zamanlayıcıyı ve bakım döngülerini (iş üretimi, politika bakımı, iş/sorun saklama, sorun eşitleme, webhook bakımı, şerit bekleme
alarmı, dış etki süpürmesi, iş hata alarmı, telefon bildirimleri, model taraması, iade kartı ve garanti onarımı, süresi dolan kiraları toplama, yeni mağazaların açılması ve ilk gönderimi, açılış
toparlaması) yalnız bir worker çalıştırır: PostgreSQL oturum düzeyi advisory kilidini (`SchedulerLeadership.cs` › `SchedulerLeadership`,
`LockKey`) tutan lider. Diğerleri yalnız iş kiralar ve çalıştırır (kiralama, bildirim dinleyicisi, vadesi gelen iş uyandırma, sağlık
bekçisi her worker'da kalır; zamanlayıcısı kapalı bir worker, `Worker:EnableScheduler=false`, kiraları eskisi gibi kendisi toplar) ve kilidi `Worker:Leadership:RetrySeconds` (varsayılan 5 sn) aralıkla dener. Tek worker'da kilit hep
boştur, o worker hep liderdir ve eskisi gibi çalışır.
- Kilit havuzdan alınmayan, ayrı bir bağlantıdadır (`Pooling=false`, `application_name=marketplacehub-scheduler-leader`); bağlantı
  kapanınca, süreç ölünce ya da `pg_terminate_backend` ile öldürülünce sunucu kilidi kendiliğinden düşürür. Bağlantı ek olarak
  havuz dışıdır: Worker'ın bağlantı toplamına +1 ekler (kilidi tutmayan worker da kilidi denemek için bir bağlantı açık tutar).
- Lider kilidi her `Worker:Leadership:CheckSeconds` (varsayılan 5 sn) bir `pg_locks` sorgusuyla doğrular. Kilit düşmüş çıkarsa ya da
  bağlantı kopmuşsa (sunucu kilidi o zaman zaten düşürmüştür) lider hemen bırakılır. Bağlantı açıkken sorgu hata verir ya da zaman
  aşımına uğrarsa lider kalır; art arda 3. hata bırakır (tek bir takılma 14 döngüyü baştan başlatmaz). Bir lider döngü hata ile
  biterse de bırakılır. Bırakınca döngüler iptal edilir, bağlantı atılır, aynı worker (ya da bir diğeri) kilidi yeniden dener;
  art arda kayıplarda bekleme ikiye katlanır (`RetrySeconds` × 2, 4, ... en çok `Worker:Leadership:MaxBackoffSeconds`, varsayılan
  60 sn) ve `StableSeconds` (60 sn) sürmüş bir liderlikten sonra başa döner. Yeniden lider olan worker döngüleri yeniden başlatır ama
  zamanlamaları korunur (`PeriodicMemory.cs` › `PeriodicMemory`: son geçiş süreç içi bellekte tutulur; 30 dakikada bir koşan döngünün
  sayacı sıfırlanmaz, günlük iş hemen yeniden tetiklenmez; süreç yeniden başlarsa bellek sıfırlanır, eskisi gibi). Süre aşımına
  uğramayan bir döngü yüzünden yeniden liderlik engellenmez (`Worker:Leadership:StopGraceSeconds`, varsayılan 20 sn sonra bırakılır).
  Veritabanına hiç ulaşılamıyorsa her deneme kısa sürer ve her `RetrySeconds`'ta tekrarlanır; zamanlama hiçbir yolda kalıcı olarak
  durmaz. Bir döngü hiç başlatılamazsa (okuyamadığı bir ayar: yapılandırma hatası) worker eskisi gibi hata ile durur (`SchedulerLeaderLoops.cs` ›
  `RunSchedulerLeadershipAsync`): sonsuz yeniden deneme yerine açılışta görünür hata tercih edildi.
- Açılış toparlaması (süresi dolan kiraları toplama, politika bakımı, ilk zamanlama turu) lider olan worker'ındır; lider olmayan
  worker açılışta atlar ve kilidi devraldığında bir kez yapar. Kapanışta lider kilidi kendisi bırakır (`pg_advisory_unlock`).
- Kilit çift üretimi azaltır, imkânsız kılmaz: eski lider kaybını ancak bir sonraki denetimde (en çok `CheckSeconds`) fark eder,
  o sürede iki worker zamanlayabilir. Asıl güvence iş tekrar anahtarlarıdır (`IX_jobs_TenantId_JobType_JobDedupKey`,
  `ScheduledJobProducer.cs` › `SaveQueuedJobsAsync`); kilidin asıl koruduğu, anahtarı zaman damgalı ya da hiç anahtarı olmayan
  işlerdir (bağlantı yeniden testi ve otomatik toparlama: `ScheduledJobProducer.cs` › `RetestFailedOperationalConnectionsAsync`;
  saklama, uyarı ve onarım döngüleri).
- İzleme: günlük `Scheduler leadership acquired after N s without a leader` / `lost: <neden>` / `released`; ölçümler
  `marketplacehub.scheduler.is_leader` (1 ise bu worker lider), `marketplacehub.scheduler.leadership.changes` (olay: acquired,
  lost, released), `marketplacehub.scheduler.leaderless` (lidersiz geçen süre, kilidi devralan worker'ın gördüğü) ve
  `marketplacehub.scheduler.lock_held_elsewhere` (kilidi başka bir oturum tutarken bu worker'ın reddedildiği süre, sn; 0 = reddedilmiyor).
  60 sn'den uzun lidersiz kalan worker `The scheduler has had no leader for N s` uyarısını dakikada en çok bir kez yazar. Kilidi başka
  oturum `Worker:Leadership:HeldWarnMinutes` (varsayılan 2) dakikadır tutuyorsa worker dakikada bir kilidi tutana bakar: çalışan bir
  liderse (oturumu son 2 dakikada kilidini denetlemiş) bir kez `Another worker leads the scheduler` bilgisini yazar ve susar; değilse
  (kaybolmuş lider, unutulmuş psql) `Scheduler lock held elsewhere for N min` uyarısını dakikada en çok bir kez yazar. Canlıda doğrulama:
  `SELECT pid, application_name FROM pg_locks l JOIN pg_stat_activity a USING (pid) WHERE l.locktype = 'advisory' AND ((l.classid::bigint << 32) | l.objid::bigint) = 5933021107547620437` tek satır döner.
- Kapatma: `Worker:Leadership:Enabled=false` her worker'a döngüleri kilitsiz verir (eski davranış). PostgreSQL olmayan bir veritabanında
  kilit alınamaz, worker döngüleri kilitsiz çalıştırır. İkinci worker'ın compose anahtarı, havuz ve yuva bölüşümü aşağıda
  ("İkinci worker").
- İlerleme nabzı (21 Aralık 2026, ikinci worker A6): zamanlayıcı döngüsü her turun sonunda (iş üretsin, boş geçsin ya da hata
  versin) nabız atar (`SchedulerLeadership.cs` › `Pulse`; `SchedulerLeaderLoops.cs` › `RunSchedulerAsync`). Son nabız
  `Worker:Leadership:ProgressTimeoutSeconds`'tan (varsayılan 600, 60–3600; 0 = kapalı) eskiyse lider kilidi bir döngü hatası gibi
  bırakır (`The scheduler loop has made no progress for N s`, ardından `Scheduler leadership lost: no scheduler progress`): hiç
  dönmeyen bir çağrıda takılan zamanlayıcı artık diğer worker'ın zamanlamasını engellemez. Tek worker'da bu yalnız takılmış
  zamanlayıcının döngülerini yeniden başlatır; çalışan zamanlayıcı her `Worker:SchedulerScanSeconds`'ta (10 sn) nabız atar. Açılış
  toparlaması nabız saatini durdurmaz (saat döngüler başlarken kurulur). Şerit bekleme alarmının sayacı (`LaneWaitAlarm`) liderlik
  değişince sıfırlanır.
- Kira toplayıcı liderde (21 Aralık 2026, `SkippedReaps`): süresi dolan kiraları toplayan döngü (`LaneRuntime.cs` ›
  `RunLeaseReaperAsync`) lider döngülerindendir (`Worker.Scheduler.cs` › `SchedulerLoops`). Toplanamayan bir satırın art arda atlanma
  sayısı süreç belleğindedir (`JobLeaseService.cs` › `SkippedReaps`, `MaximumSkippedReaps` = 3 geçişte `LEASE_REAP_FAILED` ile
  durdurulur); iki worker'da iki toplayıcı bu sayıyı ikiye bölerdi, tek toplayıcıyla bölünmez (lider değişince sayım, yeniden
  başlatmadaki gibi sıfırlanır). Ölmüş bir worker'ın kiralarını lider toplar; lider ölürse kilidi devralan worker açılış toparlamasında
  ve sonra 30 sn'de bir toplar.

**İkinci worker** (canlıda 21 Aralık 2026'dan beri iki kopya, `MARKETPLACEHUB_WORKER_REPLICAS=2`): iki worker aynı
veritabanında çalışınca tek kopyada kalması gereken işler ve kopyalar arası paylaşılan sayımlar.
- **Açılış ve dönemsel geçişler tek kopyada** (A1): iş olmayan, lider döngüsü de olmayan geçişler bir anda yalnız bir worker
  kopyasında koşar (`SingleCopyWork.cs` › `SingleCopyWork.TryRunAsync`): pano özeti yenileme (her 15 sn'lik tur), ürün fotoğrafı
  küçük kopyaları, teklif yazma durumu tohumlama, saatlik kodsuz teklif taraması, ortak referans deposu doldurma ve açılıştaki model
  hizalaması. Geçişi başlatan kopya kendi havuz dışı bağlantısında (`application_name=marketplacehub-single-copy`) bir advisory
  kilit alır (anahtarlar sekizer ASCII harf: `RVDASHBD`, `RVMEDIAR`, `RVOFSEED`, `RVOFSCAN`, `RVREFBKF`, `RVMODALN`); kilidi dolu
  bulan kopya o turu atlar ("another worker copy is running it"), bağlantı kapanınca kilit düşer. Tek worker'da kilit hep boştur,
  geçişler eskisi gibi koşar (tur başına bir kısa bağlantı fazlası).
- **Kopya sayısı, havuz ve yuva payı** (A7): `production.env` `MARKETPLACEHUB_WORKER_REPLICAS` (varsayılan 1, en çok 4) hem worker
  servisinin `scale`'ini hem worker'ın `Worker:Replicas` ayarını verir (`deploy/compose/compose.yaml`). Birden çok kopyada her kopya
  ana veritabanı havuzunun (`Database:MaxPoolSize`, 55) ve dağıtıcı yuvalarının (şerit şerit `Worker:Dispatcher:Reserved/Share`) payını
  alır: toplam ÷ kopya, yukarı yuvarlanır, yuvası olan şerit her kopyada en az 1 yuva tutar (`WorkerReplicas.cs` › `Overrides`; iki kopyada
  havuz 28, kopya başına yuva 12). Kopyaların birlikte çalıştırdığı iş yine en çok tek worker'ınki kadardır (20, şerit şerit; aşağıda
  "Yuvalar kopyalar arası"); kopyanın kendi payı yalnız havuzunu korur. Paylar son yapılandırma kaynağı olarak eklenir (`Program.cs`);
  açılışta `This worker is one of N copies`. Yalnız dağıtıcı şerit modeli (varsayılan) bölünür. Tek kopyada hiçbir şey eklenmez. Açma,
  kontrol ve geri alma: RUNBOOK-GERI-ALMA §17.
- **Yuvalar kopyalar arası** (G1, 21 Aralık 2026): dağıtıcı yuvalarını süreç belleğinde sayar (`DispatcherCore`); yukarı yuvarlanan
  paylarla iki kopya birlikte 24 iş çalıştırabilirdi (tek worker 20), tek yuvalı bir şerit her kopyada bir iş. Birden çok kopyada her
  dağıtıcı kiralaması bütün filonun yuvalarını da sayar (`JobLaneSlots`; `WorkerReplicas.cs` › `FleetSlots`, bölünmeden önceki
  `Reserved/Share`, `Worker:Dispatcher:Fleet:*` olarak eklenir): kiralama işleminde, A4'teki `RVLEASEC` kilidinden sonra, her şeritte
  çalışan işleri `LEASED` satırlardan ve güncel denemelerinin şeridinden (`job_attempts.Lane`) okur (`JobFleetSlots.cs` ›
  `HasRoomAsync`) ve şeridin tek worker kuralına göre yeri yoksa (kendi ayrılmış yuvasının altında değil ve ortak yuvalar dolu) iş
  almaz. Kilit her kiralamada alındığı için öbür kopyanın son kiralaması sayılmadan önce işlenmiş olur; filo şerit şerit tek worker'ın
  çalıştırdığından fazlasını çalıştırmaz. Yer yoksa kiralama boş döner, şerit sayım sonrası "Blocked" olur ve bir iş bitince (her
  kopyanın "freed" bildirimi) en çok saniyede bir yeniden dener. Tek kopyada `FleetSlots` boştur: kilit, sayım ve ek sorgu yoktur
  (`SecondWorkerReadinessPostgreSqlTests` › `O1_*`); açılışta `Dispatcher slots are counted over every worker copy`.
- **Park listesi veritabanında** (A3, göç `20261221140000_AddJobQuotaParks`): kotası için geri verilen iş (`JobLeaseService.cs` ›
  `ParkForQuotaAsync`) eskiden yalnız park eden kopyanın belleğindeydi (`QuotaParking`); öbür kopya onu hemen kiralayıp yuvasında
  jetonu beklerdi. Birden çok kopyada parkın bitişi geri verme işleminin içinde `integration.job_quota_parks` tablosuna da yazılır
  (`JobQuotaParks.cs` › `SaveWithParkAsync`; EF modelinde değil, yalnız ham SQL; aynı deyim biten parkları siler). Her kopyanın
  kiralaması bu tabloyu da okur (`JobQuotaPark.Shared`, `LaneRuntime.cs` › `QuotaParkNow`): parktaki işi ve kilit grubunda arkasındaki
  işleri park bitene kadar almaz; şerit bekleme alarmı da onları "parkta" sayar (`LaneWaitMonitor.cs`). `jobs` tablosuna sütun
  eklenmedi: her iş satırı kaydeden ~425 sözleşme altını (golden) değişirdi. Tek kopyada satır yazılmaz ve okunmaz (koşul sabit
  `false`); kiralama sorgusu ve şerit bekleme sorgusu tabloyu yine adıyla anar, bu yüzden tablo her kurulumda bulunmalıdır. Biten
  parklar bir sonraki parkta, bir günden eski olanlar iş saklama turunda silinir (`JobRetentionService.cs` › `PurgeAsync`; iki
  kopyadan bire dönünce kalan satırlar için). Fabrika sıfırlaması tabloyu sınıflandırılmış olarak bırakır (`PanelFactoryResetInventory`,
  kiracı sütunu yok). Park bitince park eden kopya hemen uyanır (`QuotaParking.Ended`); öbür kopya işi bir sonraki bildirim ya da
  dağıtıcı güvenlik turunda (en çok 15 sn) alır.
- **Mağaza tavanı ve bölmeler kopyalar arası** (A4): mağaza başına tavan (`JobConnectionCap`) ve pazaryeri bölmeleri (`JobBulkhead`)
  çalışan işleri veritabanındaki `LEASED` satırlardan sayar; tek dağıtıcı bir anda tek iş kiraladığı için süreç içinde tavan
  aşılmaz, ama iki kopyanın aynı anda kiralaması ikisine de "tavan - 1" gösterebilirdi (tavan + 1). Birden çok kopyada tavanlı
  her kiralama kendi işleminin başında `pg_advisory_xact_lock` alır (`JobLeaseService.cs` › `CappedLeaseLockKey`, "RVLEASEC";
  `AcrossProcesses`), commit'te bırakır: sorgu öbür kopyanın kiralaması işlendikten sonraki anlık görüntüyü okur ve tavan iki kopyada
  da tek dağıtıcıdaki gibi tutar (`MultiWorkerWriteSafetyPostgreSqlTests` › `S5b_*`). Tek kopyada kilit alınmaz. Adalet: mağaza ve
  kiracı başına çalışan iş sayıları zaten veritabanından okunur (ortak); "en uzun süredir hizmet görmeyen" eşitlik bozucusu
  (`ConnectionLeaseClock`) kopya başınadır (kabul edildi: sırayı etkiler, tavanı ve kotayı etkilemez).
- **Arka plan payı kopyalar arası tek hesap** (A2; 22 Aralık 2026'dan beri): yakın sınırdaki kovalarda (Pazarama `reads`, Hepsiburada
  `listing`, Trendyol `finance`) arka plan işi kovanın en çok 0,8'ini kullanır (`QuotaAwareWork.cs` ›
  `QuotaAwareWorkSettings.BackgroundShareFor`); bu pay kovanın önünde duran ikinci bir kovadır. Tek kopyada süreç belleğindedir. Birden çok
  kopyada PostgreSQL'dedir: aynı `integration.take_rate_token` işlevi, kovanın anahtarı + `:background-share` (`BackgroundKey`,
  `BackgroundShape`). Hangi kopya sorarsa sorsun kopyaların arka plan istekleri birlikte payı bir kez kullanır: boştaki kopya pay
  ayırmaz, iki kopya da meşgulken toplam yine 0,8'dir ve kalan 0,2 yeni sipariş okumasına ve kullanıcı işlemine kalır. Kota bundan
  bağımsızdır: her istek, payı alsa da, kovanın kendi jetonunu yine PostgreSQL'deki tek kovadan alır; pay yalnız daraltır. Kota kartı
  yalnız kovanın kendi anahtarını okur, pay satırları orada görünmez. 21-22 Aralık arasında pay kopya sayısına bölünüyordu (0,4 + 0,4,
  süreç içi); bir okuma tek kopyada koştuğu için öbür kopyanın yarısı boşa gidiyordu: saatlik Hepsiburada okuması 342 sn'den 610 sn'ye,
  Pazarama okuması 94 sn'den 190 sn'ye çıkmış, 10 dakikalık Pazarama soru okuması her seferinde 12,3 sn beklemişti.
- **Trendyol yedek pencereleri kopyaya bölünür** (A2): ortak sınırlayıcıya (PostgreSQL) ulaşılamadığında kullanılan süreç içi pencereler
  kopyanın payını tutar (`TrendyolResilienceHandler.cs` › `TrendyolResilienceState.ProcessShareOf`, en az 1 istek): o anda kopyaların ortak
  sayacı yoktur. Tek kopyada ayarlandığı gibidir. Bilerek süreç içinde kalanlar: `JobWaitLedger` (ölçüm), belirteç önbellekleri. Kovanın
  dolu olduğu bilgisi paylaşılır (aşağıda G3).
- **Dolu kova bilgisi kopyalar arası** (G3, 21 Aralık 2026, göç `20261221180000_AddQuotaFullBuckets`): kotaya duyarlı kiralama dolu bir
  kovanın arka plan işlerini kuyrukta tutar (`QuotaPressure`, `JobQuotaHold`); kovanın dolu olduğunu ise jetonunu bekleyen istek
  öğrenir, yani öbür kopya bilmez ve o işleri yuvasına alıp orada bekletirdi. Birden çok kopyada her kopya 2 sn'de bir
  (`QuotaFullBuckets.cs` › `SyncAsync`, `LaneRuntime.cs` › `RunQuotaShareAsync`) o an dolu bulduğu kovaları, her birini kullandığını
  öğrendiği bağlantı + iş türü çiftleriyle `integration.quota_full_buckets` tablosuna yazar (kova ve kopya başına bir satır; dolu
  kaldıkça yeniler, dolu değilse siler) ve öbür kopyaların satırlarını kendi `QuotaPressure`'ına okur (`ShareFrom`). `Held` ve
  `IsFull` onları kendi kovaları gibi sayar, aynı kuralla: tutma, bulan kopyada saturasyonu geçmiş bir istek bekledikçe sürer (son
  bekleyen bitince satır o kopyanın bir sonraki geçişinde silinir, öbür kopya kendi geçişinde kovayı açık görür ve tutulan işleri
  hemen kiralar), satırın süresini (`QuotaFullBuckets.Lifetime`, 30 sn) hiç aşmaz (ölen ya da veritabanını kaybeden kopyanın
  satırı kendiliğinden düşer) ve bir iş çalıştırılabilir olduktan en çok `MaximumHold` sonra yine kiralanır. Yalnız arka plan işi
  tutulur; hiçbir şey iki kez gönderilmez, kota aşılmaz. 429 ile gelen bekleme zaten veritabanındadır (`integration.connection_backoffs`,
  her kopyanın kiralaması okur). Tabloya yalnız birden çok kopyada yazılır ve okunur; kiralama sorgusu tabloyu anmaz (paylaşılan bilgi
  bellekte, kiralamaya ek sorgu yok). Bir günden eski satırları iş saklama turu siler (`JobRetentionService.cs` › `PurgeAsync`);
  fabrika sıfırlaması tabloyu sınıflandırılmış olarak bırakır (`PanelFactoryResetInventory`, kiracı sütunu yok).
- **Kopya adı günlükte** (A8): worker'ın her günlük satırı onu yazan kopyayı `Replica` özelliğinde taşır (`Program.cs`,
  `WorkerReplicas.Name` = konteynerin ana bilgisayar adı, Docker'da kısa konteyner kimliği; `docker ps --format '{{.ID}} {{.Names}}'`
  adla eşler). Beş dakikalık gölge özetleri (teklif yazma modeli, yazma kapıları, kiracı filtresi, ortak referanslar) süreç içi
  sayaçlardır: iki kopyada her kopya kendi satırını yazar, pencere toplamı iki kopyanın satırlarının toplamıdır. İleti metni
  değişmedi, eski aramalar (ör. `"Unknown":[1-9]`) aynı çalışır; `prod-logs logs worker` iki kopyanın satırlarını zamana göre birleştirir.
- **İzleme** (A7): healthwatch her worker kopyasının sağlığına, çalışan kopya sayısına (`worker copies running N of M`) ve tek
  zamanlayıcı liderine (`scheduler leaders N (expected 1)`, lider kilidini tutan oturum sayısı) bakar; dağıtım (`lib.sh` ›
  `wait_for_worker_health`) her kopyanın sağlıklı olmasını ve istenen sayıda kopyanın çalışmasını bekler; `production.env`'deki sayı
  okunamazsa sayıya bakmaz. Betikler kopyaları adla değil compose etiketiyle bulur.

## 6.2 Deploy ve ship akışı
_Son doğrulama: 9 Aralık 2026._

Sıra: **commit → `codex/<konu>` dalı → Validate yeşil → `main` → Deploy → sunucuda fast-deploy → canlı.**

1. **Ship betiği** (`.claude/skills/ship/ship.sh`) ve **Ship iş akışı** (`.github/workflows/ship.yml`): betik commit'i
   `codex/<konu>`'ya iter ve Ship iş akışını o sha için başlatıp sonuna kadar izler; iş akışı GitHub kuyruğunda
   (`.github/ship/queue.sh`) sırasını beklerken dalın Validate'ine bakar (kırmızıysa durur). Kendi başlattığı Validate'te ilk iş
   kesin düşünce sonunu beklemez ve koşunun kalanını iptal eder: tek başına giden yayın durur ve yerini bırakır, tren suçlu dalı arar. Birlikte bekleyen yayınlar kendiliğinden tek
   **tren** olur (`.github/ship/train.sh`): kilidi alan yayın bekleyenleri yanına alır, hepsini `main` ile birleştiren tek commit bir kez
   doğrulanır, `main`'e bir kez itilir ve tek Deploy hepsini canlıya çıkarır. `main` yalnız `git merge-base --is-ancestor origin/main <sha>`
   doğruysa ileri sarılır.
   Kuyruk tektir: betiğin yerel yedek yolu da (dispatch reddedilince ya da `SHIP_LOCAL=1`) `main`'e dokunmadan önce aynı kuyruğun
   kilidini alır. Force-push yok.
2. **Validate** (`.github/workflows/ci.yml`): `main` ve `codex/**` itişlerinde (ayrıca pull request'te); işler: plan (değişen içeriğe göre hangi
   işlerin koşacağını seçer), ops, backend-format, backend-analyze, backend-build, backend, doc-tests (kılavuz ve belge testleri; yalnız backend işleri
   atlandığında), backend-postgres, backup-chain, postgres-boot, image-app, image-edge, frontend, ui-layout, ui-design ve sonda gate. Bunların hepsi
   zorunludur: biri kırmızıysa gate düşer, atlanan iş geçmiş sayılır. İki yardımcı iş Validate'i düşürmez: image-mirror (PostgreSQL imajını
   GHCR'ye kopyalar) ve nuget-cache (yalnız `main` itişinde NuGet önbelleğini yazar). Ayrıntısı `docs/CI-CD-DEPLOY.md` "Hız" bölümünde.
3. **Deploy** (`.github/workflows/deploy.yml`): yalnız `main`'in yeşil Validate'inden sonra (ya da elle). Aynı anda tek
   deploy. Sunucuya yalnız sha gönderir; sonunda dışarıdan `/health/live` dener.
4. **Sunucu girişi** (`deploy/scripts/ci-entrypoint.sh`): sha `origin/main` üzerinde değilse reddeder; son başarılı deploy bu
   sha'yı zaten içeriyorsa bir şey yapmaz; geri alınmış ("hold") sha'yı ve atalarını deploy etmez.
5. **fast-deploy.sh**: imajlar sunucuda (`nice`/`ionice` altında, isteğe bağlı cgroup sınırıyla) derlenir → **taze, doğrulanmış yedek** alınır → şema göçü ya da göçten sonra koşan bir C# veri onarımı değiştiyse (ya da çalışan sürüm bilinmiyorsa) yeni göç yedekten
   açılmış geçici kopyada **prova edilir** (20 dk; başarısızsa canlıya dokunulmaz, eski sürüm hizmete devam eder; disk %80
   üstündeyse ya da doluluğu okunamıyorsa durur; neden geçici idiyse `gh workflow run deploy.yml --ref main` aynı sha'yı yeniden dener, göç hatalıysa
   düzeltme commit'i gelir) → göç canlıda
   çalışır (eski API/Worker hizmete devam eder) → yeni api/worker/caddy başlatılır ve doğrulanır → açılmazsa ve göç
   değişmediyse **önceki imajlara otomatik dönülür**, sha "hold" olur, alarm gider → son üç sürümün imajı tutulur → panel alarm
   ayarları sunucuyla eşitlenir (`deploy/scripts/fast-deploy.sh`, baştan sona).
6. **Canlı sayılma**: api, worker ve caddy'nin aynı sha'yı gösterdiği doğrulanmadan "canlı" denmez.

Son migration bu belgede tutulmaz (her yayında değişir): `src/MarketplaceHub.Infrastructure/Persistence/Migrations` klasöründeki en yeni dosya; canlıda `public."__EFMigrationsHistory"` aynı listeyi tutar. Geçmiş tablolarının saklama
varsayılanları `docs/SAKLAMA-SURELERI.md`'dedir.

Deploy anında sağlık izleme bir tur "Unhealthy (run 1)" yazabilir; alarm ancak iki ardışık başarısız turdan sonra gider.

## 6.3 İş kuyruğu (`integration.jobs`)
_Son doğrulama: 9 Aralık 2026._

Her işin yönü: **Okuma** (platformdan okur), **Yazma** (platforma gönderir), **Bildirim** (platform itti), **Panel İçi**
(dışarıya çağrı yok) (`job-presentation.ts` › `JobDirection`).

**Arama indeksleri** (`IntegrationModelConfiguration.cs`): tekrar anahtarı (`IX_jobs_TenantId_JobType_JobDedupKey`,
benzersiz), kuyruk sırası (`Status, Priority, AvailableAt, CreatedAt`), iş listesi (`TenantId, CreatedAt DESC, Id DESC`), akışın son
başarısı (`IX_jobs_succeeded_flow`, yalnız `SUCCEEDED`) ve 21 Aralık 2026'dan beri (migration `AddJobLookupIndexes`, `CONCURRENTLY`) üç arama: dış etki
anahtarının işleri (`TenantId, JobType, EffectIdempotencyKey`), tür içinde anahtar ön eki (`TenantId, JobType,
JobDedupKey text_pattern_ops`: veritabanı sıralaması en_US olduğundan benzersiz indeks `LIKE 'önek%'` aramasını daraltamaz; aktivasyon
aktarımları ve Tam Stok turları bunu kullanır) ve bir korelasyonun işleri (İş Detayı'nın ilgili işleri). Her biri canlıda bütün
tabloyu taramaktaydı (19, 22 ve 47 ms); canlının 125 bin işlik bir kopyasında indeksle 1 ms'nin altına indi.

**Durumlar** (`OperationalModels.cs` › `JobStatus`). Her durumun **tek adı** vardır; rozet, Durum süzgeci, ürün yayın iş penceresi ve
bağlantı akış penceresinin sayıları aynı adı yazar (`job-status-labels.ts` › `jobStatusLabels`). Listede ayrıca bir de
**Devam Ediyor** (`CONTINUING`) adı geçer: uzun bir işin bir dilimi bitip birkaç saniye içinde devam edecekse (`RETRY_SCHEDULED` +
`SLICE_CONTINUES`) sayım ve süzgeç onu Çalışıyor sayar; veritabanında ayrı bir durum değildir:

| Ekranda (rozet, süzgeç, pencereler) | Sabit | Anlamı |
|---|---|---|
| Bekliyor | `PENDING` | Kuyrukta; zamanı gelince bir Worker yuvası kiralar. |
| Çalışıyor | `LEASED` | Bir Worker kiraladı; kira 2 dk, 30 sn'de bir yenilenir (`JobRetryPolicy.cs` › `DefaultLeaseDuration`, `HeartbeatInterval`). |
| Yeniden Denenecek | `RETRY_SCHEDULED` | Hata, erteleme ya da bekleme kontrolü sonrası belirli zamanda yeniden çalışacak. |
| Engellendi | `BLOCKED` | Kalıcı ret (yetki, doğrulama, yazma kapalı); kendiliğinden denenmez. |
| İnceleme Bekliyor | `MANUAL_REVIEW` | Sonuç belirsiz ya da beklenmeyen veri; insan kararı gerekir. |
| Başarılı | `SUCCEEDED` | Bitti ("yapılacak bir şey yoktu" notuyla da olabilir). |
| Deneme Limiti Doldu | `DEAD` | Deneme hakkı bitti ya da açıkça ölü işaretlendi (eskiden bazı yerlerde "Hata" ya da "Ölen İş" yazılırdı; çiplerde Hata sayılır). |
| İptal Edildi | `CANCELLED` | Kullanıcı iptal etti ya da iş hiçbir şey göndermeden yerini aynı ürünün daha yeni işine bıraktı (ürün güncelleme, arşiv, onay kontrolü; fiyatı ya da stoğu gönderilmeden yeniden değişen gönderim: `JobLeaseService.cs` › `SupersededStopCodes`). Hata olarak saklanmış eski işler de aynı nedenle İptal Edildi görünür ve sayılır, yeniden denenmez (`ReplacedJobs.cs` › `Shown`). |

Durum çipleri: **Başarılı**, **Çalışıyor** (Çalışıyor + Devam Ediyor), **Bekliyor** (Bekliyor + Yeniden Denenecek), **Hata** (Engellendi +
İnceleme Bekliyor + Deneme Limiti Doldu; "görüldü" işaretlenenler Hata sayısına girmez, yanında ayrı yazılır), **İptal** (`job-status-summary.ts` › `jobStatusChip`; çipler `operations/pages.tsx` › `statusChipProps`). Deneme satırında ayrıca "bekliyor" sonucu vardır:
pazaryeri kabul ettiği işi hâlâ işliyor; panelde "Kontrol Edildi · İşleniyor / Onay Bekleniyor" (`job-waiting.ts` › `jobAttemptResultLabel`).

**Deneme ve bekleme** (`JobRetryPolicy.cs` › `JobRetryPolicy`; `JobContracts.cs` › `FromAdapterError`; `JobLeaseService.cs` › `CompleteAsync`):

- Varsayılan **en çok 6 deneme**; aralar 5 sn, 15 sn, 1 dk, 2 dk, 5 dk; her aralığa işin numarasından türeyen bir yayılma eklenir
  (ilk yeniden deneme 3–6 sn; sonrakiler aralığın 1–2 katı, en çok 3 dk fazla; `JobRetryPolicy.cs` › `WideDelay`).
- Pazaryeri "şu kadar bekle" (Retry-After) dediyse en çok 15 dakikaya kadar uyulur (`JobContracts.cs` › `MaximumRemoteWait`).
- Fatura iletimi ayrı takvim: 30 sn, 2 dk, 10 dk, 30 dk.
- Hata sınıfına göre: **kota (429)** → hak yenmez, bağlantı + kilit grubu birlikte bekletilir; **ağ / sunucu hatası** → normal
  yeniden deneme; **iç hata / sözleşme ihlali** → İnceleme Bekliyor; **kimlik reddi** → Engellendi + bağlantının aynı
  gruptaki işleri 5 dk bekletilir; diğerleri → Engellendi.
- **Erteleme** (kilit dolu vb.): hak geri verilir; 24 saatten uzun ertelenen iş hakkını geri alamaz.
- **Dilim** (uzun iş bir parçayı bitirdi): hak geri verilir, ~2 sn sonra devam eder.
- **Bekleme kontrolü** (pazaryeri hâlâ işliyor): iş 1 günden gençse (ürün onayında 8 gün) hak yenmez.
- **Yazma çakışması**: aynı kayda eşzamanlı güncelleme ilk 3 kez hak yemeden ertelenir (`JobConflictPolicy.cs` › `DeferredVersionConflicts`); aynı kaydın birlikte eklenmesi
  (tekrarlanan anahtar) 2 kez yeniden denenir, sonra İnceleme Bekliyor olur (`JobConflictPolicy.cs` › `DuplicateInsertRetries`).
- Hak bitince durum Deneme Limiti Doldu olur (hata kodu `MAX_ATTEMPTS_EXHAUSTED`; Hata çipinde sayılır).

**Kira ve kira toplayıcı**: kiralama tek sorgudur; öncelik sırası, aynı bağlantı + kilit grubunda çalışan iş yoksa, bağlantının
kota beklemesi bitmişse ve **Paneli Tamamen Sıfırla** sürmüyorsa (sürerken hesabın başka hiçbir işi başlamaz,
`JobLeaseService.cs` › `TryLeaseAsync`). Aynı öncelikte daha az işi çalışan hesap öne geçer. Kira toplayıcı 30 sn'de bir süresi geçmiş
kiraları geri alır (`LEASE_EXPIRED`; `LaneRuntime.cs` › `RunLeaseReaperAsync`). Bir işin kirası art arda 3 turda geri
alınamazsa (o satırda toplayıcının kendisi hata verirse) iş yeniden çalıştırılmadan durdurulur (Deneme Limiti Doldu, hata kodu
`LEASE_REAP_FAILED`); Sorunlar listesinde ve zilde görünür, gerekirse İşlem Takibi'nden yeniden başlatılır
(`JobLeaseService.cs` › `RetireUnreapableAsync`). İş tipi zaman aşımları: ürün kataloğu okumaları 180 dk (kod varsayılanı 60, Worker ayarında 180), paket fatura kontrolü 15 dk,
Trendyol kargo bilgisi 30 dk, Trendyol açık sipariş durumu taraması 20 dk, diğer sipariş okumaları 10 dk, geri kalanı 60 dk (`JobTypeRegistry.cs` › `TimeoutOf`). Worker kapanırken
(deploy) **yazma işleri** yarıda kesilmez (`JobTypeRegistry.cs` › `WritingJobTypes`).

**Şeritler ve öncelik** (`WorkerLanes.cs` › `WorkerLanes`; `JobPriorityPolicy.cs` › `JobPriorityPolicy`). Aşağıdaki şerit tablosu `flexible`
modelinindir (önceki 11 şerit, geri dönüş modeli); çalışan model 28 Kas 2026'dan beri `dispatcher`'dır, şeritleri 6.10'da. Öncelik küçük olan önce — kullanıcı eylemi
−3, toplu kullanıcı işi −2, ilk veri çekimi −1, anlık 0, yazmalar 1, etkileşimli 2, varsayılan 3, mutabakat 4, katalog 5,
kurtarma 6. Fiyat-stok gönderimleri 0–2 arasındadır, ürün içeriği (oluşturma, güncelleme) 3, satışa açma-kapama 4; ayrıntısı aşağıda.

**Fiyat-stok gönderim sırası** (4. bölümdeki "Stok düşüşü öne geçer"; `JobPriorityPolicy.cs` › `ForStockSend`). Bir değişikliğin gönderim
hazırlığı (`STOCK_PROJECTION_DISPATCH`) ve onun kuyruğa koyduğu gönderim (`PRICE_INVENTORY_SYNC`) aynı önceliği taşır: satışın düşüşü 0,
diğer düşüşler 1, fiyat değişikliği ve stok artışı 2 (Tam Stok Uzlaştırma ve 15 dakikalık kontrol taraması da 2). Üçü de Pazaryerine Yazma
şeridindedir; aynı öncelikte eski iş önce gider. Fiyat değişikliği ve artış (2) bu şeritte otomatik iade işlemleriyle aynı
önceliktedir ve onlarla yaşa göre sıralanır (yuva yarışı; kilit beklemesi değil, ayrı kilit grupları). Ürün içeriği (`PRODUCT_CREATE`,
`PRODUCT_UPDATE`) 3 ile kendi mağazasının fiyat-stok gönderimlerinin arkasındadır: mağazanın kuyrukta aday bir fiyat-stok gönderimi
yoksa kiralama onu 2 sayar, böylece A mağazasının fiyat yığını B mağazasının ürün güncellemesini bekletmez
(`JobPriorityPolicy.cs` › `ProductContentJobTypes`; mağazanın çalışan bir fiyat gönderimi arkasındakileri adaylardan gizler, ürün o sırada boş bir yuvayı alır, bu
mağazanın fiyatlarını geciktirmez). Şerit onu türünden alır, 3 sıcak tavanın üstünde olsa da Pazaryerine Yazma şeridinde kalır ve
yazma olduğu için kota bekletmesine ve açılış yayılmasına girmez (geri dönüş modeli `flexible`de sıcak şerit yerine arka plan şeridine
düşer). Geç gelen bir pazaryeri cevabının düzeltmesi (IND-001) stoğu düşürüyorsa, eski gönderim
kuyruğa girdikten sonra bir sipariş o varyanttan adet aldıysa 0, almadıysa 1 olur; düşürmüyorsa 2 (`StockDecreaseFirst.cs` › `SoldSinceAsync`).

- **Yükseltme**: düşüşün değerleri kuyrukta daha geride bekleyen bir işteyse yeni iş eklenmez, o iş düşüşün önceliğine alınır
  (`StockDecreaseFirst.cs` › `RaiseSameValuesAsync`). Sahibin başlattığı −3 gönderim (**Gönder**, satışa açarken borçlu fiyat ve stok) de
  henüz başlamamışsa (Bekliyor, Yeniden Denenecek) ve o varyantın stoğunu gerçekten taşıyorsa yükseltilir: yalnız fiyatı seçilmiş
  **Platformlarda Güncelle** ya da stoğu pazaryerinin onayladığı değer olduğu için dışarıda bırakılmış bir satır yükseltilmez. Seçim
  veritabanında yapılır, bir düşüş en çok 50 sahip gönderimini yükseltir; yükü bozuk (geçerli JSON olmayan) bir gönderim atlanır, düşüşü
  durdurmaz. Yükseltilen işin yalnız önceliği ve satır sürümü değişir: kimliği, yükü ve
  "kullanıcı" tetiği aynı kalır, satışa açma aynı işi beklemeye devam eder. Çalışan ve bitmiş işe dokunulmaz.
- **Devretme**: düşüşün gönderimi sırası geldiğinde değerler değişmiş bulursa (arada fiyat düzenlendi) gönderilmez; yerine geçen değişikliğin
  gönderim hazırlığı ya da gönderimi düşüşün önceliğine alınır. Sahibin bu gönderimden sonra kuyruğa koyduğu ve aynı varyantın stoğunu
  taşıyan −3 gönderimi de aynı kuralla alınır (`StockDecreaseFirst.cs` › `RaiseReplacementsAsync`).
- **Yaşlanma**: 15 dakikadan uzun bekleyen fiyat değişikliği ya da artış (gönderim hazırlığı ve gönderimi, ölçü işin çalışabilir olduğu
  an) kiralanırken diğer düşüşlerle (1) aynı sırada sayılır; sürekli gelen düşüşler onu sonsuza kadar bekletemez. Bu bilerek böyledir:
  15 dakikadan uzun bekleyen fiyat gönderimi, yeni gelen elle azaltmanın önüne geçer; satış düşüşü her zaman en öndedir. Kayıtlı öncelik değişmez, yalnız kiralama sırası (`JobPriorityPolicy.cs` › `LeaseRank`; `JobLeaseService.cs` › `TryLeaseAsync`).
- **Şerit sırası**: Pazaryerine Yazma şeridi önce 0 ve üstünü, sonra −3'leri alır (`DispatcherLanes.cs` › `LeaseFilters`). Toplu fiyat
  yayını ürün başına bir −3 gönderim açar, bir seferde yüzlercesini; −3 önce alınsaydı hiçbir stok düşüşü o yığının önüne geçemezdi. Bu
  yüzden "küçük önce" kuralının bu şeritteki tek istisnası −3'tür; düşüş taşıyan bir −3 gönderim yukarıdaki yükseltmeyle öne alınır.

| Şerit | Yuva | Ne alır |
|---|---|---|
| user | 2 | Kullanıcının beklediği işler (öncelik ≤ −2) |
| initial-data-sync | 3 | İlk veri çekimi (bağlantı başına kilit grubu sırayı korur) |
| order-status | 1 | Trendyol/Shopify açık sipariş durumu |
| returns-read | 2 | İade okumaları |
| product-catalog | 3 | Ürün/katalog okumaları, Yayın Kontrolü (gece çalışır) |
| hepsiburada-status, hepsiburada-orders, pazarama-orders, pttavm-orders | 1'er | O pazaryerinin sipariş akışları |
| hot | 3 | Öncelik 0–2 diğer işler (webhook, yeni sipariş, yazmalar) |
| background | 2 | Öncelik ≥3 diğer işler |

Toplam 20 yuva, veritabanı havuzu 55 (18 Kas 2026 ölçümü: katalog ve ilk çekim 1→3). Yeni iş eklenince boştaki şeritler hemen uyanır (`LaneWakeLoops.cs` › `RunJobNotificationListenerAsync`).

**Elle müdahale** (İşlem Takibi › iş ayrıntısı; yalnız Sahip ve Yönetici görür ve yapabilir; `operations/pages.tsx` › `elevated`):

- **Manuel Yeniden Dene**: yalnız Engellendi, İnceleme Bekliyor, Deneme Limiti Doldu durumunda; **bir** ek hak verir. Fatura işlerinde
  faturanın durumu güvenli değilse (iptal işinde: iptal isteği artık geçerli değilse, 4.4) reddedilir (`JobOperationsService.cs` › `RetryAsync`). Veri silen işler (`PANEL_FACTORY_RESET`,
  `CONNECTION_FULL_RESET`; `JobTypeRegistry.DestructiveJobTypes`) için düğme yoktur ve sunucu 409
  `JOB_RETRY_NEEDS_CONFIRMATION` verir: yeni sıfırlama onay ve parolayla kendi ekranından başlatılır (IND-004).
- **İptal Et** (çalışan işte **Durdur**): Başarılı, Deneme Limiti Doldu, İptal Edildi dışındaki her durumda (`JobOperationsService.cs` › `CancelAsync`).
  Sırada bekleyen fatura gönderimi iptal edilince E-Faturam'a hiç gitmemiş fatura sahibince yeniden gönderilebilir (`WithdrawnInvoiceSubmits.cs` › `WithdrawnInvoiceSubmits`).
- **Sonradan başarılı gönderimle kapanma** (fiyat-stok, `PriceInventoryJobSupersession.cs`): Engellendi, Deneme Limiti Doldu ve (19 Ara 2026'dan beri)
  İnceleme Bekliyor durumundaki bir fiyat-stok işi, aynı bağlantıda aynı ürün, barkod ve alan için sonradan başarılı gönderimler onu tamamen
  karşılıyorsa İptal Edildi olur (`SUPERSEDED_BY_LATER_SEND`, düz bir notla). İnceleme işinde işin kendi kabul edilen satırları sayılır, kalan
  her satır sonradan kabul edilmiş olmalıdır; kısmen karşılanan iş açık kalır. Fatura işleri bu kuralın dışındadır.
- **Sonradan başarılı yayınla kapanma** (`PublicationJobSupersession.cs`): Engellendi ya da İnceleme Bekliyor durumundaki bir ürün yayını ya da
  onay kontrolü, aynı kartın aynı mağazadaki sonraki yayını ya da onay kontrolü başarılı olunca İptal Edildi olur
  (`SUPERSEDED_BY_LATER_SUCCESS`). Ürünü pazaryerinde bulamadan ya da yeni bir şey öğrenmeden biten kontrol başarı sayılmaz, eski hatayı kapatmaz.
- **Sonradan başarılı okumayla kapanma** (`ScheduledReadSupersession.cs`; zamanlayıcının her turunda, açılışta da): Engellendi ya da Deneme
  Limiti Doldu durumundaki zamanlanmış bir okuma, aynı bağlantıda aynı okuma serisinin sonraki çalışması başarılı olunca İptal Edildi olur
  (`SUPERSEDED_BY_LATER_RUN`). Pazaryeri liste okumaları (marka, kategori, kategori özellikleri; beş pazaryerinin `*_REFERENCE_SYNC` işleri)
  her seferinde bütün listeyi okuduğu için, 21 Ara 2026'dan beri kim başlatmış olursa olsun aynı listenin sonraki başarılı okuması da yeter:
  aynı bağlantı, iş türü, `resourceType` ve üst kategori; değerleriyle okunan (`includeValues`) ya da eşlenmiş kategorileri izleyen
  (`followMappedCategories`) okumayı yalnız aynısını yapan okuma karşılar. Engellendi, Deneme Limiti Doldu ya da yeniden denemeyi bekleyen
  liste okuması İptal Edildi olur ("Aynı mağazadaki aynı listenin sonraki okuması başarılı oldu; bu eski hata kaydı kapatıldı."); iş kalmayınca
  Sorunlar'daki "İş Başarısız" kaydı kendiliğinden çözülür. Neden: 18 Aralık 03:43 UTC'de zamanlanmış Trendyol marka okuması
  `REFERENCE_LIST_SHRANK` ile engellendi, sahibin aynı gün 16:26'daki okuması 825.743 markayı uyguladı, ama haftalık seri yeniden koşmadığı
  için engel ve sorunu 3 gün açık kaldı.

**Saklama** (Worker saatte bir; `JobRetentionService.cs` › `JobRetentionService`): zamanlanmış, doğrulama (`effect-reconcile`) ve elle başlatılan
okumalar başarılı ya da iptalse 14 gün; webhook işleri ve diğerleri 30 gün; ürün çekimi ve platform yapısı çekimi işleri **silinmez**
(`JobRetentionService.cs` › `KeptJobTypes`); dış etki koruyan işler (ürün oluşturma, fiyat-stok, paket/iade işlemi, fatura kes/ilet/
iptal) **silinmez** (tekrar gönderimi önleyen anahtar budur); stok/fiyat gönderimleri (stok ve fiyat değişikliği, düzeltme, yeniden gönderim, tam kontrol partisi: `VersionedGuardKeys`) 90 gün; webhook gelen kutusu
işlenmiş 30 gün, en geç 90 gün; kota kullanım satırları 30 gün (`JobRetentionService.cs` › `RateLimitUsageRetention`). Sorun sayaçlarının hâlâ saydığı
(görüldü işaretlenmemiş, sonradan başarıyla kapanmamış) hatalı iş yaşına bakılmadan silinmez. (canlı, 12 Kas: 1074 Tamamlandı, 1 İnceleme Bekliyor.)

## 6.4 Bütün iş tipleri
_Son doğrulama: 9 Aralık 2026._

"Panel adı" İşlem Takibi'ndeki eylem adıdır (`job-presentation.ts` › `catalogue`). Tetikleyici: **Zamanlayıcı** (akış), **Kullanıcı**
(panel düğmesi), **Webhook**, **Sistem** (Worker'ın kendi taraması ya da başka işin ardından).

| İş tipi | Panel adı | Yön | Tetikleyici |
|---|---|---|---|
| `*_CONNECTION_TEST` | Bağlantı Testi | Okuma | Kullanıcı (panel düğmesi isteği içinde çalıştırır; `ConnectionTestInlineRunner.cs`); başarısız bağlantı kendiliğinden yeniden test edilir |
| `TRENDYOL_CAPABILITY_PROBE` / `EFATURAM_STAGE_CAPABILITY_PROBE` | Yetki Kontrolü / Test Ortamı Yetki Kontrolü | Okuma | Kullanıcı |
| `TRENDYOL_STAGE_TEST_ORDER` | Test Siparişi Oluşturma | Yazma | Kullanıcı (yalnız test ortamı; Hepsiburada testi de bu tipte) |
| `*_REFERENCE_SYNC` | Kategori ve Özellik Listesi Çekme | Okuma | Zamanlayıcı (Kategori ve Marka Listeleri), etkinleştirme, Kullanıcı |
| `CATALOG_STRUCTURE_IMPORT` | Ürün Yapısı Çekme | Okuma | Yalnız API; Kategori Eşleme'ye "Yapıyı Pazaryerinden Çek" düğmesi **eklenmeyecek** (sahip kararı, 13 Kas: yapı ürün çekiminde zaten geliyor; `SalesJobService.Jobs.cs` › `EnqueueCatalogStructureAsync`). İptal edilen ya da yarım kalan çekim yenisini engellemez |
| `*_ORDER_SYNC` | Yeni Sipariş Çekme | Okuma | Zamanlayıcı (Sipariş Çekimi), Kullanıcı |
| `*_ORDER_RECOVERY_SYNC` | Sipariş Geçmişi Taraması | Okuma | Zamanlayıcı (Sipariş Geçmişi Taraması) |
| `ORDER_STATUS_SYNC`, `*_ORDER_STATUS_SYNC` | Açık Sipariş Durumu Kontrolü | Okuma | Zamanlayıcı; Pazarama, PttAVM ve Shopify taraması açık paket yoksa konmaz (Trendyol ve Hepsiburada taraması konur). Hepsiburada paket durumu denetimi sürekli hata veren siparişi Sorunlar'a yazıp sıradakine geçer; hiçbiri okunamazsa durur (`OrderReadService.OrderLifecycle.cs` › `ReconcileHepsiburadaPackageStatuses`) |
| `ORDER_RECONCILIATION`, `SHOPIFY_ORDER_RECONCILIATION` | Sipariş Kontrolü | Okuma | Zamanlayıcı (Sipariş Kontrolü; geriye 1 / 90 gün; eski orta kademe 3 gün). Siparişleri tek tek okuyan kontrol bağlantı bozukken hiçbirini okuyamazsa hata verir ve dönem okunmuş sayılmaz (`OrderReadService.OrderReconciliation.cs` › `ReconcileOrders`) |
| `*ORDER_INVOICE_RECONCILIATION` | Paket Fatura Durumu Kontrolü | Okuma | Zamanlayıcı (Fatura Durumu Takibi) |
| `TRENDYOL_ORDER_CARGO_INFO_RECONCILIATION` | Kargo Bilgisi Tamamlama | Okuma | Zamanlayıcı |
| `*_WEBHOOK_INGEST` | Anlık Bildirim İşleme | Bildirim | Webhook |
| `SHIPMENT_ACTION` | Paket İşlemi Gönderme | Yazma | Kullanıcı |
| `TRENDYOL_COMMON_LABEL` | Kargo Etiketi Oluşturma | Yazma | Kullanıcı |
| `PRODUCT_SYNC`, `SHOPIFY_/HEPSIBURADA_PRODUCT_SYNC` | Ürün Çekme; PttAVM eşleme özetinde Eşleme Özeti Çıkarma | Okuma | Kullanıcı (zamanlanmış ürün çekimi kapalı) |
| `PRODUCT_CREATE` / `PRODUCT_UPDATE` / `PRODUCT_ARCHIVE` | Ürün Oluşturma / Ürün Güncelleme / Ürünü Satışa Açma veya Kapatma | Yazma | Kullanıcı |
| `PRODUCT_APPROVAL_RECONCILE` | Ürün Onay Durumu Kontrolü | Okuma | Sistem (gönderilen ürünün ardından; kontrolsüz kalmış onay bekleyen kart için bakım geçişi) |
| `LISTING_VERIFY` | Yayın Kontrolü (gece çalışır) | Okuma | Zamanlayıcı (03:00–06:00), Shopify ürün silme webhook'u |
| `MARKETPLACE_COMPARISON` | Elle Başlatılan Karşılaştırma | Okuma | Kullanıcı (Pazaryeri Karşılaştırması sekmesi; yalnız Sahip ve Yönetici) |
| `LISTING_LOOKUP` | Varyant Pazaryerinde Aranıyor | Okuma | Sistem (çalıştırma başına en çok 300); Kullanıcı (Ürünler'de Eşleştirmeyi Dene; yalnız Sahip ve Yönetici; pazaryerinde bulunamayanın bağını panelde koparır; bağlı olmayan varyantları arayan iş "Eşleştirme Denemesi" adını taşır) |
| `PRODUCT_MEDIA_ARCHIVE` / `PRODUCT_MEDIA_ARCHIVE_VERIFY` | Görsel Asıllarını Kopyalama / Görsel Arşivi Denetimi | Okuma | Zamanlayıcı (görsel arşivi) |
| `PRICE_INVENTORY_SYNC` | Fiyat ve Stok Gönderme | Yazma | Sistem (otomatik yazma açıksa) ya da elle güncelleme |
| `STOCK_PROJECTION_DISPATCH` | Stok Gönderim Hazırlığı | Panel İçi | Sistem (stok değişimi) |
| `STOCK_RECONCILIATION` | Bekleyen Stok ve Fiyat Gönderimi; anahtarı `full-stock-reconcile:` ile başlayan Stok ve Fiyat Kontrolü Turu | Panel İçi | Zamanlayıcı — yalnız otomatik fiyat-stok yazması açık bağlantıda; tur: Stok ve Fiyat Kontrolü (gece turu) çalışması |
| `RETURN_SYNC`, `HEPSIBURADA_RETURN_SYNC` | Yeni İade Çekme | Okuma | Zamanlayıcı (İade Çekimi) |
| `RETURN_STATUS_SYNC` | Açık İade Durumu Kontrolü | Okuma | Zamanlayıcı; açık iade yoksa konmaz |
| `RETURN_RECONCILIATION` | İade Kontrolü | Okuma | Zamanlayıcı |
| `RETURN_ACTION` | İade Kararı Gönderme | Yazma | Kullanıcı |
| `RETURN_BULK_ACTION` | Toplu İade Kararı Gönderme (iade başına bir iş, arka planda; sürerken üst çubuktaki Çalışanlar'da, sonucu tek bildirimle zilde) | Yazma | Kullanıcı (İadeler › Toplu Onayla / Reddet) |
| `EXTERNAL_EFFECT_RECONCILE` | Gönderim Sonucu Doğrulama | Okuma | Sistem (2 dk'da bir süpürme) |
| `MARKETPLACE_QUESTION_SYNC` | Müşteri Sorularını Çekme | Okuma | Zamanlayıcı |
| `TRENDYOL_FINANCE_SYNC` / `PAZARAMA_FINANCE_SYNC` / `N11_SETTLEMENT_SYNC` / `HEPSIBURADA_FINANCE_SYNC` | Cari Hesap Ekstresi Çekme / Sipariş Finans Hareketlerini Çekme / Hakediş Kayıtlarını Çekme / Muhasebe Kayıtlarını Çekme | Okuma | Zamanlayıcı (Cari Hesap ve Masraf Çekimi; yalnız canlı mağaza) |
| `INVOICE_SUBMIT` | Fatura Oluşturma | Yazma | Kullanıcı (sahip/yönetici onayı) |
| `INVOICE_RECONCILE` / `INVOICE_DOCUMENT_FETCH` | Fatura Durumu Sorgulama / Fatura Belgesi Alma | Okuma | Sistem |
| `INVOICE_MARKETPLACE_DELIVERY` | Faturayı Pazaryerine İletme | Yazma | Sistem/Kullanıcı (kesimden sonra) |
| `MANUAL_ORDER_INVOICE_DELIVERY` | Faturayı Elle İletme | Yazma | Kullanıcı |
| `INVOICE_CANCELLATION` | Fatura İptali | Yazma | Kullanıcı |
| `INVOICE_DUE_SCAN` | Fatura Süresi Taraması | Panel İçi | Zamanlayıcı: faturası olan her hesapta 30 dk'da bir (fatura kesmez) |
| `CONNECTION_FULL_RESET` | Tam Sıfırlama | Panel İçi | Kullanıcı |
| `PANEL_FACTORY_RESET` | Panel Verisi Sıfırlama | Panel İçi | Kullanıcı (Sistem Ayarları › Veri) |

### 6.4.1 İşleri kim çalıştırır: işleyiciler (ISLEYICI-9, son durum 17 Kas 2026)
_Son doğrulama: 9 Aralık 2026._

Pazaryeri işlerini `MarketplaceJobProcessor.ProcessAsync` alır ve artık yalnız şunları yapar: ön kontroller (bağlantı,
kapsam, ilk çekim, pasif bağlantı, otomatik yeniden test), bağlantının yürütme kilidi, akış telemetrisi ve çekilen
kayıtlar, sonra işi yönlendirme (`MarketplaceJobProcessor.cs`; `MarketplaceJobProcessor.Dispatch.cs`). İşin mantığı
işlemcide değil; iki yoldan birindedir. Hangi iş tipinin hangi sınıfa gittiğini **tek bir tablo** söyler (`JobRoutes`: işlemcinin her iş
tipi için tam bir satır; aynı tipe ikinci satır tablo kurulurken hata verir, satırı olmayan tür mimari testte yakalanır). Satırı olmayan
tanınmayan bir tür **Engellendi** biter (`F3_JOB_REJECTED`: "İşlem bu kaydın şu anki durumunda yapılamaz ya da mağaza bu işlemi
desteklemiyor; pazaryerine gönderilmedi."); aynı kod, run işleyicisinin "yapılmadı" yanıtında da kullanılır
(`MarketplaceJobProcessor.Dispatch.cs` › `JobRoutes`; `JobErrorMessages.cs` › `F3_JOB_REJECTED`):

- **Kendi işleyici sınıfı olan işler** (`IJobHandler`, kendi `JobOutcome` telemetrisiyle): soru çekme, dört finans çekimi,
  Tam Sıfırlama (`Jobs/Handlers/`).
- **Çalıştırma işleyicileri** (`IRunJobHandler`, `JobProcessing/RunJobHandlers.cs`): işlemcinin çalıştırma durumunu
  (`JobRunContext`) ve çalıştırma servislerini (`JobRunServices`) paylaşır; kilit, sayaçlar, telemetri ve çekilen kayıtlar
  işlemcide kalır, hatalar işlemcinin kendi yakalama bloklarına düşer. Her aile kendi servisindedir:

| İş tipleri | Servis | Yön |
|---|---|---|
| Ürün çekme ×3, ürün yapısı çekme | `CatalogImportService` | Okuma |
| Referans listeleri ×5 | `ReferenceSyncService` | Okuma |
| Yeni sipariş, geçmiş, açık sipariş, sipariş uzlaştırma, Trendyol kargo bilgisi | `OrderReadService` | Okuma |
| Yeni iade, açık iade, iade uzlaştırma | `ReturnReadService` | Okuma |
| Paket fatura durumu kontrolü ×3 | `InvoiceReconciliationService` | Okuma (fatura kesmez, eksik alan "faturasız" sayılmaz) |
| Günlük yayın doğrulaması, tekil varyant sorgusu | `ListingVerificationService` | Okuma |
| Bağlantı testi ×6 | `ConnectionTestService` | Okuma |
| Gönderim sonucu doğrulama | `ExternalEffectReconcileService` | Okuma |
| Paket işlemi, iade kararı | `ActionJobService` | Yazma |
| Ortak kargo etiketi, Stage yetki kontrolü, Stage test siparişi | `LabelJobService` | Yazma |
| Fiyat ve stok gönderme, stok gönderim hazırlığı, stok uzlaştırması | `PriceStockService` | Yazma (otomatik yazma canlıda açık, 30 Kas 2026) |
| Ürün oluşturma, güncelleme, arşivleme, onay durumu kontrolü | `ProductJobService` (yayın tarafı bağ yazımları dahil) | Yazma |
| Tek pazaryerinde satışa açma ve kapatma (Trendyol, Hepsiburada, N11, Pazarama, PttAVM, Shopify) | `SaleStatusJobService` | Yazma (sonra okuma) |
| Anlık bildirim işleme ×3 | `WebhookIngestService` | Okuma |

Yazma servisleri işlemcinin tek `ExternalEffectGuard`'ını ve aynı dış yazma anahtarlarını (`JobWriteSwitches`) kullanır.
İşlemcide kalan küçük üyeler (`UpsertOrders`, `UpsertReturn`, `RematchUnmatchedOrderLines`, `AddListingLookupJobAsync`,
`QueueListingLookupsForRefusedCodes`, `ApplyHepsiburadaShippingAddressAsync`, `NewImportedOfferVatRateAsync`) yalnız
testlerin işlemci üzerinden çağırdığı yönlendiricilerdir.

**Altın testler** (`tests/…/Contracts/`, ortak düzenek `JobGoldenHarness.cs`): taşınan her işin pazaryerine yaptığı her
çağrı (yöntem, idempotency anahtarı, gönderilen komutun bütün alanları), iş sonucu, etki kaydı ve kiracının taşımadan
sonraki bütün tabloları sabitlendi: `ReadLoopGolden…`, `ReadJobGolden…`, `EffectReconcileGolden…`, `ActionJobGolden…`,
`LabelJobGolden…`, `PriceStockJobGolden…`, `ProductJobGolden…`, `WebhookJobGolden…`, `SingleOrderReadGolden…`. Metinler
bellekte `StringComparer.Ordinal` ile sıralanır; testler değişmez kültürde (`JobGoldenHarness.InvariantCulture`; N11 ve
Pazarama fiyat işaretlerinin özeti her makinede aynı çıkar) ve hem C hem en-US harmanlamalı veritabanında koşar. Kural: bir iş
taşınmadan önce altın testi mevcut kodla yazılıp ayrı commit'lenir; taşımadan sonra altın dosyalar bayt bayt aynı kalır.

ISLEYICI-12 kalanları: Hepsiburada'nın tek sipariş okuması ortak `ReadSingleOrderAsync`'i kullanır; Trendyol'unki farklı
mantıkta olduğu için (ipucuyla sorar, "bulunamadı"yı paket yedeğine başlangıç sayar) kendi yolundadır, paket yedeği ayrı
adımdır (`RecoverTrendyolOrderFromPackagesAsync`). Trendyol açık sipariş tarama konumu metin imleç olarak kalır. Finans
kaydı sorunları kayıtlarını `IssueRecorder.ByPrefixAsync` ile toplu okur; açma/kapama kuralları kendi sınıfındadır.

## 6.5 Kilit grupları
_Son doğrulama: 9 Aralık 2026._

Bir bağlantıda aynı **kilit grubundaki** iki iş aynı anda çalışmaz (`MarketplaceSyncExecutionLock.cs` › `GroupFor`):

| Grup | İşler |
|---|---|
| `orders` | Sipariş okumaları, sipariş mutabakatı, sipariş webhook'u, gönderim sonucu doğrulama, Shopify/HB fatura kontrolü |
| `order-invoices` | Trendyol paket fatura kontrolü |
| `order-cargo-info` | Trendyol kargo bilgisi |
| `shipment-actions` | Paket işlemi gönderme |
| `returns` | İade okuma/karar/mutabakat; iade webhook'ları |
| `stock` | Fiyat-stok işleri |
| `products` | Ürün okumaları/yazmaları, katalog, Yayın Kontrolü (gece çalışır), Pazaryeri Karşılaştırması |
| `listing-lookup` | Tekil varyant aramaları |
| `references` | Kategori/marka listeleri |
| `finance` | Dört finans okuması |
| `connection` | Diğerleri |

Grup doluysa iş hak yemeden ertelenir: webhook birkaç saniye, kullanıcı işi 10 sn, fatura kontrolü 3 dk, tekil sipariş
yenileme 30 sn (`MarketplaceSyncExecutionLock.cs` › `ContentionResult`).

Fatura gönderme (`INVOICE_SUBMIT`) grubunu iş türünden değil işin kendi kaydından alır (`InvoiceJobCommands.cs` ›
`InvoiceJobLockGroup`): bir E-Faturam bağlantısının faturaları teker teker gönderilir, sıradaki fatura kuyrukta bekler ve hak
yemez. Durum okuma, belge ve pazaryerine iletme beklemez.

## 6.6 Kota
_Son doğrulama: 9 Aralık 2026._

- **Paylaşılan kova**: API ve Worker aynı jeton kovasını kullanır; kota satıcı başına bir kez sayılır (`SharedRateLimiter.cs` › `ISharedRateLimiter`).
- Dakika başına istek sayıları tutulur, 30 günden eskisi silinir (`JobRetentionService.cs` › `RateLimitUsageRetention`).
- Pazaryeri hatasının metni nerede okunduğuna göre biter: kuyruktaki iş kendisi yeniden çalıştığı için "yeniden denenecek" der;
  panelde beklenen anlık işlemi (Bağlantıyı Test Et, İşleme Al, soru cevabı, anlık sipariş yenileme) kimse yinelemediği için "Şimdi
  tamamlanamadı; birazdan yeniden deneyin." yazar, sonucu belirsiz kalan gönderimde önce güncel durumun kontrol edilmesini ister
  (`InlineAdapterMessages.cs` › `InlineMessage`).
- 429 ya da kimlik reddi gelince bağlantı + grup süre dolana kadar kiralanmaz (**bağlantı geri çekilmesi**).
- **Kota farkındalıklı çalışma** (Kuyruk Faz 3, `Worker:QuotaAwareWork:Enabled`, worker'da açık): kotası onu slotta 10 sn
  ya da daha uzun bekletecek iş koşmadan önce kuyruğa geri verilir (deneme harcanmaz, sırası korunur) ve jetonu beklenene
  kadar parkta durur; yazma işleri ve kullanıcı işlemleri hiç bırakılmaz. Aynı kovayı bekleyen istekler sıraya girer (ön
  plan önce, sonra ilk gelen); Pazarama okuma, Hepsiburada listeleme ve Trendyol finans kovalarında arka plan işleri en çok
  %80 kullanır. Ayrıntı, eşikler ve geri dönüş: `docs/RUNBOOK-KUYRUK-DAGITICI.md` 3. bölüm (`QuotaAwareWork.cs`).
- Pazaryeri kota gerekçeleri politikada yazılı (ör. Trendyol sipariş servisleri dakikada 30; ön plan payı 12, arka plan 18)
  (`ScheduleCadencePolicies.cs` › `SyncCadencePolicy`). Pazaryeri limitleri: `/marketplace-docs`.
- Panel: İşlem Takibi › **API Sağlık** tablosu (Anahtar / Yetki, Geride Kalma, Hata Oranı (24 sa), Hız Sınırı (429), Kuyruk
  Yaşı, Webhook) (`ApiHealthSignalsPanel.tsx` › `COLUMNS`). Anahtar hücresi her pazaryerinin kendi ret kodunu tanır (`ApiHealthSignals.cs` › `IsAuthRefusal`).
  Geride Kalma yalnız açık mağazaları sayar; açık iadesi olmayan mağazanın iadeleri yarım saatte bir okunduğu için ona göre değerlendirilir (`ApiHealthSignalsService.cs`).

## 6.7 Tekrarı önleyen yapılar
_Son doğrulama: 9 Aralık 2026._

| Yapı | Ne işe yarar |
|---|---|
| **Outbox** (değişiklik olayı) | Veri değişince aynı işlemde bir "değişti" olayı yazılır; API saniyede bir okuyup açık panelleri yeniler. Yayınlanan olay 3 gün tutulur. Pazaryerine mesaj göndermez. |
| **Inbox** (webhook gelen kutusu) | Her webhook teslimatı bir kez yazılır; aynı teslimat ikinci kez gelirse yeni iş açılmaz. |
| **İş tekrar anahtarı** | Aynı işin iki kez kuyruğa girmesini ve dış etkinin iki kez uygulanmasını önler. |
| **İstek tekrar anahtarı** (`Idempotency-Key`) | Yazan isteklerde aynı anahtar + aynı istek aynı cevabı döner; yarım kalmış istek körlemesine tekrar çalışmaz. Kullanıcıya özel; çalışan istek anahtarını 10 dk tutar (süre dolarsa kayıt "belirsiz" olur ve 7 gün saklanır, körlemesine tekrarlanmaz), biten isteğin cevabı 24 saat boyunca aynı anahtarla tekrar sunulur (`IdempotencyMiddleware.cs` › `InProgressLease`, `ReplayWindow`); işini istek içinde yapan, uzun sürebilen istekler de (Fatura Kes onayı, Bağlantıyı Test Et, API bilgisi kaydı) buna dahildir (`ApiIdempotencyRecordSave.cs` › `SaveAsync`). Anahtarını saklayan ekranlarda yanıtı kaybolan isteğin tekrarı hız sınırına ya da oturum denetimine takılırsa veya sunucu hatası (5xx) alırsa anahtar değişmez, sonraki basış ilk sonucu alır (`idempotency.ts` › `answeredUnderKey`). Ayrıntı: aşağıdaki "Anahtarın kuralları". |
| **Dış etki kaydı** | Pazaryerine yapılan her yazma önce kaydedilir; sonucu belirsiz kalırsa 2 dk'da bir süpürme **Gönderim Sonucu Doğrulama** işi açar; doğrulanamazsa "çözülemedi" kalır (`WorkerUpkeepLoops.cs` › `RunExternalEffectSweepAsync`). "Uygulanmamış" yalnız okuma değişmesi gereken durumu gösterirse denir: paketi, durumu ya da kargo firmasını getirmeyen okuma, satırı ya da miktarı bozuk olduğu için panelin uygulamadığı sipariş okuması (`ExternalEffectReconcileService.cs` › `RefreshOrderAsync`), siparişi uygulanıp işlemin kendi paketi miktarı tutmadığı için reddedilen okuma (paket oluşturmada siparişin herhangi bir paketi) ve Trendyol'un kendi incelemesindeki iade (`InAnalysis`, `WaitingFraudCheck`) "bilinmiyor" sayılır (`ExternalEffectJudgement.cs` › `ExternalEffectJudgement`). İade listesinin onayladığı karar doğrulama işiyle başarısıza dönmez. İşlem uygulanmamış çıkarsa doğrulama işi bunu notuyla yazar ve zil bir kez **İşlem Uygulanmamış Görünüyor** der; toplu iade kararını toplu işlemin bitiş bildirimi anlatır (`ExternalEffectNotAppliedNotice.cs` › `ExternalEffectNotAppliedNotice`). Sonuç hiç kesinleşmezse doğrulama işi Başarılı değil **İnceleme Bekliyor** olur ve zil bir kez **İşlem Sonucu Doğrulanamadı** der; hiçbir şey yeniden gönderilmez, bildirim telefona gitmez, toplu iade kararında zil çalmaz. Doğrulama işleri bitip kaydı süpürme kapatırsa zil yine bir kez çalar; sonucu okumayla anlaşılamayan kuyruk gönderimlerinde (ürün, etiket, fiyat, paket bölme gibi) çalmaz, çünkü onu kendi işinin uyarısı anlatmıştır. İşte **Manuel Yeniden Dene** pazaryerini okumaz: Sorunlar kaydı açıksa iş yine İnceleme Bekliyor, kapandıysa Başarılı olur (`ExternalEffectUnresolvedNotice.cs` › `ExternalEffectUnresolvedNotice`). Bu işlemlerin ve kabul edilip geri okunamayan paket ya da iade işlemlerinin Sorunlar kaydı, nedeni kalkınca aynı süpürmede kendiliğinden kapanır: paket işleme alınmış ya da kargo firması değişmiş görünür, iade sonuçlanır, sipariş yeniden okunur (`ExternalEffectIssues.cs` › `CloseSettledAsync`). O kayıtla birlikte işlemin İnceleme Bekliyor durumundaki doğrulama işi de İptal Edildi olur (`EXTERNAL_EFFECT_SETTLED_LATER`), böylece Hata sayısından ve Sorunlar'daki inceleme kaydından düşer; yalnız eskidiği için kapanan kayıt işi kapatmaz (`ExternalEffectReviewClosure.cs` › `CloseAsync`). |

**Anahtarın kuralları:**

- **Anahtar verildiği isteğe aittir**: yol, yöntem, sorgu, `If-Match` ve gövdenin özeti kayıtta durur. Aynı anahtar başka bir yolda ya da
  başka bir gövdeyle gelirse istek hiç çalışmaz, 409 `IDEMPOTENCY_KEY_REUSED` döner (`IdempotencyMiddleware.cs` › `AnswerKeyOfAnotherPathAsync`).
- **Kendi satırında anahtar saklayan servisler hedefi de karşılaştırır**, çünkü o satırlar 24 saatten uzun yaşar: elle stok yazma ürünü, farkı,
  nedeni ve kişiyi (`ManualStockSets.cs` › `SameRequest`); iade kararı ve iade stok kabulü talebi, satırı, adedi ve kararı; fatura taslağı
  yalnız siparişi (`InvoiceDraftService.cs` › `ReplayAsync`); paket, etiket, satış durumu, stok yeniden gönderim, uzlaştırma ve
  karşılaştırma işleri istenenleri (`RequestKeyMatches.cs`). Karşılaştırılan, sunucunun sonradan hesapladığı küme değil kişinin istediğidir:
  uzlaştırma istenen mağaza listesini (atlanan mağaza dahil) ve yöntemi, stok yeniden gönderim seçilen ürün kartlarını, satış durumu
  seçilen kartları ya da yazılan barkodları saklar. Uyuşmazsa 409 (`IDEMPOTENCY_KEY_REUSED` ya da `IDEMPOTENCY_KEY_CONFLICT`); aynı anda gelen
  iki istekten biri yazar, öteki bu cevabı ya da yazılanın sonucunu alır.
- **Başlayan iş tarayıcı ayrılsa da sürer** ve cevabı saklanır (`IdempotencyMiddleware.cs` › `RunAndCaptureAsync`); kimse beklemiyorsa en çok
  anahtarın 10 dakikasından kalan süre kadar. Tek istisna beden tablosu çizimidir: Vazgeç çizimi keser (`IdempotencyMiddleware.cs` › `ClientAborted`).
- **Saklanmayan cevap**: dosya ya da 1 MB'ı aşan cevap saklanmaz. Başarının tekrarı 409 `IDEMPOTENCY_RESPONSE_NOT_KEPT` ile "tamamlandı, yanıtı
  saklanmadı", retinki 409 `IDEMPOTENCY_REFUSAL_NOT_KEPT` ile "reddedildi, nedeni saklanmadı" der. Panel ilkini bilgi olarak gösterir ve
  anahtarı yenilemez (`idempotency.ts` › `isFinishedEarlier`).
- **API kapanırken** (yayın, yeniden başlatma) süren anahtarlı istek 35 sn daha çalışır (`IdempotencyMiddleware.cs` › `ShutdownGrace`), sonra
  kesilir: kaydı belirsiz olur, bekleyen ekran 503 `INLINE_BUDGET_EXHAUSTED` alır. O ana kadar yazdıkları kalmış olabilir. Kapanış 40 sn'yi
  aşmaz (`Program.cs` › `ShutdownTimeout`); iptale uymayan istek süreçle birlikte biter ve kaydı 10 dakika dolunca belirsiz olur.
  **Bu 35 sn'yi almayanlar**, kapanış başlar başlamaz iptal edilir: pazaryerine istek içinde yazan uçlar (anlık işleme alma ve kargo firması
  değişikliği, Hepsiburada paketi, iade kararı ve teslim alma, bağlantı testi gibi; `InlineExecutionBudget.cs` › `WithServerBudget`) ve
  Fatura Kes (`InvoicingEndpoints.cs` › `ConfirmWorkspaceAsync`). Fatura Kes sıraya alırken kesilirse ekran 503 alır; sıraya alınmış
  faturanın işi kuyrukta kalır ve Worker'da sürer.
- **Hata ile (5xx) biten ya da yarıda kesilen iş belirsiz kalır**: 409 `IDEMPOTENCY_RESULT_UNKNOWN`.
- **Panel** bağlantı koparsa aynı anahtarla 2, 4 ve 6 sn arayla yeniden sorar; ilk istek hâlâ çalışıyorsa da bu süre içinde bekler ve biten işin
  sonucunu gösterir (`client.ts` › `fetchThroughRestart`).

## 6.8 Sağlık izleme, yedekler, güvenlik
_Son doğrulama: 9 Aralık 2026 (canlı ölçüm notları kendi tarihleriyle durur; koddan doğrulanamaz)._

**Sağlık uç noktaları**: `/health/live` (süreç ayakta), `/health/ready` (veritabanı), `/health/queues` (kuyruk; 5 dk'dan eski
süresi geçmiş kira ya da 10 dk'dan uzun bekleyen çalıştırılabilir iş varsa 503; kilit/kota yüzünden bekleyenler sayılmaz)
(`JobQueueHealthCheck.cs` › `Evaluate`; bekleme eşiği `Health:Queues:MaximumWaitMinutes`, varsayılan 10). Kendi iş sınırını ya da ilk çekim
sırasını bekleyen çalışma alanının işi (`TenantJobShare.cs`; yeni mağazanın geçmişi okunurken uzun işler en çok sınırın bir eksiği kadar yürür, Küçük pakette tek tek) ayrı ölçülür ve ancak
4 saati geçerse 503 verir (`Health:Queues:MaximumOwnLimitWaitMinutes`, varsayılan 240); kurulumun kendi alanında böyle bir bekleme yoktur. Kuyruk derinliği ve bu
uç nokta aynı sayım sorgusunu kullanır; sorgunun "meşgul kilit grubu" adımı `MATERIALIZED` yazılır, böylece PostgreSQL'in eski
istatistikle iş başına ayrı tarama planlaması engellenir (plan kararlıdır; `QueueHealthService.cs` › `RunnableDepthAsync`).

**Healthwatch** (`deploy/scripts/healthwatch.sh`): 5 dk'da bir, gün boyu; açılıştan sonraki ilk 10 dk atlanır. Kontroller:
ready, queues, Worker sağlığı, TLS sertifikasının bitişine 14 günden az kalması (`RAVENCIA_CERT_ALERT_DAYS`), disk ≥ %85, veritabanı bağlantıları ≥ %80, en yeni yedek 30 saatten eski; WAL arşivi açıksa (`archive_mode=on`) son arşivlenen WAL parçasının 20 dakikadan eski olması ya da arşivleme hatası (`RAVENCIA_WAL_ARCHIVE_MAX_AGE_MINUTES`); sır emaneti açıksa (`deploy/secrets/secrets_escrow.enabled`) emanetin sırlardan eski kalması (`deploy/backup/secrets-escrow.sh --check`) ve son Drive kopyasının emaneti taşımaması. Aylık yedek denemesi ya da bakım 40 gündür başarıyla bitmediyse bir kez uyarı gider. API iki ardışık turda
sağlıksız ve veritabanı sağlıklıysa API yeniden başlatılır (en çok 30 dk'da bir). Alarm iki ardışık başarısız turdan sonra,
sürdükçe saatte bir, düzelince bir "Düzeldi" iletisi. Aktif bir mağazada yeni sipariş okumasının durması (`/health/order-reads` 503) ayrı bir olaydır:
iki ardışık turdan sonra bir alarm, düzelince bir "Düzeldi" gider, saatlik tekrar yoktur. Gönderilemeyen alarm sonraki turda
yeniden denenir; disk dolup durum yazılamasa da alarm aynı kurallarla gider (sayaçlar bellekte tutulur). Okuması hiç tamamlanmamış yeni mağazada
süre, ilk aktarımının bittiği andan sayılır; aktarım sürerken uyarı verilmez (`OrderReadStalls.cs` › `JudgeAsync`). Stok ve fiyat kontrolünün durması
healthwatch alarmı değildir: panelde Sorunlar kaydı ve zil olarak görünür (Bölüm 2, "Duraklayan kontrol sonraki kontrolleri kilitlemez").
Kiracı ayrımının durdurduğu işlem de ayrı bir olaydır: ilk turda alarm gider, sürdükçe en çok saatte bir (`docs/CI-CD-DEPLOY.md`, `enforce`).

**Yedekler**

| Konu | Kural |
|---|---|
| Zamanlanmış yedek | Günde iki kez **11:59 ve 23:30 İstanbul** (08:59 ve 20:30 UTC; akşam seti 18 Aralık 2026’dan beri 23:30, gece yarısı Drive kopyasına yetişsin diye); kaçarsa açılışta telafi (`deploy/systemd/ravencia-backup.timer`) |
| Deploy yedeği | Her deploy'da taze, doğrulanmış set |
| İçerik | Veritabanı dökümü, yüklenen dosyalar + şifreleme anahtarları, SHA256SUMS (manifest de içinde, 13 Kas'tan beri), manifest; yazıldıktan sonra doğrulanır, doğrulama geçince sete `.verified` işareti yazılır |
| Google Drive yedeği (Admin Paneli › Sunucu › Yedek) | Her gece bir kez tam 00:00 İstanbul (21:00 UTC), 23:30 setinden yarım saat sonra (sahip, 18 Aralık 2026; 11:59 seti yalnız sunucuda kalır; akşam seti o saatte henüz doğrulanmamışsa kopya onu en çok bir saat bekler, `OffsiteBackupContracts.cs` › `AwaitsTonightsSet`; başarısız deneme 15 dk, 30 dk, 1 sa, 2 sa, sonra 4 saatte bir yeniden denenir; `OffsiteBackupContracts.cs` › `DailySlots`). Worker yalnız `.verified` işaretli en yeni seti age açık anahtarıyla şifreleyip yükler; Drive'ın bildirdiği boyut ve MD5 gönderilen şifreli akışla tutmazsa kopya silinir ve gönderim başarısız sayılır. Aynı adlı kopya ancak son gönderimin kaydıyla (set, boyut, MD5, şifreleme anahtarı) eşleşirse "zaten var" sayılır (`OffsiteBackupCopier.cs` › `OffsiteBackupCopier`, 13 Kas). İşaretten önce yazılmış setler gönderilmez; ilk işaretli set sonraki zamanlanmış yedekle (11:59/23:30 İstanbul) ya da deploy yedeğiyle oluşur |
| Saklama | En yeni set her zaman; son 72 saatin en yeni 5 seti; 7 gün boyunca her yarım günün en yenisi; 4 hafta haftalık; bitmiş son 6 ayın her birinden en yeni set (`deploy/backup/backup.sh` › `prune_expired_backups`) |
| Disk koruması | Yeni set diski %85'i geçirecekse önce haftalık setler (en eskiden), yetmezse aylık setler silinir; son 7 günün ve son 72 saatin setlerine dokunulmaz; %95 üstünde yedek reddedilir (`deploy/backup/backup.sh` › `guard_disk_space`) |
| Geri yükleme tatbikatı | Ayın ilk pazarı 22:00 İstanbul: en yeni seti yalıtılmış geçici konteynerlerde açar, şifreli kayıtların yedekteki anahtarla açıldığını ve sipariş, ürün, fatura sayılarının canlıyı tuttuğunu denetler; canlıyı yalnız okur. Geçince de alarm kanallarına tek satırlık rapor gider (gelmediyse tatbikat çalışmamıştır) |
| Sunucu dışı kopya | İkincil rclone yolu (asıl kopya yukarıdaki Google Drive yedeğidir): `deploy/backup/offsite-copy.sh` en yeni seti sahibin açık anahtarıyla şifreleyip (ör. Google Drive'a) yükler. Zamanlayıcı birimleri depoda hazır (`deploy/systemd/ravencia-offsite-copy.service` ve `.timer`, gecede bir 21:00 UTC); `install-backup-timer.sh` bunları **yalnız** `deploy/secrets` altında açık anahtar ve uzak hedef dosyası doluysa kurar. Sahip bu iki dosyayı koymadığı için sunucuda **kurulu değil** (18 Aralık 2026 canlıda yok) (`docs/CI-CD-DEPLOY.md` › "Sunucu dışı yedek"; sahip adımı) |
| WAL arşivi ve sır emaneti | WAL arşivi 10 Aralık 2026 paketinden beri açıktır (`archive_mode=on` compose'ta; sunucuda kurtarma noktası en çok ~5 dk geride; sunucu tümüyle kaybolursa son Drive kopyası). Sır emaneti sahibin açtığı bir adımdır, açılmadıkça kurulu değildir. WAL arşivi: günlük fiziksel temel yedek (02:30 UTC) ve WAL yayını (08:45, sabah setinden önce; 20:45, akşam setinden sonra ve gece yarısı Drive kopyasından önce) (`deploy/systemd/ravencia-wal-ship.timer`; `docs/RUNBOOK-GERI-ALMA.md` bölüm 9a). **15 dakikalık WAL artıkları 21 Aralık 2026'dan beri Drive'a gider** (OPS-004; compose `MARKETPLACEHUB_WAL_DELTA_DRIVE` varsayılanı `true`): sunucu `ravencia-wal-delta.timer` ile :07/:22/:37/:52'de yeni WAL'ı age ile şifreler, worker :10/:25/:40/:55'te Drive yedek klasörünün `wal-delta` alt klasörüne yükler (`OffsiteWalDeltaCopier`). Bir artık ancak Drive'da gece tam kopyasının payı (son kopya + %10) boş kalıyorsa gider; yer yetmezse artıklar bekler ve zilde "Drive Alanı Yetmiyor" çıkar, gece kopyası yine gider. 90 dk tam tur olmazsa "WAL Artıkları Drive'a Gitmiyor" bildirimi ve healthwatch alarmı çıkar. Sır emaneti: `deploy/secrets/secrets_escrow.enabled` konunca günlük 08:40 UTC'de dört gizli dosyanın ve kuruluysa telefon bildirimlerinin APNs anahtarının age'li emaneti Drive kopyasına eklenir (`deploy/backup/secrets-escrow.sh`; `docs/RUNBOOK-GERI-ALMA.md` bölüm 5). Gece setinin WAL ek paketi 21 Aralık 2026'dan beri yalnız en yeni tabanı ve tabanın kendi WAL'ını taşır (tabandan sonrası 15 dakikalık artıklarda; PITR için set + `wal-delta` klasörü birlikte gerekir) ve Drive saklaması 7 gündür. Setin her parçasının boyu kopya satırında ve durumda tutulur; son setlerin büyümesiyle Drive 2 geceden kısa sürede dolacaksa aynı bildirim çıkar (RUNBOOK-GERI-ALMA bölüm 9a). Healthwatch ikisini de izler |
| Başarısızlık | Yedek ya da tatbikat düşerse alarm gider |

(canlı, 12 Kas 22:10Z) Zamanlayıcılar doğru; disk %49 (94 / 193 GB). Yedek klasöründe yalnız 5 set var (hepsi 12 Kas
20:26–21:58Z, 156–197 MB) — saklama kuralına göre önceki yarım günlerin, haftaların ve ayların setleri de durmalıydı;
silinmeleri 12 Kas 11:36–18:02Z arasında olmuş; sahip eski setleri kendisi silmiş olabileceğini bildirdi (13 Kas; konu kapandı). `backup.sh` yorumu artık
gerçek boyutu söyler (set 0,3–0,5 GB, disk 193 GB). Aylık bakım: ayın ilk pazarı 04:00 İstanbul, paket güncellemesi; bitince alarm kanallarına başarı raporu gider (gelmediyse pencere çalışmamıştır).

**Günlükler**: üretimde konteynerler journald'a yazar, deploy'larda kaybolmaz (önerilen 2 GB / 30 gün). Okuma yalnız
salt okunur kullanıcıyla (`/prod-logs`).

**Uygulama güvenliği**: roller ve izinler 7.5'te; oturum kuralları 1.4'te; iki adımlı doğrulama 7.1'de. Hız sınırları: giriş
dakikada 10, ikinci adım/şifre değişikliği dakikada 10, genel ağ başına dakikada 1800, ürün görseli içeriği için (webhook çağrıları da ayrı sayılır) ayrıca ağ başına
dakikada 6000 (`RateLimitPolicies.cs` › `DefaultPerNetworkPerMinute`, `DefaultMediaPerNetworkPerMinute`). Bir ağdan bir hesaba 5 yanlış → o ağ o
hesap için 15 dk durur, her yeni blokta iki katı, en çok 1 gün; hesaba toplam olarak 15 dk'da 30 yanlış gelirse hesap "saldırı altında" sayılır; o sırada
yalnız daha önce o hesaba tam girmiş (30 gün) ağlar, hiç hata yapmamış ağlar ve açık oturumlar yine deneyebilir
(`SignInThrottle.cs` › `SignInThrottle`).

**CrowdSec** (saldırı engelleyici): sunucuda SSH ve Caddy günlüklerini izler. **21 Aralık 2026'dan beri yürürlükte** (sahibin
isteğiyle `install-crowdsec.sh --enforce`; `/prod-logs host`: `global simulation: disabled`): kararlar IP'yi engeller, topluluk blok
listesi açıktır. Sahibin IP'si dinamiktir (ev ve mobil hat), bu yüzden izin listesi **IP'ye göre değil, isteğin şekline göre**
kurulur: **panel beyaz listesi** (`ravencia/panel-whitelist`, ayrıştırıcı) panelin kendi API okumalarını, SignalR'ı, derlenmiş
dosyalarını, simgelerini ve sayfa adreslerini HTTP senaryolarından düşürür; yalnız `Cookie` taşıyan ve sunucudan 2xx/304 (ya da API'nin
problem+json "kayıt yok" 404'ünü) alan tarayıcı benzeri istek düşer. User-Agent'ı boş olan ya da bilinen tarayıcı/kütüphane (sqlmap,
nikto, nmap, masscan, zgrab, nuclei, python-requests, curl, Go istemcisi…) olan istek, `.env`, `.git`, `*.php`, `/wp-*` gibi tarama
yolları ve API'ye her `POST`/`PUT`/`DELETE` görünür kalır. Pazaryerlerinin çerezsiz görsel çekimleri ayrı bir beyaz listeyle düşer
(`deploy/crowdsec/ravencia-marketplace-pictures-whitelist.yaml`). Kurallar: `deploy/crowdsec/ravencia-panel-whitelist.yaml`,
`deploy/scripts/install-crowdsec.sh`; çevrimdışı test `tests/ops/test-crowdsec-whitelist.sh`. Betiği deploy çalıştırmaz, kurmak ve
güncellemek **sahibin adımıdır**; geri dönüş `install-crowdsec.sh --simulate` (uyarı kaydeder, engellemez), yanlış ban
`sudo cscli decisions delete --ip <IP>` (`docs/CI-CD-DEPLOY.md` › "CrowdSec").

## 6.9 Dosyalar ve saatlik kalıntı temizliği
_Son doğrulama: 9 Aralık 2026._

- Yüklenen dosyalar (ürün görselleri, fatura belgeleri, etiketler) hesap klasöründe tutulur; klasör dışına çıkan yol
  reddedilir (`PrivateFileStorage.cs` › `Resolve`).
- **Saatlik kalıntı temizliği** (API, açılıştan 2 dk sonra ve saatte bir; `PurgedFileRetentionService.cs` › `PurgedFileRetentionService`); her adım
  ayrı çalışır, biri düşerse diğerleri sürer:
  1. **Sahipsiz dosyalar**: bilinen türden, 24 saatten eski ve hiçbir kaydın göstermediği dosya silinmek üzere işaretlenir
     (`FileAssetReferences.cs` › `OrphanAge`, `MarkOrphansAsync`).
  2. **Silinmek üzere işaretli dosyalar** diskten ve satırıyla birlikte kaldırılır; 15 dk güvenlik payı, turda en çok 200 dosya silinir ve en çok 4 sayfa (800 dosya) okunur; silmeden
     önce başka sahibi olup olmadığı yeniden denetlenir (`PurgedFileRetention.cs` › `Grace`, `SweepAsync`). Satır ancak dosyanın diskte
     kalmadığı kesinleşince kapanır (`PrivateFileStorage.cs` › `DeleteAsync`): silinemeyen dosyanın (izin ya da disk hatası, okunamayan ya da
     yerinde olmayan hesap klasörü: dosyaları geri yüklenmemiş boş bir birim dosyanın silindiğini göstermez) satırı işaretlendiği tarihle kalır ve
     yeniden denenir (aynı turda ikinci kez sorulmaz); tur onu atlayıp ötekileri silmeye devam eder. Önce en uzun bekleyenler okunur, turun
     son sayfası kalanlardan rastgele seçilir: silinemeyen dosya ne kadar çok olursa olsun arkadaki dosyalara da sıra gelir (`PagesPerPass`). Günlüğe dosyanın yolu (turda en çok 20 dosya) ve toplam satırı
     yazılır; en eskisi 3 günü geçtiyse toplam satırı hata düzeyindedir ve İşlem Takibi › Sorunlar'da hesap başına tek bir `STORED_FILE_DELETE_STUCK` kaydı
     açılır; 3 günden uzun süredir silinemeyen dosya kalmayınca kayıt kendiliğinden kapanır (`StuckFileIssue.cs` › `Age`, `ReviewAsync`).
     Hesap klasörünün dışını gösteren yol hiç silinmez, satırı, yolu günlüğe yazılarak kapanır.
  3. **Değiştirilmiş eski anahtarlar** silinir.
  4. **Silinmiş bağlantıların** kalan ayarları ve satırı kaldırılır (2.7).
  5. **Tamamlanmamış yüklemeler**: bir günden eski geçici (`.staged`) dosyalardan satırı kayıtlı olanın adı düzeltilir, kaydı olmayan silinir (`PrivateFileStorage.cs` › `StagedMaximumAge`).
  6. **Görsel arşivinin sahipsiz kopyaları**: satırı silinmiş görsellerin arşiv kopyaları kaldırılır (saatte en çok 20.000 kayıt). Kayıt ancak dosyası silinince
     kalkar: diskin silmediği dosyanın kaydı kalır (`DELETE_REFUSED`), günlüğe yazılır, her turda bir kez, hiç reddedilmemişlerden sonra denenir
     ve 3 günü geçince 2. maddedeki sorun kaydını açar (`ProductMediaArchiveService.cs` › `RemoveOrphansAsync`).
  - Tur bir anda yalnız bir API kopyasında koşar: yayında eski ve yeni kopya bir süre yan yana çalışır, kilidi (`RVLEFTOV`) dolu bulan kopya o
    turu atlar (`SingleCopyWork.cs` › `LeftoverSweep`).
- Worker'ın saatlik iş temizliği **bildirim merkezinin** 7 günden eski satırlarını da siler (`JobRetentionService.cs` › `PurgePanelNotificationsAsync`; `WorkerUpkeepLoops.cs` › `RunJobRetentionAsync`; `PanelNotificationPolicy.Retention`; 6.10). Bildirimin telefona gönderim kayıtları (`ops.push_claims`, `ops.push_deliveries`) da onunla birlikte gider.
- Silinen ürünlerin görselleri ve beden tabloları, Tam Sıfırlama ve panel sıfırlamasının bıraktığı dosyalar da bu yolla gider.

## 6.10 İşlem Takibi sayfası
_Son doğrulama: 9 Aralık 2026._

- Ana sekmeler: **İşler**, **Loglar**, **Sorunlar**, **API Sağlık**, **Pazaryeri Karşılaştırması** (yalnız Sahip ve Yönetici görür),
  **Bildirimler** (`operations/pages.tsx` › `mainTab`).
- **Zamanlanmış Stok ve Fiyat Kontrolü'nün işleri** (turlar ve partiler) çalışmanın kendi kimliğini taşır: iş ayrıntısı yalnız o çalışmanın
  işlerini sayar, öteki kontrollerin işlerini okumaz (`FullStockReconcileContracts.cs` › `RunCorrelation`; `JobDetailReader.cs` › `DetailAsync`).
- İş ayrıntısındaki **Tarama Türü**, iki stok ve fiyat işini ayırır: Stok ve Fiyat Kontrolü'nün işinde "Stok ve fiyat kontrolü turu", 15 dakikada
  bir gitmemiş değerleri gönderen işte "Bekleyen stok ve fiyat gönderimi" yazar (`JobDetailReader.cs` › `ScanAsync`).
- **Pazaryeri Karşılaştırması** her pazaryeri için bir kart gösterir: en yeni sonuç kartta, öncekiler Geçmiş'te, sayfa başına 25 sonuç. Geçmiş'te sizin
  başlattığınız sonuçların saklananları (son 5, en çok 30 günlük; `MarketplaceComparisonRetention.cs` › `Settings`) ve Stok ve Fiyat
  Kontrolü'nün son 7 gündeki okumaları vardır: gece okuması, kanıt okuması ve saatlik okumalar; bir de eksik teklifler açılmadan önceki fiyat okuması (`MarketplaceComparisonService.cs` › `HistoryAsync`).
- **İşler kategori sekmeleri** (`job-categories.ts` › `jobCategoryTabs`): Tüm İşlemler; Sipariş/Kargo (sipariş, paket, kargo, etiket,
  webhook; fatura işleri hariç); Fiyat/Stok; Ürün/Yayın (ürün, katalog, içe aktarma, yayın; görsel arşivi de burada);
  Katalog Listeleri (kategori, marka ve özellik listeleri); Müşteri Soruları; Faturalar (fatura, E-Faturam; paket fatura kontrolü ve
  Fatura Süresi Taraması da); Finans ve Hakediş; İadeler; Sistem (test, yetki kontrolü, sıfırlama — Ayarlar › Veri'nin `PANEL_FACTORY_RESET` işi de
  burada, "Panel Verisi Sıfırlama" adıyla — ve gönderim sonucu doğrulama).
- Süzgeçler: **Zaman Aralığı**, **Yön** (Okuma / Yazma / Bildirim / Panel İçi), durum çipleri ve ayrıntılı **Durum** (6.3).
  Boş listenin **Temizle**'si durum çiplerini ve Görülenleri Gizle'yi de kaldırır. Filtreler ve sayfa adreste tutulur; geri tuşu ve paylaşılan bağlantı aynı görünümü açar (`jobs-url-state.ts` › `JobsViewState`).
- **İşler listesinin yenilenmesi**: liste 30 sn'de bir ve iş duyurularında yenilenir (olağan ilerlemede en çok 15 sn'de bir; duran, iptal edilen ya da birinin
  yeniden denediği iş öteki sekme ve cihazlarda da hemen görünür: `JobStateMachine.cs` › `RetriedOperation`). Daha eski sayfalar okunduysa yalnız ilk sayfa yeniden okunur;
  yeni gelen işlerin ilk sayfadan aşağı ittiği satırlar listede kalır, arada bir sayfadan çok iş geldiyse eski sayfalar baştan okunur
  (`job-list-query.ts` › `withFreshFirstPage`).
- **Sorunlar satırının metni** (sahip kararı 22 Ara 2026): bir satır iki kısa cümledir: ne oldu (kaç varyant, ortak neden bir kez),
  altında ne yapılacağı ya da "Varyant varyant nedenler İşi Aç'ta." Varyantlar nedenlerine göre gruplanır, en çok iki neden ve
  üç örnek stok kodu yazılır; her varyantın kendi nedeni iş ayrıntısında kalır. Reddedilen ürün gönderimi satırı okunurken
  işin kayıtlı varyant sonuçlarından kurulur, bu yüzden eski açık satırlar da kısa okunur; saklı metin değiştirilmez
  (`VariantIssueText.cs` › `VariantIssueText`, `RefusedSendRows.cs` › `ReadAsync`).
- **Aynı ürünün bedenleri tek satırdır** (sahip kararı, 24 Ara 2026): aynı mağazada, aynı renk kartının aynı hatası
  "Ürün adı, MZ048, Siyah, 3 beden" diye bir satırda toplanır (model kodu, adda ya da stok kodunda zaten yazmıyorsa); Diğer'deki fiyat-stok reddi, boş Web Color, panelde olmayan özellik değeri ve PttAVM varyant kayıtları da
  (varyantı kaydın anahtarından bulunur, `OtherIssueVariants.cs` › `ReadAsync`); **Bedenleri Göster** her bedeni kendi düğmeleriyle açar; göz düğmesi satırdaki bütün bedenleri Görüldü yapar (Diğer'de göz düğmesi yoktur).
  Kayıtlar beden başına kalır; Açık, Görülenler ve menü sayıları bu satırları sayar: metni ya da durumu (Açık, Yeniden Açıldı) ayrı olan bedenler listede de sayıda da ayrıdır (`OperationalProblemService.cs` › `CountsAsync`), Açık ve Görülenler'de sayfa da 50 satırdır, bir ürünün bedenleri iki sayfaya bölünmez (`OperationalProblemService.cs` › `PageAsync`). Geçmiş ve Diğer kayıtları sayar ve sayfalar; orada 50 kayıtlık sayfa sınırında bölünen ürün iki satır olur (`problem-groups.ts` › `groupProblems`).
- **Sorunlar listesi** açık dururken menüdeki sayı gibi 60 sn'de bir ve sekmeye dönünce yenilenir (`ProblemsView.tsx` › `ProblemsList`).
- **Başka Ekranda Bekleyenler** (`ProblemsElsewhere.tsx`; `GET /api/v1/operational-issues/elsewhere`): Sorunlar listesinin üstünde, başka ekranda çözülen işler: reddedilen fiyat ve stok, stok farkı, faturada sorun. Mağaza ve tür başına bir satırdır,
  **Aç** o listeye götürür (`ShopWork.cs`). Yalnız mağazanın kendi panelindedir; Admin Paneli'nin **Dikkat İsteyenler**'i bunları yazmaz (7.5).
  Reddedilen fiyat ve stok, son 14 günde reddedilip aynı değeri sonradan kabul edilmemiş bedenlerdir; gönderimi İşlem Takibi'nde görüldü işaretliyse, panelin artık gönderim yapmadığı ilanınsa (`ListingSendHold.cs`) ya da istenen değer pazaryerinde zaten duruyorsa yazılmaz (`PriceStockRefusals.cs` › `StandingAsync`).
  Stok farkı, son 14 gündeki son tam Pazaryeri Karşılaştırması'nın okuduğu ve o zamandan beri gönderilmemiş farktır. Faturada sorun, Faturalar'ın kendi okumasıdır (`InvoiceWorkspaceReader.OpenProblemsAsync`): faturası gerekmeyen ve iptal edilen siparişinki sayılmaz. Bunlar sorun kaydı değildir: Sorunlar'ın sayısına ve zile girmez; bekleyen yoksa bölüm görünmez.
- **Sorunlar'da işlemler**: "Eşleştirmeyi Kaldır"ın **Geri Al** düğmesi geri alma tamamlanana kadar durur; liste üstündeki hata satırı yalnız son
  işlemi anlatır (`ProblemsView.tsx` › `useProblemActions`).
- **Yeniden Gönderilemeyen Fatura** (Sorunlar türü): değişimle kapanan Hepsiburada iadesinde mevcut fatura linki yeniden gönderilemedi: Hepsiburada
  reddetti, sonuç alınamadı ya da paket bilinmiyor (4.3). Fatura iletme anahtarının kapalı olması bu türe girmez, sayılmaz, zil çalmaz.
  İade başına bir kayıttır, sayılır, mağazası ve sipariş numarası yazar; elle "Çözüldü" yapılmaz; artık gerekmiyorsa Görüldü işareti sayaçtan çıkarır.
  Aynı duran işin kendi iş kaydı fatura işi olduğu için Sorunlar'da listelenmez ve sayılmaz (`OperationalProblemService.cs` › `OperationalProblems`). Zil fatura bildirimleri arasında bir kez çalar: Hepsiburada reddettiyse ya da denemeler
  bittiyse hata, paket bilinmediği için gönderilmediyse uyarı. Yazılamayan bildirim sonraki okumada ya da denemede çalar. Bildirim açıkken aynı
  duruş için ayrıca iş uyarısı gelmez
  (`ExchangeInvoiceResendNoticeTexts.cs` › `ExchangeInvoiceResendNoticeTexts`; `JobFailureAlerts.cs` › `RaiseAsync`).
- **Stok** (Sorunlar türü): stok yetmediği için siparişi stoktan düşülemeyen model; model başına bir kayıt, sayılır, zilde bir kez çalar (4.5).
  Satırda model kodu ve ne yapılacağı yazar, düğmesi yalnız Görüldü'dür (`StockShortfallNotices.cs` › `OpenByModelAsync`).
- **Eşleşmeyen Satış** (Sorunlar türü): kodu panelde bulunmadığı için stoktan düşülmeyen satış; mağazanın her kodu için bir kayıt, sayılır (4.5).
  Düğmesi yalnız Görüldü'dür (`UnmatchedOrderLineNotices.cs` › `RecordAsync`).
- **Sorunlar'da "Diğer"**: türü olmayan eski kayıtlar. Pazaryeri süzgeci ve mağaza penceresi bunları kaydın anahtarında adı geçen
  mağazayla bulur, satırda da o mağaza yazar; anahtarı mağaza söylemeyen kayıt yalnız süzgeçsiz listede, mağazasız görünür
  (`OtherIssueConnections.cs` › `OtherIssueConnections`). Kontrolün "N ürün pazaryerinde bulunamadı" özeti burada listelenmez:
  bulunamayan her varyantın kendi "Bulunamayan İlan" kaydı vardır (`OperationalProblemService.cs` › `Others`).
- **Eşleşmeyen Ürün (Bilgi)**: pazaryerinde olup panelde karşılığı bulunmayan ilanlar (3. bölüm, Ürün Eşleme). Yalnız Tür süzgecinde seçilince listelenir:
  Tüm Türler'de ve Diğer'de görünmez, hiçbir sayaca girmez, Görüldü işareti almaz (`UnmatchedListings.cs` › `Records`).
- **Görüldü** (sahip kararı 1 Ara 2026, 21 Ara 2026'da yenilendi): Engellendi, İnceleme Bekliyor ya da Deneme Limiti Doldu
  durumundaki bir iş, satırdaki göz düğmesiyle (model satırında o modelin görülmemiş bütün hatalarıyla birlikte) ya da iş
  ayrıntısından görüldü işaretlenir. İş değişmez, yeniden denenmez ve listede kalır; yalnız Hata sayısından, Genel Bakış'ın
  Entegrasyon Durumu'ndan ve zildeki iş uyarısından çıkar. Sonradan yeniden başarısız olan işin işareti geçersizleşir.
  Yalnız Sahip ve Yönetici işaretler (`JobAckControl.tsx` › `JobAckControl`; uçlar `JobEndpoints.cs` › `/acknowledgements`).
  - İşaret anında görünür: satır sönük tona geçer, durumun yanında **Geri Al** düğmesi, altında "Görüldü, 21.12 03:59, kişi"
    satırı çıkar; Hata sayısı ve yanındaki "(N görüldü)" sunucunun cevabını beklemeden değişir. Bir bildirim ne olduğunu
    söyler ve kendi **Geri Al** düğmesini taşır (`use-job-acknowledgement.tsx` › `useJobAcknowledgement`).
  - **Tümü Görüldü N**: listenin süzgeçlerindeki (zaman aralığı, platform, kategori ve yön, durum çipi ya da ayrıntılı Durum)
    bütün görülmemiş hataları, onay sorduktan sonra sunucuda 500'erli partilerle işaretler, bir basışta en çok 5.000; bildirim
    kaç hatanın işaretlendiğini söyler. N, Hata sayısıyla aynı sayımdan gelir. Arama kutusu doluyken düğme çıkmaz, çünkü arama
    yalnız tarayıcıdaki listeyi süzer (`JobAcknowledgements.cs` › `MarkMatchingAsync`; uç `JobEndpoints.cs` › `/acknowledgements/matching`).
  - **Görülenleri Gizle**: görüldü işaretli hataları listeden çıkarır. Süzme sunucudadır (`/jobs/page` üzerinde `hideSeen=true`,
    `JobOperationsService.cs` › `FilteredJobs`), seçim adreste `?gorulen=gizle` olarak kalır; varsayılan kapalıdır, her şey listelenir.
    Hata sayısı değişmez, sayfa altındaki toplam görülenleri saymaz. Model satırı, görülmemiş bir işi oldukça bütün kartlarıyla kalır.
- **Loglar**: **Ürün Hareketleri** (stok, fiyat, durum, iade hareketleri; 3.14) ve **Pazaryeri Gönderimleri** (pazaryerine
  gönderilen fiyat ve stok satırları) (`OperationLogs.tsx` › `views`). Sorun satırındaki **Aç** (adreste `ret` ve `magaza`) kaydın yalnız o mağazanın hâlâ geçerli retlerini, beden başına bir satır gösterir
  (`PriceStockRefusals.cs` › `StandingAsync`); **Tümünü Göster** bütün kaydı açar.
- Bazı düğmeler yalnız Sahip ve Yönetici'ye açılır (`operations/pages.tsx` › `elevated`).
- **Pazaryeri Karşılaştırması**'nın Farklı Alanlar sütunu fiyat, adet, KDV ve desiyi sayı biçiminde, barkod, stok kodu ve adı yazıldığı gibi
  gösterir (`marketplace-comparison.ts` › `cellText`). Durdur isteği hata alırsa düğme yeniden açılır ve yeni bir istek gönderir.
- **Kuyruk ve Kota** (Admin Paneli › Sunucu, yalnız kurulumun yöneticisi; 7.5; salt okunur, 30 sn'de bir yenilenir): bütün firmaların işlerini birlikte sayar; worker şeritlerinin doluluğu (çalışan iş / yuva,
  yuvayı bekleyen; kendi firmasının iş sınırını bekleyen iş yuva beklemez, sayılmaz), yeni siparişin panele düşme süresi (bildirimsizde hedef 3 dakika; paketi siparişi daha seyrek okutan mağazada
  aradaki fark eklenir; `OrderLatencyAsync`), seçilen pencerenin işleri duruma ve iş tipine göre (pencere her okumada şu andan geriye sayılır), her mağazanın pazaryeri kotasının son saatteki kullanımı
  Kota ve hata satırları firmanın adını taşır; başka bir firmanın hata veren işi açılamaz, yalnız
  bilinen nedeni yazar (`QueueQuotaView.tsx` › `QueueQuotaView`; uçlar `/api/v1/platform/queue/{lanes,types,types/failures,states,quota,order-latency}`:
  `PlatformQueueEndpoints.cs`). Yazılıp testi geçmemiş bir satıcı numarasının istekleri gösterilmez: numara herkese açıktır, başkasının olabilir.
- **Şerit modeli ve dağıtıcı** (Kuyruk Faz 2, 27 Kas 2026; `Worker:LaneModel`; geçiş, doğrulama sorguları ve geri dönüş
  eşikleri `docs/RUNBOOK-KUYRUK-DAGITICI.md`, geri dönüşün yayını `docs/RUNBOOK-GERI-ALMA.md` 2b). Çalışan model
  28 Kas 2026'dan beri `dispatcher`'dır; geri dönüş `flexible` (önceki 11 şerit, 20 slot tek havuz). Dağıtıcıyla:
  - **Şeritler iş türüne göre**, her iş tek bir şeride düşer (`DispatcherLanes.LaneFor`); slotlar toplam 20
    (`Worker:Dispatcher:Reserved:<şerit>`, `Share:<şerit>`):

    | Şerit | Ne taşır | Ayrılmış / asgari | Pay | Neden |
    |---|---|---|---|---|
    | Kullanıcı | Panelden tek tek başlatılan işler (öncelik -3 ve altı): paket, iade, etiket, elle sipariş yenileme, fatura kesme ve iletme | 2 | 0 | Kullanıcı bekler (hedef 5 sn); iki slot pay değil garanti |
    | Webhook | Pazaryeri bildirimleri (öncelik 0 ve üstü) | 1 | 0 | Kısa işler; kendi slotu hiç dolmaz, hedef 5 sn |
    | Pazaryerine Yazma | Yazmalar (öncelik 0 ve üstü); öncelik -3 olsa da fiyat-stok gönderimi (toplu fiyat yayınında ürün başına bir iş) ve otomatik geri okumalar (`INVOICE_RECONCILE`, `*ORDER_INVOICE_RECONCILIATION`, `EXTERNAL_EFFECT_RECONCILE`) | 1 | 1 | Bir yazma okumaların arkasında beklememeli; yüzlerce fiyat işi Kullanıcı slotunu tutmasın |
    | Elle Başlatılan Okuma | Diğer kısa okumalar (öncelik 0-2), öteki firmaların müşteri soruları (`JobPriorityPolicy.ForRead`) | 0 | 0 | Az ve kısa; boş ortak slotu kullanır |
    | Sipariş Okuma | Bütün pazaryerlerinin yeni sipariş ve kurtarma okumaları | 3 asgari | 0 | Siparişler en önce okunur; asgari hiç ödünç verilmez |
    | Durum Taraması | Açık sipariş durumları | 2 asgari | 0 | Sipariş okumasıyla aynı kilit grubu; 3 asgari iadeyi yavaşlatıyordu (replay) |
    | İade | Yeni iade ve iade durumu okumaları | 0 | 2 | |
    | Toplu İşler | Toplu fatura, toplu ürün güncelleme ve yayın (öncelik -2), panel ve bağlantı sıfırlaması (`PANEL_FACTORY_RESET`, `CONNECTION_FULL_RESET`, öncelik -3) | 0 | 2 | Yüzlerce iş ya da uzun bir sıfırlama tek kullanıcı işinin önüne geçmesin |
    | Katalog | Ürün çekme, yapı aktarımı, yayın doğrulaması | 0 | 2 | |
    | Arka Plan | Uzlaştırma, kurulumun kendi mağazalarının soruları, finans, liste ve diğer zamanlanmış okumalar (öncelik 3 ve üstü) | 0 | 2 | |
    | İlk Çekim | Yeni mağazanın ilk çekimi (öncelik -1) | 0 | 2 | |

    Ayrılmış 4 + asgari 5 = 9 slot başka şeride hiç verilmez; kalan 11 ortak slottan her şerit işi varken payı kadarını önce
    alır, boşken başkası kullanır. Kullanıcı'nın ikinci ayrılmış slotu ortak slotlardan geldi (ikinci doğruluk incelemesi):
    boşta beklediği için açılış dalgasında durum taraması p95 44 → 63 sn (hedef 300 sn), iade p95 62 → 70 sn olur. Slotu
    Pazaryerine Yazma'nın ayrılmışından almak bunu geri getiriyordu ama o zaman yazmalar uzun arka plan okumalarının
    arkasında ~15 dk bekledi (replay); yazmanın garantisi seçildi. Şerit eşlemesi yalnız dağıtıcınındır: işlerin öncelik değerleri değişmez, `flexible` ve
    `legacy` modellerinde öncelik -3'ün hepsi yine kullanıcı şeridindedir (ikinci doğruluk incelemesi, 28 Kas).
  - **Karar tek yerde** (`DispatcherCore.Decide`, saf ve deterministik). Boş slot sırayla: ayrılmış/asgarisinin altındaki
    şeride; sonra payının altındaki şeride; sonra payının ötesindeki kısa iş şeridine (Kullanıcı, Webhook, Yazma, Elle
    Başlatılan Okuma, Sipariş, Durum, İade); en son toplu ve uzun şeritlere (Toplu İşler, Katalog, Arka Plan, İlk Çekim).
    Aynı basamakta payının en az ötesinde çalışan şerit, eşitse tablo sırası. İşi ve yeri varken 20 kiralama boyunca
    atlanan şerit sıradaki kiralamayı alır, ondan sonraki kiralama yine bu sırayla verilir (`DispatcherCore.Next`,
    `DefaultPatience`): binlerce çok kısa fiyat-stok gönderimi iade, soru ve fatura okumalarını bekletemez. Ayrılmış slot
    yine ödünç verilmez, payını aşan toplu iş yine en son gelir; payını aşan kısa iş ise atlanınca, başka bir şerit payının
    altındayken de sıra alabilir. Güvenlik sayımı sonuncusunun üstünden 20 sn geçince kiralamaların önüne geçer; hata
    verdiyse bunu ancak bir dakika sonra yeniden yapar. `LaneDispatcher` tek döngüdür ve **işleri tek tek kiralar**; hangi işin kiralanacağı yine `JobLeaseService`'tedir (öncelik, mağazalar arası 15 dk öne alma, kilit
    grupları, kota geri çekilmesi ve bekletmesi, pazaryeri sınırları, mağaza sınırı).
  - **Mağaza sınırı** (`ConnectionCap` 3, `CappedLanes` = Katalog, Arka Plan, İlk Çekim): bir mağazanın bu üç şeritteki işleri
    **birlikte** sayılır; mağaza aynı anda en çok 3 yığın işi çalıştırır. Sipariş, durum, iade, webhook, yazma, toplu ve
    kullanıcı işleri sınıra girmez ve sayılmaz. Varsayılan ikinci incelemeden (28 Kas) beri 3: replay'in ölçtüğü her hücrede
    2'den iyi (bir mağazanın 50 işlik selinde arka plan p95 444 → 210 sn, sipariş okuması maks 35 → 12 sn; Tüm Ürünleri Çek'te
    sipariş okuması p95 9,6 → 8,2 sn; iki 8,5 dk'lık referans okuması varken mağazanın uzlaştırmaları ~500 → ~15 sn). Bedeli
    kalır: iki yeni mağazanın altı ilk çekim işi üçer üçer çalışır, sonuncusu ~11 dk sonra başlar (bugün ~3 dk, sınır 2'de ~21
    dk). Sınırı bütün şeritlere yaymak sipariş okumasını bozar (Tüm Ürünleri Çek'te p95 ~1,7 → 21 sn).
    `Worker:Dispatcher:ConnectionCap` ile değiştirilebilir.
  - **Erteleme** (`DeferStatusScans`, varsayılan açık): mağazanın aynı kilit grubunda **şu an kiralanabilecek bir yeni sipariş
    okuması** (`*_ORDER_SYNC`, öncelik 0-2: kota bekletmesinin hiç tutmadığı aralık; vadesi gelmiş, geri çekilmede değil,
    mağaza sınırında değil) varken durum taraması ve arka plan işi (örneğin `ORDER_RECONCILIATION`) kiralanmaz; önce siparişler
    okunur. Kurtarma okuması (`*_ORDER_RECOVERY_SYNC`, öncelik 6, 15 dk'ya kadar kota bekletmesinde kalabilir) ve ilk çekimin
    sipariş okuması (`*_ORDER_RECOVERY_SYNC`, önceliği ne olursa olsun) erteletmez. Kira ve sayım aynı koşulu aynı parametrelerle uygular (`JobDeferral`). Sipariş
    okuması geldiğinde zaten çalışan bir uzlaştırmayı bekler.
  - **İşi nereden öğrenir**: NOTIFY yükü `job:<tip>:<öncelik>` o şeridi hazır yapar; vadesi gelen iş (due-time wake) ve kota
    bekletmesinin bitişi de öyle. Kira boş dönerse tek bir "sayım" sorgusu her koşulabilir işi mağazasıyla ve onu tutan
    mağazayla (`HeldBy`: o mağazanın aynı kilit grubundaki çalışan işi, mağaza sınırı, öndeki sipariş okuması ya da dolu bir
    bölme sınıfının işini çalıştıran mağaza) listeler. Yalnız bir mağazaca tutulan şerit o mağazanın bir işi bitince yeniden
    dener; nedeni adlandırılamayan şerit en çok saniyede bir denenir (bir iş bitişi her engelli şeridi sorgulatmaz); boş
    şerit bildirim gelene kadar sorgulanmaz. Bildirim kaybolsa bile sayım her 15 sn'de (`SafetyTickSeconds`), Kullanıcı,
    Webhook ya da Yazma bekliyorken her 5 sn'de bir okunur. Boşta işçi saniyede ~0,09 sorgu yapar (esnek modelde ~1,5).
  - **Hatalar**: kira ya da sayım 10 sn'de dönmezse iptal edilir (`LeaseTimeoutSeconds`) ve şerit 1, 2, 4 ... 15 sn bekler.
    Zaman aşımı yalnız iş satırı kilitlenene kadar geçerlidir: satır kilitlendikten sonra kira kaydı ve COMMIT iptal edilmeden
    tamamlanır (`JobAttemptStart.FinishOnceLocked`), yani iş yarım kirada kalıp reaper'ı beklemez ve bir deneme hakkı yanmaz.
    Döngünün bir turu hata verirse günlüğe (her hata türü dakikada bir kez) yazılır, 1 sn sonra döngü sürer. Worker'ın sağlık
    dosyası son başarılı dağıtıcı turunu izler; tur durursa watchdog worker'ı yeniden başlatır. `SafetyTickSeconds`,
    `Worker:HealthStaleAfterSeconds` değerinden kısa değilse açılışta uyarı yazılır ve sayım aralığı onun üçte birine indirilir
    (boştaki worker boşuna yeniden başlatılmasın). Kapanışta çalışan işler
    bitirilir (yazma işi tamamlanır, okuma kuyruğa geri verilir), sonra döngü durur.
  - Ölçüm: denemenin `Lane` sütunu yeni şerit adını (`kullanici`, `siparis-okuma` ...), `Borrowed` "şeridin kendi payının
    (ayrılmış + pay) dışında çalıştı" bilgisini yazar. `WaitSlotMs` dağıtıcıda slot için beklemedir: bütün bekleme eksi kilit,
    geri çekilme ve kota bekletmesi (sayım ve kira gecikmeleri, engelli şeridin yeniden deneme aralığı dahil). İki worker kopyası çalışırken aynı mağazanın öteki kopyada süren işini beklemek de kilittir: işin kirasından
    sonra veritabanındaki denemelerden okunur ve `WaitSlotMs`'ten `WaitLockMs`'e geçer (`OtherCopyLockWaits.cs` › `ApplyAsync`;
    1 saniyeden kısa beklemeler hariç). Öteki kopyanın yarıda bırakıp kuyruğa geri verdiği çalışmanın ne zaman başladığı bilinmez:
    o çalışmanın bittiği ana kadarki bekleme "Boş slot yok" sayılmaz, "Nedeni bilinmeyen" altında görünür. İşin kendisi öteki
    kopyada kota için bekletildiyse bekletmenin sonuna kadarki süre de öyledir.
  - Kanıt: `QueueReplayTests` iki modeli aynı sahte saat ve kira modeliyle oynatır (5 tohum, ortanca ve en düşük-en yüksek
    bant; canlı 27 Kas 13:33-19:43 penceresi esnek modelde canlının p95 ve maksına tolerans içinde oturur).
- **Bildirimler** (bildirim merkezi; sahip kararı, 13 Kas 2026): zilin gösterdiği **her bildirim** sunucuda **7 gün** saklanır;
  zilden temizlenenler "Zilden Kaldırıldı" etiketiyle, hesap geneli uyarılar "Herkese" etiketiyle kalır. Yeniden eskiye, sayfada
  50 kayıt; kategori, önem, tarih, durum (Okunmuş/Okunmamış) ve arama süzgeçleri vardır; ilk sayfa 30 sn'de bir yenilenir.
  Arka plan uyarıları (süresi dolan ürün onayı, duran Google Drive yedeği) 5 dk'da bir ve panele dönünce okunur, iş duyuruları bu okumayı
  tetiklemez (`realtime-query-keys.ts` › `skipsRealtimeRefetch`). Okundu işareti kaydedilemezse liste üstünde yazar, bildirim zilde de okunmamış kalır. Salt Okunur dahil her rol bildirimleri okur; yazma ve okundu işaretleme çalışan rollerindir. 7 günü geçen satırı Worker'ın
  saatlik temizliği siler (`NotificationCenter.tsx` › `NotificationCenter`; `NotificationEndpoints.cs` › `MapNotificationEndpoints`; `PanelNotificationContracts.cs` › `PanelNotificationPolicy`;
  `JobRetentionService.cs` › `PurgePanelNotificationsAsync`; `RoleAuthorizationMiddleware.cs` › `WorkingRoles`).
- **Telefon bildirimleri** (iOS uygulaması; `PushSender.cs` › `RunPassAsync`, `WorkerUpkeepLoops.cs` › `RunPushNotificationsAsync`): zamanlayıcı
  lideri 15 sn'de bir sunucunun yeni bildirimlerini Apple'ın bildirim servisine (APNs) gönderir.
  - Hangileri: yeni sipariş, iptal edilen sipariş, işlem hatası, fatura hatası, Günlük Stok ve Fiyat Özeti, okunamayan sipariş, yalnız kurulumun yöneticisine Admin Paneli'nin hata düzeyindeki bildirimleri (Admin Paneli › Bildirimler'de **Acil Olanlar Telefonuma da Gelsin**; 7.5; kilit ekranında firma adı yazmaz) (`PushContracts.cs` › `PushKinds`). İşlem ve
    fatura bildirimlerinden yalnız hata düzeyinde olanlar ve zilde uyarı olan **Fatura Sonucu Belirsiz** gider (telefonda da bu adla; "Fatura
    Hataları" anahtarına bağlıdır). Bir günde 30 işlem bildiriminden (faturada 10) sonrası zilde iki özette sayılır: duran işler "Başka
    İşler de Durdu", yalnız bekleyenler "Başka İşler de Bekliyor"; faturada ve Sorunlar'da da böyle. Duranların özeti telefona bir kez gider,
    sonradan büyürse yeniden çaldırmaz; bekleyenlerin özeti yalnız zildedir (`JobFailureAlertContracts.cs` › `SummaryKey`,
    `OperationalIssueAlerts.cs` › `SummaryKey`). Okunamayan sipariş yalnız Sahip ve Yönetici'ye. Tarayıcının yazdığı bildirimler gitmez.
  - Kime: bildirimin hesabına kayıtlı, bildirimden önce kaydolmuş telefonlara; kişinin üyeliği ve hesabı etkin, o tür açık olmalı, telefonun
    oturumu kapatılmış olmamalıdır (süresi dolan oturum engel değildir; 7.1). Bu, gönderimden hemen önce yeniden okunur.
  - Bir bildirim telefonu bir kez çaldırır: yenilenen, yeniden açılan ya da uyarıyken sonradan hataya dönen aynı bildirim tekrar gitmez.
    Gönderim sırasında worker kapanırsa o bildirim yeniden denenmez (telefona gitmeyebilir, zilde durur). İki saatten eskisi gönderilmez.
  - Yığılma: aynı mağazadan aynı türde üçten çok bildirim tek bildirim olur. Yeni siparişte ve iptalde toplam sayı yazılır ("Trendyol
    Ravencia: 200 Yeni Sipariş"). Fatura hatasında birleşen hata bildirimlerinin sayısı yazılır ("Trendyol Ravencia: 5 Fatura Hatası"; sonucu
    belirsiz olanlar sayılmaz); tek bildirimde sayı yoktur. İşlem hatası ve okunamayan siparişte sayı yazılmaz ("Trendyol Ravencia: İşlem
    Hatası"). Bir
    turda telefon başına ondan fazlası "N Yeni Bildirim" olarak bu sayfaya götürür (`PushPlan.cs` › `For`; `PushText.cs` › `Body`).
  - Yalnız bazı ürünleri iptal edilen sipariş telefonda "Kısmi İptal" diye ayrı sayılır ("Trendyol Ravencia: 2 Sipariş İptal Edildi, 1
    Kısmi İptal"; `PushText.cs` › `CountOf`; `CancelledOrderNoticePolicy`).
  - Metin tür, pazaryeri, mağaza ve (yeni siparişte, iptalde, birleşen fatura hatalarında ve günlük özette) sayıdan kurulur; mağaza yazmayan bildirim çalışma alanının adıyla başlar ("Ravencia: Dün 37 Fark Kapandı, 2 Fark Kapanmadı"); sipariş numarası ve hata metni kilit ekranına yazılmaz (`PushText.cs` › `Body`). Simgedeki
    sayı kişinin zilde okumadığı ve kaldırmadığı bildirimlerdir; okunamayan sipariş bildirimi yalnız Sahip ve Yönetici'de sayılır; kurulumun yöneticisinde kırmızı kalkanın saydıkları da eklenir (7.5). Aynı sayıyı
    `GET /api/v1/notifications/push/badge` verir (`PanelNotificationService.cs` › `UnreadInBellAsync`).
  - Apple'ın cevabı: geçersiz telefon kaydı silinir (o andan sonra yeniden kaydolduysa kalır); Apple tarafındaki hata 15 ve 30 dk, ağ hatası 1 ve
    5 dk sonra yeniden denenir, üçüncü denemede bırakılır. Anahtar reddedilirse telefonlar silinmez, reddeden Apple sunucusuna
    (üretim ya da test) gönderim bütün hesaplar için 15 dk durur, öteki sürer ve günlüğe bir hata satırı düşer (`APNs refused the push key`). Bir hesabın turu
    hata verirse öteki hesaplar aynı turda gönderilmeye devam eder.
  - Anahtar: kurulumda bir tanedir, bütün hesapların bildirimleri onunla imzalanır; panelde girilmez (`ApnsKey.cs` › `ApnsKey`; kurma,
    yenileme ve kaldırma: `docs/CI-CD-DEPLOY.md` "Telefon bildirimlerinin APNs anahtarı"). Anahtar yokken hiçbir şey gönderilmez ve hiçbir
    bildirim gönderilmiş sayılmaz; kurulunca yalnız son iki saatin, telefon kaydolduktan sonra gelmiş bildirimleri yukarıdaki yığılma
    kuralıyla gider, daha eskisi hiç gitmez. Kullanılamayan anahtar en çok 15 dakikada bir uyarı yazar.
    Döngüyü kapatan ayar: `Worker:Push:Enabled` = false (worker açılırken okunur).
- **Çalışanlar** (üst çubukta zilin yanında; sahip kararı, 20 Ara 2026: "sonuçlar bildirim kutusunda olsun, buradan
  kalksın"): yalnız **süren** işleri listeler ve sayar: toplu iade kararı ve sahibin onayladığı faturalar (arka plan işlemi) ile kişinin panelden başlattığı
  pazaryeri gönderimleri (Yayınla, Ürün Bilgilerini Güncelle, görsel gönderimi, Stok ve Fiyatı Gönder, Satışa Aç / Kapat).
  Biten iş listeden ve sayaçtan hemen kalkar, açık kartı da kapanır; liste boşsa "Çalışan İşlem Yok" yazar. Sonuç zile düşer:
  - Toplu iade kararı: sunucunun tek bitiş bildirimi (`background-run:`; başlık, kaç iadenin sonuçlandığı, hatalar, iadeler).
  - Fatura (sahip kararı, 27 Ara 2026; `InvoiceRunContracts.cs` › `InvoiceRunPolicy`; `InvoiceRuns.cs` › `SettleAsync`): "Onayla ve Faturayı Kes" (tek ya da toplu) ile Tekrar Dene ve
    Tekrar Gönder, onaydan zincirin sonuna kadar tek satırdır. Tek faturada başlık "Fatura Kesiliyor" (yalnız iletimse "Fatura İletiliyor"), sipariş numarası, pazaryeri
    ve adım yazar: Kesiliyor, E-Faturam Onayı Bekleniyor, Pazaryerine İletiliyor. Topluda "4 Fatura Kesiliyor" (içinde önceden kesilmiş, yalnız iletilecek fatura varsa
    "4 Fatura İşleniyor") ve kaçının sonuçlandığı yazar; kart açılınca faturalar görünür.
    Nerede olduğu faturanın kaydından okunur, bir işin cevabından değil: sekme kapansa, sunucu yeniden başlasa ya da iletim saatlerce yeniden denense de satır sürer.
    Pazaryerine iletilen fatura işi biter bitmez, diğer sonlar 2 dk'lık süpürmede kapanır. Hiçbir satır sonsuza kadar açık kalmaz: 3 günün sonunda, kesilmemiş ve bekleyen
    işi olmayan faturada 2 saat hareketsizlikten sonra "sonucu bilinmiyor" diye kapanır. Kayıt yazılamazsa fatura yine kesilir, yalnız satırı olmaz.
    Bitişi zile sunucu yazar, tek bildirimle: "Fatura kesildi ve Hepsiburada'ya iletildi."; topluda sayılarla (kaçı iletildi, kaçı iletilemedi, kesilmedi ya da belirsiz;
    önceden kesilmiş olup yalnız iletilenler ayrı sayılır, "kesildi" denmez).
    Topluda bildirim açılınca (zilde ve İşlem Takibi › Bildirimler'de; `InvoiceRunDetails.cs` › `ReadAsync`, web `RunResults.tsx`) faturaların hepsi pazaryeri, sipariş numarası, tutar ve
    sonucuyla listelenir: Başarısız, Kontrol Gerekli, Sürüyor, Kapanan ve Başarılı düğmeleri sayılarıyla süzer, sorunlular önce gelir, ilk 10 satırdan sonrası "Hepsini Göster" ile açılır.
    Satırda Neden, Ne Yapmalı (4.4'teki açıklamanın aynısı), Fatura No, Fatura Tarihi (faturadaki tarih; aynı gün yeniden denenen fatura ilk denemenin tarihini korur) ve Faturaya Git, İşe Git, Siparişe Git vardır; ekrandan fatura gönderilmez.
    İşe Git, İşlem Takibi'nde o işin ayrıntı penceresini (Fatura Durumu ve hatasıyla) açar; pencere kapatılmışsa aynı bağlantı yeniden açar.
    Durum bildirimin yazıldığı andan değil faturanın bugünkü kaydından okunur: işlem bittikten sonra kesilip iletilen fatura "Sonradan Çözüldü" yazar ve ilk denemenin nedenini söyler, İşe Git onu kesen işi açar. Kenara alınan
    kayıtta siparişin yerine geçen faturası (yeni taslak ya da Eski Faturayı Kullan ile dönen eski fatura) anlatılır. Kapanan: iptal edilen, çözüldü işaretlenen, yerine manuel belge eklenen ve
    siparişi bütünüyle iptal ya da iade edildiği için gerekmeyen fatura.
    İşlem kaydı silinmişse (30 gün) bildirimin kendi listesi görünür. Toplu iade kararının bildirimi aynı listeyi kullanır (İadeye Git, İşe Git).
    Başlatan ekranın "Fatura Kesildi" yazısı ekranda görünür, zile ayrıca yazılmaz. Tek faturanın sorunu fatura sorun bildiriminde (4.4) ya da
    işinin durduğu "Arka Plan İşi Durdu" bildiriminde söylendiyse ikinci kez yazılmaz; sonucu bilinmeyen fatura "kesildi" diye anlatılmaz.
  - Pazaryeri gönderimi: önce gönderimi başlatan ekranın sonucu (tarayıcı işi izler, sonucu bildirim kutusuna yazar ve
    anlattığı işleri bildirimde `settledJobIds` olarak adlandırır). Hiçbir tarayıcı anlatmadıysa (sekme ya da pencere kapandı,
    sayfa yenilendi, gönderim tarayıcının 30 dakikalık takibinden uzun sürdü) sunucu anlatır: gönderimin son işi kuyruğa
    girdikten 35 dk ve bittikten 1 dk sonra, gönderim başına tek ortak bildirim (`send-result:`). Başlık işlem ve sonuç
    ("Ürün Bilgisi Güncellemesi Kısmen Tamamlandı"), metin model ya da ürün sayısı, pazaryeri, kaç kartın gittiği ve
    gitmeyenlerin nedeni (biten Yayınla "gönderildi" diye yazılır, "yayınlandı" denmez: pazaryeri onayı sürüyor olabilir); bağlantı kartınkiyle aynı (tek model: Ürünü Aç, değilse İşlem Takibi'nde gönderimin işleri).
    Kısmen ya da hiç gitmeyen gönderim uyarı ya da hata olarak düşer; işi biten ama sonucu bilinmeyen gönderim
    "gönderildi ama sonucu bilinmiyor" diye bilgi olarak düşer, tamamlandı demez. Yeni bir güncellemenin yerini aldığı gönderim
    anlatılmaz (yenisi anlatır); otomatik gönderimler (gece, sipariş stoku, fiyat değişikliği) hiç anlatılmaz.
  (`RunningWorkButton.tsx`, `RunningWorkList.tsx`; `InvoiceRunService.cs` › `StartAsync`; `BackgroundRunService.cs` › `ActiveAsync`; `RunningSendNoticeText.cs` ›
  `RunningSendNoticePolicy`; `RunningSendNotices.cs` › `RaiseAsync`, Worker'ın 2 dk'lık etki süpürmesiyle; `notifications.ts` ›
  `settledSendJobs`.)

## 6.11 Kayıt kancaları: bir `SaveChanges` yazılan satırlardan başka ne yapar
_Son doğrulama: 21 Aralık 2026 (süre bütçeleri kalıcı değer sayıldı, ölçüm ailesi kapandı; önceki: 17 Aralık 2026, değişiklik tespiti `ChangeDetection` adımına alındı, `AppendOnlyGuard` tek geçiş, sürecin ilk kaydı bütçe uyarısı yazmaz; önceki: 10 Aralık 2026, büyük iş 7: faz F0 görünürlük; F2 iş meta verisi, F3 alıcı türü ve F4 müşteri arama adı kancaları kalktı, `AppendOnlyGuard` öne alındı; ARC-002 kapanış faz A: hata politikası tablosu, adım başına süre bütçesi ve atlama envanteri; davranış değişti: fabrikasız (elle kurulmuş) iş artık `SaveChanges`te reddedilir)._

Panelin veritabanı bağlamı (`AppDbContext`) her kayıtta, çağıranın görmediği adımlar da çalıştırır: değişen satırlardan
türetilen sütunlar, değişiklik olayları, korumalar, model bağları, zil bildirimleri. Bu adımların **tek listesi**, adları,
tetikleyen varlık türleri ve yan etkileri kodda `src/MarketplaceHub.Infrastructure/Persistence/SaveHooks.cs` › `Pipeline`'dadır;
`SaveChangesAsync` o listedeki adımları **tam bu sırayla** çağırır ve `SaveHooksArchitectureTests` listeyle yöntemin, listeyle
kancaların okuduğu varlık türlerinin ve listeyle bu tablonun uyuşmasını sabitler (yeni kanca, silinen kanca ya da değişen sıra
testi düşürür); `SaveHookScopeArchitectureTests` ayrıca gövdeleri ifade ifade okur: adımın kapsamı (`using (SaveHooks.Time(…))`)
dışında kalan çağrı, kanca olmayanların kısa listesinde değilse ve bir adımın sarmaladığı çağrı kaydın `Source`'unun adıyla
uyuşmuyorsa testi düşürür. Senkron `SaveChanges` aynı tek yolu çalıştırır. Birden çok SQL ifadesi yazan kayıtta EF kendi işlemini
`EntityFrameworkWrite` içinde commit eder; `CommitDeferredModelValuesRefresh` ve `CommitInvoiceProblemFlush` o kayıtlarda orada çalışır. Kancalar tek tek çıkarılıyor: `IntegrationJobMetadata` (F2) ve `OrderBuyerType` (F3) ve `OrderCustomerSearchName` (F4) kancaları kalktı (alanlar yazıldıkları yerde, `IntegrationJobFactory.New` ve `OrderSnapshots`, dolar; `SaveChanges` yalnız eksiğini hata olarak reddeder). F5a'da yeniden adreslenen bağın teklif işaretleri (K-3) yazana geçti: bağı yazan yer kaydından hemen önce `ChannelOfferSendMarks.SettleAsync` çağırır, kayıt `ReaddressedOfferMarksCheck` ile yalnız denetler; F5b'ye kadar yazanı çağırmamış bağı eski adımın aynısıyla kendisi düzeltip uyarı yazar. Diğerleri yerinde; ham SQL ve
`ExecuteUpdate` yazarları kancaları atlar (`HookedTableBulkWriteArchitectureTests` bu atlamaları sayar ve artmasına izin vermez).

Her adımın süresi `marketplacehub.persistence.save_hook.duration` ölçümüne (saniye; tek etiket `hook` = adım adı; çağrı sayısı =
ölçümün sayısı) yazılır; dinleyici yokken adım başına tek bayrak denetimidir. `EntityFrameworkWrite` satırın kendi yazımıdır (kanca
değil): kancaların süresini yazımla karşılaştırmak içindir.

| Adım | Evre | Tetikleyen varlıklar | Yan etki |
|---|---|---|---|
| `ChangeDetection` | Yazımdan önce (1) | (izlenen bütün satırlar) | Kanca değil, ölçüm işareti: EF'nin değişiklik tespiti kayıt başına bir kez çalışır (bağlam kendiliğinden tespit ediyorsa, varsayılan); `AppendOnlyGuard` ve dört `…Check` bu sonucu otomatik tespit kapalıyken okur (`ReaddressedOfferMarksCheck` en sonda; geçiş evresindeki yedek yolunun değiştirdiği teklifleri tespit yeniden açılınca görür), tespit onlardan sonra (biri fırlatsa da) yeniden açılır. 17 Aralık 2026'ya kadar her `Entries<T>()` çağrısı bütün satırları yeniden taradığı için bu iş `AppendOnlyGuard`'ın içinde dokuz kez ödeniyordu |
| `AppendOnlyGuard` | Yazımdan önce (2) | `AuditLog`, `OrderStatusHistory`, `ProductChangeEntry`, `InvoiceLine`, `InvoicePartySnapshot`, `InvoiceDocument`, `InvoiceSubmissionAttempt`, `MarketplaceDelivery`, `MarketplaceInvoiceReferenceHistory` | Eklenebilir-yalnız satır değiştirilir ya da silinirse hata fırlatır, hiçbir şey yazılmaz. İzleyiciden tek geçişle okunur; birden çok kural bozulursa kural sırasındaki ilkinin iletisi atılır (`AppendOnlyGuardTests` her tür, durum ve ileti sırasını sabitler) |
| `TenantWriteGuard` | Yazımdan önce (3) | (`TenantId` taşıyan her satır) | Koruma: kaydın eklediği, değiştirdiği ya da sildiği satır kapsamdaki kiracının değilse ya da var olan satırın `TenantId`'si değişiyorsa sayar ve yolun adını yazar (`TenantIsolationChecks`). `Database:TenantWriteGuard=enforce` ile hata fırlatır, hiçbir şey yazılmaz (canlıda böyledir); kodun kendi varsayılanı `shadow` yalnız sayar |
| `IntegrationJobMetadataCheck` | Yazımdan önce (4) | `IntegrationJob` | Kanca değil, denetim: kaynak türü hâlâ "jobs" olan ve iş türünün kaynak, işlem ya da tetikleyici türü vermesi gereken yeni iş (elle kurulmuş, `IntegrationJobFactory.New`'den geçmemiş) hata fırlatır; hiçbir şey doldurulmaz. Üç alan işin kurulduğu yerde (`IntegrationJobFactory.New`) iş türünden dolar. Denetimin kendisi iş ekleme kapısının yanındadır (`JobEnqueuer.CheckBuiltByFactory`); kayıt yalnız onu çağırır |
| `OrderBuyerTypeCheck` | Yazımdan önce (5) | `Order` | Kanca değil, denetim: yeni ya da müşteri/fatura adresi görüntüsü değişen siparişin `BuyerType`'ı görüntülerinin verdiği değere eşit değilse (görüntüler `OrderSnapshots` dışından yazılmış) hata fırlatır; hiçbir şey doldurulmaz. Tür, görüntülerin yazıldığı yerde (`OrderSnapshots.Write` / `Derive`) dolar. Görüntüsü değişmeyen kayıt denetlenmez; türü boş sipariş saatlik doldurma geçişini bekler |
| `OrderCustomerSearchNameCheck` | Yazımdan önce (6) | `Order` | Kanca değil, denetim: yeni ya da görüntüsü (müşteri, teslimat adresi, fatura adresi) değişen siparişin `CustomerSearchName`'i görüntülerin verdiği isme eşit değilse ya da damgası yoksa (değişen siparişte: önceki damgayla aynıysa) hata fırlatır; hiçbir şey doldurulmaz. İsim ve yeni damga, görüntülerin yazıldığı yerde (`OrderSnapshots.Write` / `Derive`) dolar. Görüntüsü değişmeyen kayıt denetlenmez
| `ReaddressedOfferMarksCheck` | Yazımdan önce (7) | `MarketplaceVariantLink` | F5a'dan beri denetim (geçiş evresi): adresi değişen ya da silinen varyant bağının tekliflerini (bir sorguyla yüklenir; LastPriceHash, LastStockProjectionVersion, LastSentCode silinir) bağı yazan yer, kaydından hemen önce "gönderilmedi" yapar (`ChannelOfferSendMarks.SettleAsync`). Kayıt, tespit kapalı blokta korumaların ardından, yalnız her yeniden adreslenen bağın yazanın kaydettiği adresi taşıdığına bakar (ek tarama yok). Yazanı bunu yapmamış bir bağ (ya da çağrıdan sonra yeniden değişen bağ) F5b'ye kadar reddedilmez: kayıt onu eski adımın aynısıyla kendisi düzeltir ve çağıranı adlandıran bir uyarı yazar (dakikada bir). Yazanları `ReaddressedOfferMarksWriterArchitectureTests` adlandırır; `ReaddressedOfferMarksCharacterizationPostgreSqlTests` iki yolun aynı sonucu verdiğini sabitler |
| `SyncCursorProgress` | Yazımdan önce (8) | `SyncCursor` | İmleç ya da filigran ilerlediyse LastCursorAdvancedAt yazılır. İmleç alanlarını (`OpaqueCursor`, `LastModifiedWatermark`, `LastSuccessAt`) yazan bütün yerler tek kapıdan, `SyncCursorWrites`'tan geçer (`SyncCursorWriterArchitectureTests` doğrudan atamayı yasaklar); kural kapının yanında, `SyncCursorProgressTracker.Settle`'dadır ve kayıt anında son değerleri saklı değerlerle karşılaştırır (damga, yazıcının konumdan sonra koyduğu sayılara da baktığı için kapı çağrısında hesaplanamaz). `SyncCursorProgressDoorArchitectureTests` kuralın `AppDbContext`'e dönmesini, başlatıcıda konum yazımını ve toplu kapı yazımlarının yeni çağıranını yasaklar |
| `DataChangeOutbox` | Yazımdan önce (9) | 22 tür: sipariş, sipariş satırı, paket, paket satır dağılımı, ürün, varyant, görsel, stok kalemi, stok defteri, rezervasyon, iade, iade satırı, fatura, fatura satırı, fatura belgesi, elle fatura belgesi ve teslim durumu, pazaryeri fatura referans geçmişi, pazaryeri teslimi ve durumu, bağlantı, soru | Eklenen, değişen ya da silinen her satır için kaynak türü, küme ve kayıt başına bir değişiklik olayı (yalnız "son kontrol" saati değişen satır hariç); raporlar, panel yenilemesi ve rapor önbelleği bunlara bağlıdır |
| `ReturnCardColumnsBefore` | Yazımdan önce (10) | `ReturnClaim`, `ReturnLine`, `ReturnDecision` | Kayıtla eklenen/değişen iadenin TabGroup, CardSplit, ApprovedAt sütunları (iki okuma); diğer iadeler `ReturnCardColumnsAfter`'a bırakılır. İki adım da kapıdan geçer (`ReturnCardColumns.SettleBeforeSaveAsync` / `SettleAfterSaveAsync`, koruması kendi içinde); sütunları yalnız `ReturnCardColumns` yazar, kaydı atlayan iade yazımları (iptal temizliği, veri temizliği, onarım) adlıdır ve onarım geçişi bağlı kalır: `ReturnCardColumnsDoorArchitectureTests` |
| `ProductModelLinkCapture` | Yazımdan önce (11) | `Product`, `ProductVariant`, `ProductAttributeAssignment`, `ProductSizeChart`, `ProductMedia` | Değişen kart, varyant, model kodu, marka ve verilen model alanları yazımdan önce okunur (özgün değerler sonra yok) |
| `CatalogListGenerationBump` | Yazımdan önce (12) | `Product`, `ProductVariant` | Kartı/varyantı değişen kiracının sayacı artar (ürün listesinin önbellekli kural denetimi). Kural `CatalogListGenerations` içindedir; kaydı atlayan toplu/ham SQL kart-varyant yazanları (`ProductDeleteService`, `ProductEditorSaveService`, `OperationalDataMaintenanceService`, `PanelFactoryResetService`, `ModelMirror`, `ProductModelLinks`) sayacı kendileri, yazımdan ve kendi işlemlerinin onayından sonra artırır; `CatalogListGenerationDoorArchitectureTests` artırmayan yazanı kırmızıya çevirir |
| `InvoiceProblemCapture` | Yazımdan önce (13) | `Invoice`, `ShipmentPackage`, `Order` | Satış faturasının sorun durumu hareketi ve "fatura gerekmiyor" kararını değiştiren paket/sipariş hareketi okunur; hata günlüğe yazılır, kayıt bildirimsiz sürer |
| `ProductModelLock` | Yazım çevresi | (model bağı varsa) | Kaydın alan verdiği model satırları kilitlenir (kaydın işleminde) |
| `ProductModelGiveNewCards` | Yazım çevresi | (model bağı varsa) | Yeni karta eklenmeden önce kendi modeli ("#kart-no") ve model değerleri verilir |
| `EntityFrameworkWrite` | Yazım | | Satırların kendisi yazılır (kanca değil, ölçüm işareti) |
| `CatalogListGenerationBumpAfter` | Yazımdan sonra | | Yazımdan önce bulunan kiracıların sayacı bir daha artar |
| `ReturnCardColumnsAfter` | Yazımdan sonra | | Satırları/kararları kaydedilen diğer iadelerin kart sütunları veritabanındaki hâlinden yazılır (koşullu güncelleme) |
| `ProductModelLinkAfterSave` | Yazımdan sonra | (model bağı varsa) | Kartlar modeline bağlanır (`products.FamilyId`), model açılır/yeniden anahtarlanır/silinir, değerleri yazılır (ModelMirror, ProductModelValues, EffectiveCatalog) |
| `ProductModelSettleFresh` | İşlemden sonra | (model bağı varsa) | Yeni kartlara verilen kendi modeller kart satırları oturunca kesinleşir |
| `DeferredModelValuesRefresh` | İşlemden sonra | | Çağıranın işleminde ertelenen modellerin türetilmiş değerleri yenilenir |
| `InvoiceProblemRecord` | İşlemden sonra | (yakalama bir şey bulduysa) | Zilin fatura sorun bildirimleri yazılır; çağıranın işlemindeyse onun commit'ine ertelenir |
| `GivenModelFieldsForget` | İşlemden sonra | | Bu kayıt için verilen model alanları unutulur (başarısız kayıt yeniden deneme için tutar) |
| `ProductModelFreshForget` | Kayıt başarısızsa | | Yeni kartlara verilen kendi modeller geri alınır |
| `ModelMirrorReportForget` | Kayıt başarısızsa | | Başarısız kaydın "modele yazıldı" bildirimi düşürülür |
| `CommitDeferredModelValuesRefresh` | Her commit'te | | Ertelenen model değerleri commit'ten hemen sonra yenilenir |
| `CommitInvoiceProblemFlush` | Her commit'te | | İşlem içindeki kayıtların fatura sorun bildirimleri commit'ten sonra yazılır |
| `InvoiceProblemSavepoints` | Kayıt noktasında | | Bekleyen bildirimler kayıt noktasında sayılır, ona dönüşte kesilir (süre ölçülmez) |
| `InvoiceProblemDrop` | İşlem commit'siz biterse | | İşlemin bekleyen fatura bildirimleri düşürülür (süre ölçülmez) |

Sıranın nedenleri (yalnız bunlar bağımlılıktır; kalanı bağımsızdır): `ChangeDetection` her şeyden önce gelir (denetimler onun sonucunu okur); `AppendOnlyGuard`, `TenantWriteGuard` ve `IntegrationJobMetadataCheck`, `OrderBuyerTypeCheck` ve `OrderCustomerSearchNameCheck` en başta çalışır (fırlattıklarında kaydın eklediği outbox olayı, sipariş sütunu ya da temizlediği gönderim işareti izleyicide kalmaz; yazanın kayıttan önce temizlediği işaretler onun diğer değişiklikleri gibi kalır); `DataChangeOutbox`, `ReturnCardColumnsBefore`'dan önce
gelir (kart sütunları iadede kendi olayını doğurmaz); `ProductModelLinkCapture` ve `InvoiceProblemCapture` özgün değerleri
yazımdan önce okur; model satırları kart satırı yazılmadan kilitlenir; ürün listesi sayacı yazımdan önce ve sonra artar;
fatura bildirimi hiçbir zaman çağıranın (serileştirilebilir) işlemine yazılmaz.

**Hata politikası ve süre bütçesi.** Her adımın başarısız olunca ne yaptığı ve en çok ne kadar sürebileceği kodda tek tablodadır
(`SaveHookPolicies.cs` › `All`); `SaveHookPoliciesArchitectureTests` tabloyu boru hattıyla eşler ve politika matrisini sabit bir liste olarak
tutar. Yedi politika vardır: **Rejects** (koruma ya da denetim: hiçbir şey yazılmadan hata fırlatır; `AppendOnlyGuard`, `TenantWriteGuard` ve üç `…Check`),
**Throws** (hata kaydı düşürür, kayıt geri alınır; çoğu adım), **ThrowsInTransactionElseLogged** (`ReturnCardColumnsBefore/After`: işlem
içinde kaydı düşürür, dışında günlüğe yazıp sürer, kart sütunları saatlik onarımı bekler), **ThrowsInTransactionElseRecordedAsIssue**
(`ProductModelLinkAfterSave`: işlem içinde kaydı düşürür, dışında `PRODUCT_MODEL_LINK_FAILED` sorunu açar; günlük model taraması bütün bağları yeniden kurunca sorunu kapatır, `ProductModelScan.cs` › `RunTenantAsync`), **RecordedAsIssue**
(`DeferredModelValuesRefresh`, `CommitDeferredModelValuesRefresh`: commit sonrası, sorun açılır, commit durur), **SwallowedAndLogged**
(`InvoiceProblemCapture/Record`, `CommitInvoiceProblemFlush`: fatura akışı bildirim yüzünden asla düşmez; adım başına dakikada en çok bir uyarı)
ve **Bookkeeping** (bellek içi defter tutma). Politikası "kaydı düşürür"ten fazlası olan adımlar kendini gösteren testi tabloda adıyla
taşır; testi henüz olmayanlar testteki açık boşluk listesindedir (yalnız kısalır). Her adımın süre bütçesi aynı tablodadır
(`BudgetMs`): adım bütçeyi aşarsa `marketplacehub.persistence.save_hook.over_budget` sayacı artar (etiket `hook` = adım adı) ve adım başına
dakikada en çok bir uyarı günlüğe yazılır ("SaveChanges step … took … ms, over its budget of … ms"; satır, kiracı ya da değer yok). Bütçeler
yalnız alarm eşiğidir, hiçbir kaydı durdurmaz. 10 Aralık'ta başlangıç değeri olarak kondu, 21 Aralık 2026'da kalıcı değer sayıldı ve ölçüm ailesi (`save-hook-budgets`) `ShadowCodeRegistryArchitectureTests` tablosundan çıktı: 17 Aralık düzeltmesinden sonra (18–21 Aralık) API hiç bütçe uyarısı yazmadı, worker 6 yazdı; hepsi 50 ms'lik adımlarda (en çok 69 ms, dördü gece 21:00Z geçişlerinde), 250 ms ve üstü bütçeli adımlarda hiç yok. Canlıda histogramın dışa aktarıcısı olmadığından adımların olağan süresi bilinmiyor; daha sıkı bütçe tahmin olurdu. Bütçe değişikliği artık sıradan ayardır (`SaveHookPolicies.cs`). Sakin bir sunucuda bile aşılabilirler: 10–17 Aralık 2026'da 50 ms'lik `AppendOnlyGuard` bütçesi API'de 27, worker'da 63 kez aşıldı (en çok 139 ve 338 ms). API'deki aşımların çoğu sürecin ilk kaydıydı (soğuk başlangıç), worker'dakiler binlerce satır izleyen kayıtlardı (dokuz tam tarama). Bu yüzden değişiklik tespiti kendi adımında (`ChangeDetection`, 250 ms) ölçülür ve sürecin **ilk kaydı** bütçe uyarısı yazmaz: süre ölçümü ve `over_budget` sayacı o kayıtta da yazılır, yalnız günlük uyarısı atlanır (kayıt ilk mi, ilk adımı `ChangeDetection` başlarken `SaveHookBudget.TakeFirstSave` ile belirlenir).

**Kancaları atlayan yazımlar.** `ExecuteUpdate`/`ExecuteDelete` ve ham SQL yazarları bu adımları çalıştırmaz.
`HookedTableBulkWriteArchitectureTests.Allowed` bunları sayar ve artmasına izin vermez (atlama, anahtar ve dosya sayısının tavanları `HookBypassInventoryArchitectureTests` içinde sabit olarak durur ve yalnız düşer; sayı bu belgede tekrarlanmaz);
`HookBypassInventory.cs` her dosya için hangi sembollerin yazdığını, neden güvenli olduğunu ve atlanan adımın işini hangi onarımın
(ör. saatlik `BackfillAsync`, iade kartı sütunu onarımı, model taraması, sıfırlamanın kendi olayı) telafi ettiğini yazar;
`HookBypassInventoryArchitectureTests` her dosyanın girişi olmasını, girişin adlandırdığı sembollerin dosyada durmasını ve atlanan
adımın boru hattından türetilebilmesini (adı elle yazılmaz) sınar. Yeni bir atlama hem tabana hem bu envantere nedeniyle eklenir
ya da izleyiciden geçer.

**Kayıtta kalan adımlar (ARC-002 kapanışı, 19 Aralık 2026).** Denetimin bulgusu `SaveChanges` içindeki gizli kurallardı. Kayıtta kalan
her yan etkili adım artık gizli değil:
- adı ve sırası bellidir (`SaveHooks.Pipeline`, `SaveHooksArchitectureTests`);
- gerçek bir kayıtta adıyla izlenir (`SaveHookTrace`);
- hata politikası ve süre bütçesi vardır (`SaveHookPolicies`);
- aşağıdaki satırda neden kayıtta kaldığı ve onu sabitleyen test yazılıdır (`SaveHooks.KeptInSave`).

`SaveHookRationaleArchitectureTests` bu tabloyu, envanteri ve boru hattını birbirine bağlar. Yan etkili yeni bir adım bu üçünü taşımadan geçemez.

Taşınan aileler: iş üst bilgisi (F2), alıcı türü (F3), müşteri arama adı (F4), yeniden adreslenen bağın teklif işaretleri (F5a, geçiş evresi).
Fatura sorun bildirimini taşıma denemesi (F6a) bırakıldı. Bildirim fatura akışını hiç düşürmediği için denetim reddedemez; zil yine
kaydın bulduğunu çalardı. Fatura yolunda 105 kayıt çağrısını değiştirmek yalnız ikinci bir bildirim yolu eklerdi.

| Adım | Neden kayıtta kalıyor | Sabitleyen test |
|---|---|---|
| `ReaddressedOfferMarksCheck` | Geçiş evresi: işaretleri yazan siler (F5a); kayıt yalnız yazanın atladığı bağı düzeltir, F5b reddedene kadar | `ReaddressedOfferMarksCharacterizationPostgreSqlTests.TheWritersCallRightBeforeTheSave_EndsExactlyAsTheOldSaveStep` |
| `SyncCursorProgress` | Damga kaydın anındaki saattir ve konumdan sonra yazılan sayılara bakar; yazana taşınınca damga birebir aynı olmaz | `SyncCursorProgressRowsPostgreSqlTests.The_saved_cursor_rows_are_exactly_the_progress_rules_answer` |
| `DataChangeOutbox` | 22 türün her kaydı kendini duyurur; yazana taşınsaydı her kayda çağrı gerekir, denetimi de her olayı yeniden hesaplardı | `DataChangeDeletedEventsPostgreSqlTests.ADeletedRow_RaisesOneEventForItsAggregate` |
| `ReturnCardColumnsBefore` | Sütunlar kaydedilen iade, satır ve kararlardan gelir (54 yazan); kayda bağlı iki okuma | `ReturnCardColumnsPostgreSqlTests.SaveHookTrace_TheCardColumnsStepsWriteTheClaim_BeforeAndAfterTheWrite` |
| `ProductModelLinkCapture` | Model bağı, kaydın değiştirdiği kartların özgün değerlerine ihtiyaç duyar; yazımdan sonra yoktur | `PostgreSqlProductModelLinksTests.AnImportFromEmpty_OpensOneModelPerBrandAndCode_LinksNewColours_AndGivesEachBrandItsOwnModelOfACode` |
| `CatalogListGenerationBump` | Ürün listesinin süreç içi önbellek anahtarı; kaydın yazdığı her kart ve varyantla birlikte artmalı | `CatalogListGenerationSavePostgreSqlTests.The_saves_of_cards_and_variants_move_their_tenants_generation_as_recorded` |
| `InvoiceProblemCapture` | Bildirim fatura akışını düşürmez, bu yüzden unutan yazanı reddeden denetim olamaz; tek kaynak kayıt kalır | `InvoiceProblemNoticePostgreSqlTests.ARefusedDeliveryIsAnnouncedOnceAndClosedWhenDelivered` |
| `ProductModelLock` | Model satırları kart satırı yazılmadan kaydın işleminde kilitlenir (kardeş kayıtlar kilitlenmez) | `PostgreSqlProductModelValuesTests.TwoSavesOfSiblingColoursAtOnce_TakeTurns_InsteadOfDeadlocking` |
| `ProductModelGiveNewCards` | Yeni kartın satırı eklenmeden önce modeline ihtiyaç duyar (veritabanı modelsiz kartı reddeder) | `ProductFamilyRequiredPostgreSqlTests.ADraftWithoutBrandOrModelCode_IsSavedWithAModelOfItsOwn` |
| `CatalogListGenerationBumpAfter` | Aynı sayaç yazımdan sonra bir daha artar; commit'ten önce okunmuş denetim tutulmaz | `CatalogListGenerationSavePostgreSqlTests.The_saves_of_cards_and_variants_move_their_tenants_generation_as_recorded` |
| `ReturnCardColumnsAfter` | Diğer iadelerin sütunları yazımın bıraktığı veritabanından okunur; yazımdan sonra çalışır | `ReturnCardColumnsPostgreSqlTests.SaveHookTrace_TheCardColumnsStepsWriteTheClaim_BeforeAndAfterTheWrite` |
| `ProductModelLinkAfterSave` | Kart ve modeli tek işlemde yazılır; hiçbir okuyucu modelsiz kart görmez | `PostgreSqlProductModelLinksTests.RecodingEveryCardOfAModel_KeepsTheModelItsLinksAndAttributes` |
| `ProductModelSettleFresh` | Yeni kartlara verilen kendi modeller kart satırları oturunca, commit'ten sonra kesinleşir | `ProductFamilyRequiredPostgreSqlTests.NewCards_AreWrittenWithTheirModel_CodedOnesJoinTheirCodesModel_AndNoInsertModelIsLeftBehind` |
| `DeferredModelValuesRefresh` | Serileştirilebilir çağıranın türetilmiş model değerleri, açık işlem kalmayınca yenilenir | `PostgreSqlProductModelValuesTests.TheDerivedModelValues_OfASerializableSave_FollowItsCommit_AndARollbackWritesNone` |
| `InvoiceProblemRecord` | Bildirim yalnız duran kayıt için yazılır, çağıranın işlemine asla yazılmaz | `InvoiceProblemNoticePostgreSqlTests.SaveHookTrace_ANoticeIsRecordedAtOnce_OrDeferredToTheCallersCommit` |
| `GivenModelFieldsForget` | Karta verilen model alanı tek kayda aittir: duran kayıt unutur, düşen kayıt yeniden deneme için tutar | `PostgreSqlProductModelValuesTests.AGivenModelField_IsForgottenByTheSaveThatStood` |
| `ProductModelFreshForget` | Kayıt düşerse yeni kartlara verilen kendi modeller geri alınır; yeniden deneme model bırakmaz | `ProductFamilyRequiredPostgreSqlTests.ASaveThatFails_IsRetried_WithoutALeftoverModel` |
| `ModelMirrorReportForget` | Düşen kaydın "modele yazıldı" bildirimi düşürülür; yazanın sayısı yalnız duranı sayar | `PostgreSqlProductModelValuesTests.AFailedModelSave_IsNotCountedInTheColoursApplied` |
| `CommitDeferredModelValuesRefresh` | Ertelenen türetilmiş değerler, kim commit ederse etsin commit'ten hemen sonra yenilenir | `PostgreSqlProductModelValuesTests.TheDerivedModelValues_OfASerializableSave_FollowItsCommit_AndARollbackWritesNone` |
| `CommitInvoiceProblemFlush` | İşlem içindeki kayıtların bildirimleri, kim commit ederse etsin işlem commit olunca yazılır | `InvoiceProblemNoticePostgreSqlTests.OnlyACommittedSaveIsAnnounced` |
| `InvoiceProblemSavepoints` | Kayıt noktasına dönüş, o noktadan sonraki kayıtların bildirimlerini de geri alır | `InvoiceProblemNoticePostgreSqlTests.ASaveRolledBackToASavepointIsNotAnnounced` |
| `InvoiceProblemDrop` | Commit'siz biten işlem hiçbir şey duyurmaz | `InvoiceProblemNoticePostgreSqlTests.OnlyACommittedSaveIsAnnounced` |

**Fatura durumu tek kapıdan yazılır.** Faturanın durumu (`Status`, `LastErrorCode`, `ExternalReference`) ve teslim yeniden deneme sayaçları
(`DeliveryRetryAttempts`, `DeliveryRetryNextAt`) yalnız `InvoiceStatusTransition` (`InvoiceStatusTransition.cs`) üzerinden yazılır: tek alanlı
yöntemler (`SetStatus`, `SetErrorCode`, `ClearError`, `SetExternalReference`, `CountDeliveryAttempt`,
`SetDeliveryRetryNextAt`) ve eski kodun iki alanı art arda yazdığı yerlerde bileşik yöntemler (`Move`: durum sonra hata kodu,
`SetDeliveryRetry`: sayaç sonra zaman). Yöntemler eski atamanın aynısını koşulsuz ve aynı sırayla yapar; eski durumu yakalamaz, bildirim
çağırmaz: bildirim hâlâ `SaveChanges`'teki `InvoiceProblemCapture`/`InvoiceProblemRecord` adımlarından gelir (davranış değişmedi).
`InvoiceStatusWriterArchitectureTests` derlenmiş derlemelerdeki `Invoice` ayarlayıcı çağrılarını okur (tür bazlıdır, değişken adı
gizleyemez): yardımcı dışında yalnız yeni fatura kuran yöntem (`InvoiceDraftService.CreateDraftAsync`) bu alanları ayarlayabilir; toplu
`SetProperty`, `Property(...).CurrentValue` ve `UPDATE billing.invoices` yazımları kaynak metinde taranır.
