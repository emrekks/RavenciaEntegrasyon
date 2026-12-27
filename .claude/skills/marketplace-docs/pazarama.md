# Pazarama

Docs: https://isortagim.pazarama.com/auth/integration (e.g. `/iade-durum-guncelleme`,
`/saticiya-sorulan-urun-soru-ve-cevap`). Numbers below were not re-checked on the web on 2026-10-31.

Code: `Adapters/Pazarama/` — `PazaramaHttpClient.cs`, `PazaramaOrders.cs`, `PazaramaOrderMapper.cs`,
`PazaramaPackageActions.cs`, `PazaramaReturns.cs`, `PazaramaInvoices.cs`, `PazaramaFinance.cs`,
`PazaramaPriceInventory.cs`, `PazaramaProducts.cs`, `PazaramaProductWrites.cs`, `PazaramaQuestions.cs`,
`PazaramaReferences.cs`, `PazaramaVatRate.cs`, `PazaramaAuthenticationHandler.cs`, `PazaramaRateLimitHandler.cs`.

## Connection
- API `https://isortagimapi.pazarama.com/`, token `https://isortagimgiris.pazarama.com/connect/token`. No sandbox.
- OAuth2 client credentials: POST token URL with `Authorization: Basic clientId:clientSecret`, form
  `grant_type=client_credentials&scope=merchantgatewayapi.fullaccess`; then `Authorization: Bearer <token>`.
  Token lives 1 h; cached per credential, refreshed 5 min early and once on 401.
- Generating a new API key invalidates the old one at once.
- The docs (`pazarama-api-son.md:103-150`, token-alma) give no error answers and no limit for the token service.
  Seen live 17 Nov 2026 from 22:27Z: right after `order/getOrdersForApi` answered "İşleminiz şu anda
  gerçekleştirilemiyor" (22:25Z) and a 30 s timeout, every token request got **HTTP 200 with an empty body** (field
  outline "boş"), twice a 504, for at least 25 minutes; same credentials had worked all day, nothing changed on our side.
  So an empty 2xx is a Pazarama outage, not a key or contract problem: code `PAZARAMA_TOKEN_REMOTE_ERROR` (Remote5xx),
  asked again after 2 s and 5 s inside the single token flight, the failure held 30 s per credential, then the job is
  requeued (`PazaramaHttpClient.IssueWithRetriesAsync`, `PazaramaTokenCache.FailureHold`). A 2xx with fields but no token
  stays `PAZARAMA_TOKEN_INVALID` (contract, manual review). Each failed token answer is logged with status, OAuth
  `error`, field names, content type and length in bytes (never values). Source: worker logs and `integration.jobs`, 17 Nov 2026.
- Token answer rules since the 18 Nov review (no official source; our own conservative reading): a 200 HTML page or
  `[]` is the same passing remote error, and so is the token service's own 5xx (`PAZARAMA_TOKEN_REMOTE_ERROR`, a token
  code); `success:false` with the busy words (`SaysTryLater`, as the order service says them) is a passing remote
  error, not a refused key. A refused key is only OAuth `invalid_client` / `unauthorized_client`, 401/403, or a
  `success:false` that plainly says so: one clause names the key as a phrase (client id, client secret, istemci
  kimliği, api key, api anahtarı, kimlik bilgisi, kullanıcı adı, şifre, parola, secret, credential) and refuses it
  (geçersiz, hatalı, yanlış, invalid, wrong, incorrect, reddedildi, eşleşmiyor), or the text says "bad credentials",
  "yetkisiz" or "unauthorized" (Turkish İ/ı matched). A text naming a service fault (servis, service, gateway,
  unreachable, ulaşılamıyor, zaman aşımı, timeout, in progress, yakında) is never a refused key. Everything else
  ("Access denied", "Erişim reddedildi", a lone "client"/"anahtar", "Oturum bilgileriniz alınamadı", a 400 with no
  body) stays `PAZARAMA_TOKEN_INVALID` (unknown): a wrong "refused" holds the connection, a wrong "unknown" only waits
  for a review. A held token failure counts from when it was stored, so a clock set back does not keep it.
- Open-order status scans (`PAZARAMA_ORDER_STATUS_SYNC` and the other marketplaces' status scans), `OpenOrderReadTally`:
  rule A only. A run that got no answer (an answer is a read or a "not found"), every failure the connection's (token
  or session code, a refused sign-in, the network, a quota), fails with that error (retry, hold or, for
  `PAZARAMA_TOKEN_INVALID`, manual review); its position and watermark stay. This is the 17 Nov live case: the scan
  ended SUCCEEDED every two minutes while no token could be had. Every other run goes on exactly as before (position,
  watermark, older-pass stamp, last success), with "· bazı siparişler okunamadı" in its label when an order or package read failed with a passing or connection error (no count: one Trendyol request carries up to 50 packages and a "not found" is an answer, so no request count is an order count).
  **Known limit:** while the order service answers 5xx only (however many requests), the scan still looks successful;
  only the label note shows that some orders were not read. Telling a 5xx outage from orders that always answer 5xx was tried
  and dropped (review of 18 Nov).

## Limits
- Price/stock and product create: documented 10 s between requests per seller; code keeps 12.5 s, price and stock
  share one bucket, 90 s timeout for spaced requests.
- Orders 60/min, other reads 30/min (both undocumented guesses).
- Items per request: price/stock ≤ 3000, product create ≤ 500, VAT bulk ≤ 1000.

## Windows and paging
- `POST order/getOrdersForApi {pageSize, pageNumber, startDate, endDate, orderNumber}` filters by **order date** only.
  Max 1 month per request (code 28 days), end day exclusive; by order number it looks back 6 months. Page 100
  (docs sample uses 500). First read 3 months; incremental re-reads 2 days.
- End day excluded and 1 month at most: `pazarama-api-son.md:2294-2296`; the code sends tomorrow as the end day.
- An order appears in the list only once Pazarama creates it (first history entry, status 3), which can be a day
  after its `orderDate`: live 500000001, orderDate 29 Oct 17:48, status 3 at 30 Oct 17:48:55 Istanbul time, read by
  the panel three minutes later (674000001: 15 min after its orderDate). The hot read re-reads 2 days, the recovery
  read (15 min) 7 days since 6 Nov 2026 (`PazaramaOrderHistoryPolicy.RecoveryLookbackDays`).
- Status changes of older orders: the open-order scan (`ORDER_LIFECYCLE`, default every 2 min, queued only while a
  package is open) re-reads open orders by number, 25 a run. With more than 25 open orders placed in the last 3 months
  it re-reads the order-date windows from the oldest of them and reads only older open orders by number. No age cuts an
  open order off (`OrderReadService.OrderLifecycle`, `OrderReadService.PazaramaOpenOrders`, `PazaramaOpenOrderPolicy`).
- `success:false` with "İşleminiz şu anda gerçekleştirilemiyor. Lütfen daha sonra tekrar deneyiniz." is a busy
  answer (live on getOrdersForApi 28 Oct 23:25 and 5/6 Nov 00:07-00:11 Istanbul time; the next run passed): since
  6 Nov 2026 it is PAZARAMA_REMOTE_BUSY (Remote5xx, 60 s), no longer a refusal (`PazaramaHttpClient.SaysTryLater`).
- Finance (`PAZARAMA_FINANCE_SYNC`): one call per order of the last 60 days, 100 a run; unread orders first, then the
  one refreshed longest ago (before 6 Nov 2026 the newest, so older orders past 100 never got their refunds or
  `transferredDate`). A refusal of one order (not found, refused, unreadable) opens an issue for that order and the
  run goes on; a quota, network, server or sign-in failure stops it (`PazaramaFinanceSyncJobHandler.Due/OrderOnly`).
  Since 29 Nov 2026 a run whose last success is older than the 60 days also asks the stored orders back to a day before
  it (at most 180 days, `FinanceGapPolicy`; paymentAgreement documents no oldest date, `pazarama-api-son.md:3666-3716`)
  and continues in slices while gap orders stay unread and a slice stores movements.
- Questions (`getApprovalAnswersByMerchantSearch`, `pazarama-api-son.md` ~3951-4000): `questionStartDate`/`questionEndDate`
  with no documented range limit or oldest date (checked 29 Nov 2026). The catch-up after a gap is capped at 3 months
  (PlatformHistoryLimits, panel cap).
- Page sizes: refunds 100, approved products 100 (cursor), brands 500, price/stock batch result 1000.

- Finance `order/paymentAgreement` line: `trxCode`, `trxId`, `orderId`, `amount`, `commissionAmount` (negative on a
  sale), `allowanceAmount` (hakediş: what the payout pays), `couponDiscount`, `integrationAmount`, `merchantCargoDebt`,
  `stoppageAmount`, `status`, `transactionDate`, `transferredDate` (null until paid). Source: official docs
  `pazarama-api-son.md:3666-3716` (Muhasebe ve Finans Servisi). A line without a code, `amount`, `allowanceAmount` or
  `transactionDate` is not stored and opens a FINANCE_RECORD_INCOMPLETE issue; coupon/integration/cargo/stoppage left
  out are 0; a missing commission is stored null and the report keeps the order's commission estimate (5 Nov 2026).
  An order whose movements all carry it is costed at their net and labelled Gerçek Komisyon, no longer "tahmini"
  (`ReportMarketplaceCommissions`, 5 Nov 2026).
- The same answer's `commissionInvoiceDetails.totalAmountKDV` is the commission invoice's total with VAT for the order,
  not its VAT: in the official sample it is −180.9 beside `commissionAmount` −174 (`finance-docs-sample.json`). The
  shipment detail shows it as "Toplam" (`ShipmentPages.tsx`).
- Payouts: no payout report service is documented (the panel's "Mutabakat Raporu > Hakediş Ödeme Raporu" with Ödeme ID
  has no API; only `paymentAgreement`, whose request also takes `allowanceStartDate`/`allowanceEndDate`). A sale's
  allowance has its cargo in (799 − 115.05 − 8.28 − 7.26 − 112.33 = 556.08); a return's leaves `merchantCargoDebt` out
  (−725 + 104.40 + 6.59 = −614.01, cargo debt 224.66 apart) and Pazarama takes it off an earlier payout than the
  return's own day: 3 Dec 2026 paid 331.42 = 556.08 − 224.66 (one of two returns, transacted 6 Nov; the other, 20 Nov,
  not yet). The Hakediş places each such debt on the first payout day at least 14 days after the return
  (`PayoutBuilder.WithPazaramaCargoDebts`; the data only bounds the lag to 14-27 days).
- Movement `status` words seen live (read-only, 25 Dec 2026, every row): "Satış" (due day to come), "Ödeme Yapıldı",
  "İade - Tahsil edildi". The docs list no words (`pazarama-api-son.md:3666-3716`,
  the sample shows "Satış" only). "İade - Tahsil edildi" is a closed refund. Source: the seller panel's waiting allowance
  screen, 25 Dec 2026: Bekleyen İade Tutarı 0,00, and its total equal to the Hakediş's payouts to come. Both
  refunds share their sale's `transferredDate` (14 and 24 Dec), and those sales read "Ödeme Yapıldı". The Hakediş takes
  the whole word as closed (`PayoutBuilder.IsPazaramaCollected`): out of the balance and out of its day's paid amount, listed
  apart in that day's records; any other word stays unknown. Not known: which payout really took a refund, as no payout amount is reported; a paid day's amount is its paid records' sum, an estimate.
- A sale and its refund share one `trxCode` (live 23 Nov-7 Dec 2026: orders 674000002 and 739000001 listed "Satış"
  +725 and "İade" −725 under one code; the docs say nothing on uniqueness, `pazarama-api-son.md:3666-3716`). Until
  7 Dec 2026 the refund was written over the sale (both under the bare code) and the sale's allowance
  was lost from the Hakediş. Since then a refund (negative `amount`) is stored as `{code}:RETURN`, the sale keeps the
  bare code (`PazaramaFinanceSyncJobHandler.Key`, B14A-01); the next read of an order restores an overwritten sale.
  Two or more movements of one kind under one code (partial refunds, instalments; `installmentNumber` is sent) get
  `{single}:{trxId}` when `trxId` differs from the code, else `{single}:{yyyyMMdd Istanbul}-{installment}` (`#2`… for
  identical ones); the row stored under the single key is renamed into the group, not doubled (`Keys`). The stored rows
  of an order follow its latest answer both ways: a row stored under another key of the same code and kind is renamed
  (`Adoptable`, closest day and amount); a row the answer no longer lists is marked `TransactionSubType` NOT_LISTED,
  kept but out of every Hakediş total and the order's commission, and named in PAZARAMA_FINANCE_MOVEMENT_NOT_LISTED
  until listed again. An answer with no movement at all for the order changes nothing.

## Time
Turkey time without offset; finance dates sent in Turkey time with milliseconds.

## Endpoints
| Purpose | Call |
|---|---|
| Orders | POST `order/getOrdersForApi` |
| Item status (12 preparing, 13 unsupplied, 5 shipped) | PUT `order/updateOrderStatus` |
| Packages | POST `order/api/packages-split`; PUT `order/update-packages` |
| Labor costs | PUT `order/api/{orderId}/items/labor-costs` |
| Cancel requests / decision (2 approve, 3 reject) | POST `order/api/cancel/items`; PUT `order/api/cancel {refundId, status}` |
| Refunds / decision | POST `order/getRefund`, `order/updateRefund` |
| Invoice link | POST `order/invoice-link` |
| Finance | POST `order/paymentAgreement` |
| Price / stock / result | POST `product/updatePrice-v2`, `product/updateStock-v2`; GET `listing-state/batch-id/{dataId}/lake-projections` |
| Product create / result | POST `product/create`; GET `product/getProductBatchResult?BatchRequestId=` |
| Open / close sale (1 open, 10 closed) | POST `product/external-status` |
| VAT | PUT `product/vatRate/bulk` |
| Products | GET `product/products/approved`, `product/products/unapproved` |
| Reference | GET `brand/getBrands`, `category/getCategoryTree`, `category/getCategoryWithAttributes?Id=` |
| Questions | POST `QuestionAnswer/getApprovalAnswersByMerchantSearch`; GET `getApprovalAnswerById`; PUT `sellerAnswer` |

## Sale state (T2-D30, 2026-11-05)
- Approved list `productStatus`: 1 open, 10 closed, the values `product/external-status` writes (offline doc
  `## Kataloglu Ürünleri Satışa Kapatıp-Açma`). That the read field uses the same enum is **unverified** (the doc
  sample shows 0); 0 or another value stays unknown. Code: `PazaramaProductMapper.SaleState`.
- Read side checked 6 Nov 2026: the approved list (`pazarama-api-son.md:1139-1290`, "onaylanmış ve satışta olan
  ürünler") and `getProductDetail` (`:1296-1345`, `state` 3 = approval "Onaylandı") document no sale-state field
  besides `productStatus`, whose sample is 0; the external-status write (`:1831-1912`) has no read counterpart. Live,
  none of the 142 links ever got 1 or 10, so the sale state stays unknown; being on the approved list is not read as
  on sale. LISTING_VERIFY logs the productStatus values per approved page ("Pazarama approved page productStatus
  values") to show what the store sends.

## Statuses
- Item codes: 3 Created; 12 Picking; 18 CancelRequested (OnHold); 6/13 Cancelled; 5/16/19 Shipped; 11/7/9 Delivered;
  14 Undelivered; 8/10 Returned.
- Package status: an active item of unknown code makes the package ManualReview (İnceleme Gerekli), before an item
  being cancelled (18) holds it; otherwise the least advanced known item decides. Code: `PazaramaOrderMapper.PackageStatus`.
- Refund codes: 1 WaitingInAction; 2/4/6/8 Accepted; 3/5 Rejected; 7 Cancelled.

## Quirks
- One product with variants per `groupCode` ("Ürünün bağlı olduğu diğer ürünler ile ilişkilendirilmesi"): a new size
  or colour of a card already there goes as new barcodes with the same groupCode and joins the product; the panel
  treats the family as one product (`holdsFamilyAsOneProduct`). Source: offline `pazarama-api-son.md` ~545.
- Envelope `{data, success, messageCode, message, userMessage}`; money fields are objects (use `value`); ids are GUIDs.
- A price or stock equal to the current value is refused — send only changed values.
  The panel sends a price only when it differs from the one Pazarama holds as far as it knows (the last confirmed value
  for the barcode, else the stored price while the price mark names it): a new price version alone, such as a VAT rate
  saved on a VAT-inclusive offer, sends no price (`PriceInventoryComposer.PazaramaHeldPrice`). That holds only while
  every price version since the mark (`ChannelPriceHistory`, at most 64 back) carries the current price: another price in
  between may reach Pazarama by a send whose result (up to 4 h) is still out, so the price goes then (review of 24 Nov
  2026). The mark cannot tell a confirmation from a baseline (decision B), so a baseline counts as held. The refusal ("…
  önceki değerleriyle aynı olamaz") of a whole request or of one barcode in the batch result counts as already held,
  not failed (`PazaramaHttpClient.PushAsync`, `PazaramaBatchMapper.Merge`; scan finding O2, 23 Nov 2026; whether
  Pazarama also answers it per barcode is not documented, the panel accepts both).
  A first-ever price (no mark, nothing confirmed) is compared with the one the last deep read of Stok ve Fiyat Kontrolü saw
  on Pazarama (`offer_write_states.ObservedSale/List`, at most 26 hours old, no price
  sent since the read began, the same barcode): equal, its mark moves
  without a request; different or not known, it goes (`PriceInventoryComposer.PazaramaObservedPricesAsync`, 28 Dec 2026).
- One refused barcode refuses the whole price or stock request, and the answer does not name it in a field the panel reads.
  A gathered send (`PriceSendGathering`, off by default) is split in halves to find it. A list of several lines of which
  Pazarama took none counts as a refusal of the request, not of its lines: they go again one by one (`PazaramaPriceStockPush`).
- A discount of 70% or more goes to approval. Price/stock results can take up to 4 h; product batch results are
  queryable for 4 h.
- Orders without a package get a virtual package `order:{orderNumber}`.
- Order level: `orderDate` ("2026-02-17 17:23"), `orderAmount` (a number: "Siparişin tutarı"; the field table calls it
  datetime, the sample sends 7), `discountAmount`, `shipmentAmount`, `currency: "TL"`; item money objects carry
  `currency: "TL"` too (`pazarama-api-son.md:2310-2420`). The panel reads "TL" as TRY; another value refuses the order
  with an issue and a re-read; a read without the field is lira. An order with an unreadable item takes `orderAmount`
  as its amount; an order without `orderDate` is refused and read again, never dated by an item's history (5 Nov 2026,
  `PazaramaOrderMapper.cs`).
- Unapproved list (`product/products/unapproved`): "onay sürecinde olan veya reddedilen" products; the documented
  sample sends `status` and `waitingApproveExp` null (`pazarama-api-son.md:1160-1200`, no value list). The panel reads
  no text as waiting, "red…" (without "bekl…") as REJECTED, "bekl…"/"incele…" as waiting, and any other text as
  UNKNOWN (review), never as waiting (`PazaramaProductWriteMapper.Publication`, report item 13, 5 Nov 2026).
- Asked for one `Code`, the approved and the unapproved list refuse with "Ürün bulunamadı" (`success: false`) instead of an
  empty page when they hold no such product: "not on this list", never a failed read, so a one-product import goes on to the
  unapproved list and a listing lookup ends as not found (`PazaramaListRefusal.Of`, 24 Dec 2026).
- Product create batch (status 2 done / 3 error) names its failed and, sometimes, its done products. A sent barcode
  it names neither way is no longer taken as created: it is CREATE_RESULT_UNKNOWN at once (the batch will not name it
  later) and the approval check reads it from the lists (`PazaramaProductWriteMapper.BatchStatus`, report item 14).
- A create Pazarama accepts without a `batchRequestId` names no barcode. Before 13 Nov 2026 every sent size was taken
  as created ("Onay Bekliyor"); seen: 6 sizes sent, 1 opened, 5 waited the whole 7-day check. Now its operation id is
  `u:{barcodes}` and every size is CREATE_RESULT_UNKNOWN (`PazaramaOperationId.Unconfirmed`). The approval check keeps
  a size its lists do not show unknown, and one still not found 24 h after the check began goes to review
  (PRODUCT_CREATE_NOT_FOUND, `ProductApprovalReconciliationPolicy.NotFoundStatus`; all marketplaces, for unknown sizes only).
- Order list `data: null` is still read as an empty page (`PazaramaOrderMapper`): whether Pazarama answers an empty
  window with `null` or `[]` needs a read-only look at live logs first (report item 15, left as is on 5 Nov 2026).

## Job types
PAZARAMA_CONNECTION_TEST, _REFERENCE_SYNC, _ORDER_SYNC (2 min), _ORDER_RECOVERY_SYNC (15 min), _ORDER_STATUS_SYNC
(2 min, only while a package is open), _FINANCE_SYNC (issue code PAZARAMA_FINANCE_SYNC_FAILED). The minutes are the
application defaults (`ScheduledJobProducer.DefaultPolicies`, `ScheduledOrderPollingCadencePolicy`); the panel can change
them per connection, and a STAGE connection is read every 10 min at most.

## Returns, invoices, buyer (stage 5, 5 Nov 2026)
- `order/getRefund` rows name the product as `productCode` (barcode) and `productStockCode` (the field table spells it
  `ProductStockCode`); `refundAmount` is an object `{value, valueInt, valueString, currency}`
  (`pazarama-api-son.md:3195-3226`, sample `:3240-3290`). Quantity: the field table has none, the SplitItems note says a
  `quantity` exists (`:2846-2850`); the panel reads `quantity` when present, else 1 for a one-unit order line, else
  refundAmount / order-line unit price when whole, else records "adet bilinmiyor" (`PazaramaReturnMapper.ResolveQuantity`).
- Refund states 1-8 are mapped explicitly; any other code is Unknown (no Onayla/Reddet, issue RETURN_STATUS_UNKNOWN).
- Invoice link: "Fatura Linki Güncelleme" (`:3540-3556`) — a new link replaces the earlier one and there is no
  read-back, so an uncertain delivery goes to the automatic retry schedule (`InvoiceDeliveryAutoRetryPolicy`).
- Buyer kind: billingAddress `invoiceType` 1 Bireysel, 2 Kurumsal (`:2305`, `:2333`).
- E-Arşiv internet sale: purchaseUrl `https://www.pazarama.com`, paymentMeans MEDIATOR.

## Return progress: requested / on its way / arrived (6 Nov 2026)
- `order/getRefund` documents no field that tells a request, a parcel on its way and a parcel that reached the seller
  apart: `refundStatus` 1 "İade Onayı Bekliyor" covers all three until the seller (2/3), Pazarama (4/5) or the auto
  approval (6) decides; there is no delivery, receipt or cargo-status date (`pazarama-api-son.md:3198-3223` field
  table, `:3337-3350` flow: customer starts the return → getOrdersForApi item 7, getRefund 1 → seller decides).
- `shipmentCode` is the **İade Kargo Kodu** Pazarama generates for contracted cargo (`:3194`, `:3222`), not a sign that
  the customer shipped: live 674000001 (refundDate 5 Nov 11:00 Istanbul) carried `shipmentCode` PZ10000000001 with
  Aras Kargo in the first read at 11:16, and on 6 Nov, after the parcel reached the seller, every read (RETURN_SYNC
  each minute, 0 updated) still sent status 1 with the same code; the claim row never changed. So a code present does
  **not** put a Pazarama return in Kargoda: status 1 stays Aksiyon Bekleyen (the seller may decide at any time).
- Order side: getOrdersForApi `orderItemStatus` 7 "İade Süreci Başlatıldı" while the refund is open, then 8 approved,
  9 rejected, 10 "İade Edildi" (`:2306`, `:3352-3360`); 674000001 showed 7 on 6 Nov, and its `orderItemStatusHistory`
  ended at 11 Teslim Edildi (no history entry for 7).
- The raw refund row is not stored; since 6 Nov 2026 each poll logs the row's field names and progress values (status,
  date, cargo, shipment, delivery, tracking; no customer fields, the cargo code only as set/none) as "Pazarama refund
  rows" (`PazaramaReturnMapper.RowShapes`). Read it in the worker log on the next return before mapping a new field.
- Images: order line `imageUrl` / `product.imageURL` is an `img.pzrmcdn.com/asset/{stockCode}/images/…` address. The
  674000001 one answered 403 (4.5 KB HTML) to a plain curl on 6 Nov, the same answer as the docs' own sample image
  (`:3893`): a block page, not proof the photo is gone; the panel showed "Görsel yok". Return rows and details now
  carry the catalog photo as `fallbackImageUrl` behind the marketplace's (`MarketplaceSalesService.LineImageUrls`).

## Report data gaps (7 Nov 2026)
- Discount: a line carries `listPrice`, `salePrice`, `discountAmount` and `discountDescription`; the field table
  (`pazarama-api-son.md:2348-2353`) documents only ListPrice, SalePrice and TotalPrice, the two discount fields appear
  only in the JSON samples (`:2403-2404`, `:2534-2543`, empty there). No field says who funds a discount.
- Live (all 8 stored lines, 7 Nov 2026): `discountAmount` is always 0 and `listPrice` = `salePrice` = `totalPrice`
  (e.g. 725,00 TL), while `discountDescription` carries the marketplace's own discount as text only: "(Pazarama
  İndirimi - 21.75 TL)", "(Pazarama İndirimi - 611 TL)", "(Pazarama İndirimi - 798.99 TL)". So the amounts the API
  sends are before Pazarama's discount (the order amount 725 = totalPrice), the panel's sale amount already includes it,
  and the funder is named only inside the free text. The mapper takes `discountAmount` as the order's discount
  (`PazaramaOrderMapper.cs:100`), never as PlatformDiscount; nothing is parsed from the text. Owner asked 7 Nov 2026
  ("Api yollamıyor mu?"): the API sends the amount only in that text, no structured funder field.
- Not known: whether `salePrice` is before or after a `discountAmount` that is not 0, and what a cancelled line's becomes (live, 27 Dec 2026: 0 on all 24
  lines, none of them cancelled). The mapper takes it as before.
- Due date: the lines' `estimatedShippingDate` (the earliest) fills ShipmentDueAt (5/5 orders in 60 days).
- Returns page sort (11 Nov 2026): `ReturnClaim.RequestedAt` is the claim request date the İadeler page sorts by (default "En Yeni İade Talebi"); a claim without it lists last, never guessed. Pazarama: getRefund `refundDate` (Istanbul, `PazaramaReturnMapper.Instant`).

## Model link (Model Kaydı Faz 2, 14 Nov 2026)
- Model-level id = `group:<groupCode>` (ExternalCode = groupCode); `code:<barcode>` products have no group and record
  nothing. Live backfill: 59 models. A colour card with no Pazarama product of its own is created with its model's
  groupCode from the verified model link, so it joins that product (`PazaramaProductPublicationComposer`).
