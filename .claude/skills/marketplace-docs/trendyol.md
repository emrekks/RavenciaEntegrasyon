# Trendyol

Docs: https://developers.trendyol.com (`/docs/1-servis-limitleri`, `/v2.0/docs/authorization`,
`/v2.0/docs/getshipmentpackagesstream`, `/v2.0/docs/getshipmentpackages`, `/v2.0/docs/getting-returned-orders-getclaims`,
`/v2.0/docs/current-account-statement-integration.md`).

Code: `Adapters/Trendyol/` — `TrendyolHttpClient.cs` (+ the `TrendyolHttpClient.*.cs` partials: Catalog, Connection, Invoices, Orders, Packages, ProductWrites, Returns, Transport, Webhooks), `TrendyolFinance.cs`, `TrendyolQuestions.cs`,
`TrendyolAuthenticationHandler.cs`, `TrendyolResilienceHandler.cs`, `TrendyolOrderTier.cs`, `TrendyolOptions.cs`,
`TrendyolStockRules.cs`, `Mapping/TrendyolJsonMapper.cs` (+ `.Orders.cs`, `.Products.cs`, `.References.cs`, `.Returns.cs`).

## Connection
- Prod `https://apigw.trendyol.com/integration/`, stage `https://stageapigw.trendyol.com/integration/`.
- The stage connection writes only while both write switches are on (the server's `FeatureFlags:ExternalWrites` and the
  connection's own switch; owner decision, 10 Dec 2026, no environment skips them): product, price/stock, package action,
  common label, claim, question answer, invoice link, the stage test order and the LABEL_WRITE probe are all refused with
  the switches off and no call goes to Trendyol (`IntegrationRuntimePolicy.AllowsManualWrite`, `TrendyolHttpClient.CanWrite`).
  With them on the stage behaviour is unchanged (stage host, seller 2738 fixtures, the probes).
- `Authorization: Basic base64(ApiKey:ApiSecret)`; `User-Agent: "{sellerId} - {IntegratorName}"`, ASCII only — a
  missing User-Agent is a 403; the server writes it for a new connection (`TrendyolUserAgentPolicy.For`), never the user; `storeFrontCode` header, default `TR`. Seller id = `ExternalStoreId`, in the path.

## Limits
- Docs: 50 requests per endpoint per 10 s, the 51st gets 429 `too.many.requests`. Code: 50 per 10 s per seller and
  endpoint family (the two order reads share one), in a PostgreSQL bucket shared by the API and the workers (10 at once,
  then 4/s); concurrency 8 per process, timeout 30 s (`TrendyolResilienceHandler.GlobalRateBucketFor`,
  `SharedRateLimits.ForWindow`, `TrendyolOptions`).
- Order packages (stream and V2): 30/40/50/100/100 per minute by listing tier (50k/75k/150k/500k/unlimited listings).
  Code learns the tier (`TrendyolOrderTier`): floor 30, steps up after 20 quota waits in 10 min (a wait for the full window counts for the requests of that time), a 429 steps back and
  holds a day. 40% of the order quota is reserved for foreground work. The foreground share is a sliding window
  (30 Dec 2026, `SharedRateLimits.WaitSlidingAsync`; slots `...:fg#n`, each back after 66 s): all of it may go at once.
- Stream: at least 5 s between pages of one query (docs); code waits 1 s between new queries.
- Group limits since 14 Sep 2026: Product Read 1000-2000/min, Product Write 200-600/min, Inventory & Price Write
  350-2000/min, per-barcode price 30/min, claim approve/reject 5/min, finance 100/min. Brand and category lists
  (Marka Listesi, Kategori Listesi, its attributes and values) count in Product Integration Read (1000-2000/min); the
  "TY Marka/Kategori Listesi 50 req/min" rows are the table valid until 14 Sep 2026 (offline doc
  `trendyol-api-son.md:503-526` vs `:572-575`; corrected 14 Nov 2026).
  Code models claim approve/reject (5/min per seller, every non-GET under `claims/`) and finance (`finance/che`,
  100/min per seller) as their own quotas (`TrendyolResilienceHandler.GroupQuotaFor`, 13 Nov 2026); the others are
  covered by the tighter 50/10 s cap. Claim approve/reject also has its own circuit (`order:claim-actions`): before
  13 Nov 2026 it shared the claim read circuit, so a 429 on the 6th approval in a minute stopped claim reads too.
- Price and inventory: an identical request is refused for 15 min (`TRENDYOL_REPEAT_REQUEST_WAIT`); stock max 20,000
  per barcode; max 1000 items per request.
- 429 handling: circuit opens for `Retry-After` (clamped 5-300 s, default 30 s; circuit cap 15 min); 5 failures
  (408/429/5xx) open it for 30 s; local quota wait over 10 min → `LOCAL_QUOTA_BUSY`. Retries 2, 5, 15, 30, 60 s
  + 0-20% jitter, 6 attempts.

## Windows and paging
- Stream `GET order/sellers/{id}/orders/stream`: `lastModifiedStartDate`/`EndDate` epoch ms, max 14 days per request,
  data 3 months back, no dates = last 2 weeks. `size` ≤ 200 (default 50). Cursor `nextCursor`/`hasMore`; changing a
  filter mid-cursor is a 400. Initial lookback 3 months; hot sync overlaps 10 min.
  Cursor lifetime is **unverified** (live order reconciliation has ~2 pages per 14-day window, 7 Dec 2026). A page
  cursor refused with a 400 restarts its window from page 0 once per run (hot/recovery read `OrderSync`) or once per
  window and storefront (ORDER_RECONCILIATION); a second refusal stops the reconciliation pass with
  TRENDYOL_ORDER_RECONCILE_CURSOR_REFUSED, no coverage, and the next pass reads that window from page 0 (since 7 Dec
  2026; before, every refusal restarted the window, slice after slice, spending the order quota the hot read shares).
- V2 `GET order/sellers/{id}/v2/orders`: `startDate`, `endDate`, `orderNumber`, `shipmentPackageIds` (≤ 50), `page`,
  `size` (≤ 200). **Unverified:** 1 month back, ≤ 14 days per request, ≤ 10,000 records per query. An orderNumber
  that finds nothing is retried quoted.
- Package lookup by status time: ±6 days, 3-month cutoff. A package without a status time is looked for ±6 days
  around its order's last change, else its order date (`TrendyolHttpClient.PackageStreamWindow`, since 16 Nov 2026; an
  order built from its return claim has no change time, so its order date is used);
  outside V2's month and the stream's 3 months nothing is asked: TRENDYOL_PACKAGE_OUT_OF_READ_WINDOW (unknown, not 404-gone).
- Claims `GET order/sellers/{id}/claims`: dates filter the claim's lastModifiedDate; one cursor bucket per
  `claimItemStatus`; page 200 and 3-month depth **unverified**; no storeFrontCode sent (TR only).
  From 15 January 2027 the service returns only claims of the last six months (Trendyol's announcement to its partners, Dec 2026; which date
  it goes by is not said): an older one asked for by claimIds is missing from the answer, which does not mean it was deleted.
  `startDate`/`endDate` work on the claim's lastModifiedDate (offline docs `trendyol-api-son.md` getClaims parameter
  table, ~6822). A 404 on a bucket's page 0 is an empty bucket (Stage answers so, d9f341625; the docs list no
  WaitingFraudCheck status); a 404 on a later page fails the read with TRENDYOL_CLAIM_PAGE_NOT_FOUND (since 7 Dec 2026;
  it used to end the bucket and the window counted as read). The docs do not say what a page past the end answers.
- Finance `finance/che`: max 15-day window, page 500 or 1000, `supplierId` required.
- A statement record carries both `debt` and `credit` (one of them 0.0), `id` and `transactionDate` (epoch ms).
  Source: official docs `trendyol-api-son.md:12410-12437`. A record without `id`, `transactionDate` or any readable
  debt/credit is not stored (the page's other records are) and opens a FINANCE_RECORD_INCOMPLETE issue (5 Nov 2026).
- Platform service fee ("Platform Hizmet Bedeli", DeductionInvoices/PlatformServiceFee), international service fee
  ("Uluslararası Hizmet Bedeli") and e-commerce withholding tax (Stoppage, "E-ticaret Stopajı") come as invoices of a
  payment day: `orderNumber`, `shipmentPackageId`, `orderLineItemId` and `orderDate` are null; only `paymentOrderId`
  ties them to the payout, and the settlement lines of the orders that payout paid carry the same `paymentOrderId`
  once the payout is read (Trendyol lists a payout after paying it; its lines are read a day later). A few fee invoices
  carry no `paymentOrderId` either. Live, payouts Aug–Dec 2026: platform fee = the payout's sale
  packages × 13.19 TL (10.99 + VAT; 5.99 a same-day "Bugün Kargoda" one, below; 10.99 on AZ payouts), international fee ≈ 5.1–5.9 % of its sales abroad, withholding tax ≈ 0.7–0.9 %
  of its sales less returns. The report splits them over the payout's orders (`ReportFeeAllocation`). Source: live
  `sales.marketplace_finance_transactions`, 5 Nov and 22 Dec 2026.
- "Bugün Kargoda" platform fee (`TrendyolPlatformFee`): 5.99 TL (4.99 + VAT) only for a package with `fastDeliveryType`
  `SameDayShipping` and `fastDelivery` true on the Türkiye storefront, **and** handed to the carrier on its order day; else 13.19. The day is the
  Istanbul calendar day of `orderDate` (Turkey wall-clock epoch) and of the first `Shipped` entry's `createdDate` in
  `packageHistories` (real UTC epoch; `trendyol-api-son.md:3819`). Live, every payout with such packages (5 Nov -
  21 Dec 2026) come out to the kuruş; by UTC days four of them do not (79000008, 79000009, 79000010, 79000011), and by the
  mark alone two do not (78000004, 79000011: orders 11700000001 and 11800000002, handed over the next day, paid 13.19).
  The payout and order numbers here and below are made up (public repository); the fees and dates are live.
  Seen marked only on weekday orders placed 00:03-12:44, so a cut-off hour or a 24-hour rule could not be told apart from
  the calendar day. Every marked cross-border order carries `fastDelivery` false (the billed ones all
  at 13.19). A snapshot is one package's (`shipmentPackageId`), so another package of
  the order is not taken as same-day. No live marked order has a second package (22 Dec 2026).
- A package sent twice (a second parcel of one order) is billed cargo and platform fee twice, each in the payout of its own
  evening, not the payout that pays the sale: 11800000003 (78000005 and 79000005), 11800000004 (79000001 and 79000010).
  Payouts 77000002 and 78000002 also hold one fee (13.19) more than their packages; no record names its package.
  Two Azerbaijan payouts of one package each hold one fee (10.99) more as well: 77000001 (one 21.98 invoice, cause unknown)
  and 79000007 (two of 10.99, 29 Nov and 2 Dec; perhaps the missing bill of 79000004, 26 Nov, unproven). Source:
  live `marketplace_cargo_invoice_items` and `marketplace_finance_transactions`, 22 Dec 2026.
- Return reconciliation (RETURN_RECONCILIATION, 3/90 days) follows the per-bucket cursor `s:Accepted=2` like
  RETURN_SYNC; before 6 Nov 2026 it asked all eight buckets page + 1, finished ones too (`MarketplaceJobProcessor.NextReconcilePage`).
- Products waiting for approval ("Onay Bekleyen Ürünleri Dahil Et"): after the approved pass the import reads GET
  `.../products/unapproved` (page ≤ 1000, page × size ≤ 10,000, `nextPageToken` beyond; rows are per barcode, keyed by
  `productMainId`, no `contentId`/`variantId`, `status` = `pendingApproval` or `rejected`, `docNeeded`,
  `rejectReasonDetails`). The docs list `status=rejected|pendingApproval` as a filter, but live 14 Nov 2026 the full
  import (job 01a1d77e, 12 pages = 11 approved + 1 unapproved) and LISTING_VERIFY both read **0 rows** with
  `status=pendingApproval` while the owner had products waiting in the seller panel. Since 14 Nov the pass sends no
  status and keeps every row, `rejected` ones included (`TrendyolHttpClient.CatalogQuery`,
  `TrendyolJsonMapper.CatalogProducts`); the worker logs each unapproved page's status counts ("Trendyol unapproved
  catalog page"). Whether `status=pendingApproval` itself is broken or the panel's waiting products carry another
  status is still **unverified**: read that log line after the next import. Source: offline docs "Ürün Filtreleme -
  Onaysız Ürün v2" and the filterUnapprovedProducts OpenAPI; live `catalog.product_import_sessions` and
  `LISTING_VERIFY_STATE` cursor, 14 Nov 2026.
- The unapproved pass takes no date window either (since 14 Nov 2026). An incremental run ("Yeni Ürünleri Aktar",
  job 01a1da88, 14:49Z, 13 approved rows) sent `startDate=<PRODUCTS watermark>&dateQueryType=LAST_MODIFIED_DATE` to
  `/products/unapproved` and got `total 0`, while products put up on the 13th waited unchanged in "Onay Bekleyenler":
  a waiting product's `lastUpdateDate` does not move, so a "since last read" window never sees it. The pass now reads
  the whole list every time (barcode / productMainId lookups keep their filter). The offline docs name no other list
  of waiting products: `/products/unapproved` is the only one (v1 `filterProducts?approved=false` was retired 15 Oct
  2026; "Temel Bilgiler v2" `.../product/{barcode}` answers one barcode only). Host, path and seller id are those of
  the approved list that reads fine. Source: offline docs "Ürün Filtreleme - Onaysız Ürün v2", "Ürün Filtreleme V1",
  "Ürün Filtreleme - Temel Bilgiler v2"; live job 01a1da88 and its worker log line, 14 Nov 2026.
- Approved list `dateQueryType=VARIANT_MODIFIED_DATE` filters `sellerModifiedDate`, "the date the seller last updated
  the barcode" (offline docs, approved products v2 parameter table). Whether a stock fall from a sale, or a stock or
  price change in the seller panel, moves it is **not documented** (unknown). Live hint, 18 Nov 2026: "Fiyat ve
  Stokları Güncelle" (job 01a1f0bc, 22:17Z) sent `startDate=<PRODUCTS watermark 17 Nov 17:00:41Z less 2 min>` and got
  13 of 1,013 contents; MZ040RCY (panel 44, read 17 Nov 17:15Z by a full scan; owner: 50 on Trendyol) was not among
  them. Since 19 Nov 2026 the existing-only run reads the whole approved list without a date
  (`ProductImportScanPolicy.IncrementalReadStart`); only the plain incremental read takes the window. Source: offline
  docs "Ürün Filtreleme - Onaylı Ürün v2"; live `integration.jobs`, `integration.sync_cursors`,
  `inventory.inventory_items`, 19 Nov 2026.
- Live 14 Nov 2026 15:33Z, the whole list without status or date: `statuses "rejected=6", total 6`. The seller panel's
  "Onay Bekleyenler" held products the API names `rejected`, not `pendingApproval`. Owner: rejected ones are imported
  too. Since 14 Nov every unapproved row is imported; its `status` becomes the imported listing profile's state
  (`pendingApproval` -> APPROVAL_PENDING "Onay Bekliyor", `rejected` -> REJECTED "Reddedildi"; another or none is
  unknown and writes nothing), and a rejected row's reasons are each `rejectReasonDetails[].rejectReason` (its
  `rejectReasonDetail` when the title is empty), joined by "; ", kept in `LastRejectionCode` and shown in the products
  list tooltip and the editor ("Red nedeni: …"). No reason is made up for a row without one. When a later read finds the
  code on the approved list the state goes back to UNKNOWN; panel-made profiles are never touched
  (`ImportedApprovalStates`, `TrendyolJsonMapper.UnapprovedStatus/RejectionReasons`). Source: offline doc "Ürün
  Filtreleme - Onaysız Ürün v2" sample response; live worker log of job at 15:33Z, 14 Nov 2026.
- An unapproved row has no `contentId`, so the import links the product by its `productMainId` (live MZ056: product
  link `MZ056`, variant links = barcodes). Such a product is not on sale: a variant whose listing is REJECTED or
  APPROVAL_PENDING does not count as matched (products list, publish card, filters, bulk publish), and a model group
  with any refused card shows red. A Trendyol contentId is numeric, so a non-numeric product link means "not approved":
  its update and its Yayınla go whole to `unapproved-bulk-update` (the service Trendyol names for sending a rejected
  product back to review), never a second create (`ProductUpdateComposer.ApprovedContentId`,
  `CatalogService.IsTrendyolUnapprovedImportAsync`). Source: offline doc "Ürün Filtreleme - Onaysız Ürün v2"
  ("gerekli güncellemeleri yapmanız halinde, ürününüz tekrar onay sürecine girecektir"); live SQL 14 Nov 2026.
- Not matched is not "not there" (15 Nov 2026): a REJECTED / APPROVAL_PENDING card is still on Trendyol, so every
  write path reaches it through `unapproved-bulk-update`: the editor's family update (Hızlı Güncelle / Platformlarda
  Güncelle) sends it instead of naming it "bu mağazada yok" (`family-update-plan.ts`, `trendyol-unapproved.ts`), the
  product list's bulk update sends it its product information (no price/stock job), Yayınla re-sends any card with a
  held listing and no numeric content link as an update, and a held variant link never makes a card a "split content"
  (`ProductUpdateComposer.HeldVariantIdsAsync`). Live 14 Nov 22:00Z: a family update of MZ056 queued 9 cards and left
  out the rejected Kahverengi/Mürdüm card. The unapproved update carries product information only: no
  `quantity` / `listPrice` / `salePrice` / `currencyType`, and no field the card has no value for, since Trendyol
  deletes a field sent as null (`ProductUpdateComposer.UnapprovedUpdatePayload`). Source: offline
  `trendyol-api-son.md` ~9036 "Ürün Güncelleme - Onaysız Ürün v2".
- Products: the PRODUCTS watermark is the moment a full catalog read began, less 60 s (the next read starts 2 min
  before it). Before 6 Nov 2026 it was the job's end (a scan took 11 min on 31 Oct, its own changes were lost) and a
  scoped read (newOnly, existingOnly, mappingOnly, optionsOnly) moved it too, so products it skipped were missed by
  the next incremental read (`ProductImportScanPolicy.CompletedWatermark`; shared by every marketplace).
- Product pull speed (live 12 Nov 2026, job 01a1cff0, 1,379 read, 17 min): the import groups staged rows by model and
  rebuilds the category context per model (its cache is cleared with the change tracker), mapping every value of every
  required or observed category attribute: ~5 s and ~4,000 queries per model whatever its product count. An attribute's
  values, value mappings and value snapshot are now read once per attribute (`StoredAttributeValues`). A reference
  snapshot older than 24 h is re-read from Trendyol on first use (510 ATTRIBUTE_VALUES reads in that run, under the
  50/10 s cap). A worker restart hands the job back to the queue and it resumes at the next unfinished model.
- Product pull options (owner, 12 Nov 2026): "Mevcut Ürün Bilgilerini Güncelle" on (single lookup, Mevcut Ürünleri
  Güncelle, and a full scan whose job names `updateExistingProducts: true`) takes Trendyol's content over panel edits
  and adds the sizes Trendyol has; "Ekli Olmayan Ürünler" (`newOnly`) adds new products and new sizes of existing
  cards, never a card's own fields; any other run keeps an owner-edited card whole (stock/price only) and opens a
  `PRODUCT_NEW_SIZES_NOT_IMPORTED` issue for the sizes it did not add. Trendyol has one picture list per colour
  content (written to the colour's first size and the card gallery); a size's own list that differs from the gallery
  is the panel's and no pull replaces it (`ProductImportMergePolicy.OverwriteLocalChanges`,
  `MarketplaceJobProcessor.VariantPicturesAreOwnersAsync`).
- Pull modes and what each writes (owner, 12 Nov 2026; `ProductImportScanPolicy`, tests in
  `TrendyolImportRegressionPostgreSqlTests`):
  - Mevcut Ürünleri Güncelle (`existingOnly`) / Tek Ürün with "Mevcut Ürün Bilgilerini Güncelle" on: the full path above;
    prices/stock only if ticked.
  - Same, the content box off and prices and/or stock ticked: the focused path (`FocusedPriceStock`,
    `MarketplaceJobProcessor.ApplyFocusedPriceStock`). Card by product link, else the card owning the variants (link,
    stock code, barcode); variant by link, stock code, barcode inside the card; writes only sale+list price (price
    history `TRENDYOL_CATALOG_IMPORT`) and/or stock (ledger `MARKETPLACE_STOCK_IMPORT`) through the same
    `UpsertCatalogOfferAndInventory`. No category context, no reference read, no content/attribute/picture/desi/link/mark
    change. Sale state (on sale / archived / blacklisted / locked) is recorded at page read for every mode
    (`MarkVariantLinksSeen`). Sizes the panel lacks are reported (`PRODUCT_NEW_SIZES_NOT_IMPORTED`), never added; a
    single lookup of a product the panel lacks still adds it. Result line: "Fiyatı değişen X varyant · Stoğu değişen Y
    varyant · Değişmeyen Z · Yeni beden N". Nothing ticked: the panel disables the start, the API answers 400
    `PRODUCT_SYNC_NOTHING_SELECTED` (Trendyol only).
  - Yeni Ürünleri Aktar (`newOnly`): a listing whose every variant the panel holds (link, stock code or barcode) is
    skipped before any category context; a card the panel links gets only its missing sizes (no link made for a variant
    the panel holds under another code, no desi fill, no category, the card's product link untouched); category
    references are read on the first product that needs them. "Yeni ürün X · Yeni beden Y · Zaten panelde Z".
  - Ürün Eşleme (`mappingOnly`): links only (variant links, a missing product link); an existing product link keeps its
    state (it was re-marked MAPPED before 12 Nov 2026). Match: link holds, then barcode, stock code, model code + colour/
    size; archived panel variants are candidates. Always a whole-catalog read; archived Trendyol listings only with
    "Arşiv Ürünlerini Dahil Et" (the API forced it on before 12 Nov 2026). No reference read. "Eşlenen X · Zaten eşli Y
    · Panelde karşılığı yok Z · Çakışma W".
- Questions: default from now − 7 days; ≤ 14 days per request, page ≤ 50, older ranges silently trimmed.
  Exactly: "Bu süreyi aşan isteklerde endDate otomatik olarak startDate + 2 hafta şeklinde ayarlanır"; no oldest
  date is documented (offline `trendyol-api-son.md` "Müşteri Sorularını Çekme", ~7351 and ~7490). Since 29 Nov 2026 a
  question read whose last success is older than its 14-day live window (passive connection, outage) reads from a day
  before that success in 14-day windows, never past PlatformHistoryLimits (3 months, the panel's own cap)
  (`MarketplaceQuestionService.CatchUpStart`, cursor `QUESTIONS_CATCH_UP`).
- Expired questions: the docs contradict each other on `status=UNANSWERED`: the guide's parameter table names it as a filter
  value (offline `trendyol-api-son.md`, line 7379: "cevaplama süresi dolmuş"), the API schema
  does not list it. Not tried on live (**unverified**), so the panel does not ask for it. A waiting or
  rejected question no list brought for 6 hours is read by id (`GET qna/sellers/{id}/questions/{questionId}`, at most 5 every
  10 minutes, `QuestionWaitingRecheck`) and takes the status in the answer; a 404 is asked again a day later; what that read answers for an expired one is
  **unverified** on live.
- Catalog comparison reads (11 pages, total 1,014 contents, 3,930 variants): every read of 1-8 Dec 2026 named the same
  198 variant codes twice (each an "İkinci İlan" naming its own code), a steady count, so a code is not taken for one
  listing here and nothing is dropped. Why Trendyol answers them twice is **unknown**. A total that changes between
  pages counts as a moving list (`MarketplaceComparisonPolicy.ReadByPosition`): what the read did not see is "Okunamadı".

## Time
Docs: stream epochs are GMT+3; claims `claimDate` is GMT (+3 h to match the panel). Code uses plain UTC epochs on
purpose (`TurkeyTime.cs`).

## Endpoints (`TrendyolOptions.cs`)
| Purpose | Call |
|---|---|
| Product create / updates | POST `product/sellers/{id}/v2/products`; `.../products/unapproved-bulk-update`, `content-bulk-update`, `variant-bulk-update`, `delivery-info-bulk-update` |
| Archive (the panel's Satışa Aç / Kapat) | PUT `.../products/archive-state` `{items:[{barcode, archived}]}`, ≤ 1,000 items, answer `batchRequestId` |
| Products | GET `.../products/approved`, `.../products/unapproved` (`dateQueryType=VARIANT_MODIFIED_DATE`) |
| Batch status | GET `product/sellers/{id}/products/batch-requests/{batchId}` |
| Price and stock | POST `inventory/sellers/{id}/products/price-and-inventory` |
| Package status | PUT `order/sellers/{id}/shipment-packages/{pkg}`; sub-actions `/items/unsupplied`, `/tracking-details`, `/cargo-providers`, `/alternative-delivery`, `/manual-deliver`, `/manual-return` (PUT), `/split`, `/multi-split` (POST) |
| Common label | POST/GET `sellers/{id}/common-label/{cargoTrackingNumber}`. GET returns only `data[].label` (a ZPL string) and `format`; the TEX sticker's route/sort code ("1 - 20 - 346") and branch ("BÜYÜK ŞUBE") exist only drawn inside that ZPL, in no structured field of the package or order data (offline docs `trendyol-api-son.md` getCommonLabel / CommonLabelResponse; live `sales.*` snapshot keys checked 7 Nov 2026) |
| Claims | GET `.../claims`, `.../claims/items/{itemId}/audit`; PUT `.../claims/{claimId}/items/approve`; POST `.../claims/{claimId}/issue` (multipart); GET `order/claim-issue-reasons` |
| Invoice link | POST `sellers/{id}/seller-invoice-links`, `.../delete` (202 done, 404 none) |
| Finance | GET `finance/che/sellers/{id}/settlements`, `/otherfinancials`, `/cargo-invoice/{serial}/items` |
| Webhooks | `webhook/sellers/{id}/webhooks[/{webhookId}]` |
| Stage test order | POST `test/order/orders/core` (header `sellerId`) |
| Reference | GET `product/product-categories`, `product/brands`, `product/categories/{c}/attributes[/{a}/values]` |

## Identifiers: barcode is the listing, variantId is not unique per barcode (9 Dec 2026)
- Docs: the barcode is the seller's listing key. The price/stock send carries `items[].barcode` only ("Stok ve Fiyat
  Güncelleme (updatePriceAndInventory)", offline `trendyol-api-son.md` ~2722-2765); the İhracat Merkezi OpenAPI names
  `barcode` "Ürünün benzersiz tanımlayıcısı olan barkod numarası" (~24037). `contentId` is Trendyol's content (one
  colour of a model; the approved list filters "Tekil contentId", ~10587; the order v2 changelog renames `productCode` to
  `contentId`, ~33994). `productMainId` is the seller's model code ("Ürünün model kodudur", ~7470). `variantId` appears
  only in sample responses and the `ApprovedVariant` schema (`"variantId": {"type": "integer"}`, ~30129), with no
  definition and nothing on its uniqueness.
- Live (worker log "repeats variantIds" of the 13:00Z read, pages p:9 and p:10, 9 Dec 2026): the 18 repeated
  `variantId`s are each listed under 2 to 53 DIFFERENT barcodes (216 rows: 0013 5/5/5, 0014 2/3/3, 0066K 6/6/6, 0072E
  2/2/2, 0074EGM 52/53/52 and 4/4/4), same `contentId`, different `sellerModifiedDate`, mixed `archived`. They are not
  page shifts and not byte copies. 1090743887 (content 817180140) even carries barcodes named after other models
  (0062BST…, 0066K…, 0101010100…). Of the 63 barcodes the log shows, only the 18 linked ones exist in the panel (as a
  variant barcode, SKU, alias or link); the other 45 match no panel variant and no order line ever. `TYB…` barcodes are
  Trendyol-generated (30 panel variants carry one). One copy, 0101010101421 under 1013134938 (0014 Gri L), reads
  `onSale` true with stock 1: a listing the panel neither knows nor sends to.
- Everywhere else the variantId is one per barcode: the store's 3,728 variant links hold 3,728 distinct ids, each link's
  barcode equals its panel variant's (7 RYP003T links have no barcode). The 18 linked variants: panel stock 0, Trendyol
  stock 0, no Trendyol `price_stock_send_log` row ever (their 70 rows are PTT AVM). Source: live SQL 9 Dec 2026.
- Code: a variant link keeps `ExternalId` = variantId and `ExternalBarcode` = barcode; the send addresses the barcode
  (`TrendyolWriteComposers`: `Link.ExternalBarcode`), so the variantId never reaches a write. Since 9 Dec 2026 the
  comparison takes a Trendyol listing whose barcode differs from the link's as another listing (Unmatched "Panelde
  Eşleşme Yok", flagged when it has stock), not as "İkinci İlan" (`MarketplaceComparisonJob.Match`), and a link's sale
  state is read from its own barcode only, a page with only other barcodes of its variantId leaves it as stored
  (`ListingSaleStateReads.For`). Still keyed by the
  variantId first: the product import's variant match and `MarkVariantLinksSeen` (a copy counts the link as seen).

## Approved list repeats variantIds (live, 9 Dec 2026; cause: see Identifiers above)
- The whole approved list (`products/approved`, no sort, no date, page size 100, 11 pages, `totalElements` 1014) gives
  3,930 variant rows for 3,732 distinct `variantId`s: 18 `variantId`s come back 198 extra times (2 to 53 copies each),
  every hourly read since 1 Dec, the same ids and the same count (87 NIGHTLY_READ + 2 NIGHTLY_VERIFY runs). All copies
  of one id sit on the SAME page (pages 10 and 11: models 0066K, 0072E, 0074EGM, then 0013, 0014), so it is not a page
  boundary shift. Copy counts follow content groups (0074EGM Gri: 52/53/52 per size, Mor 4/4/4), and one copy of
  1013134938 reads stock 1 while the others read 0: the copies are not byte-identical. The 3,728 links of the store
  were all seen (Missing 0), so `totalElements` seems to count the copies themselves. Every affected variant has panel
  stock 0, a passive offer or no value to send, Trendyol stock 0, and no `price_stock_send_log` row ever.
  The worker logs "Trendyol approved catalog page ... repeats variantIds" with
  variantId/contentId/barcode/archived/onSale/stock/lastModifiedDate/sellerModifiedDate per copy
  (`TrendyolJsonMapper.RepeatedVariants`); its 9 Dec line showed every copy is another barcode (above). Until 9 Dec the
  comparison matched by `variantId` first and showed each as "İkinci İlan" of the linked variant. Source: live
  `catalog.marketplace_comparison_runs/_rows` (run 01a233ea, UUIDv7 row times per page), `MarketplaceComparisonJob.Match`.

## Sale state (T2-D30, 2026-11-05)
- Approved v2 list `variants[].onSale` (boolean) is the sale state; `locked`, `blacklisted`, `archived` sit beside it.
  Source: offline doc `## Ürün Filtreleme - Onaylı Ürün v2` (sample response; the list also filters `status=onSale|notOnSale`).
- Live (import staging 2026-10-07): `onSale=false` on every variant with stock 0 and on none with
  stock, so most closures are stock-outs. Code: `TrendyolJsonMapper.SaleState/SaleStateReason` (STOCK_ZERO when the same
  answer has quantity 0). The unapproved list has no sale state.
- Trendyol names no reason field for `onSale=false`. STOCK_ZERO is our own inference: `onSale=false` + `quantity` 0 +
  none of `locked` / `blacklisted` / `archived` set (those give LOCKED / BLACKLISTED / ARCHIVED instead). The October
  live staging never showed `onSale=false` with stock > 0, so a closure with stock and no flag (reason null, plain
  "Satışa Kapalı") has not been seen yet. Source: live staging 2026-10-07 above; `TrendyolJsonMapper.SaleStateReason`.
- Display rule (owner, 6 Nov 2026, all marketplaces): a STOCK_ZERO closure is no closure in the products list, the
  publish card or the Satışa Kapalı filter (`ListingSaleState.ClosedBeyondStock`, server `OffSaleReasonCounts`).
- Blacklisted = no price or stock write at all (live, read-only SQL 20 Dec 2026, `integration.price_stock_send_log` of the last 7
  days joined to the links' sale state): BLACKLISTED 8 of 8 sends REJECTED, each line FAILED with "Satışa kapatılan ürünlerin fiyat
  stoğu güncellenemez." (a stock-only line too, 19 Dec 21:02); ARCHIVED 55 of 55 and STOCK_ZERO 1,423 of 1,423 APPLIED. The offline
  docs name no such refusal. Since 20 Dec 2026 a link read OFF_SALE/BLACKLISTED gets no send on any path (owner;
  `PlatformProfile.SaleReasonsRefusingPriceStock`, `SaleClosedPriceStock`; the composer leaves it out and names it, the comparison
  marks it SKIPPED, `PriceInventoryJobSupersession` closes the refused jobs once the read names the blacklist). A link not read, or read
  with another reason, still went until 21 Dec (next point). The text also fooled `TrendyolPriceRefusal` (it names "fiyat" and not
  "stok": "stoğu" folds to "stogu"), which then sent the stock alone; "stog" and "satisa kapat" now count as other subjects.
- Archived, not found, not linked = no send either (owner, 21 Dec 2026; `ListingSendHold`, `PlatformProfile.SaleReasonsNotSent` and
  `SendsOnlyConfirmedLinks`). Live 20 Dec 2026 21:02 UTC (read-only SQL, job 01a29543…): the nightly full reconcile sent 31 Trendyol
  rows, all FAILED with "930112 tedarikçi id si ve <barkod> barkod ile ürün bulunamadı." 24 were MZ048-01..24 (published, link without a
  barcode of its own, OFF_SALE/ARCHIVED; the owner had removed the product on Trendyol), 7 imported links also OFF_SALE/ARCHIVED; all
  31 links read healthy at send time. Trendyol also refuses an archived listing's price ("Ürün arşivde olduğu için fiyat
  güncellenemez."). So on every path (event send, 15-minute catch-up, hourly/nightly checks, full reconcile, the panel's sends) a
  Trendyol variant is left out, and named per row on a panel send, when its link is: OFF_SALE with ARCHIVED or BLACKLISTED ("Satışa
  Kapalı"); NOT_FOUND, or answered NOT_FOUND by a single-code lookup after it was last seen ("Bulunamadı (son görülme <gün>)");
  missing, UNLINKED or UNVERIFIED ("Eşleşmedi"). SUSPECT, STOCK_ZERO and an unread sale state still go. Nothing is written: the next
  read that sees the listing on sale (MarkSeen, sale state ON_SALE) lets it go again. Exception: "Satışa Aç" sends what the archived
  listing owes before unarchiving it (`PriceInventoryJobPayload.SaleOpening`). A send refused as "ürün bulunamadı" already queues a
  read-only single-code lookup per variant (`ListingVerificationService.QueueListingLookupsForRefusedCodes`, once per spacing, never
  a blind retry count); a variant whose publication is in flight (APPROVAL_PENDING) is not asked by it: its approval check asks (next
  point). The panel never says
  "deleted": why Trendyol no longer knows a code is unknown. The other marketplaces keep only the blacklist rule: none names such a
  closure (live 21 Dec 2026: Hepsiburada and n11 links read only STOCK_ZERO/BY_SELLER, the rest ON_SALE or unread).
- An imported card in review (from `products/unapproved`, no panel send): no product import is scheduled, so the nightly verification, which
  reads the same lists, ends its wait too (`ImportedApprovalStates.SettleWaitingAsync`, only variants already APPROVAL_PENDING, 22 Dec 2026).
- A removed product and the approval check (22 Dec 2026, live MZ048). Docs (offline `trendyol-api-son.md` ~2784, ~30620,
  "Ürün Silme (deleteProducts)"): products waiting for approval and approved ones archived for more than a day can be deleted. No list,
  field or status names a deleted product: it is only absent from `products/approved` and `products/unapproved`, which is also how
  a barcode never sent looks, so the panel says "Bulunamadı", never "silindi". Rules:
  - `GetPublicationStatusAsync` answers NOT_FOUND only after three reads by barcode: approved, unapproved, approved with
    `status=archived` (whether the plain barcode read lists an archived product is still unverified). The single-code lookup
    (`LookUpListing`) asks the archived ones the same way before it says not found.
  - A variant approved before (a numeric variantId link, seen there) that no list names is asked twice, 15 minutes apart
    (`ApprovedListingAnswers`): the first miss already holds its price and stock, the second marks the link NOT_FOUND; the card is not
    reset to unpublished. Twice because Trendyol moves a product between its lists for some minutes (live 5 Nov 2026, MZ021Y-CD:
    pending at 00:59, on neither list at 01:03). An archived one stays a listing, OFF_SALE/ARCHIVED.
  - A link made by the approval check carries Trendyol's variantId and no barcode (152 of 3,795 links on 22 Dec 2026). `barcode=` takes a
    barcode only, so a lookup uses the listing row's barcode; asked by the variantId it answered "not held" for a listing that is there.
  - Not documented: how long after a deletion the lists still name the product, and whether a deleted barcode can be created again.

## Satışa Aç / Kapat = archive (owner, 17 Dec 2026)
- Closing a listing from the panel archives its barcodes, opening unarchives them (`TrendyolArchiveState.cs`,
  `SaleStatusPlatforms`). Docs (offline `trendyol-api-son.md` "Ürün Arşivleme (archiveProducts)", ~3266-3370): PUT
  `product/sellers/{id}/products/archive-state`, `items[].barcode` (≤ 40 chars) + `archived` (true archives, false unarchives), at
  most 1,000 items a request; "Arşivlenen ürünler Trendyol'da görünmez hale gelir ancak tamamen silinmez", "Arşivden çıkarılan
  ürünler tekrar aktif hale gelir"; the result is read with getBatchRequestResult (sample answer: `status` COMPLETED,
  `batchRequestType` ProductArchiveUpdate, per item `requestItem.barcode`, `status` SUCCESS/FAILED, `failureReasons`). It counts in
  the Product Integration Write group (200-600 req/min). An approved product archived for more than a day becomes deletable by
  deleteProducts (~2784); the panel never calls delete.
- The approved **v2** list (`products/approved`, offline `trendyol-api-son.md` "Ürün Filtreleme - Onaylı Ürün v2", ~10139-10360) has
  no `archived` parameter: it filters with `status` = archived, blacklisted, locked, onSale or notOnSale, and multi-barcode reads with
  `barcodes` (at most 50). The `archived=true` parameter (~3129) belonged to the v1 filterProducts, retired 15 Oct 2026. The
  sale-status read asks `status=archived` when the plain barcode read does not name the product (`ProductReadFilter.ArchivedOnly`).
  Live, plain full-list reads do return archived variants (41 links ARCHIVED on 17 Dec 2026); whether a plain barcode read does is
  **unverified**.
- The variant's `archived` flag is read before `onSale`: archived with `onSale` true is not on sale (`TrendyolJsonMapper.SaleState`).
- The panel's switch reads only an archive as closed: `onSale=false` for a stock of 0 is open (nothing to unarchive), a blacklist or
  lock leaves the switch unknown (`SaleStatusPlatform.SwitchState`). An unarchived product with stock 0 stays `onSale=false`.
- Price and stock (review 17 Dec 2026): whether a price-and-inventory send unarchives an archived barcode is **not documented**, so
  closing pauses the offers (`PausesPriceStock` true, no send can open it behind the owner's back) and opening sends what the
  product owes to the archived barcode first, then unarchives (`SaleStatusJobService.StockFirstAsync`). Trendyol documents no error
  for a price-and-inventory send to an archived barcode, so none is recognised: a send that does not get through leaves the product
  archived with the send's reason. The owner's first live try shows whether such a send is taken.

## Statuses
- Packages: shared mapping. The order uses the top-level package `status`, not `shipmentPackageStatus`.
- Claims read: Created, WaitingInAction, WaitingFraudCheck (accepted as a request parameter: **unverified**),
  Accepted, Cancelled, Rejected, Unresolved, InAnalysis. WaitingFraudCheck and InAnalysis are Trendyol's own check: the
  panel lists them under Askıda İadeler (`ReturnClaimStatus.Suspended`) and offers no decision. A claim with no deadline is auto-accepted 48 h after it
  starts waiting. The status is per claim item: the panel reads the claim's as its first item's that is not Cancelled
  (`TrendyolJsonMapper.ClaimStatus`); whether Trendyol sends a claim that mixes Cancelled with other items is **unverified**
  (no live claim did, Dec 2026).
- Invoice: NotInvoiced, Received, Rejected, Invoiced.

## Quirks
- New variants of a model already there (Yayınla, owner 11.11.2026, live RYP006): only the barcodes not there yet go,
  through the normal create (`products` v2) under the same `productMainId`. A new size of a live colour joins that
  colour's content; a new colour (Renk is a slicer) opens its own content under the model code with the images and
  attributes its items carry, so each item goes with its own variant pictures (size chart last) and its own Renk value.
  A new-colour variant without pictures of its own, or one without a price, stock row, valid barcode/stock code, desi
  or required attribute, is left out with its reason and the others still go (`PublicationSkippedVariant`); such a send
  never writes a live content, so a card marked PRODUCT_APPROVAL_CONTENT_SPLIT may add barcodes and keeps the mark.
  Source: offline `trendyol-api-son.md` ~2081-2100 (slicer opens separate contents, varianter = sizes of one content).
- `products/approved?productMainId=` is case-sensitive: live 7 Nov 2026 "Ryp003t" read 0 products, "RYP003T" 7. A single
  import by a typed code that reads nothing asks once more in upper case (`ProductImportMergePolicy.UpperCaseLookupRetry`).
- One content (`contentId`) per colour: a model (`productMainId`) with several colours is several contents, each with
  its own title, description, images and content attributes (Renk is a slicer); sizes are variants inside a content.
  `content-bulk-update` takes one item per contentId, so a multi-colour panel card is updated content by content: the
  job reads each barcode's content from `products/approved?barcode=` right before the send (`TrendyolContentGroups`).
  Source: offline docs "Ürün Güncelleme - Onaylı Ürün v2" and "Ürün Filtreleme - Onaylı Ürün V2"; live RYP006
  (6.11.2026, six colours x three sizes = six contents; the panel's product link held only the first approved one).
- `content-bulk-update` (approved products) is a partial update: only `contentId` is required per item; `title`,
  `description`, `images` (max 8) and `attributes` are optional and a field left out stays as Trendyol has it. The
  exception is the attributes: if any attribute changes, the whole attribute list with every value must go (so a value left
  out of the list is taken as removed: since 19 Dec 2026 a first send leaves an optional field's unmapped value out, but an
  update that sends the list stops on it when Trendyol may hold it, `PublicationLeftOutHistory`: first the card's last read of the
  approved list, at most 7 days old, kept on the listing profile by `CardAttributeReads` (nightly verification and a full
  product import; focused imports write only their own field); the approved list's content
  `attributes[]` carry `attributeId` with `attributeValues[]` (filterApprovedProducts schema `ApprovedAttribute`, offline
  trendyol-api-son.md ~30020) or, in the v2 sample, a flat `attributeValueId`/`attributeValue` (~10437); variants carry flat ones). Max 1,000
  items per request. So "Platformlarda Güncelle" sends only the picked content fields (Görseller alone = `contentId` +
  `images`); ATTRIBUTES sends the full list (colour, size, Menşei); nothing picked from the content group = no content
  request. A product not yet approved still goes whole via `unapproved-bulk-update`. Source: offline
  `trendyol-api-son.md`, `updateContentBulk` / `ContentBulkUpdateRequest` / `ContentUpdateItem` (~line 31769); bug
  6.11.2026, RYP007 images-only job 01a1b1c8-6fe7-78d3-bc90-702736436c38 had sent title, description and 18 attributes.
- Several cards in one request: the colour cards one "Platformlarda Güncelle" sends to a Trendyol connection share a
  `SendGroupId`; each step (content, variants, delivery, unapproved) goes once for all ready cards (max 1,000 items)
  and the one batch id is polled once by the sending card (`TrendyolUpdateGroups`). The content batch result names
  each line by `requestItem.contentId`, so a refused content stops only its own card; a refused line no card's
  content names stops every card of the request. Each card's effect record is written before the request, so an
  unclear answer stops every card of it for review. Source: owner 7.11.2026 (RYP003T, six cards had gone in six
  content requests); `TrendyolJsonMapper.Batch` (line key: barcode, contentId or stockCode of `requestItem`).
- A content's attribute list is built for the content, not taken from its first variant (`TrendyolContentGroups
  .ContentAttributes`, owner 6.11.2026): the category's **varianter** attribute (the size, one value per variant
  inside a content) is left out of `content-bulk-update`; every other attribute, the **slicer** (Renk) included, must
  have the same value on every variant of the content, else that content is not sent (PRODUCT_CONTENT_GROUP_MISMATCH,
  "aynı içerikteki varyantların özellikleri farklı: …"). The flags come from `getCategoryAttributes` (`varianter`,
  `slicer`), read right before the send; when they cannot be read nothing is left out and any differing attribute stops
  the content. Source: offline `trendyol-api-son.md` ~2081-2100 (slicer opens separate contents, varianter = sizes of
  one content, one varianter per category), ~2135 and ~2208 ("Onaylı ürünlerde … slicer veya varianter olan attribute
  value değerleri güncellenememektedir"; updatable only when both flags are false). **Unverified on live:** the guide
  also says a content attribute update must carry "tüm attribute ve değerleri"; whether Trendyol accepts the list
  without the varianter has not been seen yet (live RYP007 6.11.2026 went with the first variant's size and was
  accepted). Check the first ATTRIBUTES content update's batch result.
- Approved-product variant update (`variant-bulk-update`) is partial too, and a null DELETES: the guide says a partial
  request is taken when you send the `barcode` plus the field to change, and that sending a field as null (e.g.
  `vatRate: null`) removes that field's current value from the product entirely. So the variant request carries
  `barcode` + only the picked field (VAT_RATE → `vatRate`, DESI → `dimensionalWeight`), never `stockCode` or `origin`
  (no pick for them; all 14 live Trendyol profiles had an empty Origin on 6.11.2026, so the old request would have
  wiped Menşei), and never a null: a value the card lacks is left out, an item left with its barcode alone is dropped
  and an empty phase makes no call. The delivery request likewise carries only `barcode` + `deliveryOptions` (an
  object). Treat the same null-deletes rule as applying to every Trendyol update body. The older API reference
  sentence "Partial update desteklenmez" is contradicted by this guide; the guide (newer) wins. Source:
  https://developers.trendyol.com/docs/%C3%BCr%C3%BCn-g%C3%BCncelleme-onayl%C4%B1-%C3%BCr%C3%BCn-v2 (Varyant
  Güncelleme tab, checked 6.11.2026); audit Y1/D1. The job drawer lists a field a stored payload sent as null as
  "(silinir)" (`JobWritePayloadReader.ClearedFields`).
- Cross-border storefronts: orders are read per `storeFrontCode` (TR, AE, SA, GR, DE, BG, QA, KW, OM, BH, AZ, SK, RO,
  CZ; QA/OM/BH/AZ only when the connection already has orders there). Listed ones probed every 6 h, others 24 h; a
  400/404 pauses one for 30 days. SA, AZ, BG, RO, GR, AE orders ship to the Istanbul export depot but count in their
  storefront's country.
  A 400/404 no longer moves the storefront's last read: the next read starts from the last good one, and the
  rejection only spaces the next try (`TrendyolStorefrontActivity.LastRejectedAt`, 6 Nov 2026).
- Invoice references count only when invoice number AND link are present; a missing field is not "not invoiced", and
  an older observation never rolls a final state back. `invoiceLink` fills only once Invoiced; 409 = already has an
  invoice or the link is used elsewhere.
- Unsupplied or partial cancel changes the package id and cargo barcode; cargo company change max once per package
  per 5 min. A split package replaces its origin (origin kept, excluded from totals).
- An order awaiting payment (`Awaiting`) carries package id `0` until Trendyol creates the real package, so several
  orders of one store hold `0` at once: the unique package index skips `0` (`ShipmentPackageSupersession.
  PlaceholderExternalId`, migration `AllowTrendyolZeroPackagePlaceholders`) and the `0` row is superseded once the
  order has a real package. Source: live ORDER_PACKAGE_ID_CONFLICT on order 11700000007, 6 Nov 2026.
- A line without `vatRate` gets the rate of its siblings; no invoice until the rate is known.
- Every shipment package carries `orderDate` (Turkey wall-clock epoch ms) and `currencyCode`; live never had a 1970
  order. Since 5 Nov 2026 a package without `orderDate` is refused (no `lastModifiedDate`/1970 fallback) and one
  without a three-letter `currencyCode` is skipped with an issue instead of failing the whole save (Order.Currency is
  char(3)); both join the re-read list (`TrendyolJsonMapper.Orders`, `RefusedOrders`).
- Price-inventory batches report only per-item SUCCESS/FAILED.
- A price-inventory item may carry the stock alone or the prices alone: "Sadece stok veya fiyat bilgilerinden biri
  güncelleneceği zaman diğer alanın gönderilmesi zorunlu değildir" (offline `trendyol-api-son.md` ~2732 and ~9287,
  "Stok ve Fiyat Güncelleme"); a field left out is not updated (the docs say nothing more about it). Per barcode at most
  30 price requests a minute; more come back as an error for that barcode in the batch result (~511, error text not given).
- The texts of a refused price are **not documented**: the price-inventory batch sample has an empty `failureReasons`
  (~3012-3036), and live (17 Trendyol price/stock sends up to 18 Nov 2026, worker journal 30 days, `ops.operational_issues`,
  `integration.price_stock_send_log`, read 27 Nov 2026) no item was ever FAILED. The documented price rule is only
  listPrice ≥ salePrice (~8425, product create); the panel checks it before sending (CHANNEL_OFFER_INVALID).
- Owner decision 27 Nov 2026 (`TrendyolPriceRefusal`): a FAILED item whose every failure reason names the price (fiyat,
  salePrice, listPrice, price, PSF, TSF) and none names the stock, the barcode/product, approval/archive/lock/sale state,
  the request (any limit, sınır, aşıldı, exceed, frequent, sık, throttle, 429, later/sonra, tekrar dene, 15-minute repeat),
  an error (hata, error, exception, timeout, geçici) or authorisation counts as a price refusal (texts compared lower-cased
  in tr-TR and invariant, Turkish letters folded to ASCII); the mark is exempt from the 30-day stale pass; the row then goes stock-only
  on the next send that happens anyway while the price to send is the refused one (issue `TRENDYOL_PRICE_REFUSED`, key
  `trendyol-price-refused:{connection:N}:{variant:N}`). Any other refusal is handled as before. Check the first live
  refusal's text in the worker log ("failure reasons") against this rule.
- Webhooks: max 15 per seller; URL may not contain "Trendyol", "Dolap", "Localhost"; retried every 5 min then set
  PASSIVE; payload has `orderCountryCode`, no storefront. No timestamp or nonce of the delivery itself: a body whose newest
  package `lastModifiedDate` is older than 7 days is taken as a replay, answered 200 and dropped
  (`MarketplaceWebhookService.IsStaleTrendyolDelivery`, B14B-W02, 8 Dec 2026); Hepsiburada bodies carry business dates
  only, so their replay protection stays the inbox/job deduplication. The stream stays the source of truth. The list
  (`GET webhook/sellers/{id}/webhooks`, offline docs `trendyol-api-son.md` getWebhook ~6280: `id`, `url`, `status`)
  returns each webhook's `url`, so an opening that timed out is settled by the
  route token in it (adopted or removed; SKILL.md, 13 Nov 2026).
- Webhook passive/active services: PUT `webhook/sellers/{id}/webhooks/{webhookId}/deactivate` and `.../activate`, both
  answer 200 OK (offline docs `trendyol-api-son.md` 174-175 list, ~6430-6470 "Webhook Aktife/Pasife Alma"). Owner,
  13 Nov 2026: Pasife Al sets the connection's webhook passive with deactivate (same id and address, row PAUSED);
  activation calls activate and opens the same row again. A webhook Trendyol no longer has (404) or that is refused (4xx)
  on activate is removed (404 skipped) and a new one is made; a quota, network or 5xx failure keeps it PAUSED and the
  hourly upkeep activates the same one again. A replaced passive webhook is deleted at Trendyol before its row closes
  (one that cannot be deleted stays PAUSED with a pending record, retried hourly). Webhook'u Kapat and Bağlantıyı Sil delete a passive one too
  (`InstantNotificationService.PauseForInactiveConnectionAsync`, `ActivatePausedTrendyolAsync`, `DisableAsync`).
- Webhook writes (create, activate, deactivate, delete) obey the external write switches (owner, 11 Dec 2026): with the
  server flag or the connection's switch off nothing goes to Trendyol; buttons answer `EXTERNAL_WRITES_DISABLED`, the
  automatic paths leave a note and retry hourly. Only Bağlantıyı Sil removes the webhook with the switches off
  (`InstantNotificationService.WebhookWritesClosed`, `RemoveForDeletedConnectionAsync`). Listing is a read.
- Product update polling: every 2 min for 10 min, then 5, 15, 30 min; stops after 4 h.
- Commission tariff workbook ("KomisyonTarifeleriÜrünleri", seller panel → Ürün Komisyon Tarifeleri; no API): one
  row per barcode, band limits `1.Fiyat Alt Limit`, `2.Fiyat Üst/Alt Limit`, `3.Fiyat Üst/Alt Limit`,
  `4.Fiyat Üst Limit`, both ends included and a band's lower limit one kuruş over the next band's upper one (all 641 rows
  of the 29 Oct 2026 file). The week is two periods with the same limits and their own rates: "Tarih aralığı (3 Gün)"
  (Thu 08.00 – Sun 07.59) and "Tarih aralığı (4 Gün)" (Sun 08.00 – Thu 07.59), each with its 1.–4.KOMİSYON columns
  (export of 31 Oct 2026; `CommissionTariffFileParser`). Uploaded back, Trendyol reads `YENİ TSF (FİYAT GÜNCELLE)` and
  `Tarife Seçimi` ("3 Günlük Fiyat", "4 Günlük Fiyat", "7 Günlük Fiyat", "Trendyol Satış Fiyatı"): one price per row,
  so a product priced alike in both periods is "7 Günlük Fiyat" (`TrendyolTariffWorkbook`). A file uploaded before
  31 Oct 2026 03:02 kept only its first period and not the file itself; uploading the same file again adds the second.
  The week does not always start on Thursday: the file of 17 Dec 2026 has "15 Aralık 08.00-18 Aralık 07.59" (3 Gün,
  Tuesday) and "18 Aralık 08.00-22 Aralık 07.59" (4 Gün), seven days in all. The panel's validity days (Geçerlilik
  Tarihleri) take the file's clock since 18 Dec 2026: 15–22 Aralık is 15 Aralık 08:00 to 22 Aralık 07:59, [start, end)
  in UTC (`CommissionTariffValidity.Bounds`); before, they were whole days (15 Aralık 00:00 – 22 Aralık 23:59, eight days).
- Catalog import and brands (owner decision 12 Nov 2026, replacing the 28 Oct rule): a listing carries `brand.id` and
  `brand.name` (`TrendyolJsonMapper.ProductSnapshot`), and the import maps it like the category: the brand mapping on
  the connection for that id (re-verified if it was not VERIFIED); else the panel brand with the same catalog key
  (`CatalogKeyNormalizer`), mapped now; else a new panel brand under the listing's name, mapped now (VERIFIED,
  `brand_mappings.Source = IMPORT`, SnapshotId = the current BRANDS snapshot, or empty when none was read). No
  marketplace call is made for it (no per-brand lookup; the list is synced from the mapping page only). Left for the
  user (BRAND_MAPPING_MISSING issue, `GET /reference-data/brands/unmapped`, Marka Eşleme card 2): a mapping whose panel
  brand is switched off, a brand id mapped to two panel brands, a same-named panel brand that is switched off (product
  without brand) or already mapped to another id on the connection (product takes it, no mapping written). Applied in
  full scans and "Yeni Ürünleri Aktar" for products they write; a run that only adds sizes to a linked card reads an
  existing mapping and writes nothing; the focused price/stock path and Ürün Eşleme never touch brands. An existing
  product the run preserves (local edits, Mevcut Ürün Bilgilerini Güncelle off) keeps its brand. It does not change the
  panel product's or variant's status either; the listing's sale state stays on its link (`SaleState`) and offer.
  Source: `MarketplaceJobProcessor.ImportBrandId`, `ImportedBrandRule`.
- Product and reference pages: no `content` is empty only while the page counts nothing; a page that counts elements
  (totalElements > 0) without the list, or a `content` that is not a list, is a contract error (before 6 Nov 2026 it
  ended the catalog scan). Finance pages (records, payouts, cargo invoice lines) are
  stricter: without `content` they are empty only when `totalElements` (or `totalPages`) says 0, no count is a contract
  error too. The webhook list must be a JSON list (`TrendyolJsonMapper.Content`, `TrendyolFinanceMapper.RequireEmpty`,
  `TrendyolWebhookList.Read`).
- Brand and value list paging (incident 18 Dec 2026, `TrendyolReferencePaging`): the nightly brand read asked
  `product/brands?page=0&size=2000` and got **200** brands on page 0 (live `integration.sync_cursors` REFERENCE_DATA:
  LastRequestCount 1, LastReceivedCount 200, 8.8 s; job 01a2873f-8821, BLOCKED REFERENCE_LIST_SHRANK). The rule "a
  page shorter than the size asked is the last" ended the list at 200 of 824,078; only the shrink guard kept the
  stored list. The read of 11 Dec 2026 took all 824,078 at size 2000 (257 s, ~413 pages), so either Trendyol caps
  `size` at 200 since then or page 0 came back short once; not decided (no call made to check, 18 Dec). Docs:
  getBrands answers `{"brands": [...]}` only, no totals, no maximum size ("Bir sayfada minimum 1000 adet" in the
  description; offline `trendyol-api-son.md` ~967, OpenAPI ~27829); getCategoryAttributeValues takes `size` ≤ 1000 and
  `page` ≤ 1000 and answers `totalElements`, `totalPages`, `page`, `size`, `content` (~8362, OpenAPI ~28690). What a
  brand page past the end answers is not documented; an empty `brands` list is assumed.
  Since 18 Dec 2026: brands are read until an EMPTY page (one request more per read); the first page's count is the
  page size, a later bigger page or a non-empty page after a short one fails the read as
  TRENDYOL_REFERENCE_PAGES_INCONSISTENT (retried in 15 min, list kept). A brand body without the `brands` list is a
  contract error (it read as 0 brands), and since 26 Dec 2026 so is a 200 answer without `categories`, `categoryAttributes` or the
  values' `content` (a stated `totalElements: 0` is empty): without the list `?required=true` read as "nothing is required". Values follow `page + 1 < totalPages` (cap-proof, one request for a one-page
  list) or a full page at the answer's `size` (the old rule); an empty page inside totalPages is a gap. A short page is
  logged with page, size asked and count. Live 18 Dec 2026: 779 current value lists, longest 2,235/1,723/1,210 (read
  whole at size 1000 on 17 Nov), none a multiple of 200; no value list read since 30 Nov, so the cap is unseen there.
  At 200 a page the brand read is ~4,180 requests (836k brands, live 30 Dec 2026). One after the other they took 3,591 s on 26 Dec and
  hit the 60 min job timeout on 30 Dec (~65 requests a minute, 5 s of quota wait in the whole read: the answers' own time, not the
  limit). Since 30 Dec 2026 the pages after the first are asked for four at a time (`TrendyolHttpClient.ReadBrandPagesAsync`), under
  the bucket's 4 requests a second; each page is still judged in its turn, and a page asked past the list's end is not looked at. A brand list far below the stored one is read again by its job's first tries 45 min apart
  (`BrandListShrinkRetry`, 3 tries); only the last raises REFERENCE_LIST_SHRANK and "Küçülmeyi Onayla"; a later
  complete read resolves the issue.
- Finance: a 400 on the first page of a type is a refusal of the type only if the connection has no record of that
  type yet; for a type read before it fails the window, which is read again (before 6 Nov 2026 the window was
  written as read without it). Live, 6 Nov 2026: all twelve types read so far have records, RejectedTypes empty.
  The payout read (by `paymentOrderId`) follows the same rule since 7 Dec 2026: a first-page 400 for a type read before
  holds the payout back for a day behind its issue instead of writing it read without that type (B14A-12).
- Order and claim pages always carry `content` (an empty list when nothing matches); a 200 without it is a contract
  error, never "no orders" (`TrendyolJsonMapper.RequiredContent`, report item 15, 5 Nov 2026).
- Exception, claims: since 5 Nov 2026 22:43 (live, main store) an empty `claimItemStatus` bucket of getClaims can answer
  without `content`; it counts as empty only when it says `totalElements` 0 (`TrendyolJsonMapper.ClaimContent`). Any
  other claim page without the list is still a contract error and its top-level keys are logged per bucket.
- Per-sale fees by storefront (live payouts Oct-Nov 2026, 6 Nov reconciliation): the platform service fee is 13.19
  TL (10.99 + VAT) a sale package on Türkiye-Körfez and Avrupa payouts, but 5.99 a same-day "Bugün Kargoda" package of
  the Türkiye storefront (the platform fee entry above), and 10.99 TL without VAT on the Azerbaijan ones
  ("AZ-Platform Hizmet Bedeli", Trendyol's AZ company); the international fee is exactly 6.00 % of the micro-export
  sale net of the seller's discounts and coupons; the e-commerce withholding tax is cut on every storefront's sales
  (0.855-0.886 % of all sales on each TR and CEE payout, Bulgarian, Greek, Romanian and Gulf sales included) but on
  none of the Azerbaijan payouts (`ReportCosts.TrendyolServiceFee`, `TrendyolStoppageBase`).
- Settlement lines vs the panel: for every October 2026 order with a settlement, Sale − Discount − Coupon − Return
  equals the report's kept amount, and the commission the report's, to the kuruş.
- Payout days (Ödeme Özeti, 7 Nov 2026, against live records): Türkiye-Körfez **and Azerbaycan** pay Monday and
  Thursday; Monday takes the settlements due Monday-Wednesday, Thursday those due Thursday-Sunday (`paymentDate` is
  "the earliest day it can enter a payout", yet Trendyol pays it on the payout day on or before it), a deduction the
  first payout on or after its due day. Source: `trendyol-api-son.md:12361`, the payouts of 30 Oct-5 Nov 2026 in
  `sales.marketplace_payout_orders` and their records (`PayoutBuilder.Expect`).
- Trendyol's payout calendar (seller panel, Kasım 2026): "Ödeme Günü" every Monday and Thursday, "Erken Ödeme" every
  Tuesday and Friday (an early payout the seller requests, not a regular one), nothing on Wednesday, Saturday or
  Sunday. Ödeme Özeti → Gelecek Ödemeler on 11 Nov 2026 ("Tahmini Hesaplanmıştır") listed Türkiye-Körfez and
  Azerbaycan on 12/11, 16/11 and 19/11, and **Avrupa** too on 23/11. Source: the owner's Trendyol panel screenshots, 11 Nov 2026.
- Avrupa (CEE) is paid on the **fourth Monday of the month** (the Monday of the 22nd-28th): live CEE payouts 22 Jun,
  27 Jul, 24 Aug, 28 Sep, 26 Oct 2026 and 23 Nov in the Ödeme Özeti. Each takes the Avrupa settlements due up to the
  payout day (26 Oct took those due 29 Sep-26 Oct), the cargo and platform fee invoices of Avrupa parcels billed
  through the month (with the Türkiye deduction days, 98.34 + 13.19 TL a parcel), and its international fee (6 %) and
  withholding tax (1 %) of all its sales net of discounts, billed the evening before. Every Türkiye-written deduction
  the first Türkiye payout after its billing left out (Aug-Nov 2026: Avrupa parcels' cargo and platform fee
  invoices with no parcel list, some "Yurtdışı Operasyon Iade Bedeli") was paid by the next Avrupa payout. Source:
  `sales.marketplace_payout_orders` and their records, 11 Nov 2026 (`PayoutBuilder.EuropePayoutDayOnOrAfter`).
  A payout takes only part of the records due on its own day, and not by the hour (made ~06:00 Istanbul, yet 26 Oct took
  one due 15:17 and 23 Nov one due 22:37): some of the records due 26 Oct were in the 26 Oct payout (78000001) and the rest were
  paid on 23 Nov (79000002); most of those due 23 Nov were left out of 79000002. Rule inferred
  from that single precedent: once the day's payout is read, a record due on that payout day it did not take is
  expected on the next Avrupa payout, shown as an estimated payout day (`PayoutBuilder.EuropePayoutDay`, B14A-10).
- An Avrupa or Azerbaycan cargo invoice billed on the Türkiye account comes with one platform service fee invoice of
  its own the same evening: parcels × 13.19 (live 29 Nov, 2 Dec, 6 Dec 2026). The fee names no parcel; the Hakediş places it in the region of the cargo invoice whose
  parcel count makes its amount, never when two regions match (`PayoutBuilder.WithServiceFeeRegions`, B14A-11). A night
  of the last 14 days whose open fee invoices stand beside an Avrupa cargo invoice and none matches (a changed tariff)
  opens TRENDYOL_FEE_REGION_UNMATCHED from the finance read; it closes by itself once no such night is left.
- "Yurtdışı Operasyon Iade Bedeli" (micro-export return operations) is billed every Tuesday (03:05 Istanbul), with
  no order or region on it; most weeks the Thursday Türkiye payout takes it, some weeks the Avrupa payout. The
  11 Nov 2026 Ödeme Özeti left the ones billed 10 Nov out of its 12/11
  Türkiye estimate. Source: live records and the owner's screenshots, 11 Nov 2026.
- A payout's deductions are billed the evening before it (21:30-21:40 UTC, `paymentDate` = that day) and the
  withholding tax the payout's morning (~01:40 UTC): cargo ("Kargo Fatura": the shipment and return parcels of the
  payout's own orders, 98.34 TL a 0-2 desi parcel, 106.76-128.64 TL heavier ones), platform service fee (13.19 TL a
  package; 10.99 on Azerbaycan; 5.99 a "Bugün Kargoda" package handed over on its order day,
  `TrendyolPlatformFee`), international fee (6 % of the micro-export sales net of
  discounts), withholding tax (1 % of the domestic sales net of discounts and returns without VAT + 1 % of the Gulf
  sales; none on Azerbaycan). Trendyol's Ödeme Özeti estimate already takes them off the payouts to come: on 7 Nov 2026
  the Azerbaycan ones were rebuilt to the kuruş, two Türkiye ones within one package's fee or one parcel, and one was
  further below (cause not visible in the API: a parcel or return Trendyol knew and the records did not yet). Source: live `sales.marketplace_finance_transactions`,
  `sales.marketplace_cargo_invoice_items`, the owner's Ödeme Özeti of 7 Nov 2026 (`PayoutBuilder.Estimate`).
- The cargo and platform fee invoices of Avrupa orders (and an Azerbaycan order's cargo) carry `country` "Türkiye" and
  affiliate TRENDYOLTR; only the cargo invoice's parcels (`cargo-invoice/{serial}/items` → order → settlement country)
  tell the region. The Türkiye payouts leave them out (open since 29 Oct 2026 past three Türkiye payouts); an
  Azerbaycan parcel's cargo invoice says in its description that it is netted from the Azerbaycan payout, yet the
  Türkiye payout's id is stamped on it. Source: live records, 7 Nov 2026.
- A payout's `paymentOrderId` is sometimes stamped on a record another payout of the same day netted (between
  the AZ and TR payouts of 5, 12 and 19 Oct, and between 30 Oct and 2 Nov): the payouts of a day add up, one alone
  may not. Its lines are read a day after the payout (`LinesReadAt`); until then the Hakediş shows no records total.
- The coming payout's `paymentOrderId` is written on its deductions as soon as they are billed (the evening before),
  on an advert or other deduction billed days earlier, on a sale or two and on the region transfers ("Virman Ödemesi",
  WireTransfer: an Azerbaycan parcel's cargo billed on the Türkiye account, 98.34 moved from the AZ balance), half a day
  or more before the payout itself is listed. Live 3 Dec 2026: Türkiye-Körfez paid its open settlements due
  Thu-Sun + the stamped sales − the stamped deductions + the virman; Azerbaycan its own −
  fees − the virmans, to the kuruş. Unstamped deductions billed the same evening (Avrupa parcels'
  invoices) were not in it. Such records are a payout to come, not paid (`PayoutBuilder.Stage`).
- Webhook package body names `supplierId` (`trendyol-api-son.md:6047`); a delivery whose `supplierId` is not the
  connection's seller id is answered 200, recorded (WEBHOOK_MERCHANT_MISMATCH) and dropped, as on Hepsiburada
  (`MarketplaceWebhookService.ForeignSupplier`, report item 17).
- A request whose quota wait ran out before it got its token was never sent: LOCAL_QUOTA_WAIT (RateLimit, the job
  keeps its attempt). One that was sent and timed out stays REMOTE_TIMEOUT (outcome unknown on a write)
  (`TrendyolHttpClient.SendAsync`, report item 16).
- The unapproved list (`products/unapproved`) carries no `contentId` and no `variantId`, so a card imported from it is
  linked under its `productMainId` and each variant under its barcode. Those links are placeholders: once the card is
  sent again and approved, the approval check replaces them with the numeric `contentId` / `variantId` it reads (or drops
  the product link when the content is a sibling card's of the same model); a link already holding a numeric id that
  differs still stops for review (`ProductApprovalReconciliationPolicy.IsTrendyolPlaceholderId`). Source: live MZ056
  Mürdüm/Kahverengi, approval job 01a1dc5a-d922-7bf6-84b0-dd4d2e49fc6d went to PRODUCT_APPROVAL_IDENTITY_CONFLICT on
  14.11.2026 because the product link was "MZ056".
- A product-create line refused as "Aynı barkodlu bir ürününüz bulunduğundan…" is not a refusal: it stays
  CREATE_RESULT_UNKNOWN and the approval check reads the barcode; the same now holds for any marketplace's
  "zaten mevcut/kayıtlı/var", "already exist" wording (`ProductBatchResultPolicy.SaysBarcodeExists`, report item 14).
- Product `images[].url`: https only, at most 8 per barcode, pictures 1200x1800 at 96 dpi (offline docs
  `trendyol-api-son.md`, product create/update "images"). We send our own pictures as
  `https://panel.ravencia.com/api/v1/public/product-media/{assetId}/content` (`ProductPublicationComposer`). While a
  product waits for approval the seller panel shows these URLs from partner.trendyol.com itself, so the response must
  carry `Cross-Origin-Resource-Policy: cross-origin` or Chrome shows broken pictures there (live 2026-11-06, MZ028IH-10
  Zümrüt: two empty picture slots; `deploy/caddy/Caddyfile.production`).
- Order line amounts, v2 names (offline docs `trendyol-api-son.md`, order line fields ~4041-4059 and the discount
  table ~5614-5657): `lineGrossAmount` (unit gross, was `amount`), `lineTotalDiscount` = `lineSellerDiscount` +
  `lineTyDiscount` (was `discount`), `lineUnitPrice` (net unit price, was `price`); per unit in `discountDetails[]`
  `lineItemPrice` = `lineGrossAmount` − `lineItemSellerDiscount` − `lineItemTyDiscount` (was `lineItemDiscount`). Live
  2 Dec 2026 every stored line still carries both names. The order mapper and reports read the v2 names
  (`TrendyolJsonMapper.Orders.cs`, `ReportsService.cs`); return amounts (`ReturnMarketplaceAmounts`) read the old name
  first and fall back to the v2 one.
- The stored unit price is the one after the seller's and Trendyol's discount: `lineUnitPrice` (`price` on older lines) on all 3678 stored lines;
  no line has `lineItemPrice` at its top level. Live read-only SQL, 27 Dec 2026, packages without a cancellation, return or claim: on all 1917 discounted
  ones the prices x units are the package's net (1915 exactly, 2 with a line of several units one kuruş off) and on none its gross; on the 401
  without a discount they are both. Where the whole set differed, 27 packages, one of the order's lines had no package allocation; with it all 27 match.
- A cancelled line keeps its price and its discount (same check): on all 101 cancelled packages, 78 of them discounted, its lines are the package's net.

## Micro export flags (16 Nov 2026)
- The order package carries `micro` (true for a micro-export order; independent of `countryCode`) and `3pByTrendyol`
  (Trendyol export partnership: when true, `micro` is false and `invoiceAddress` holds Trendyol's company). Both are
  package top-level fields (offline docs `trendyol-api-son.md` ~l.403, 802, 3822, 4100).
- Live 16 Nov 2026 (read-only SQL): some Trendyol orders have `micro: true`, always with `3pByTrendyol: false`;
  none has `3pByTrendyol: true`, `microExport`, a micro `shipmentPackageType`/`orderType`, or `micro: true` anywhere but
  the top level. They are exactly the SA/AZ/BG/RO/GR/AE storefront orders.
- Live 27 Nov 2026 (read-only SQL): `micro: false` + `3pByTrendyol: false` on TR,
  `micro: true` + `3pByTrendyol: false` on SA/AE/AZ/BG/GR/RO, return-claim-built orders (August) with neither field
  and no storefront. Every order has at most one `micro` key; no other marketplace's order carries a micro signal.
- Micro-export countries (docs ~l.314-318): Gulf SA, AE, QA, KW, OM, BH; Europe RO, BG, GR, UA, MD, RS; AZ. The country
  code table (~l.4197-4211) adds SK and CZ. The docs ask not to match `micro` with the address `countryCode` (~l.802).
- Undocumented: `microExport`, a `shipmentPackageType`/`orderType` naming MICRO/İHRAC (in the docs `shipmentPackageType`
  is only a cargo-invoice item type, ~l.12774) and PM3/ARVATO buyer names (Trendyol's former export partner). They
  never decide alone.
- The one rule (`MicroExportRule`, owner 27 Nov 2026, C-11.9) for invoice, list label, row flag, filters and card:
  Trendyol only (others Domestic); top-level `micro`/`3pByTrendyol` decide; nested or duplicate flag keys, a missing or
  non-boolean `micro`, both true, a TR storefront on an export flag, a micro-export storefront or an undocumented
  top-level indicator on `micro: false` give Unknown (storefront codes any case; a `\u0000` or lone-surrogate escape
  makes the snapshot unreadable), and the invoice then stops with `INVOICE_MICRO_EXPORT_UNKNOWN`. In PostgreSQL each
  snapshot is decoded once (`json` + `json_to_record`, one `regexp_count`), ~1.6x the old regex on 50k orders.

## Job types
TRENDYOL_CONNECTION_TEST, _REFERENCE_SYNC, _ORDER_SYNC (120 s; 8 min while notifications are healthy), _ORDER_RECOVERY_SYNC (15 min),
_ORDER_CARGO_INFO_RECONCILIATION, _FINANCE_SYNC (every 6 h since 4 Nov 2026, `MarketplaceSync:TrendyolFinance:IntervalSeconds` 21600 in `ScheduledJobProducer`; 90-day first read, 3-day overlap, 15-day windows),
_WEBHOOK_INGEST, _COMMON_LABEL, _CAPABILITY_PROBE, _STAGE_TEST_ORDER; plus shared ORDER_STATUS_SYNC (1800 s; hourly while notifications are healthy),
ORDER_INVOICE_RECONCILIATION (15 min), RETURN_SYNC (10 min, 20–30 min while no claim is open; ReturnCadencePolicy;
15-min overlap), RETURN_STATUS_SYNC (open claims only, claimIds batched), PRODUCT_SYNC. The webhook carries order
packages only, no claim events.

## Advertising (7 Nov 2026)
- The API has no ad performance endpoint: advertising appears only as statement records ("Reklam Bedeli", category
  ADVERTISING; the docs list AdSharingExpense / MarketingExpense invoice types). The panel's "Trendyol Reklamı" is that
  amount by transaction date.
- ROAS, ad revenue, clicks and impressions come only from the seller's export, uploaded in Raporlar (Maliyet ve Reklam
  › Reklam Raporu, `POST /connections/{id}/ad-reports`): "Ürün Reklamları Raporum - dd.MM.yyyy-HH.mm.xlsx" from Reklam
  Yönetimi (the owner's sample of 7 Nov 2026). One sheet, one row per campaign: Reklam Adı | Reklam Statüsü | Başlangıç
  Tarihi | Bitiş Tarihi | Ürün Adedi | Ürün ContentId Listesi | Toplam Bütçe | Günlük Bütçe | Kalan Bütçe | Harcanan
  Bütçe | TBM Teklifi | Gerçekleşen TBM | Tıklanma | Görüntülenme | Doğrudan / Dolaylı / Toplam Satış Adedi | Doğrudan
  / Dolaylı / Toplam Reklam Cirosu | Harcama Getirisi. Every cell is a shared string in Turkish format ("1.508,76",
  "1.000" = a thousand, "-" = none); TBM Teklifi can be a list ("1,10 - 1,30 - 1,10"). Figures are each campaign's
  totals since its start as of the export (the time in the file name, Istanbul): no per-day breakdown, so they are never
  matched to a report period. Harcama Getirisi = Toplam Reklam Cirosu ÷ Harcanan Bütçe (3.834,27 ÷ 1.000 = 3,83).

## Return cargo (7 Nov 2026, live read-only)
- Cargo invoice lines typed "İade Kargo Bedeli" name their order, as "Gönderi Kargo
  Bedeli" lines do. "Yurtdışı Operasyon Iade Bedeli" (OTHER_FINANCIALS, category OTHER_DEDUCTION) names no order, so the reports count it by its transaction date, among the deductions tied to
  no order. The overview's İade Kargo Zararı is both, billed amounts only (an unbilled return is not estimated there).
- A parcel never delivered and brought back (order RETURNED, lines `UnDeliveredAndReturned`) is billed its way out alone (live, 2 Jan 2027:
  0 of 10 with a billed shipment had a return line, 49-117 days on; all 397 delivered and returned ones had one, at most 36 days after the return). The reports and Hakediş estimate none (`ReportCosts.NeverDelivered`).
- Returns page sort and filter (11 Nov 2026): `ReturnClaim.RequestedAt` is the claim request date the İadeler page sorts by (default "En Yeni İade Talebi") and its "İade Talep Tarihi" range filters by (Istanbul days; an undated claim is left out while a range is set); a claim without it lists last, never guessed. Trendyol: getClaims `claimDate` only (GMT epoch ms; `createdDate`/`requestDate` are not taken). Claims stored before it are dated by RETURN_LIFECYCLE, one claimIds request of 20 undated claims per run (`DateTrendyolReturnRequestsAsync`, cursor RETURN_REQUESTED_AT); claim-built orders' snapshot claimDate dated 23 older claims in migration AddReturnClaimRequestedAt (`TrendyolJsonMapper.Returns`).

## Resend packages ("Yeniden Gönderim", 11 Nov 2026, live read-only)
- A resend opened after a missing-item request on a delivered order (11800000001: original package 4320000001
  Delivered 11 Nov 11:40Z; resend 4330000001, 2 lines, Trendyol Express 7330000000000015, seller panel → Yeniden
  Gönderimler, "Sipariş Tarihi" 16:56 = 13:56Z) is **not returned by any order read**: v2 `orders?orderNumber=` (with
  and without dates), v1 `orders?orderNumber=`, v2 `shipmentPackageIds=4330000001,4320000001` and the stream window
  13:50–14:10Z all answered only 4320000001 (`createdBy` "order-creation", `originPackageIds` null). No webhook brought it,
  and getClaims `orderNumber=11800000001` answered no claim (totalElements 0, read again 17:10Z): the missing-item
  request is not a claim in the API either.
- The only trace in the API: the original package's `lastModifiedDate` moved to the resend's moment (13:56:41Z) with no
  new `packageHistories` entry and no status change; its lines carry no resend or claim marker
  (`defectiveClaimListingInsight` ""). Delivered packages are touched like this 13–57 times a day for other reasons
  too, so the bump alone does not identify a resend.
- No Trendyol package with `createdBy` other than order-creation/cancel was ever stored (live
  `sales.shipment_packages`, 11 Nov 2026); the panel's Yeniden Gönderim card (`ShipmentPackageClassification.IsResend`)
  cannot count Trendyol resends from the order API. Source: a one-time diagnostic read, 11 Nov 2026 16:10Z and 17:10Z
  (its code is removed; the cursor `TRENDYOL_RESEND_DIAGNOSTIC_2` in `integration.sync_cursors` is what is left of it).

## Model link (Model Kaydı Faz 2, 14 Nov 2026)
- `catalog.marketplace_model_links.ExternalId` = the `productMainId` of the import's rows (one content per colour, the
  model groups them); card links stay contentIds. Written after each product import/match from the variant links just
  saved (`MarketplaceModelLinks.ModelListings` / `RecordAsync`), never backfilled (productMainId was stored nowhere).
- Create payload `productMainId` (`ProductPublicationComposer.ProductMainIdFor`, owner 14 Nov 2026 "eşlenmiş olduğuna
  eklesin"): a card with nothing on Trendyol and never sent takes the verified model link's productMainId even when the
  panel model code differs, so Trendyol adds it as a new colour of the linked product. A card already on Trendyol (product
  or variant link) keeps the panel code, or the link's spelling when it is the same code key (Trendyol compares
  case-sensitively: "Ryp003t" / "RYP003T"); a card sent before but not linked yet keeps the code its last create job
  carried. No link, a link no variant link holds, a code over 40 characters or an open `PRODUCT_MODEL_AMBIGUOUS` for
  the model's key: the panel model code. (Since 17 Nov 2026 a model is brand + model code, the same code under two
  brands is two models, `ProductModelLinks` resolves open `PRODUCT_MODEL_AMBIGUOUS` issues and opens none, so the last
  case no longer occurs; the composer check stays.)
- The composer reads the model code from the model record (KATALOG-14 D5b, as the Hepsiburada, n11 and Pazarama ones do). The update composer builds on the same payload, so an update never moves a
  live card's productMainId.

## Claim-built orders (15 Nov 2026, ADAPTOR-TY-HB-1)
- getClaims carries `orderDate` and each `orderLine.price` but **no currency field** (trendyol-api-son.md, getClaims
  sample around :6830). An order built from a claim (`TrendyolJsonMapper.OrderFromReturnClaim`) takes lira when the
  claim names no currency, refuses an unknown one, and builds no order without `orderDate` (the claim date is not the
  order date) or with a line whose price is unreadable (never priced 0); the claim then waits as RETURN_ORDER_NOT_FOUND
  until the order itself is read. Live 15 Nov 2026: some Trendyol orders still carry the RETURN_CLAIM mark.

## Approved product update: what a batch SUCCESS says (18 Nov 2026)
- `content-bulk-update` (Ürün Güncelleme - Onaylı Ürün v2, Content): partial update (only `contentId` required),
  attributes all or none, a field sent as `null` is deleted, "slicer/varianter" attributes, barcode, productMainId,
  brandId and categoryId cannot change; the result is read with `getBatchRequestResult` by `batchRequestId`.
  Source: offline `trendyol-api-son.md` ~9106-9130.
- The documentation says nothing of whether the changed content is reviewed before it shows on the storefront, and it
  does not define a batch item `SUCCESS` as "applied on the storefront". Only product creation is said to enter the
  approval process ("ürün onay sürecine girer", ~1304 / ~8426). The panel itself sets a listing to `APPROVAL_PENDING`
  after an update (`ProductJobService.CompleteProductUpdate`) and polls approval.
- So a value accepted by a batch `SUCCESS` is recorded only as "last sent" (`MarketplaceKnownListingValueStore`, Source
  SENT) and the update summary never calls a panel value equal to it "no change" (state `SENT_SAME`, "Son Gönderilenle
  Aynı · Pazaryerinde Uygulandığı Bilinmiyor"); only a value read back from the catalog (Source IMPORT) is.

## Exchange claims ("Değişim", 18 Nov 2026)
- getClaims has no claim-type field and no refund/exchange request field. Its only documented exchange datum is
  `replacementOutboundpackageinfo` ("Değişim giden paket bilgisi (değişim yoksa boş)": cargo, `packageid`, `items` =
  claim item ids; trendyol-api-son.md:6850-6858 sample, :17450-17478 schema). The "İade Sebepleri" table
  (trendyol-api-son.md:6996-7037) lists ids and names only, no `code` strings and no customer exchange reason; 2006
  "Analiz Değişim" is a Trendyol (analysis) reason. The seller's reject reasons 2101 "Sipariş sorusundan gelen değişim
  talebi" and 1851 "Ürün değişimi yapıldı" (getClaimsIssueReasons, :7150-7162) are what the seller sends, not what the
  claim carries.
- Live code: `customerClaimItemReason.code` WRONGCHANGEREQUEST (the customer note is Trendyol's automatic note
  about an exchange), order 1000000001 (placeholder; the real number is not kept in this public repo), claim of 12 Nov 2026, WaitingInAction; the owner called it an exchange
  (18 Nov 2026). It was the only one among the live Trendyol claims (18 Nov 2026; the others: BIGSIZE, SMALLSIZE, DISLIKE,
  UNDELIVERED, WRONGORDER, ABANDON, WRONGITEM, UNDELIVEREDINT, OTHER, DAMAGEDITEM, FAKEPRODUCT).
  The claim's raw JSON is not stored, so whether live claims carry `replacementOutboundpackageinfo` is **unverified**.
- Code: `ReturnCustomerRequestPolicy.FromTrendyol` sets `CustomerRequest` CHANGE for that code only; a replacement package
  may cover one item, so it never makes the whole claim an exchange (review, 18 Nov 2026), and the reason text is never
  searched. Shown as the "Değişim Talebi" tag; the reason reads "Yanlış gelen ürünümü değiştirmek istiyorum" (Trendyol's
  seller panel). Nothing infers "exchange made": `ResolvedWith` stays null on Trendyol unless the owner marks it.
- Invoice: only Hepsiburada's exchanges take no units back (`ExchangeNoReturnPlatform`). A Trendyol exchange request
  Trendyol accepted (48-hour auto-acceptance, an approval in its panel) may be a refund, so it counts as a return as
  before; its detail tells the owner to check in Trendyol's panel. The reports also count exchange requests apart, for
  information (`ReportSummaryView.ExchangeClaims`).
- No exchange action in the API: Trendyol's seller panel handles it with "Değişim Yap" (owner's screenshot, 18 Nov
  2026). approveClaimLineItems (trendyol-api-son.md:7044-7084, "İade Siparişleri Onaylama") is documented for returns
  only, so the panel never approves an exchange request (`ReturnCustomerRequestPolicy.ApprovalBlocked`, error
  TRENDYOL_EXCHANGE_APPROVE_IN_SELLER_PANEL; no bulk selection; a queued approval is not sent). createClaimIssue stays.
- A made exchange comes back **Rejected** (1000000001, exchanged with "Değişim Yap", live Rejected 13:55Z 18 Nov 2026);
  a rejected claim never counts as a return. The owner (owner or admin) marks it "Değişim Onaylandı Olarak İşaretle"
  (POST `returns/{id}/exchange-approved`, panel only): ResolvedWith CHANGE, `ResolvedWithSource` MANUAL, audit
  RETURN_EXCHANGE_MARKED_APPROVED. It then lists in Onaylananlar (wire EXCHANGE_APPROVED, TabGroup APPROVED; one rule in
  `ReturnQueryService.ReturnStatusWire`, repeated by `ReturnCardColumns` and the tab filters/counts), leaves the
  refused-return cards and keeps Stoğa Ekle. "İşareti Kaldır" undoes it; a read that shows the claim no longer rejected
  drops it and opens RETURN_EXCHANGE_MARK_LAPSED.
- An open claim is read again by RETURN_STATUS_SYNC; a closed one only while RETURN_SYNC / RETURN_RECONCILIATION
  (3/90 days by lastModifiedDate) brings it back. `CustomerRequest` is kept once known.
- Exchange resend (owner, 18 Nov 2026): Siparişler › Yeniden Gönderimler listed only packages with `createdBy`
  transfer/resend/replacement and an origin package (`OrderQueryService.OrderList` RESENT, `ShipmentPackageClassification`),
  which Trendyol's order reads never return (11 Nov diagnostic above), so 1000000001's exchange was not there. Now the
  claim's `replacementOutboundpackageinfo` (package id not 0, carrier, tracking number and link) is stored on the claim
  (`ReturnClaim.Replacement*`, kept once read) and an order is in that tab when its exchange claim names the package or
  the owner marked it "Değişim Onaylandı"; it waits for the carrier until the package's tracking link is known. The
  row reads "Değişim". Whether live claims carry the block is **unverified**: the worker logs one Information line per
  exchange claim read ("replacementOutboundpackageinfo present=…, package id=…", no content).
- Exchange package as an order package (18 Nov 2026): the 11 Nov diagnostic asked v2 `shipmentPackageIds=<resend>,<first>`
  with a date window and got only the first package; whether an exchange package (1000000001 → 2000000001) comes back
  was asked by a second read-only diagnostic with the same queries. The Yeniden Gönderimler row shows the claim's
  package data (no label print, no invoice actions on it).
- Diagnostic result (ran 18 Nov 2026 22:47Z, read 23 Nov 2026 from its resolved operational issue; the code of both
  diagnostics is removed, their `TRENDYOL_…_DIAGNOSTIC…` cursors in `integration.sync_cursors` stay): v2 `orderNumber` with and without dates, v1
  `orderNumber`, v2 `shipmentPackageIds` with dates and the stream page all answered 200 **without** package 2000000001;
  only getClaims `orderNumber` held it. So **the order API does not return an exchange package**; only the claim names it.
- The live claim's block is spelt `replacementOutboundPackageInfo` (capital P) and holds only `items`, `packageId`,
  `cargoProviderName` and `cargoTrackingNumber` (a JSON number): **no `cargoTrackingLink` and no status** (same answer).
  The tracking number is there before the parcel leaves, so neither it nor the missing link says whether it was shipped.
- Exchange resend closing (owner, 23 Nov 2026, order 1000000001 stuck at "Yeniden Gönderim · 1 Paket"): the row and the
  card's not-shipped count (`OrderQueryService.OrderList` RESENT + resentNotShipped) wait until the claim's tracking link
  is known or the owner marks it "Kargoya Verildi Olarak İşaretle" (POST `returns/{id}/replacement-shipped`, owner/admin,
  audit RETURN_REPLACEMENT_MARKED_SHIPPED, `ReturnClaim.ReplacementShippedAt`/`ReplacementShippedSource` MANUAL; panel
  only, "İşareti Kaldır" undoes it). A tracking number alone closes nothing. RETURN_STATUS_SYNC reads such closed claims
  again by claimIds (`RereadTrendyolExchangeResendsAsync`, cursor RETURN_EXCHANGE_RESEND, one request an hour at most,
  30 days after the claim's lastModifiedDate), so a link Trendyol adds later closes the row by itself. The card's gear is
  a separate typed reminder (`orders-resend-reminder`, live 0): typing 0 there never removed the exchange row.
