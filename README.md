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
bağlantı dizisi) verilmediğinde atlanır.

## Kontroller

Arka uç (depo kökünde):

```bash
dotnet build MarketplaceHub.sln
dotnet test tests/MarketplaceHub.Application.Tests
dotnet format MarketplaceHub.sln --verify-no-changes
```

Web (`src/MarketplaceHub.Web` içinde):

```bash
npm run typecheck
npm run lint
npx vitest run
npm run build
npm run check:bundle
```

## Belgeler

- [İşleyiş Kılavuzu](docs/ISLEYIS-KILAVUZU.md): panelin bugün nasıl çalıştığı, ekran ekran ve kural kural (giriş ve içindekiler;
  bölümler `docs/kilavuz/` altında).
- [CI/CD ve Deploy](docs/CI-CD-DEPLOY.md): Validate, Deploy ve sunucuda yayın akışı.
- Runbook'lar: [Olay](docs/RUNBOOK-OLAY.md), [Geri Alma](docs/RUNBOOK-GERI-ALMA.md), [Felaket](docs/RUNBOOK-FELAKET.md),
  [Kuyruk Dağıtıcı](docs/RUNBOOK-KUYRUK-DAGITICI.md).
- [Saklama Süreleri](docs/SAKLAMA-SURELERI.md).
- Sürüm notları: panelin "Yeni Sürüm Hazır" kartındaki kısa metinler `src/MarketplaceHub.Web/release-notes/` altındadır (kurallar oradaki `README.md`).
- Entegrasyon planları: [N11](docs/N11-ENTEGRASYON-PLANI.md), [Pazarama](docs/PAZARAMA-ENTEGRASYON-PLANI.md),
  [PttAVM](docs/PTTAVM-ENTEGRASYON-PLANI.md), [Pazaryeri Veri Çekimi](docs/PAZARYERI-VERI-CEKIMI-PLANI.md).
- [Kargo Tarifeleri 2026](docs/KARGO-TARIFELERI-2026.md), [E-Fatura Mükellef Sorgusu](docs/EFATURA-MUKELLEF-SORGUSU.md).

Belgelerdeki kod atıfları `dosya` › `sembol` biçimindedir; satır numarası yazılmaz ve biçimi bir test denetler
(`DocReferenceTests`).
