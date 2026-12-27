# PttAVM

Docs: https://developers.pttavm.com/en/ (SOAP pages `*_soap`; behind Cloudflare, WebFetch gets 403).
WSDL: `https://ws.pttavm.com:93/service.svc?singleWsdl`.

Code: `Adapters/PttAvm/` — `PttAvmHttpClient.cs`, `PttAvmSoap.cs`, `PttAvmOrders.cs`, `PttAvmOrderMapper.cs`,
`PttAvmInvoices.cs`, `PttAvmReturns.cs`, `PttAvmPriceInventory.cs`, `PttAvmProducts.cs`, `PttAvmProductWrites.cs`,
`PttAvmProductUpdate.cs`, `PttAvmSaleStatus.cs`, `PttAvmVariants.cs`, `PttAvmReferences.cs`, `PttAvmCodeLookup.cs`,
`PttAvmAuthenticationHandler.cs`, `PttAvmRateLimitHandler.cs`.

## Connection
- SOAP 1.1 WCF `https://ws.pttavm.com:93/service.svc`, binding `WsSecured_IService`. No sandbox.
- The REST API `https://integration-api.pttavm.com/api/v1` is not used: the seller panel issues no Api-Key /
  Access-Token.
  - Offline doc: no token or login endpoint exists. REST takes headers `Api-Key` + `access-token` + `X-Correlation-Id`
    (`pttavm-api-son.md:98-103`, get-by-barcodes `:356-362`); the values come from "API key documentation.docx"
    (`:56`, not in the offline copy) and the seller panel's Hesap Yönetimi > Entegrasyon Bilgileri, one token per
    integrator per store (`:2889-2913`); the same note says user name / password access works during the transition
    (`:2891`). The doc's curl attachments use host `integrator-core-api.prod.pttavm.com` (get-by-barcodes `:2972`).
  - Unproven with the stored SOAP pair until the owner runs "REST Okumasını Dene" (connection window, owner/admin;
    `PttAvmRestReadProbe`, 6 Dec 2026): ≤3 POST get-by-barcodes (A1 documented headers = user/password, A2 Basic,
    A3 the attachment host), reads bucket, 20 s each. Result: audit log `PTTAVM_REST_PROBE`, API log `PTTAVM_REST_PROBE`.
- WS-Security Timestamp (5 min) + UsernameToken (PasswordText) with the panel's API username and password; Mağaza ID
  = `ExternalStoreId`. `SOAPAction: http://tempuri.org/IService/<Operation>`.
- Nulls must be `i:nil="true"`. A malformed element returns the same security fault as a wrong password.

## Limits
None documented. Code: orders 30/min, reads 30/min, product writes 15 s apart. The same product or price/stock request
may not repeat within 5 min (`PTTAVM_REPEAT_REQUEST_WAIT`). Price/stock ≤ 1000 items per request.

## Windows and paging
- `SiparisKontrolListesiV2 (BaslangicTarihi, BitisTarihi, AktifSiparisler)`: no paging, one call returns the whole
  window. Documented max 40 days, code 35. First read 3 months; incremental re-reads 2 days.
- The order watermark moves to the run's start only after every window was read; a run stopped between windows (timeout,
  shutdown) throws there and the open-order scan does not count it as answered (`ReadPttAvmOrderWindows`, explicit
  since 7 Dec 2026; before, only the cancelled token failing the next save kept the watermark in place).
- No paging means the whole window is one answer, capped at 16 MB by `MarketplaceResponseLimits`; an answer over it
  fails as PTTAVM_NETWORK_ERROR on every retry and the window is not split (2 orders live, 6 Nov 2026: not reached).
- One order is found by reading the day in its number (`PTT-…-ddMMyy`) ±1 day.
- `GetProductsWithVariants(page, size)` pages from 1; `StokKontrolListesi` read until `RowCount`.

## Time
`IslemTarihi` has no offset; read as Istanbul time.

## Operations
`SiparisKontrolListesiV2` (orders), `SaveInvoince` (sic; invoice link), `UpdateProductsStockPrice`,
`GetProductsTrackingResult` (async result), `UpdateProductsV3` (upsert by barcode), `AktifYap` (open/close for sale),
`GetProductsWithVariants`,
`StokKontrolListesi`, `BarkodKontrol`, `GetCategoryTree`, `GetMainCategories`, `KullaniciTedarikciBilgisiGetir`,
`KargoBilgiListesi`. Shipping is a separate REST service (`shipment.pttavm.com`) and is blocked.

## Sale state (T2-D30, 2026-11-05)
- StokKontrolListesi row `Aktif` ("Ürünün aktiflik bilgisi", set by `Aktif Yap`) and a variant entry's own `Aktif`;
  `Mevcut` is stock, not sale. Source: offline doc `# Aktif Yap` and the product list field table. A row without
  `Aktif` stays unknown. Code: `PttAvmProductMapper.SaleState`.
- A product with variants is listed under its model code; GetProductsWithVariants names its variants only by
  colour/size value (live shape `Variant[Limit,PriceDifference,Quantity,VariantId,VariantName]`, no code, no Aktif), and
  BarkodKontrol on a panel variant stock code answered no product (300 lookups a night, all UNKNOWN). The nightly
  LISTING_VERIFY therefore saw 20 of 3,017 linked codes from 30 Oct to 6 Nov 2026 (only products without variants):
  StokKontrolListesi returns 204 products, paging was not the cause. Since 6 Nov 2026 a linked panel variant of a
  listed model counts as seen when the model lists its colour and size values (`PttAvmVariantMatch.MissingOptionValues`), and its sale state is the model's Aktif (`MarketplaceJobProcessor.MarkPttAvmModelLinksSeen`).
- Since about 22 Dec 2026 GetProductsWithVariants gives the variants WITH their barcodes (live MZ015U: 1 Dec 27 barcoded rows and
  15 value rows, 22-24 Dec 36 barcoded rows, no value row). PTT AVM's colour names are its own (MZ015U29: panel İndigo, PTT AVM
  "Lacivert / XL"). Which field carries the names there (`VariantName`, `Variant1Deger`/`Variant2Deger` or attributes) was not checked:
  the panel reads all three and links nothing it cannot read.
- Ürün Eşleme (`PttAvmProductMapping`, `PttAvmVariantMatch`, since 25 Dec 2026): a listed barcode links the one active panel variant that
  holds it as barcode or stock code; an unlisted variant is never linked; a barcode held or listed twice links nothing. A
  list of values links only where one colour or one size is listed. When the variant list cannot be read
  (`PTTAVM_VARIANT_LIST_UNAVAILABLE`) the products come as if they had no variants: only a one-variant model is linked. The price-stock
  and product sends name a variant by colour and size, never by barcode, so a link whose PTT AVM name differs keeps it
  (`MarketplaceVariantLink.ExternalOptionSignature`) and the sends use it. A variant of a draft card is not linked. A
  new link's offer takes the status of the model's other offers (PTT AVM takes price and stock of a closed product) and is not marked
  as sent even when PTT AVM shows the same values, so the usual pass sends it once. No two variants of a model are linked under one
  name; should two still share one, that product alone stays out of the send (`PTTAVM_VARIANT_NAME_REPEATED`). `mappingPreview` on the job writes nothing and
  reports what would be linked.
- The value-only shape kept variant products without a listing profile (live 12 Dec 2026: 20 profiles for 822 linked
  products, all link `ExternalId` = panel stock code, none `MODEL/VariantId`): the profile step matched the read's codes
  (`MODEL/VariantId`, no barcode) against the links. Since 12 Dec 2026 a scan or product sync also gives a profile to the
  colour cards whose linked variants the listed model shows by colour and size, by the same rule
  (`CatalogImportService.PttAvmModelProfileProductIdsAsync`); a model code whose linked cards sit on more than one panel
  model is left without one (`PTTAVM_LISTING_PROFILE_MODEL_AMBIGUOUS`). A product kept under another code than its model
  code (`PTTAVM_PRODUCT_CODE_NOT_MODEL`) still gets none.
- A profile does not make a variant family updatable: "Platformlarda Güncelle" must carry every variant PTT AVM holds
  (`PttAvmProductUpdateRules.CarryVariants`), and the single-value records above are unreadable there
  (`PTTAVM_REMOTE_VARIANT_UNREADABLE`), so the update window locks a PttAVM family with more than one active variant
  (`update-record.ts`, 12 Dec 2026). A family read back with no variant at all is refused
  (`PTTAVM_FAMILY_VARIANTS_NOT_READ`): without `Variants` the upsert deletes every variant (`pttavm-api-son.md:726`).
  A create that adds variants to a listed product read back with none is refused with the same code (`UnreadOnCreate`).

## Opening and closing for sale (AktifYap, 16 Dec 2026)
- SOAP `AktifYap(req: AktifUrunRequest)`, soapAction `http://tempuri.org/IService/AktifYap`; `AktifUrunRequest {Aktif:
  boolean, UrunId: int}` in that (alphabetical) order, result `AktifYapResult: ApiResult {ErrorCode: string, ErrorMessage:
  string, Success: boolean}`, both types in `http://schemas.datacontract.org/2004/07/ePttAVMService`. Source: the service
  WSDL (`service.svc?singleWsdl`, read 16 Dec 2026). The answer is immediate, there is no tracking id.
- REST twin: `PUT /api/v1/products/{productId}/status` `{isActive}` (`pttavm-api-son.md:285-341`); it needs the Api-Key and
  Access-Token the seller panel does not issue, so it is not used.
- UrunId is the product id of `marketplace_product_links.ExternalId` (live 16 Dec 2026: all numeric, all
  within int32). One PTT AVM product carries a whole model family: every colour card under it opens or closes
  together (live: no product partly closed).
- Never called live yet: whether the change shows in StokKontrolListesi at once, and what a refusal says, is unknown. The
  panel takes Success=true as "accepted" and changes the shown state only from a later read. Success=false with a text that
  says the work was done, or that names no cause, is an uncertain result (as SaveInvoince answers).
- `UpdateProductsV3`: only the publication's request (`PttAvmProductPayloadRules.ItemsXml`: Yayınla, a new variant of a
  model) carries `Active=true`, which reopens a closed product; since 16 Dec 2026 it leaves `Active` out for a product the
  owner closed from the panel. "Platformlarda Güncelle" (`PttAvmProductUpdateRules.ItemsXml`) never carries it.
- A closed product takes price and stock: 594 closed cards got their updates and stayed closed (live, 16 Dec 2026). So an opening
  from the panel sends what the product still owes first and calls `AktifYap` only once PTT AVM holds it
  (`SaleStatusJobService.StockFirstAsync`).

## Statuses (SiparisDurumu, Turkish letters folded)
kargo_yapilmasi_bekleniyor → Created; havale_onayi_bekleniyor / onay_surecinde → Awaiting (OnHold); gonderilmis /
gonderildi → Shipped; gondericisine_teslim_edildi → UndeliveredAndReturned (package Returned, the same panel state as
Trendyol's UnDeliveredAndReturned: the parcel is back with the seller, no sale invoice; the line keeps its own name so
the return read, which takes `iade` lines only, does not see a customer return); tamamlandi → Delivered; iptal /
odeme_gecersiz → Cancelled; iade → Returned. The offline doc lists the value without explaining it
(`pttavm-api-son.md:1622,1699,1838`); "delivered to its sender" is read literally.
Package status: an active line of unknown status makes the package ManualReview (İnceleme Gerekli); otherwise the
least advanced known line decides. Code: `PttAvmOrderMapper.PackageStatus`.

## Quirks
- Variant prices (owner decision 18 Nov 2026; offline doc `pttavm-api-son.md` "Ürün Ekleme Güncelleme" and "Fiyat Stok
  Güncelle"): a product keeps one price and each variant a VAT-inclusive `Price` difference added to it (product price
  + difference must not be below 0). The panel computes it: product price = the family's lowest price, difference =
  variant price − that (100 and 150 → 50), on the price-stock send and, since 18 Nov, on the product upsert too
  (`VariantV3.Price`, left out at 0); a difference PTT AVM holds is carried, a variant priced on its own is not. Live 18
  Nov: 13 models had size-based prices on Trendyol (e.g. 799 normal, 899 big) but one price on PTT AVM (447 of the 468
  differing sizes), because the publication refused differing prices before.
- A model with variants is one product under its model code; the family goes whole and the adapter adds only the
  variants the product lacks (`PttAvmVariants`), so a new colour is a new variant of that product.
- Price/stock of some variants only (owner, 2 Dec 2026; `PttAvmPartialVariantPolicy`).
  - Documented (offline `pttavm-api-son.md`, Fiyat Stok Güncelle, around lines 1236 and 1262): send only the variants
    that need an update and only the changed fields; sending no variant deletes none. WSDL (`service.svc?singleWsdl`,
    read 2 Dec 2026): every `ProductStockPriceRequest` field and `Variant.Price`/`Quantity` are optional (`minOccurs 0`).
  - Assumed, NOT proven: that a variant left out of a request keeps its stock and its record, that a request without
    `PriceWithVAT`/`Price` keeps the product price and every variant's price difference, and whether the product's
    stock ("toplam stok") is summed over the variants sent or all of them. The docs say none of this.
  - So the first live sends are a trial. Automatic stock sends (order, stock edit) of a product whose every variant PTT
    AVM last confirmed at the price in force carry only the changed variants (`Barcode` + `Variants{Attributes,
    Quantity}`, no price or VAT). A price change, a panel send, the catch-up scan (job `PttAvmPartialAllowed: []`), a
    resend and Tam Uzlaştırma always go whole. Until 3 checks in a row held (`Streak`) a request carries one partial
    product, then up to 3, every one checked; one checked request per connection at a time (lease `CheckJobId`/
    `CheckUntil` on the state row); a job that cannot take it, or meets a changed state at SUBMIT, goes whole at once.
  - The check reads per product StokKontrolListesi (`Miktar`, `KDVli`) and the GetProductsWithVariants records
    (`PriceDifference`, `Quantity`, key = barcode or `{model}/{VariantId}`) before the send (a failed or incomplete read:
    that product goes whole) and after PTT AVM's tracking answer. Unsafe (mark for good on sync cursor
    `PTTAVM_PARTIAL_VARIANT_STATE.LastErrorAt`, products re-sent whole, one bell notice, issue and job code
    `PTTAVM_PARTIAL_VARIANT_UNSAFE`): a record gone, `KDVli` or any `PriceDifference` changed, a record not sent dropped
    to 0 (only when every sent variant's code is found among the records), or the zeroing signature (`Miktar` after =
    the sent variants' stock while the panel holds more), looked at before the difference rule. Any other stock miss,
    PTT AVM already holding only the sent variants' stock, or a family that moved between the two reads (another job's
    send log row, a stock ledger entry) is inconclusive: the family goes whole, the trial starts over, nothing counts
    towards a pause (a record gone stays unsafe). A read after the send that fails is read again (2, 4, 8, 16 min,
    `PTTAVM_PARTIAL_VARIANT_VERIFY_PENDING`); if it never comes the result is unknown: the family goes whole at once, one
    bell notice (once per connection), counted as unproven. Live (2 Dec 2026) the records carry `Quantity` 0, so per-variant
    stock proves nothing there. Three unknown results pause partial
    sends 7 days (`PTTAVM_PARTIAL_VARIANT_PAUSED_UNVERIFIED`); a product unproven twice or not listed
    (`PTTAVM_PRODUCT_NOT_LISTED`) goes whole for good. Tam Sıfırlama deleting the sync cursor forgets the state on purpose.
  - Live field map (diagnosis `PttAvmReadFallbacks.RowFields`/`RecordFields` in job payloads, SLR005LD 3 Dec 2026 19:05Z;
    also MZ019CD, MZ043DDC, MB002LP01): a product with variants answers StokKontrolDetay `KDVli` 0, `KDVsiz` and `KDVOran`
    set, `Miktar` set, `VariantListesi` nil; its GetProductsWithVariants records are its colour and size VALUES, not its
    combinations (`Limit` set, `PriceDifference` 0, `Quantity` 0, `VariantId`, `VariantName` without "/"): 11 records for
    30 panel variants, 8 for 12 (2 colours + 6 sizes). So until 3 Dec every read before a partial send was incomplete
    (`PRICE_MISSING_OR_ZERO`) and every product went whole. Since then the price evidence is `KDVli` when > 0, else
    `KDVsiz` > 0 with `KDVOran` (both compared before/after; KDVsiz 0 or missing still goes whole); records are compared by
    key `{model}/{VariantId}` (a record gone: unsafe; `PriceDifference` or `Limit` changed: unsafe; a different record
    count: inconclusive). The panel-variant count against the record count is information only. There is NO per-variant
    stock evidence (record `Quantity` 0, records are values): the only stock evidence is the product's `Miktar`.
  - Review of 3 Dec 2026: only a family whose variants all have one price goes partially (a priceless request resetting a
    combination's price difference could not be seen); a family priced apart goes whole with prices and the job names it
    (`PttAvmReadFallbacks` reason `MIXED_PRICES`; live 3 Dec: 14 of 167 linked PTT AVM families). Three inconclusive
    results in a row (no check holding between them) pause partial sends 24 h (`PausedUntil` on the state row, one bell
    notice per pause), never the unsafe mark. The REST `products/get-by-barcodes` (per-combination `variantListesi` with
    barcode, stock, price) would give combination evidence but needs the REST Api-Key/Access-Token the panel does not
    issue (see Connection), so it is not read.
- No return service: returns come from "iade" lines, already completed; return actions are refused. RETURN_SYNC reads
  the last 2 days, the whole 3 months every 6 h (PttAvmReturnReadPolicy). A read answered with an unexplained fault
  ("Bilinmeyen bir hata oluştu") is retried (PTTAVM_REMOTE_FAULT); on a write (SaveInvoince, UpdateProductsStockPrice,
  UpdateProductsV3) the same fault is an uncertain result (Remote5xx PTTAVM_REMOTE_FAULT, "sonuç belirsiz"; an invoice is
  settled by reading IsInvoice back), never a definite refusal (scan B-3, 25 Nov 2026; source PttAvmSoap.FaultError).
- `IsInvoice=true` only for invoices sent through the API; panel uploads leave it false, so false = unverified.
- `SaveInvoince` answers Success=false with "işlem gerçekleştirilmiştir" on success — the result is read back.
- An upsert without the variant list deletes all variants. Known limit (26 Dec 2026): a product sent without variants is stopped only when
  GetProductsWithVariants names its variants (`RemoteVariantRisk`); a listed model that answer leaves out, although the list was read
  whole, reads as one without variants. The product answer documents no field that says it: `VariantListesi` is nil for products with
  variants too (live 3 Dec 2026, above). Their `KDVli` 0 is an observation, not documented and not checked on products without
  variants, so the panel does not judge by it.
- Manual external writes are gated by `PttAvmManualWritePolicy`.
- `PTTAVM-ENTEGRASYON-PLANI.md` gives PTTAVM_ORDER_SYNC as 60 s in §4 and 2 min in §6.1; check the code.
- Order lines (SiparisKontrolListesiV2): `UrunKodu` is the stock code ("Ürün stok kod bilgisi"), `UrunId` the product
  id, `UrunBarkod` the barcode (a model's code for a variant product; `VariantBarkod` the variant's). There is no order
  total, only line amounts (`KdvDahilToplamTutar`) (`pttavm-api-son.md:1597-1632`). Since 5 Nov 2026 a line's code is
  the barcode, else `UrunKodu`, never `UrunId` or the line id; an order with an unread line says its amount may be
  short (ORDER_AMOUNT_MAY_BE_INCOMPLETE, order list mark) (`PttAvmOrderMapper.cs`).
- No product approval step. The publication check reads the listed product's `Aktif` (and a variant entry's own
  `Aktif`) as the sale state: on sale → APPROVED, passive → ARCHIVED (review), no `Aktif` → UNKNOWN (review); a missing
  flag is never "live" (`PttAvmProductPayloadRules.ListedStatus`, report item 13, 5 Nov 2026). Before, passive meant
  "still waiting" and a missing flag meant live.
- A price/stock tracking answer that leaves a product out settles that line UNKNOWN (not sent; it goes again with the
  next change), the job asks for a look (PRICE_INVENTORY_LINES_UNCONFIRMED) (report item 14).
- A tracking answer "Ürün bilgilerinde herhangi bir değişiklik tespit edilemedi." (status CANCELLED in our test data,
  `Fixtures/PttAvm/GetProductsTrackingResultResult.xml`; the official document's example leaves status and message empty and
  defines Cancelled as a failed update, `pttavm-api-son.md:940`, which is why it is measured) counts as success, whatever its status (`PttAvmPriceInventoryRules.Tracking`,
  `SaysNoChange`): the price/stock line is APPLIED and its values become the last confirmed ones (`LastSent*`).
  - It does not prove the value (live 14-25 Dec 2026: a model sent whole at 825 every night, read and shown at 799; other models raised
    the same day did change; why is not known). When the value sent differs from the last one read (as of that read's start) or taken after
    it without this answer, or with neither from the last confirmed one, the send log row carries `PTTAVM_NO_CHANGE_UNPROVEN` with PTT AVM's text and is shown as "Doğrulanmadı" (`PttAvmUnprovenAnswers.cs`).
    A SUPERSEDED row keeps the answer as `PTTAVM_SUPERSEDED_TAKEN` or `PTTAVM_SUPERSEDED_NO_CHANGE`; without either the value is unknown.
  - The one documented reason a listed product keeps its price is a lock: "Kilitli ürünler güncellenemezken … bir uyarı mesajı sağlanacaktır"
    (`pttavm-api-son.md`, Fiyat Stok Güncelle, rules). No field the panel reads says whether a product is locked; an accepted line whose text
    speaks of a lock ("kilit", `SaysLocked`) is noted as unproven. The warning's exact words and status: unknown, not seen yet.
  - "Updated" proves the price no more than "no change" does (live 26-27 Dec 2026: 36 variants of one model answered as updated at 825, read
    40 minutes later still at 799; its stock did change). A price already taken before and read otherwise since gets the same note with
    PTT AVM's text, so the reason, if PTT AVM gives one, is on the send log row (`ShownOtherwiseAsync`).
    First night kept (live 28 Dec 2026, 00:02): 63 rows, every one "Ürün güncellendi." and nothing else: PTT AVM names no reason and no lock.
  - The storefront (pttavm.com) can show an older price than the service reads (live 28 Dec 2026, 00:15): of 45 product pages read, three models
    raised 799 to 825 on 14 Dec still sold at 799. One of them the service reads at 799 too; the other two it reads at the sent 825, so the
    panel's comparison finds no difference there. Why is not known; the panel does not read the storefront.
    The site answers a burst of page reads with 429 and a bot check: read a few pages at most.
  - Measured, one Information line per job that got it, in the worker log:
    `PTTAVM_NO_CHANGE_MEASURE ConnectionId: …, JobId: …, Lines: …, PriceChanged: …, StockChanged: …, NeverConfirmed: …`.
    `Lines`: price/stock lines (variants) answered so. `PriceChanged`/`StockChanged`: of those, the value sent differed
    from the one confirmed before this send (a line can be in both). `NeverConfirmed`: a value sent had no confirmed one
    of the same code to compare with; such a line is in neither of the two. No barcode, code or name
    (`src/MarketplaceHub.Infrastructure/Persistence/PttAvmNoChangeMeasure.cs`). A line whose offer was not read is
    left out and told in one warning (`PTTAVM_NO_CHANGE_MEASURE could not be taken`); the measurement never fails the send.

## Job types
PTTAVM_CONNECTION_TEST, _REFERENCE_SYNC, _ORDER_SYNC, _ORDER_RECOVERY_SYNC, _ORDER_STATUS_SYNC.

## Invoices, buyer (stage 5, 5 Nov 2026)
- SaveInvoince answering Success=false with "işlem gerçekleştirilmiştir" is an uncertain delivery (BusinessConflict),
  settled by reading the order's per-line `IsInvoice` (true: confirmed; false: sent again on the automatic schedule).
- Invoice link (17 Nov 2026): the docs ask for "url: Faturanın .pdf, html ve htm formatında url bilgisi"
  (`pttavm-api-son.md:1924`). Whether a link without an extension (E-Faturam's `.../documents/download/<number>`) is
  accepted: unknown, never tried. PTT AVM therefore keeps the panel link (`.../invoice.pdf`) whatever
  `Invoicing:MarketplaceInvoiceLink` says (`MarketplaceInvoiceLinkPolicy`, efaturam.md).
- Buyer kind: `FaturaTip`/`faturaTip` ("Bireysel", "Kurumsal"; `pttavm-api-son.md:1644,1859`), kept as invoiceType.
  The sample sends it null: then the TCKN/VKN decides.
- E-Arşiv internet sale: purchaseUrl `https://www.pttavm.com`, paymentMeans MEDIATOR; the carrier (needed for the
  e-Arşiv delivery info) is known only once the tracking number comes.

## Report data gaps (7 Nov 2026)
- Discount: a line carries `IndirimPttavm` ("Pttavm indirim bilgisi") and `IndirimTedarikci` ("Tedarikçi(mağaza)
  indirim bilgisi") apart (`pttavm-api-son.md:1632-1634`, 1848-1850); the mapper reads only `IndirimToplam`
  (`PttAvmOrderMapper.cs:71`). Live, the 3 lines of 60 days have both at 0, so the split was never seen on a real
  discount: not read yet. No list price field, only the amounts with and without VAT.
- Coupon: `couponAmount` ("Kupon tutar bilgisi", `pttavm-api-son.md:1635`) is documented on the line; no stored line has it (live, 27 Dec 2026, 4 lines) and the
  mapper does not read it, so whether `KdvDahilToplamTutar` is before or after it is not known. A line with one other than 0 closes "Dahil Et"
  (`OrderLineDiscountEvidence`). The one cancelled line has `IndirimToplam` 0; whether PTT AVM sets it to 0 on a cancellation is not known.
- No shipment due date in the order API (the field table near `pttavm-api-son.md:1600-1660` has IslemTarihi only):
  ShipmentDueAt stays empty (0/2 orders), so the reports cannot measure late shipping on PTT AVM and say so.
- Returns page sort (11 Nov 2026): `ReturnClaim.RequestedAt` is the claim request date the İadeler page sorts by (default "En Yeni İade Talebi"); a claim without it lists last, never guessed. PTT AVM has no claim (a return is an order line in iade status), so RequestedAt stays empty and its returns list last.

## Model link (Model Kaydı Faz 2, 14 Nov 2026)
- Model-level id = the product id (`UrunId`), ExternalCode = the product barcode (`Barkod`; the model code for a product
  with variants, a variant barcode for some one-variant products: live 18 of 196). Live backfill: 68 models (only where no
  other colour card holds PTT AVM variant links; the rest wait for the next import's evidence).
- Family publication adds the model link's barcode to the parent-barcode check (can only stop a send); price/stock of a
  card without its own link goes under the model link's barcode before the model-code rule (`TrendyolWriteComposers`).
- The approval writes the family's parent barcode (from the create request) as the product link's ExternalCode; a link without
  one is filled by the listing scan when PTT AVM's `Barkod` for that `UrunId` equals the panel's own succeeded create request
  (`PttAvmCreatedProductCodes`, 23 Dec 2026: five panel-opened families, 137 variants, had sent no stock or price since opening).
