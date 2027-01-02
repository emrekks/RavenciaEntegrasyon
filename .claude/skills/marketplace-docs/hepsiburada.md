# Hepsiburada

Docs: https://developers.hepsiburada.com/tr/companies/hepsiburada (older: `/hepsiburada/reference/...`,
changelog `/hepsiburada/changelog/...`). Both return 403 to WebFetch; use WebSearch snippets or the browser.

Code: `Adapters/Hepsiburada/` — `HepsiburadaHttpClient.cs` (+ the `HepsiburadaHttpClient.*.cs` partials: Catalog, Connection, Invoices, Orders, PriceInventory, ProductWrites, Returns, Transport), `HepsiburadaPackageOperations.cs`,
`HepsiburadaQuestions.cs`, `HepsiburadaJsonMapper.cs` (+ `.Catalog.cs`, `.Invoices.cs`, `.Orders.cs`, `.Packages.cs`, `.ProductImports.cs`, `.Returns.cs`), `HepsiburadaAuthenticationHandler.cs`,
`HepsiburadaRateLimitHandler.cs`, `HepsiburadaWebhookVerifier.cs`, `HepsiburadaInvoiceDeliveryPolicy.cs`.

## Connection
| Service | Prod | SIT |
|---|---|---|
| OMS (orders, packages, claims) | `https://oms-external.hepsiburada.com/` | `https://oms-external-sit.hepsiburada.com/` |
| Test order stub | — | `https://oms-stub-external-sit.hepsiburada.com/` |
| Listing (price, stock, shipping) | `https://listing-external.hepsiburada.com/` | `https://listing-external-sit.hepsiburada.com/` |
| Catalog | `https://mpop.hepsiburada.com/product/` | `https://mpop-sit.hepsiburada.com/product/` |
| Questions | `https://api-asktoseller-merchant.hepsiburada.com/` | `...-sit...` |

- `Authorization: Basic base64(integratorUsername:serviceKey)`, `User-Agent` = integrator name, merchantId =
  `ExternalStoreId` in the path. If the username fails the code retries with merchantId as username and saves it.
- Service key: Satıcı Paneli › Hesabım › Bilgilerim › Entegrasyon › Entegratör Bilgileri. The integrator user is the software's, the
  same for every store (`IntegratorIdentity.HepsiburadaUsername`): the seller authorises it there with Entegratör Ekle and gets a
  service key for it; the authorisation takes up to 2 hours. Whether Hepsiburada lets any seller add it is not known (28 Dec 2026).
- `Hepsiburada:AuthenticationMode` defaults to `UNVERIFIED` (blocks calls); production sets `BASIC`.
- ticket-api (product update) names Bearer auth; a 401 there is `HEPSIBURADA_PRODUCT_UPDATE_AUTH_REJECTED`.
- SIT (a STAGE connection) writes only while the write switches are on (owner decision, 10 Dec 2026): the server's
  `FeatureFlags:ExternalWrites` and the connection's own switch, like a PRODUCTION connection. With either off, the
  manual price/stock upload, package create/unpack/cargo actions, return decisions, product create/update, questions
  and the test order are refused (`EXTERNAL_WRITES_DISABLED` or the panel send's blocked code) and no call goes to
  Hepsiburada. For the certification run switch both on for that connection first. With them on, the SIT behaviour is
  unchanged (SIT hosts above, the upload built from the imported offers, the test order from an imported hbSku, no
  RETURN_WRITE evidence demanded). No STAGE connection skips the switches any more, Trendyol's and E-Faturam's included
  (`IntegrationRuntimePolicy.AllowsManualWrite` needs both for every environment).

## Limits
- Code buckets: catalog (mpop) 180/min is one bucket per egress IP shared by every account (`hepsiburada:egress:catalog`;
  official docs, Katalog Ürün Giriş Önemli Bilgiler: "180 istek/1 dakika" for each IP); if the shared limiter is down each
  process sends one catalog call and one product update a minute, so six processes stay under both quotas (the other buckets, and n11, Pazarama and PTT AVM:
  a third of the bucket's rate, `SharedRateLimits.WaitLocallyAsync`). With `Hepsiburada:CatalogSharing` `on` a 429 of the mpop host halves everybody's catalog pace for 30 minutes (`HepsiburadaAddress`). Per account: oms 600/min, listing
  100/min, asktoseller 60/min (undocumented), finance 60/min (the `mpfinance-external` host, accounting records
  `transactions/merchantid`; undocumented). Money text in the catalog uses a decimal comma ("130,50").
  (`HepsiburadaRateLimitHandler`, 2026-11-05)
- Product update (mpop `ticket-api`, upload and status) has its own documented quota: "100 istek/1 dakika" for each IP
  (official docs, Ürün Güncelleme Önemli Bilgiler). Code: a second bucket shared by every account
  (`hepsiburada:egress:product-update`), taken besides the catalog token. `Hepsiburada:ProductUpdateQuota` is `enforce` on live
  (one every 0.9 s, at most 67 in any minute; the rest waits); `shadow` (the code's default) only counts.
- Catalog share (`HepsiburadaCatalogShare`): a workspace beside the installation's own takes a token of its package's allowance
  (`hepsiburada:workspace-<id>:catalog`) and one of all such workspaces' 60 a minute (`hepsiburada:workspaces:catalog`) before the
  common catalog token; `Tenants:Quotas` is `enforce` on live, `shadow` only counts. `Hepsiburada:CatalogPacing` is `even` on live (one every 0.4 s,
  150 a minute); `burst` (the code's default): 36 at once, then 144 a minute.
- Repo docs say orders 1000/s and catalog 180/min per IP; a May 2024 changelog snippet says 10k per 10 s
  (**unverified** directly). Jan 2026 changelog: catalog burst measured in 5 s windows, excess blocks the IP and
  unblocking needs a ticket with a static IP (number **unverified**).
- Reads `X-RateLimit-Limit/Remaining/Reset` and `Retry-After`; retry waits Retry-After, else the reset time; a 429
  whose wait reads 0 or less waits 1 s (`HepsiburadaHttpClient.MinimumRateLimitWait`, scan B-10, 25 Nov 2026).
  Request id header `X-Request-Id`. Timeout 30 s.
- Seller cancellations max 100 per day. Inventory upload: adapter caps 1000 items (Hepsiburada documents 4000, below);
  the price-inventory result check in `PriceStockService.SyncPriceInventory.cs` uses the same constant (`MaxInventoryUploadItems`).

## Windows and paging (offset + limit, always both)
- Paid orders `GET orders/merchantid/{m}`: `begindate`/`enddate` max 24 h (else `HEPSIBURADA_ORDER_WINDOW_TOO_LARGE`),
  limit ≤ 100, no dates = last day only. Imports only OPEN/UNPACKED orders inside 1 month.
- Packages `GET packages/merchantid/{m}`: 24 h window, limit ≤ 10, **Open packages only**. Shipped / delivered /
  undelivered come from `.../{status}` with limit 50 and a 1-month lookback (**unverified** on the web).
- Cancelled orders and missing-invoice lists: limit ≤ 50; missing-invoice has no date filter, covers the last month
  (the code's assumption; the OpenAPI text says "all packages").
- The missing-invoice list decides INVOICED by absence for orders whose detail has no `hasInvoice`. It is read by
  offset and shrinks as invoices are uploaded, so since 6 Nov 2026 it is read twice, a pass whose pages give different
  totals changes nothing (HEPSIBURADA_MISSING_INVOICE_FEED_MOVED), and a package listed in either pass stays
  NOT_INVOICED (`HepsiburadaMissingInvoiceStatusPolicy`).
- Open packages: the docs spell the paging parameter `Offset` (`hepsiburada-api-son.md:15232`, also `status/unpacked`
  :16584), every other OMS list the code calls takes `offset` (orders :14893, cancelled :14979, delivered :15390,
  missing-invoice :15464, shipped :16504, undelivered :16685, claims :27757); the code sends `offset`. Whether the
  service reads both is **unverified** (live never had ≥ 10 open packages in one window; query strings are not
  logged). Since 6 Nov 2026 a next page with the same packages closes the window with HEPSIBURADA_PACKAGE_OFFSET_IGNORED
  instead of looping. To settle it: on SIT with ≥ 11 open packages compare `offset=10` and `Offset=10`.
- Paid-order list: the live queue of lines waiting to be packaged (:8391-8399), `begindate`/`enddate` filter the day the
  line was added (:14880-14888), `totalCount` is the count at that moment (:18089); an unpacked package puts its lines
  back (:9222). Read by offset, so since 6 Nov 2026 a 24 h window whose pages give different totals is read again from
  its start, at most twice (`NextHepsiburadaOrderPage`). Live 6 Nov 2026: every late
  order matched a worker outage, none a page shift.
- Questions: `minModifiedAt`/`maxModifiedAt` are `date-time` with no zone in the docs (:23240-23273); the code sends
  UTC ISO with offset and the service honours it: live, a question asked 19 Oct 07:22:07Z came back on a read whose
  upper end was UTC now (a 3 h shift would have left it out). No range limit or oldest date is documented for the
  question list (`hepsiburada-api-son.md` ~23040-23273, checked 29 Nov 2026); after a gap longer than the 7-day live
  window the read goes back to a day before its last success, at most 1 month (PlatformHistoryLimits, panel cap).
- Accounting records (`transactions/merchantid`): one of the four date ranges is required, limit ≤ 100; no longest range
  or oldest date is documented ("Muhasebe Önemli Bilgiler", `hepsiburada-api-son.md` ~19560-19600). The code reads
  30-day windows; since 29 Nov 2026 a run whose last success (FINANCE cursor) is older than LookbackDays (60) goes back
  to a day before it, at most 180 days (`FinanceGapPolicy`, the setting's own ceiling, not an API limit).
- Claims `GET claims/merchantId/{m}/status/{Status}`: limit ≤ 100; `beginDate`, `endDate`, `statusBeginDate`,
  `statusEndDate`. Status must be PascalCase ("Wrong Claim Status" otherwise). First read 30 days; incremental passes
  look back ≥ 2 days because the status filter misses claims; the first pass that starts in each clock hour is full,
  decided by when the last complete pass started (the RETURNS watermark), not when its job ended (since 7 Dec 2026; a
  pass straddling the hour used to push the full pass to the next hour, so a missed claim waited about two hours).
- Order history first read: 1 month (the package feeds only cover a month). Catalog `page` from 0, `size` ≤ 100.
- Listings `GET listings/merchantid/{m}` (offline doc, OpenAPI `getListings` "Listing Bilgilerini Sorgulama"): only
  `offset` and `limit` (both required), `hbSkuList`, `merchantSkuList`, `salable-listings`, `notsalable-listings`,
  `updateStartDate`/`updateEndDate` and `productId`. No sort, no cursor: no stable order can be asked for.
  `HepsiburadaSku` is documented as the listing's unique id ("Listinglerin Hepsiburada tarafındaki uniqueId değeridir").
  The list moves under an offset read: live 8 Dec 2026, three hourly reads of the same total read one
  listing twice and never read its neighbour, so its linked variant showed "Pazaryerinde Yok". Since 9 Dec 2026 a
  comparison read drops a hepsiburadaSku it already read in that run and counts the move (`ListShifts`, also when the
  total changes between pages); a linked variant such a read did not see is "Okunamadı" with
  `MarketplaceComparisonNotes.ListShifted`, never missing
  (`src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/MarketplaceComparisonJob.cs` › `RecordMissing`).
  The plans treat it as before (deep run sends, hourly holds). Not re-read in the same run.
- Every size is a product of its own there. Live 25 Dec 2026: of the 940 panel cards linked to Hepsiburada 751 have variant links and no
  product link, so a variant link stands without one. Eşleştirmeyi Dene links each asked variant by its own `merchantSku` or barcode
  (`ModelLookupProfile.LinksByOwnCodeOnly`) and writes no product link; the whole Ürün Eşleme still keeps one product link a card.
- Listing page size (offline OpenAPI `getListings`, `hepsiburada-api-son.md` ~4900-5030, answer ~6355-6378): `limit` default
  10, **no maximum documented**; the answer names `totalCount`, `limit` and `offset`, none nullable. The code asks 10 until
  the connection's read probe proved a larger page ("Sayfa Boyutunu Dene", connection window, owner/admin;
  `HepsiburadaListingPageProbe`: the first 100 listings at 10, 50 and 100, at most 13 GETs, writes only the size row below).
  A size is accepted only when the answer names it back, fills the page and gives the same listings in the same order as
  the read at 10; the largest accepted one is taken, a size proven before stands when this run got no answer about it, and
  a run that learned nothing about 50 or 100 records nothing. What live answers is not recorded in this repository: read
  the size row or the log line.
  Result: audit log and API log `HEPSIBURADA_LISTING_PAGE_PROBE`, and `integration.sync_cursors`
  `HEPSIBURADA_LISTING_PAGE_SIZE` (`OpaqueCursor`: Size, Source PROBE / REFUSED / RESET, At, Note). No row = 10.
  Only the walk of every listing takes that size (`HepsiburadaListingWalk`; `Hepsiburada:ListingPageSize`, default 100, is
  the ceiling); lookups, `hbSkuList`, `ModifiedAfter`, order and package reads keep theirs. The size stays in the walk's
  cursor (`offset:limit`; a plain offset is 10), so it never changes mid-run except on a 400/422: the same offset is
  asked at 10 (`offset:10`, the walk keeps the rules above 10) and 10 is stored. A missing total, or an empty page before it, is an error that is retried, never the
  end. Above 10 the answer's offset must be the asked one, and distinct listings ≠ total counts as a moved list.
  Live to 22 Dec 2026, at 10: 109 completed reads, listings read ≠ total in 10, the same 10 that counted a move.

## Time
Istanbul local time without an offset (`2026-10-19T14:19:58`), parsed as UTC+3. Queries sent as `yyyy-MM-dd HH:mm`
Turkey time (`HepsiburadaJsonMapper.QueryTime`). Migration `20261019140000_CorrectHepsiburadaTurkeyTimes` fixed old rows.

## Endpoints
| Purpose | Call |
|---|---|
| Orders / detail / cancelled | GET `orders/merchantid/{m}`, `.../ordernumber/{n}` (has `hasInvoice`), `.../cancelled` |
| Packages | GET `packages/merchantid/{m}`, `.../{status}`, `.../packagenumber/{p}`, `.../missing-invoice`; POST `packages/merchantid/{m}` (create) |
| Package actions | POST `.../packagenumber/{p}/unpack`; GET `.../changablecargocompanies`; PUT `.../changecargocompany`; GET `.../labels?format=zpl|base64zpl|pdf|png|jpg` |
| Packageable lines | GET `lineitems/merchantid/{m}/packageablewith/lineitemid/{id}` |
| Invoice link | PUT `packages/merchantid/{m}/packagenumber/{p}/invoice`, then read back until `INVOICED` (2, 3, 5 s) |
| Claims | GET `claims/merchantId/{m}/status/{s}`; POST `claims/number/{n}/accept`, `/preapprovalconfirm`, `/reject` |
| Listings, price and stock | GET `listings/merchantid/{m}`; POST `.../inventory-uploads` (+ GET `/id/{id}`); POST `.../shipping-info-uploads` |
| Product import | POST `api/products/import?version=1` (multipart → trackingId); GET `api/products/status/{trackingId}?version=1` |
| Product update | POST `/ticket-api/api/integrator/import?version=1`; GET `/ticket-api/api/integrator/status/{id}` |
| Categories | GET `api/categories/get-all-categories?leaf=true&status=ACTIVE&available=true&version=1`, `api/categories/{c}/attributes?version=2`, `.../attribute/{a}/values?version=5` |
| Questions | `api/v1.0/issues[/{id}[/answer|/reject]]` (1 waiting, 2 answered, 3 rejected, 4 expired) |
| Stage test order | POST `orders/merchantId/{m}` on the stub host |

Order detail (`.../ordernumber/{n}`): whether it carries the order's own change time is **unknown** (not in these notes, not
checked against the docs or live; the fixtures have none). The code reads `lastStatusUpdateDate`/`lastModifiedAt` when present and
falls back to `orderDate` (`HepsiburadaJsonMapper.Orders.cs`, `Order`), so on an order whose package has moved a detail read may
count as older than the order although it was read just now.

## Sale state (T2-D30, 2026-11-05)
- Listing API `isSalable` ("Listingin satış durumunu belirtir. True: satışta / False: satışta değil"), with
  `isSuspended`, `isLocked`, `isFrozen`, `deactivationReasons`. Source: offline doc `#### Listing Bilgilerini Çekme`.
- Live reasons (import staging 2026-10-22): `StockIsLessThanOrEqualToZero` alone (most),
  `PriceIsLessThanOrEqualToZero`+stock, `ByMerchant`+stock (once); `isSalable=false` exactly when stock is 0.
  Code: `HepsiburadaJsonMapper.SaleStateReason`.
- Who records it: the nightly LISTING_VERIFY (~01:00 UTC) and, since 19 Dec 2026, every comparison read too (the hourly Stok ve
  Fiyat Kontrolü read, `MarketplaceComparisonPolicy.RecordsSaleState`). Live 18 Dec 2026: MZ048 published 13:42 UTC, matched
  13:53 (links LISTING_PENDING), the 21:50 hourly read saw all 24 listings SAME, yet their sale state stayed null until the night.
  A comparison records only the sale state: a LISTING_PENDING link still waits for the verification to heal it.

## Sale open/close from the panel (18 Dec 2026)
- `POST listings/merchantid/{merchantId}/sku/{sku}/deactivate` closes a listing, `.../activate` opens it; path `sku` is the
  HepsiburadaSku (the listing's unique id; the link's ExternalId), header User-Agent, answer 200 "Success" with no body
  (offline `hepsiburada-api-son.md` "Listing Satışa Açma/Kapatma" ~4465 and OpenAPI `activateListing` / `deactivateListing`
  ~5889). One listing a call, synchronous: no tracking id, the answer is the result (`HepsiburadaSaleStatus`,
  `SaleStatusAnswers`). Listing bucket 100/min.
- "Stok ve fiyat bilgisi 0 olan listingler bu endpoint üzerinden satışa açılamaz" (~4469), and FAQ 8 (~112): a closed
  listing opens again by the activate call or by "ürüne stok ve fiyat bilgisi besleyerek". So while the panel keeps it
  closed its price and stock sends pause (offers INACTIVE), and an opening sends what it owes first, then activates
  (`SaleStatusPlatform.StockBeforeOpening`). The error body of a refused call is not documented: a 4xx is read as
  Hepsiburada's refusal of that listing, shown with the body's own code and message fields made safe; on an opening a
  stock or price of 0 is named only as a possible reason. A 5xx/timeout is unclear for that listing.
- Each listing gets its own answer (review of 18 Dec 2026): a refusal or an unclear answer is the listing's line and the
  calls go on. A refused sign-in or access (401/403), a quota (429) or the panel's own circuit stops them: the listings not
  asked yet are "not sent" (`SaleStatusAnswers.NotSentCode`), never unclear; the job asks them again as a unit of their own
  (`SaleStatusJobService.SplitUnsentAsync`), and "Manuel Yeniden Dene" sends a refused unit again under a new effect record
  (`SaleStatusUnit.Attempt`); a partly refused unit hands its refused listings to a unit of their own on that retry, with
  the offers this request moved for them (`SaleStatusOffers.SplitOffAsync`; the unit left behind reads by a code it still holds). Two unclear
  answers in a row stop the calls the same way. The split-off listings are never asked in the same turn: the job waits the
  quota's Retry-After (carried on the not-sent line), 2 min after unclear answers, else 30 s. Error bodies: code and message
  fields (an "errors" list too) or a short text, with links, e-mail addresses, phone numbers and token-like strings masked.
- An opening whose owed stock already went and whose own call then fails at call level (401/403, 429, circuit) keeps its
  brought-back offers and says "listing stok gönderimiyle açılmış olabilir, stok gönderimi sürüyor" (job and issue): the stock
  send may have opened it. A refused opening is read after the usual 30 s; the final undo of an opening the list still shows
  closed touches only the asked listings (a refused one read open keeps its sends). An opening given up after the four-hour stock
  wait while its stock send is still queued or running keeps its brought-back offers too, and says so.
- A price and stock send opens a closed listing by itself (`SaleStatusPlatform.StockSendOpens`): a refused opening keeps its
  brought-back offers until the list is read, and pauses them again only when it reads the listing closed (BY_SELLER);
  read on sale, the sends go on and the owner is told. A closing the list still shows on sale after the read rounds keeps
  its sends paused (resuming them would open it) and goes to review (`HEPSIBURADA_SALE_STATUS_NOT_APPLIED`).
- Read-back: the listing read (`hbSkuList`, one SKU a read; `ListCatalogAsync` tries `productId` first, so two calls)
  shows a closed listing isSalable=false with `deactivationReasons` ByMerchant → BY_SELLER (live 22 Oct 2026 saw it once).
  Only BY_SELLER is the panel switch's closing; isSuspended / isLocked / isFrozen are Hepsiburada's own (unknown).
- **Unverified on live** (no call made yet): whether activate on an already open listing answers 200, and whether a
  stock-only upload to a ByMerchant-closed listing opens it (the FAQ says stock and price together).

## Statuses (own mapping in `OrderModels.cs`)
OPEN/UNPACKED → New; PROCESSING → Processing; PACKAGED/INVOICED/READY_TO_SHIP → ReadyToShip; SHIPPED/INTRANSIT →
Shipped; DELIVERED; UNDELIVERED → Undelivered (Teslim Edilemedi, as elsewhere; it was OnHold/Askıda before 5 Nov 2026,
so a sale invoice was not stopped); CANCELLED* (BYMERCHANT/BYCUSTOMER/BYSAP) → Cancelled; RETURNED.
An order without packages whose lifecycle status is unknown (or a new order read without one) is MANUAL_REVIEW, never
NEW; a read of a known order carrying no status keeps its status; the lifecycle sweep re-reads unpackaged
MANUAL_REVIEW orders. Code: `HepsiburadaOrderLifecycleStatusPolicy.UnknownUnpackagedStatus`.
Defaults kept on purpose: a package of the open-packages list without a status is "Open" (the list returns only open
packages), and a paid-list order without paymentStatus is "Received" (only Shopify uses the payment status).
A line in `ClaimCreated` must not put the order on hold.
Claims: NewRequest, AwaitingAction, InDispute, Accepted, Rejected, Refunded, Cancelled, AwaitingPreApproval.

## Quirks
- Cargo barcode vs tracking number (14 Nov 2026): a package's `barcode` is its cargo barcode, given as soon as the
  package exists (Open): the open package list (`hepsiburada-api-son.md:9282` "Siparişin kargo barkod numarasıdır"),
  the package cargo read `.../packagenumber/{p}` (:9739 "Oluşturulan paketin kargo barkodudur"), the shipped/delivered
  lists (:10321, :10418, :10502), the Create Packages webhook (:13365, with `"status": "Open"`), and every order-detail
  line (`barcode` beside the product's `productBarcode`). `trackingInfoCode` comes later. Live read-only SQL: for hepsiJET
  the two are the same number (6275 + package number + check digit) on all 30 packages; for Aras Kargo they differ
  (5530000001: barcode 62200000000001, tracking 6520000000001). So the panel keeps it apart
  (`ShipmentPackage.CargoBarcode`, never `CargoTrackingNumber`), shows it on the order row only while no tracking number
  exists, and tracking links keep using the tracking number. The panel's own cargo sticker (1 Dec 2026) scans the
  tracking number; before it comes, the cargo barcode for hepsiJET only (live: barcode = tracking on every hepsiJET
  package). Aras is undecided (barcode and tracking differ on 3/3 and which one Aras scans is unknown), so Aras and
  other carriers keep the "Takip Numarası Bekleniyor" placeholder (`cargo-number.ts` `labelCargoNumber`). Hepsiburada's own label document (`.../labels`, read by the COMMON_LABEL job) is a separate path; none
  has been read on live yet (0 `shipment_documents`).
- Delivery address snapshot (1 Dec 2026, live key scan): `address` / `shippingAddressDetail` is the whole
  address text ending "... district town city"; `town` is the ilçe (most equal a Trendyol `district`), `district` the
  mahalle; no `fullAddress`, `address1` or `neighborhood`. `OrderSnapshotReader.ListAddress` reads only the standard
  keys, so the label rebuilds street, mahalle and ilçe from the detail's raw `shipmentAddressJson`
  (`shipping-label-data.ts` `snapshotLabelAddress`).
- Variants are separate listings grouped by `VaryantGroupID` ("Renk, Beden vb özelliklere göre ayrılan aynı ürünler
  için bu değerin aynı gönderilmesi gerekmektedir"): a new size or a new colour of a card already there is sent as new
  SKUs with the same group id and joins the group; each SKU carries its own images. Source: offline
  `hepsiburada-api-son.md` ~521 and ~532 (VaryantGroupID), ~819.
- The listing service calls the SKU `hepsiburadaSku`, not `hbSku`; stage uploads map merchantSku to hbSku first.
- The live-proven invoice PUT body sends a MIME `contentType` and no serialNumber/rowNumber; the schema copy differs
  and was never confirmed.
- No single-claim GET; action results are confirmed by the periodic status scan.
- Accounting record (`transactions/merchantid`): `id`, `amount {value, currencyCode}` (949 = TRY), `isIncome`, and
  the days `invoiceDate` / `orderDate` / `dueDate` / `paymentDate` (Istanbul time). Source:
  `HepsiburadaFinance.cs` and the guide's Kayıt Bazlı Muhasebe Servisi. A record without `id`, a readable
  `amount.value` or any of invoice/order/due day is not stored and opens a FINANCE_RECORD_INCOMPLETE issue; the rest
  of the 60-day read goes on (before 5 Nov 2026 one such record failed the whole job).
- A stored WillBePaid record that a complete read lists neither as WillBePaid nor as Paid (its due day inside the
  window) is not deleted or changed (its fate is unknown); a HEPSIBURADA_FINANCE_RECORD_DROPPED issue names it and is
  resolved when none is left (7 Dec 2026, B14A-14; none seen live so far). No lower bound on the due day: the issue stays
  open after the record's due day leaves the 60-day window, while it is still WillBePaid.
- Commission record types: `Commission` (the order's commission invoice), `CommissionRefund` and
  `CommissionInvoiceRefund` (given back on a return), `CommissionCorrection` (paid back for a VAT difference on a
  commission invoice), `OverseasCommissionRefund`. Each record carries `orderNumber` and `packageNumber`. Source:
  `hepsiburada-api-son.md:19600-19650` (Kayıt Tipi Bilgileri). Since 5 Nov 2026 the reports cost an order with its own
  `Commission` record (one per current package when they name packages) at the net of these records
  (debt − credit) and label it Gerçek Komisyon; otherwise the estimate (`ReportMarketplaceCommissions`).
- Commission VAT (live, 6 Nov 2026, every `Commission` record): the record charges 1.20 x the line's
  `commission.amount`: the line's amount and `commissionRate` are
  without VAT, Hepsiburada adds 20 % (`ReportBuckets.EstimatedCommission`).
- The seller's own discount (`merchantDiscount.unitPrice`, on package items also `unitMerchantDiscount` /
  `totalMerchantDiscount`) is already taken off `unitPrice` and `merchantUnitPrice`; it is never subtracted again, so a
  Hepsiburada order's and package's İndirim is 0. Live read-only SQL, 26 Dec 2026: on all 89 lines carrying it
  `merchantUnitPrice = unitPrice + hbDiscount` and `merchantUnitPrice + merchantDiscount` is a whole-lira list price; on all 81
  orders with one and a `Payment` record the payment equals the sum of `unitPrice` (none equals that minus the discount).
  `HepsiburadaSellerDiscountPostgreSqlTests` pins it for packages read apart. Again on 27 Dec 2026: on all 103 orders without a cancellation (89 with
  such a discount) the unit prices are the order's amount, and on all 96 with a `Payment` record, 18 of them with a return or a claim, the payment. The 7 cancelled lines kept
  their price and discount. No stored line has more than one unit, so a price a unit of several is not measured.
- Hepsiburada's own campaign discount: the line's `hbDiscount.unitPrice.amount`. Hepsiburada credits it as a `CampaignDiscount` record grossed up from the product's VAT to 20 %
  (100 at 10 % -> 109.09; `CampaignDiscountRefund` gives it back on a return). The order's and package's
  `totalPrice` is the price paid, without it. Since 6 Nov 2026 it is the line's `PlatformDiscount` and counts in the
  sale (`HepsiburadaJsonMapper.PlatformDiscount`); October's Hepsiburada sales then equal Payment + CampaignDiscount
  (at the product's VAT) − Return for every order.
- Other accounting record types seen live: `ShipmentCostSharingExpense` (cargo, 98.39 = 81.99 + VAT a hepsiJET
  parcel; live read-only, 25 Dec 2026, every record has a `packageNumber`: a parcel has one record per
  order line, adding up to its price, and a return's way back comes under a `packageNumber` of its own, about 196.78 in
  all, so count the distinct `packageNumber`s, not the records; the documented
  `ReturnShipmentCostSharingExpense` was never seen), `Stoppage` (1 % of the VAT-free payment) / `StoppageRefund`,
  `PaymentServiceCostReflection` (~0.87 % of the payment) / its Refund, `ProcessingFeeExpense` (13.19, rare),
  `CustomerSatisfaction` (150.00), `TotalPayment` (the week's payout, equal to its records to the kuruş).
- Service charges per order (live read-only SQL, 6 Nov 2026):
  `PaymentServiceCostReflection` (net of refunds) and `ProcessingFeeExpense` come to about 0.86 % of the
  sale; `ProcessingFeeExpense` (13.19) is rare. The reports take the order's own cargo, service
  and `Stoppage` records (`ReportMarketplaceCharges`) and, without them, the mean share of the payment its orders of the last
  60 days without a return were charged (`ReportLearnedFees`), 10.99 + VAT (`ReportPlatformCosts`) with fewer than five; a return gives the
  same share of the returned amount back (live, 2 Jan 2027: 0.871-0.875 % on every settled order); Fiyat Hesapla's hint shows the records' mean (`ReportPriceAssumptions`).
- What the cargo is billed by (live, Oct-Dec 2026): not the order's `totalDeci` (every hepsiJET order above
  2 desi was billed the 0-2 desi price, 98.39), and the barem by the price paid, without Hepsiburada's own discount (seen on one
  order: billed 91.19 = 75.99 + VAT; every other recorded hepsiJET order was billed 98.39, 25 Dec 2026).
- Accounting amounts include VAT: `amount = netAmount + taxAmount` on every record read, 0 tax on `Stoppage` (live
  read-only, 25 Dec 2026).
- Money objects carry `"currency": "TRY"` (e.g. `hepsiburada-api-son.md:8371`, `:12479`). Since 5 Nov 2026 an order
  with another, unknown currency value is refused with an issue and read again; a read without any currency is lira.
  The paid-order list (one item per line) no longer fails the page on one unreadable line: that order is read by
  number instead (its detail's packages count the line), and an order without its own `orderDate` is refused, never
  dated by a package event. With an unreadable line the order keeps Hepsiburada's stated amount instead of the lines'
  sum (`HepsiburadaHttpClient.PollAsync`, `HepsiburadaJsonMapper.PaidOrderLine`, `MarketplaceJobProcessor`).
- Webhooks: Basic auth only; answer within 5 s — more than 20 slow answers in an hour blacklists the feed. Changes
  made through the API are not echoed back as webhooks.
- A non-2xx answer makes Hepsiburada retry and mail the seller ("404 Not Found" with the RequestUri and body; the mail
  shows the merchant's other integrator's Base Url). A paused connection (Pasife Al, 12-14 Nov 2026) answered 404 from
  the route gate; its authenticated deliveries are now acknowledged, recorded (WEBHOOK_CONNECTION_PAUSED) and not
  processed. 8 deliveries came within one second at 14 Nov 00:23:50Z, ~6 min after reactivation (likely the retries).
- A 403 HTML page is a gateway block (HEPSIBURADA_GATEWAY_BLOCKED, RateLimit, 15 min); a 403 that is not a page stays
  HEPSIBURADA_ACCESS_FORBIDDEN (`MarketplaceErrorRules`, report item 16, 5 Nov 2026).
- A 429 of the catalog host (mpop) is named HEPSIBURADA_IP_RATE_LIMITED, because that quota is counted per IP and not per
  account (`HepsiburadaCatalogShare.NamedForCatalog`); the other hosts' 429 keeps the account's own code.
- Price/stock results list only the refused SKUs, so a SKU left out was applied: the one marketplace where an unnamed
  line counts as applied (the others settle it UNKNOWN, report item 14).
- Product images: order and package lines give `productImageUrlFormat`
  (`https://productimages.hepsiburada.net/s/777/{size}/110001289850735.jpg`); we put `500` in `{size}`
  (`MarketplaceSalesService`). The offline docs show the token only in examples and list no allowed sizes, so the panel
  does not ask for a smaller one (speed plan P9 skipped, 9 Nov 2026; source: Ravencia-API-Docs/hepsiburada-api-son.md,
  `productImageUrlFormat`).

## Exchange claims and the invoice (owner decision, 6 Nov 2026)
- The claim list carries `finalizedWith` ("Onaylanan talebin onay türü": `Refund` ücret iadesi, `Change` yeni ürün ile
  değişim; `hepsiburada-api-son.md:26135`, schema :28262). Stored as `ReturnClaim.ResolvedWith` (REFUND/CHANGE, null =
  unknown). The claim model has **no package field**: a replacement package is never named by the claim.
- The exchange product comes as an order item whose `creationReason` is `ClaimChangeAccepted` (other values: OrderCreated,
  OrderLineTransferred, OrderLineResend, DeliveryCreated; `hepsiburada-api-son.md:9097`, :9549, :12032, :13340). The
  item's raw JSON is kept in `OrderLine.SourceSnapshotJson` (live 23 Nov 2026: 65 HB lines, all `OrderCreated`; no
  exchange yet, so whether the item comes under the claim's own order number is **unverified**). Yeniden Gönderimler
  (`ExchangeResendRules.NotShipped`): an HB exchange is handed to the carrier when such a line of the claim's order has a
  shipped quantity (MARKETPLACE), else by the owner's "Kargoya Verildi" mark.
- HB's guide (Talep Önemli Bilgiler) asks for cancel + new invoice after an exchange:
  https://developers.hepsiburada.com/tr/companies/hepsiburada?category=hepsiburada-talep-entegrasyonu&product=talep-entegrasyonu&version=v1&guide=talep-onemli-bilgiler-2&view=guide
  The owner knowingly chose instead: re-send the SAME invoice link (no new invoice, no cancellation, no E-Faturam call).
- Rule (`ExchangeInvoiceResendPolicy`, `HepsiburadaExchangeInvoiceResend`): a claim Approved/Completed whose
  `finalizedWith` (or the panel's own confirmed approval) is Change and not Refunded, on an order whose sale invoice
  link was CONFIRMED on a package, queues one INVOICE_MARKETPLACE_DELIVERY job (dedup `hb-exchange-invoice-resend:{claim}`)
  that PUTs the same link to that package (`IsExchangeInvoiceResend`: no "empty before" check, no read-back; HB's 2xx
  is the result, a refusal fails the job). Package not certain (several delivered packages, claim line elsewhere),
  or the invoice delivery switch off: no send, an OperationalIssue `hb-exchange-invoice:{claim}` for the owner.
  Open claim, refund, unknown outcome, no invoice / not delivered yet: nothing. Live had no exchange claims on 6 Nov 2026.
- A re-send whose answer was lost (timeout, 5xx, a killed worker) is sent again by the job's retry, six attempts at most: the same
  PUT (package, link, number), pinned by `AResendWithoutAnAnswerIsRetriedWithTheSameRequest`.
- What this PUT answers: the guide page "Fatura Linki Gönderme" (`hepsiburada-api-son.md:9893`) lists 400 (the link's content is no PDF), 403
  (the package is another merchant's) and **409 "Conflict: Pakete ait fatura eklenmiş."** (the package already has an invoice); the Swagger of
  the same PUT (:15643) lists only 204/400/401/500. An exchange re-send always goes to a package that has an invoice, so by the guide it is
  refused with 409, the first time too; whether HB takes the same link again is **unverified** (no exchange on live up to 23 Nov 2026). A refusal
  fails the job and the owner's note says "yeniden gönderilemedi"; after a lost answer it does not tell whether the first one arrived.

## Job types
HEPSIBURADA_CONNECTION_TEST, _REFERENCE_SYNC, _PRODUCT_SYNC, _ORDER_SYNC, _ORDER_RECOVERY_SYNC (also reads packages,
cursor `PACKAGES`), _ORDER_STATUS_SYNC, _WEBHOOK_INGEST, _RETURN_SYNC, _ORDER_INVOICE_RECONCILIATION.

## Buyer kind (corrected 16 Nov 2026)
- No corporate/individual field anywhere in the order or package payloads. The docs only describe the fields: package
  `taxNumber` "Kurumsal müşterinin vergi numarası", `identityNo` "Müşterinin TCKN bilgisi" (`hepsiburada-api-son.md`
  schema ~17411-17478); order detail `items.invoice.turkishIdentityNumber` / `taxNumber` / `taxOffice` (~8640-8664).
- `11111111111` in `identityNo` / `turkishIdentityNumber` is NOT an individual flag (the 5 Nov note said so from the one
  sample at :13394, where `taxNumber` is empty). Live, 16 Nov 2026: order 4470000001 (seller panel: "Kurumsal Müşteri",
  company name, VKN, tax office) came with `turkishIdentityNumber` 11111111111 next to a valid 10-digit `taxNumber` and a
  `taxOffice`, and was wrongly issued an e-Arşiv to 11111111111.
- Shapes of the live Hepsiburada orders (read-only SQL, 16 Nov 2026): nearly all placeholder + `taxNumber` "" + `taxOffice`
  null; rarely the placeholder alone (no tax fields) or placeholder + valid VKN + tax office. No real personal TCKN seen.
- Sole proprietors (18 Dec 2026): order 4400000001 came with the placeholder `turkishIdentityNumber`, an 11-digit
  `taxNumber` that is a valid TCKN (a real-person taxpayer's tax number) and a `taxOffice`; Hepsiburada's seller panel
  showed it as "Kurumsal Müşteri" with "<number>/<office>" under Fatura Bilgileri. Live shapes then (read-only
  SQL): individual, placeholder + VKN + office, placeholder + 11-digit TCKN + office.
- Rule (`TrendyolEFaturamCanonicalPayload.HepsiburadaBuyerEvidence`): beside the identity field, placeholder with no tax
  number and no tax office = individual; valid VKN or valid 11-digit TCKN + tax office = corporate (lookup decides
  e-Fatura/e-Arşiv, recipient = that number); anything else (a number without office, office alone, a number whose check
  digits fail, real TCKN + tax number) = unclear, labelled "Kurumsal (Vergi No Belirsiz)" (never "Vergi No Yok"), and the
  invoice stops with EFATURAM_RECIPIENT_KIND_UNKNOWN for the owner.
- Guard on every marketplace (16 Nov 2026, `TrendyolEFaturamCanonicalPayload.SendsPlaceholderToCorporateTaxNumber`):
  an invoice whose recipient would be 11111111111 while the order's snapshots hold a company's valid VKN stops with
  EFATURAM_RECIPIENT_PLACEHOLDER_FOR_CORPORATE (`InvoiceIssuePolicy`).
- Invoice link (17 Nov 2026): Hepsiburada gets E-Faturam's permanent document URL, not the panel link
  (`MarketplaceInvoiceLinkPolicy`, efaturam.md "Permanent document URL").

## Report data gaps (7 Nov 2026)
- Advertising in the accounting records: the documented ad types are `AdSharingExpense`, `MarketingExpense` (and their
  refunds), `SponsorshipFee` ("Sponsorluk bedeli"), `FacebookAdExpense` ("MP Facebook reklam gideri"),
  `MarketingSupportParticipation` (influencer-ad orders' participation fee, and its refund) and
  `AdBalanceTopUpFromAllowance` (payout moved into the ad balance, and its refund) (`hepsiburada-api-son.md:19628-19680`).
  All but the balance top-up count as ADVERTISING (`HepsiburadaFinanceSyncJobHandler.Category`); the top-up moves money
  into the ad balance and is not the spend itself, so it stays OTHER.
- Live, 90 days to 7 Nov 2026 (read-only SQL): the OTHER records are only PaymentServiceCostReflection (+Refund),
  StoppageRefund, TotalPayment (the weekly payout total) and one CustomerSatisfaction, Description empty. No ad record,
  so no Hepsiburada ad was bought in that window; the panel's ad figures stay Trendyol's.
- Returns page sort (11 Nov 2026): `ReturnClaim.RequestedAt` is the claim request date the İadeler page sorts by (default "En Yeni İade Talebi"); a claim without it lists last, never guessed. Hepsiburada: `claimDate` (Istanbul local, `TurkeyDate`); `createdAt` is not taken (`HepsiburadaJsonMapper.ReturnClaim`).

## Long reads and late claims (13 Nov 2026)
- A full or first package read (one month, day by day) ends each finished day with a Continue and resumes a saved
  month younger than a day; the order part of that full job is not read again while its package month is unfinished
  (`ReadHepsiburadaPackageSyncState`, `HepsiburadaOrdersDoneForPackageBaseline`).
- A claim whose order is older than the 30-day history (or of unknown date) is taken when the panel holds the order;
  otherwise it is named in `HEPSIBURADA_RETURN_ORDER_OUTSIDE_HISTORY` while it may wait for the store's answer; the record
  closes once it is listed as Accepted, Rejected, Refunded or Cancelled, not one closed as an exchange (`HepsiburadaReturnHistoryPolicy.ImportsClaim`, `IsSettled`).

## Model link (Model Kaydı Faz 2, 14 Nov 2026)
- Hepsiburada has no model-level listing: no `marketplace_model_links` row is ever written (unknown stays unknown).

## Claim-built orders (15 Nov 2026, ADAPTOR-TY-HB-1)
- A claim carries `orderDate` and `line.price` / `line.totalPrice` as `{currency, amount}` (hepsiburada-api-son.md,
  awaitingaction sample around :26160). An order built from a claim (`HepsiburadaJsonMapper.OrderFromReturnClaim`)
  needs the order's own date and every line's price, takes lira when no currency is named (the order read's rule) and
  refuses an unknown one; it is stored with change time UnixEpoch, so the later order read always replaces it. A claim
  inside a replacement-package notification (`ClaimPackageOrder`) keeps the older lenient reading. Live 15 Nov 2026:
  2 Hepsiburada orders hold ClaimCreated lines, both with packages and amounts (none left half-built).

## Claim refund amount (25 Nov 2026)
- The claim list documents `RefundAmount` ("İade edilen tutarın bilgisidir") and `RefundCurrency` (hepsiburada-api-son.md
  "Talep Detayını Listeleme" :25925, :26004; the claim-package notification sample :26925 carries `"refundAmount": 0`
  on a rejected claim). Its list sample (:26160) shows no such key, so a claim without it is possible.
- "0 = not paid yet" is an inference from one docs sample (a rejected claim with `refundAmount` 0 and an empty
  `refundDate`), not a documented rule; what a reversed refund sends is unknown.
- `HepsiburadaJsonMapper.ClaimRefundAmount` takes a positive lira amount only (another currency = unknown) and only
  while the claim is `Refunded` with a non-empty `refundDate` when sent (live 25 Nov 2026: the one refunded claim
  snapshot had both) into `ReturnClaim.RefundAmount`. A fresh refunded read without it keeps the stored amount; a fresh
  read of a claim no longer `Refunded` clears it; an older snapshot (`IsStaleReturnObservation`) changes nothing. The İadeler
  row shows it as "İade Tutarı" (`ReturnMarketplaceAmounts.Line`, one-line claims). Before this the claim JSON was not
  kept, so only a claim-built order line snapshot showed it: live 25 Nov 2026, 1 of 9 Hepsiburada return lines (that
  snapshot's refundAmount was a positive number equal to the line price); the other 8 read "İade Tutarı —".
- Approval date of a refunded claim (26 Dec 2026): a `Refunded` claim carries no approval date. The one stored live snapshot of
  such a claim has `claimDate`, `preApprovalConfirmedDate`, `markedAwaitingPreApprovalDate`, `lastStatusUpdateDate`, `refundDate` and
  `finalizedWith`, no `acceptedDate` (docs show that key only in the accept notification, :26832). So a claim approved on
  Hepsiburada's side and refunded before the panel read it as `Accepted` has no `DecidedAt` (live: 21 of 22 refunded claims) and is not in
  İadeler "Bugün Onaylanan" unless the panel sent the approval; the refund date never stands in for it.
- Return amounts before the refund (1 Dec 2026): `refundAmount` exists only once the claim is Refunded, so a claim
  awaiting action showed every figure "—". The claim keeps no amount of its own then, but the order line (and the
  claim's line) carries per unit `unitPrice` (paid by the customer), `hbDiscount.unitPrice` / `unitHBDiscount`
  ("Hepsiburada tarafından uygulanan indirim tutarı") and `merchantUnitPrice` ("Merchant birim satış fiyatı";
  `hepsiburada-api-son.md` :9425-9437, claim line :25834-25850). Live read-only SQL 1 Dec 2026, 13 Hepsiburada return
  lines: `merchantUnitPrice = unitPrice + hbDiscount` on every line carrying all three, and all 10 refunded claims with
  an amount had `refundAmount = unitPrice × quantity`. `ReturnMarketplaceAmounts.Hepsiburada` shows Satış Tutarı
  (merchantUnitPrice, else unitPrice + hbDiscount), İndirim Tutarı (hbDiscount), Faturalanmış Tutar (unitPrice), each
  × the returned quantity, beside the claim's İade Tutarı when known. Read from the stored snapshot at query time: no
  backfill, no marketplace call. A missing field or a currency other than TRY stays "—". `merchantDiscount` (the
  seller's own) is not used: merchantUnitPrice is already after it (see "The seller's own discount" above).

## Product update status, field by field (18 Nov 2026)
- The ticket-api import asks for only the fields to change (so Hepsiburada's enriched values are not overwritten) and
  reads an empty attribute value as "delete it" (offline `hepsiburada-api-son.md` ~2817, request sample). So
  `HepsiburadaProductUpdateComposer.UpdateItem` leaves `warrantyPeriod` out when the card holds no warranty (26 Nov
  2026); a 0 is a known "no warranty" and is sent.
- `GET /ticket-api/api/integrator/status/{trackingId}` answers per item (`IntegratorImportStatusItemDto`): `hbSku`,
  `message`, `productStatus` (`COMPLETED` | `UNCOMPLETED` in the schema; live answers also carry review states the mapper
  knows, e.g. `WAITING_APPROVAL`, `IN_REVIEW`) and `updateResults[]` (`IntegratorUpdateResultsDto`): `fieldName`
  (`NAME`, `DESCRIPTION`, `KDV`, `BARCODE`, `IS_CUSTOMIZABLE`, `BRAND`, `DESI`, `WARRANTY_PERIOD`, `MEDIA`, `ATTRIBUTE`),
  `fieldResult` (`APPROVED`, `REJECTED`, `IN_PROGRESS`, `PARTIAL_APPROVED`), `rejectReason`, `attributes[]`.
  Source: offline `hepsiburada-api-son.md` ~3140-3250.
- `HepsiburadaJsonMapper.ProductImportStatus` counts a review state as `Succeeded` (the job goes on); the fields with
  `fieldResult = APPROVED` travel separately as `RemoteOperationLine.ApprovedFields`. Only those are recorded as the
  listing's last known values (`MarketplaceKnownListingValueStore`); a line still in review records nothing.
- The listing read (`listings/merchantid/{m}`) is a price/stock service: a listing that carries no `productName` /
  `description` leaves the title and description unknown (the mapper's stock-code fallback title is not Hepsiburada's).

## Pictures-alone update (12 Dec 2026, owner approved "dar istek")
- The offline doc asks for only the fields to change, so Hepsiburada's enriched values are not overwritten
  (`hepsiburada-api-son.md:2817`); the request table (:2722-2737) lists every field but `merchantId`/`hbSku` as one to send
  when it changes, and image1-image10 take a NEW URL to replace a picture (:2730). Only an attribute sent EMPTY is
  documented as deleting a value (:2817 sample); a field left out is not documented as cleared.
- So "Platformlarda Güncelle" with Görseller as the one product field sends `{merchantId, items:[{hbSku, merchantSku,
  image1..imageN}]}` (`HepsiburadaProductUpdateComposer.NarrowItem`), read from the card as the publication reads them
  (`HepsiburadaProductPublicationComposer.BuildNarrowAsync`), with no category, attribute, brand, price or stock: it
  needs no category mapping. A pick with any field but these and the two texts below keeps the whole package (golden
  `Fixtures/Catalog/hepsiburada-update-full-package.golden.json`). A variant without a public picture is refused; an item
  never goes without image1. Which pictures Hepsiburada keeps beyond the slots sent is not documented: watch the first
  live pictures-only update (status `MEDIA` field result) before relying on it.

## Name and description alone (23 Dec 2026, owner "Tek Başına Gitsin")
- Same source: the update's description (`hepsiburada-api-son.md:2817`) says "sadece güncellenmek istenen alanların iletilmesi
  önemlidir", so `productName`, `productDescription` and the images may go without the rest; the sample there carries the three in one
  item, so a pick of several is one request. The docs do not say what a left-out field does; its request table (:2722-2737) marks no field as required.
- So a pick of only Ürün Adı, Açıklama and/or Görseller from the product's editor sends `{hbSku, merchantSku}` and the picked fields
  (`HepsiburadaNarrowContent`, `NarrowItem`): an empty required attribute (Menşei) or a missing category mapping does not stop it. The name
  still carries the brand in front. An empty text is never sent. Any other product field, the delivery time included, keeps the package.
- From the Ürünler list (`POST /products/bulk-update-jobs`, one product or many) only Görseller goes alone while
  `HepsiburadaNarrowContent.BulkEnabled` is false; the name and description go in the package and stop there for an empty attribute.
- Result: the same job, status read (`NAME`, `DESCRIPTION` field results), late re-read and approval check as the pictures; a REJECTED is
  Hepsiburada's report, not proof (13 Dec 2026). **Unverified on live**: no name- or description-only request has been sent yet.

## Panel-hosted picture address (13 Dec 2026)
- Live 13 Dec 2026 00:27Z, SLR007VCD (7 colours, 42 variants, pictures-alone update): every variant came back `MEDIA`
  REJECTED "3. görsel için verilen linkte geçerli bir görsel yer almalıdır." within 2 minutes (status read). image1/2 were
  Trendyol CDN addresses ending in `.jpg` (taken); image3 was the panel's own
  `https://panel.ravencia.com/api/v1/public/product-media/{id}/content`: GET 200 `image/jpeg`, 744,220 bytes, baseline
  JFIF 2400x3600, 3 components (sRGB ICC), no redirect, 200 with an empty User-Agent too; but HEAD answered 405
  (`Allow: GET`) and the address has no file extension. First time Hepsiburada was sent that address; Trendyol took it in
  19 PRODUCT_UPDATE jobs (14 Nov-12 Dec). CrowdSec had no decision (HTTP scenarios in simulation), the media rate limit is
  6000/min. Caddy did not log `/api/v1/public/*` then, so what Hepsiburada requested is not known.
- Documented: the image URL must be reachable, is tried 5 times, png and jpg only (offline `hepsiburada-api-son.md:520`);
  every sample image URL ends in `.jpg`, and invoice links must be `.pdf` addressed (:80). Neither HEAD nor an extension
  rule is written down: the cause is HEAD 405 or the missing extension (probable, not proven).
- Since then the public endpoint answers GET and HEAD on the bare and the typed address `.../content.jpg` /
  `.../content.png` with one check (a typed address serves only its own type). Every other marketplace keeps the bare
  `.../content` (golden
  `Fixtures/Catalog/model-composers-panel-pictures.golden.json`). Caddy now logs `/api/v1/public/product-media/*`, so the
  next refusal shows Hepsiburada's requests (`/prod-logs journal caddy --grep product-media`). Marketplace fetches that
  got the picture are dropped from CrowdSec's HTTP scenarios (`deploy/crowdsec/ravencia-marketplace-pictures-whitelist.yaml`).
- A product job sends the payload stored in it (`integration.jobs.PayloadJson`, the URLs included):
  `JobOperationsService.RetryAsync` re-queues the same job. A job refused before this change (SLR007VCD, 13 Dec) sent
  again from the jobs screen still carries the address it was built with; a new "Platformlarda Güncelle -> Görseller"
  send builds the current one.
- Live 13 Dec 2026 12:44-12:47Z (a new pictures-alone update with the typed address): `MEDIA` REJECTED again, "3. görsel
  için verilen linkte geçerli bir görsel yer almalıdır". Caddy's access log shows Hepsiburada (193.28.225.x, browser-like
  User-Agents) fetched `.../content.jpg` twice with GET, 200 `image/jpeg`, all 744,220 bytes. So reachability, HEAD,
  extension and content type are ruled out. The refused file: baseline JFIF 2400x3600 (8.6 MP) with an embedded ICC
  profile (APP2); image1/image2 of the same items, Trendyol CDN JPEGs of 1200x1800 (~1.7 MB), were taken. Source: the
  live job's status read and Caddy's log of that window.
- Size and ICC are ruled out too (live 13 Dec 2026 13:42-13:45Z): Hepsiburada fetched the plain 1200x1800 JPEG copy
  without metadata (`.../content-1800.jpg`, 266,972 bytes, 200, twice) and refused it with the same `MEDIA` message.
  The picture is a size chart (logo, text, frame, drawing), which Hepsiburada's picture rules forbid (offline docs,
  "Gönderilecek Olan Görsellerde Dikkat Edilmesi Gereken Kurallar"). So "geçerli bir görsel yer almalıdır" also comes
  back for a reachable, well-formed picture whose CONTENT breaks those rules: read it as "not accepted", not as "not
  reachable" or "bad file". Source: Caddy's log of that window and the job's status read.
- Hepsiburada (publication, whole update, pictures alone) gets a stored JPEG or PNG as
  `.../content-1800.jpg` (`ProductPublicationComposer.BuildMarketplaceJpegPublicProductMediaUrl`): a plain 8-bit sRGB
  baseline JPEG (q 90), long edge at most 1800 px (aspect kept, never upscaled), transparency on white, no ICC/EXIF/XMP
  (`ProductMediaRenditions.RenderMarketplaceJpeg`), kept as `{tenant}/renditions/{id}-m1800v1.jpg`, tag
  `"{sha256}-m1800v1"` (the `v1` is `MarketplaceRenderVersion`, raised when the render changes), public immutable, GET
  and HEAD, the bare address's check. The copy is made at upload and by the worker's fill at start (a missing one on the
  first fetch); the composer makes a missing one before it builds the file and stops with `PRODUCT_MEDIA_COPY_FAILED`
  ("'SKU' için N. görselin Hepsiburada kopyası ... hazırlanamadı") when it cannot, rather than send an address that
  answers 404. The `.../content[.jpg|.png]` addresses still serve the original (stored job payloads hold them).

## Product update of a colour with variants not on Hepsiburada (1 Dec 2026, owner approved)
- ticket-api updates an existing product by `hbSku` (+ `merchantSku`); a variant Hepsiburada does not hold has no
  hbSku, so it cannot be in the file. Live (RYP003T): 7 colours, 28 variants, 18 linked; a new size on every colour (not
  created on Hepsiburada yet) made every colour refuse with HEPSIBURADA_HB_SKU_REQUIRED, though the matching had just run.
- Now (`HepsiburadaProductUpdateComposer.ComposeItems`): the file carries the linked variants only (same item shape, the
  validator's 1..1000 unique merchantSku/hbSku still holds; HB_SKU_AMBIGUOUS is checked among the linked ones); a variant
  with no link or an empty one is left out and answered back as `skippedVariants` of POST `/products/{id}/update-jobs`
  (`ProductUpdateSkippedVariant`: SKU, options "Lacivert / 2XL", code HEPSIBURADA_VARIANT_NOT_LISTED,
  `JobVariantResultPolicy.HepsiburadaNotListedReason`). A colour with no linked variant is still refused
  (HEPSIBURADA_HB_SKU_REQUIRED, "henüz ürün olarak yok … Önce Yayınla ile Hepsiburada'ya gönderin"). The dispatch-time
  upload carries the same linked variants.
- The draft's `Variants` are the sent ones: only their listing states take the payload hash; the job payload (and its
  approval check) names the rest in `NotSentVariantIds`, and UpdateProduct / ReconcileProductApprovalCore / the
  Mark*Result helpers leave them out (no IMPORT_ACCEPTED, no expected merchantSku line, no status written). İşlem
  Takibi lists them NOT_SENT with that reason (`JobOperationsService.VariantResultsAsync`).
- Panel: the update window's reach line counts them from the links it has ("N varyant Hepsiburada'da henüz ürün olarak
  yok …, gönderilmez", `familyUpdateReach`); after Gönder the result toast names them from the server's answer
  (`updateSkippedVariantLines`), as does the bulk update.

## Matched product, listing not there yet (1 Dec 2026)
- Live: the approval check took 3 new RYP003T sizes as MATCHED (hbSku HBCV…) at 13:37 UTC; the reconcile sent them stock
  at 13:41 and Hepsiburada refused all three (2× `ListingNotFound`, 1× `CandidateListingUpdatedException`). Later reads
  of the same trackingId answered those lines FAILED with "Can not update product in matched or in catalog progress
  status" (the documented message of Katalog Sürecinde / Ön Katalog Eşleşen, `hepsiburada-api-son.md` :634-643).
- So a create line MATCHED, or that message, does not mean the listing exists on the listing service. Since then the
  link is written `LISTING_PENDING` (`MarketplaceVariantLinkHealth.ListingPending`, `HepsiburadaListingPendingPolicy`):
  no price or stock in any send (`SkipsPush`), never broken, never judged by a scan or a refusal; a listing read
  (LISTING_VERIFY, product import: `MarkSeen`) clears it. The catalog-process line waits (APPROVAL_PENDING), not
  REJECTED, and turns an existing SUSPECT/REJECTED link of that size into LISTING_PENDING. An update approval
  (`UPDATE_APPROVED`) is of a listing on sale and writes no pending mark. The other marketplaces' approvals come from
  their approved/product lists (the listing itself), so the gap is Hepsiburada's only.
- A create file line with that message (live 1–2 Dec 2026: two creates of cards already in the catalog process were
  refused whole as PRODUCT_BATCH_REJECTED) is no refusal either (owner, 2 Dec: "bekliyor say"). The create's result read
  takes it as CREATE_RESULT_UNKNOWN and queues the approval check, which keeps it APPROVAL_PENDING (writing
  `LISTING_PENDING` on an existing link) and reads the trackingId seldom (`CatalogProcessRecheck`: half the wait, 30 min
  to 6 h), since its answer does not change; a listing read that saw the variant on sale, or the check's 7-day deadline,
  settles it. Yayınla does not send those barcodes again meanwhile. Text: "Ürün Hepsiburada'da önceki yüklemeden katalog
  sürecinde; Merchant Panel > Aksiyon Bekleyen Ürünler'den kontrol edin."
- Own creates whose approval was never read (owner, 21 Dec 2026; `OwnCreatedListingLinks`). Live: the RYP003T 2XL sizes created
  1 Dec 12:08 UTC (RYP003T-04, -08, -16, -20, -28 CREATE_ACCEPTED; -12 CREATE_REJECTED with the catalog-process text) got a status
  answer with hbSku and importStatus but an empty productStatus: no approval was read, no link made, five approval checks of their
  cards went to MANUAL_REVIEW (PRODUCT_APPROVAL_BARCODES_INVALID), and from 2 Dec every nightly comparison listed the six
  merchantSkus UNMATCHED with their hbSku (HBCV0000SUM9KJ, SSJWAI, STUEDL, SUL381, SSWNM3, SUKFAS). Since then the nightly listing
  verification links such a listing as an approval read would (ExternalId = hbSku, listing row and state LIVE) when the merchant's
  listing shows exactly the stock code the panel created it with, under exactly one hbSku, the listing row is CREATE_ACCEPTED (or
  refused only with the catalog-process text), it is the only listing row of the connection with that code, the variant has no
  link and no link holds the hbSku. The approval checks of cards whose every listed variant then has its link close CANCELLED
  (PRODUCT_APPROVAL_SETTLED_BY_READ). Nothing is sent again (Hepsiburada already holds them); price and stock follow the normal
  rules from then on (the panel is the stock source). No other matching: imported or never-created rows are left alone.
- IMPORT_ACCEPTED that never ended (22 Dec 2026, live: 15 imported RYP003T sizes on 5 cards since 10 Dec 23:15 UTC). It is written when an
  update's (or a create's) result was accepted; the approval check (reads the send's trackingId) moves it on. Job history: four updates of
  the same payload (1 Dec 16:29, 19:09, 20:11, 10 Dec 23:13); only the first got a check, which went to review
  (PRODUCT_APPROVAL_BARCODES_INVALID) and held the key product-approval:{connection}:{profile}:{hash}. LISTING_VERIFY saw every code each
  night but writes the link (LastSeenAt, sale state), never the listing row. Since then (`ApprovalCheckQueue`, five-minute policy pass, no call):
  a send not checked yet and younger than 7 days gets its check (key given up by the finished one); otherwise the listing read answers.
  A healthy link whose sale state was read after the send: LIVE (OFF_SALE too: the listing exists). A link NOT_FOUND / REJECTED / UNLINKED:
  UNKNOWN. SUSPECT, LISTING_PENDING or not read since: untouched. LastSeenAt alone is not taken: the approval check writes it too (live: 32
  LISTING_PENDING links carry one). UPDATE_REJECTED, REJECTED and APPROVAL_PENDING rows are never changed by the read.
- A create whose check ended with no answer (MANUAL_REVIEW with PRODUCT_APPROVAL_DEADLINE_EXPIRED or HEPSIBURADA_TRACKING_ID_REQUIRED) still counts
  as an own create for `OwnCreatedListingLinks`: a later listing read links it.
- `PARTIAL_APPROVED` in the update result is taken as partly applied (`UPDATE_PARTIALLY_APPROVED`, job note
  HEPSIBURADA_UPDATE_PARTIALLY_APPROVED), not as a full approval.

## Update result entries without their own result, approval keys (1 Dec 2026, evening)
- Live 16:29 UTC (Lacivert, Taş Rengi): every status value met was documented, yet one `updateResults` entry carried no
  `fieldResult` of its own; its `attributes[]` (IntegratorUpdateResultAttributeDto, schema :3190-3215) did. Since then
  such an entry is read attribute by attribute ("ATTRIBUTE Malzeme: reason"), never given a result of its own; an entry
  with neither stays a contract error naming its keys and raw values.
- Live 19:09 UTC the same two rows held an EMPTY `updateResults` entry (`{}`: no keys) beside real APPROVED/REJECTED
  entries; the attributes-only guess above was not what failed. The schema (IntegratorUpdateResultsDto :3217-3250) does
  not document an empty entry. Since then a null or key-less entry is set aside (counted as "boş kayıt: N" in an error
  summary) and the row is read from the rest; a row with nothing readable stays a contract error. A refused field's
  reason is its rejectReason, else its message, else its first rejectReasons text; without any, the field is named
  ("MEDIA: Hepsiburada reddetti, gerekçe yazmadı"). The update job's summary lists each refused size with that reason.
- "Bu ürün satıcının envanterinde mevcut değil" (ticket-api update, live 20:11 UTC, RYP003T04/11/12): the product is
  matched in Hepsiburada's catalog but the merchant has no listing for it yet. The docs: a new product goes through
  catalog checks ("Katalog Sürecinde") and only then "listing yaratılmış olur" (status Yaratıldı / Satışa Hazır, :828);
  "Satışa hazır olan listingleri envanter alanında görebilirsiniz. Satışa açmak için fiyat stok gönderilerek ürün
  satışa açılmalıdır" (:136). The create answer MATCHED came before that listing existed. Since then a link whose
  listing was never seen open (LISTING_PENDING, or SUSPECT/REJECTED ListingNotFound without any listing read, lookup
  found or applied price/stock line) is left out of content updates with HEPSIBURADA_LISTING_NOT_OPEN ("ilan henüz
  açılmadı"); once the listing exists, the nightly listing read heals the link and the automatic stock send (price
  with it) opens the sale.
- Hepsiburada approval checks match by stock code (merchantSku, or hbSku through the link): an imported card's listing
  rows carry no barcode, and the check used to require one (5 checks PRODUCT_APPROVAL_BARCODES_INVALID, 16:31 UTC).
- A create's check sets aside the file lines of sizes a newer send now answers for (their state holds the newer hash;
  live: the 16:29 update took over two sizes of the 13:31 create file), instead of stopping as "not 1:1".
- A link refused twice before its listing existed (REJECTED, ListingNotFound) and never seen live goes back to
  LISTING_PENDING when an approval check answers it MATCHED; a listing read heals it in any case (`MarkSeen`).

## Inventory upload without an upload id (2 Dec 2026)
- Limits (offline `hepsiburada-api-son.md` :142, :236-239, :3743): at most 4000 SKUs per inventory-upload request, at
  most 5 uploads in progress at once, a daily total of 10 × the listing count; uploads ~10 s apart avoid the in-progress
  limit. The adapter caps a request at 1000 (`MaxInventoryUploadItems`); a full reconciliation batch of 500 is inside
  both. Before 2 Dec 2026 no Hepsiburada request ever carried more than 4 lines (live send log, 30 days).
- Live 2 Dec 2026 00:00 UTC: the first 500-line full reconciliation batch was answered 2xx with no upload id (no refusal
  or fault logged, ~0.3 s), five attempts in a row; each read as "outcome unknown" and the same lines went again blindly.
  The swagger documents the 200 answer without a schema (:5032-5078).
- Since then (`HepsiburadaHttpClient.UploadInventoryAsync`): such an answer (or a 2xx that is not JSON) is resolved by
  reading the listings of the sent hbSkus (documented `hbSkuList` filter, 50 per read) and comparing stock (and price
  when sent). All at the sent value: done (`LISTING_INVENTORY_VERIFIED:`, nothing to poll or resend). Otherwise it stays
  unknown, the answer's keys are named, and the absolute values go again (harmless).

- Live 2 Dec 2026 01:20-01:32 UTC (worker log after the read-back above went live): the answer was `{"errors": [...]}`
  with no upload id, a 2xx. That is a refusal; since then it is HEPSIBURADA_INVENTORY_UPLOAD_REFUSED (Validation:
  nothing taken, no resend, no listing read) carrying Hepsiburada's error texts (SKU, code, message; up to 5 distinct).
  An empty `errors` list still goes to the read-back. The error texts themselves were not stored before this change.

## Stock-only sends: stock-uploads (2 Dec 2026)
- The listing upload (`inventory-uploads`, XML) requires `Price` on every listing ("ProductName, ShippingProfileName ve
  MaximumPurchasableQuantity haricindeki tüm bilgilerin gönderilmesi zorunludur", offline :3806). Live 2 Dec 09:12 UTC
  the stock-only full reconciliation batch (500 lines, price held by the owner's rule) was refused whole: "The element
  'listing' has incomplete content. List of possible elements expected: 'Price'." Every other Hepsiburada send carried a
  price (send log, 7 days: ORDER 47, MANUAL_STOCK 23, RECONCILE 18, STOCK_CHANGE 9 lines, all priced).
- Hepsiburada documents a stock-only upload: POST `listings/merchantid/{m}/stock-uploads` with a JSON array of
  `StockUploadRequestModel {hepsiburadaSku, merchantSku, availableStock (required), maximumPurchasableQuantity}` →
  `{id}`; status GET `.../stock-uploads/id/{id}` → `StockUploadResultRepresentation {id, status, createdAt, total,
  errors[] {elementNo, hepsiburadaSku, merchantSku, errors[]}}` (offline :4747, :5121-5312, schemas :6906-6940). Either
  SKU alone is accepted (:3811).
- Since then (`HepsiburadaHttpClient.UploadInventoryAsync`): a request whose lines carry no price goes to stock-uploads
  (`LISTING_STOCK:{id}`, read back like the listing upload); a priced request keeps inventory-uploads; no listing line
  goes without its Price and no price is sent in a stock-only send.
- A request mixing both is split (2 Dec 2026): priced lines to inventory-uploads, the others to stock-uploads, op id
  `LISTING_SPLIT:{listing op}|{stock op}`. The poll reads both: either running → waiting; both refused whole → REJECTED;
  one half failed → the other half's lines read as usual and the failed half's unnamed lines stay unconfirmed
  (`RemoteOperationStatus.UnconfirmedPart`; a line belongs to the stock half when it was sent without a price). The
  listing half failing at its send, or the stock half ending unclear (network, 5xx, no upload id), rate-limited (429, the
  panel's open circuit) or refused for credentials, fails the request and
  the retry sends both halves again: harmless, both carry absolute values (the same price), at the cost of one more
  upload against the daily/pending upload limits. The stock half refused for good (validation, conflict, not found,
  unsupported) after the listing half was taken
  (scan of 2 Dec 2026, FS-3): the op id names it `LISTING_SPLIT:{listing op}|LISTING_STOCK_REFUSED:{code}`, the listing
  lines are read and recorded as usual and only the stock half's lines are logged failed (sent again next time). Jobs with a single
  `LISTING_INVENTORY:`/`LISTING_STOCK:` id are read as before.

## Product update result (ticket-api status, 1 Dec 2026)
- `GET /ticket-api/api/integrator/status/{trackingId}?version=1&page&size` ("Ürün Güncelleme Talep Durumu Sorgulama",
  operationId getTicketProductsStatusByTrackingId, offline `hepsiburada-api-son.md` :2912) answers
  `PageResponseIntegratorImportStatusDto`: the page fields, then `data[]` groups `{merchantId, items[]}`; each item
  `{hbSku, message, productStatus COMPLETED | UNCOMPLETED, updateResults[] {fieldName NAME | DESCRIPTION | KDV | BARCODE |
  IS_CUSTOMIZABLE | BRAND | DESI | WARRANTY_PERIOD | MEDIA | ATTRIBUTE, fieldResult APPROVED | REJECTED | IN_PROGRESS |
  PARTIAL_APPROVED, rejectReason, attributes[] {attributeId, displayName, rejectReason, attributeType, fieldResult}}}`
  (schemas :3148-3300). No merchantSku and no importStatus; the docs give no prose for COMPLETED / UNCOMPLETED.
- Until 1 Dec 2026 this answer was read with the product import parser (flat ImportStatusDTO lines), so no update ever
  settled: live, the 5 jobs of 30 Nov stopped earlier on the payload check, and all 7 RYP003T jobs of 1 Dec ended
  HEPSIBURADA_PRODUCT_STATUS_CONTRACT_INVALID ("satır alanları: merchantId,items").
- Read since (`HepsiburadaJsonMapper.ProductUpdateStatus`, per hbSku, matched to the variant by its HB code link): a
  REJECTED field refuses that variant's update with its rejectReason (attribute reasons too); a field IN_PROGRESS or the
  item UNCOMPLETED is in Hepsiburada's review (accepted, followed by the approval check); COMPLETED with every field
  APPROVED or PARTIAL_APPROVED is applied. No hbSku, another productStatus, COMPLETED without field results or an unknown
  fieldResult is a contract error (manual review); an empty data list is no answer yet. Pages run to `last`.

## A refusal that was applied anyway; late re-read (13-14 Dec 2026)
- Status values (offline `hepsiburada-api-son.md` schema :3171-3175, :3212, :3244): item `productStatus` COMPLETED |
  UNCOMPLETED; field `fieldResult` APPROVED | REJECTED | IN_PROGRESS | PARTIAL_APPROVED. The docs say NOTHING about which
  of them are final: neither "COMPLETED means settled" nor "REJECTED never changes" is written anywhere.
- Observed fact (13 Dec 2026, SLR007, owner confirmed he did NOT upload the picture by hand in the seller panel):
  Hepsiburada reported `MEDIA` REJECTED at the +2 min poll for an update that it nevertheless applied. Three
  pictures-alone runs (00:27, 12:44 and 13:42 UTC; 7 jobs / 42 variants each) all ended `BLOCKED` /
  `PRODUCT_UPDATE_REJECTED` ("MEDIA: 3. görsel için verilen linkte geçerli bir görsel yer almalıdır"), yet the 3 pictures
  are on Hepsiburada (the 3rd is the size chart). The 00:27 run sent the extension-less address, which Hepsiburada never
  fetched; so the picture came from the 12:44 or the 13:42 run. In the 13:42 run Hepsiburada fetched the picture again
  AFTER the panel had recorded the refusal (Caddy log vs. job time). Which productStatus came with those refusals was
  not stored then.
- Two hypotheses, neither proven: (a) the +2 min answer was interim (REJECTED later turning into APPROVED); (b)
  Hepsiburada reports REJECTED but applies the picture anyway. Until a real event shows which, a refusal is Hepsiburada's
  REPORT, not proof that nothing changed.
- Since 14 Dec 2026 (`ProductJobService.HepsiburadaLateRead`): a refused line keeps its raw answer as codes
  (`RemoteOperationLine.ResultCodes`, "productStatus=COMPLETED; MEDIA=REJECTED, NAME=APPROVED"), stored in the update
  job's payload (`RefusedLineCodes`) and in each refused variant's outcome text ("Hepsiburada yanıtı: …"); the job keeps the
  trackingId (`RemoteRequestId`). The same trackingId is then read again, read only, at about +15 min and +1 h after the
  refusal (a `PRODUCT_APPROVAL_RECONCILE` job with `LateRead`, dedup `hepsiburada-update-late-read:{connection}:{job}`; at
  most two reads, a quota answer waits, a passive connection is stopped by the processor's gate, never a send).
  Only positive evidence changes anything: the line COMPLETED with every field APPROVED (`UPDATE_APPROVED`), or
  PARTIALLY_APPROVED with each refused field approved, records the variant like a first acceptance (`IMPORT_ACCEPTED`,
  accepted known values, the approval check) and, once none is left refused, closes the update job with
  `SUPERSEDED_BY_LATER_SUCCESS` ("Hepsiburada sonradan onayladı", both times). Refused again, in review, empty or a failed
  read: nothing changes; the update's text then says "Hepsiburada ret bildirdi; yeniden okumalarda değişmedi" (or
  "yeniden okunamadı"; answered still in review: "Hepsiburada hâlâ inceliyor; yeniden okumalarda sonuçlanmadı"). Only a
  variant whose current refusal is still the product request's is flipped: a dispatch time refusal (same or another
  variant) is never, and keeps the update open with its reason (review of 14 Dec 2026). Check the next real refusal's codes and late reads before deciding between (a) and (b).

## Import status line without productStatus (1 Dec 2026)
- `GET api/products/status/{trackingId}` lines (`ImportStatusDTO`) carry `importStatus` per line, enum PROCESSING |
  SUCCESS | FAILED ("Dosyanın işleme durumundaki statüsüdür"), `importMessages[] {severity INFORMATION|WARNING|ERROR,
  message}`, `validationResults[] {attributeName, message}`, `taskDetails[] {reason, url}` (offline
  `hepsiburada-api-son.md` :602-616, schema :2034-2100). `productStatus` is only "Ürünün mevcut durum bilgisi"; the docs
  do not say when it is empty.
- Live 1 Dec 2026 (Yayınla of RYP003T's new sizes, 7 colour files): 2 files answered lines with `productStatus` empty
  beside `importStatus`, `importMessages`, `validationResults` (the stored summary was cut at 512 characters before
  the value). Both files held the sizes coded without a dash (RYP003T04, RYP003T11, RYP003T12).
- Since then (`HepsiburadaJsonMapper.ProductImportStatus`): such a line with importStatus PROCESSING waits (no answer
  yet), FAILED is that size refused with importMessages (ERROR first) / validationResults / taskDetails as the
  reason; SUCCESS or no importStatus with an empty productStatus stays unknown (manual review), never guessed. The
  error summary lists the status values before the field names.
- A line that waits as "Görev açılmış" or one of the matched states (Eşleşen, Ön Katalog Eşleşen, PRE_MATCHED, MATCHED_WITH_STAGED) carries
  the state as Hepsiburada wrote it and its `importMessages` / `validationResults` / `taskDetails[].reason` as the waiting reason
  (`HepsiburadaWaitingLine`).
- Yayınla of a card already on sale sends only its new sizes; the sizes on sale keep their earlier payload hash. The
  approval check of that file now names them as not sent (`ProductApprovalReconciliationJobPayload.NotSentVariantIds`);
  before, they made every check cancel itself at once as PRODUCT_APPROVAL_SUPERSEDED (live: 5 checks, 1 Dec 2026).
- A line whose `productStatus` is a value the panel does not know is that line's "no answer yet" (retryable), then followed by
  the approval check; the file's other lines keep their own answers (24 Dec 2026; before, one such line made the whole file unread).
