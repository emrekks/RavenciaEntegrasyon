# Ravencia Marketplace Hub

Tek panelden birden çok pazaryerini yöneten bir entegrasyon platformu: ürün kataloğu, stok ve fiyat, sipariş, iade, fatura,
hakediş ve raporlar tek yerde tutulur; panel stok ve fiyat için esas kaynaktır, pazaryerleriyle arka plan işleri üzerinden
eşitlenir. Desteklenen pazaryerleri: Trendyol, Hepsiburada, N11, Pazarama, PttAVM ve Shopify; faturalama için E-Faturam
entegrasyonu vardır.

## Yığın

- **Sunucu:** .NET 10, API (`src/MarketplaceHub.Api`) ve arka plan işçisi (`src/MarketplaceHub.Worker`); iş mantığı
  `MarketplaceHub.Application`, `MarketplaceHub.Domain` ve `MarketplaceHub.Infrastructure` (EF Core, Npgsql) katmanlarında.
- **Veritabanı:** PostgreSQL. Göçler `src/MarketplaceHub.Infrastructure/Persistence/Migrations` altındadır.
- **Web:** `src/MarketplaceHub.Web`: React 19, TypeScript, Vite, TanStack Query, vitest.
- **Dağıtım:** Docker imajları, Caddy ters vekil; GitHub Actions ile Validate, ardından Deploy.

## Yerel kurulum

Gerekenler: .NET SDK (`global.json` sürümü), Node.js ve npm, PostgreSQL.

```bash
dotnet build MarketplaceHub.sln

cd src/MarketplaceHub.Web
npm ci
npm run dev
```

PostgreSQL'e dayanan testler `MARKETPLACEHUB_TEST_CONNECTION` ortam değişkeni (yerel, tek kullanımlık bir test veritabanının
bağlantı dizisi) verilmediğinde atlanır. Yerelde `bash .claude/scripts/test-pg.sh <Sınıf> [...]` (ya da `--filter "<ifade>"`)
kurulu PostgreSQL ikilileriyle boş bir 127.0.0.1 portunda geçici bir küme açar, o sınıfların testlerini koşar ve kümeyi siler.
Linux'ta root olarak koşunca küme `postgres` kullanıcısıyla çalışır; geçici klasörü (`TMPDIR`) o kullanıcı da görebilmelidir.
Göçler PostgreSQL 18 ister (`uuidv7()`); ikilileri başka yerdeyse `PG_BIN` ile gösterilir.

Bir test kendi `AppDbContext`'ini `TestDb.cs` › `TestDb` ile kurar: `TestDb.New(options)`, tek kiracı için `TestDb.NewFor(tenantId, options)`,
kapsayıcıda `AddTestDb(options)`. Modelde kiracı filtresi canlıdaki gibi açıktır. Filtresiz modelin kendisini sınayan test
`TestDb.WithoutTenantFilter(options, "neden")` yazar. Başka yoldan kurulan bir bağlamı `TestDbContextArchitectureTests` reddeder.

## Kontroller

Arka uç (depo kökünde):

```bash
dotnet build MarketplaceHub.sln
dotnet test tests/MarketplaceHub.Application.Tests
dotnet format MarketplaceHub.sln --verify-no-changes
```

Kod boyu kilidi göndermeden önce tek başına koşulabilir: `dotnet test tests/MarketplaceHub.Application.Tests --filter CodeSizeRatchet`.
Kaynak dosyaları diskten okuduğu için ilk derlemeden sonra `--no-build` yeter (saniyeler sürer); ret iletisi dosyayı, satırı, kaç satır
eksileceğini ve ne yapılacağını yazar (kurallar: `CI-CD-DEPLOY.md`, "Boyut kontrolleri").

Web (`src/MarketplaceHub.Web` içinde):

`npm run typecheck` TypeScript 7 ile `tsc -b` koşar (`typescript-7` takma adı; eslint ve betikler `typescript` 6'da kalır;
`tsc -p .` proje başvurularını kaçırır).

```bash
npm run typecheck
npm run lint
npx vitest run
npm run build
npm run check:bundle
```

## iOS uygulaması (`mobile/`)

Canlı paneli açan Capacitor kabuğu; web kodu içermez. Yapılandırma `mobile/capacitor.config.ts`, Xcode projesi `mobile/ios/App`,
web'in `RavenciaShell` adıyla çağırdığı eklenti `mobile/ios/App/App/RavenciaShellPlugin.swift` (yazdırma, uygulama kilidi, simge sayısı,
uygulamayı açan bildirim). Kilidin kuralları `AppLock.swift`, ekranı `LockCover.swift`, bildirim dokunuşları `PushTaps.swift`, sayfaya uyan saat yazısı
`RavenciaViewController.swift`. Barkod ve bildirim, resmî Capacitor eklentileridir. Yeni Swift dosyası `App.xcodeproj/project.pbxproj`'a da eklenir.
Bildirim yetkisi `App.entitlements`'tadır: Debug `development`, Release `production`.

```bash
cd mobile
npm ci
npm run sync   # yapılandırmayı, bağlantı yok sayfasını ve eklentileri Xcode projesine kopyalar
```

Derleme macOS ve Xcode 27 ister; Mac yoksa `codex/ios-*` dalına push edilir, GitHub derler ve ekran görüntülerini saklar
([CI/CD ve Deploy](CI-CD-DEPLOY.md) "iOS Uygulaması"). Panel adresi `RAVENCIA_PANEL_URL` ile derleme anında değişir. Windows'ta `npm run sync`
sembolik bağ izni (Geliştirici Modu) ister. `mobile/ios/App/CapApp-SPM/Package.swift` elle değiştirilmez, `npm run sync` yazar; `Package.resolved` ile birlikte commit'lenir ve
`iOS` iş akışının `archive` işi ikisinin güncel olduğunu denetler.

Kilit ekranının ve açılış ekranının logosu ile uygulama simgesi elle çizilmez: `mobile/scripts/sync-brand.mjs` bunları web'in koyu tema
dosyalarından (`public/pack/brand/ravencia-symbol-dark.svg` ve `ravencia-wordmark-dark.webp`) üretir. Bu iki dosyadan biri değişince `mobile/`
içinde `npm run sync:brand` çalıştırılır, çıkan görseller ve `mobile/brand.json` commit'lenir. `archive` işi `brand.json`'daki içerik özetlerini
karşılaştırır; görseller eski kaldıysa durur.

## Belgeler

- [İşleyiş Kılavuzu](ISLEYIS-KILAVUZU.md): panelin bugün nasıl çalıştığı, ekran ekran ve kural kural (giriş ve içindekiler;
  bölümler `docs/kilavuz/` altında).
- [CI/CD ve Deploy](CI-CD-DEPLOY.md): Validate, Deploy ve sunucuda yayın akışı.
- Runbook'lar: [Olay](RUNBOOK-OLAY.md), [Geri Alma](RUNBOOK-GERI-ALMA.md), [Felaket](RUNBOOK-FELAKET.md),
  [Kuyruk Dağıtıcı](RUNBOOK-KUYRUK-DAGITICI.md).
- [Saklama Süreleri](SAKLAMA-SURELERI.md).
- Sürüm notları: panelin "Sürüm Notları" penceresindeki kısa satırlar ve ayrıntılı anlatımlar `src/MarketplaceHub.Web/release-notes/` altındadır (kurallar oradaki `README.md`).
- Entegrasyon planları: [N11](N11-ENTEGRASYON-PLANI.md), [Pazarama](PAZARAMA-ENTEGRASYON-PLANI.md),
  [PttAVM](PTTAVM-ENTEGRASYON-PLANI.md), [Pazaryeri Veri Çekimi](PAZARYERI-VERI-CEKIMI-PLANI.md).
- [Kargo Tarifeleri 2026](KARGO-TARIFELERI-2026.md), [E-Fatura Mükellef Sorgusu](EFATURA-MUKELLEF-SORGUSU.md).

Belgelerdeki kod atıfları `dosya` › `sembol` biçimindedir; satır numarası yazılmaz ve biçimi bir test denetler
(`DocReferenceTests`).
