# Trendyol E-Faturam (invoice provider)

Docs: https://developers.trendyolefaturam.com/ — "API Dokümantasyonu" (`/OpenApi/...`, direct integration) and
"Pazaryeri Entegratörü Dokümantasyonu" (`/marketplace-docs/...`, partner integration). The site is a Docusaurus SPA:
the HTML is empty and WebFetch sees nothing. Each page's OpenAPI object sits in a chunk named in `assets/js/main.*.js`
(search the page's `.api.mdx` path there, then fetch `assets/js/<id>.<hash>.js`).

Code: `Adapters/TrendyolEFaturam/` — `TrendyolEFaturamHttpClient.cs`, `TrendyolEFaturamOptions.cs` (endpoints),
`Contracts/TrendyolEFaturamCanonicalPayload.cs`, `Contracts/TrendyolEFaturamInvoicePayload.cs`.

## Connection
- Stage `https://stage-apigateway.trendyolefaturam.com/` (IP whitelist), production `https://apigateway.trendyolecozum.com/`.
- Invoice writes (create, cancel, and the stage capability probe that creates a test invoice) go to the provider only while
  the server's `FeatureFlags:ExternalWrites` and the connection's own switch are both on, in the stage account too
  (owner decision, 10 Dec 2026, no environment skips them): `TrendyolEFaturamHttpClient.CanWrite`,
  `IntegrationRuntimePolicy.AllowsManualWrite` through the panel's write gate, and the probe's own refusal
  (`InvoicingBillingService.EnqueueStageCapabilityProbeAsync`, `EXTERNAL_WRITES_DISABLED`). Reads, sign-in and status checks
  are not writes and are not gated by the switches.
- `POST api/auth/signin` returns the token in `x-access-token`; the JWT carries `companyId`, `userId` and `privs`.
  Our account is a direct API_USER (source `PORTAL`), not a marketplace partner: the token has no partner id.
- A 408 is a timeout (EFATURAM_REMOTE_TIMEOUT, TransientNetwork), not a refusal: on an invoice creation the outcome
  is unknown (`InvoiceSubmissionOutcomePolicy`) and the invoice is read back by its own UUID, never sent again blind
  (`TrendyolEFaturamErrorMapper.FromStatus`, report item 16, 5 Nov 2026). Before, a 408 read as "request refused".
- A 403 whose body is an HTML page is the gateway's temporary block (EFATURAM_GATEWAY_BLOCKED, RateLimit, 15 min), as on
  every adapter (`MarketplaceErrorRules.GatewayBlocked`): the request never reached E-Faturam, so it is a pre-provider
  refusal and a resend is safe (same ETTN). A 403 JSON problem stays EFATURAM_OPERATION_FORBIDDEN (scan D11, 15 Nov 2026).

## e-Fatura taxpayer lookup (live since 31 Oct 2026)
- `GET api/invoice/taxpayers/{taxId}?showDeleted=false` ("Mükellef Sorgulama / getTaxPayersByTaxId").
- 200: rows `{taxId, alias, title, gibUserType, postBoxType, aliasType: INVOICE | DESPATCH_ADVICE, deletedAt…}`.
- 404 with problem type `…/gateway/tax-payer-not-found`: not an e-Invoice taxpayer. The docs name no empty 200 list; the panel
  reads a 200 without a live row (empty, or every row has `deletedAt`) the same way (owner, 25 Dec 2026). Live, 25 Dec 2026: an
  11-digit TCKN got a 200 without a usable INVOICE alias (which kind of 200 was not logged then; the log now has row counts).
  A live row that is only DESPATCH_ADVICE or only GB, a row of another identity, a `deletedAt` that is no date, before 2000 or in the
  future, and any other failure stay unknown; so does a 200 without a live row when the invoice would go to 11111111111.
- `createEArchive` documents a 409 `…/invoice/earchive-receiver-is-tax-payer`; not seen live, treated as an unknown result.
- `createEArchive` answered a 409 once with the detail "Invoice can not be processed at the time. Please try again." (live, 29 Dec 2026;
  one of 16 invoices sent within three seconds with 11 submissions open at once, the other 15 were issued; none of the 71 earlier
  submissions, at most 6 open at once, met it; the problem type is not known and no limit is documented, so concurrency is the likely
  cause, not a proven one). Since then a connection's submissions run one at a time (lock group `invoice-submit`). This 409 is an unknown
  result like every other 409; the status read by the UUID five minutes later said "not found", so nothing had been issued.
- Outgoing e-Invoice takes an optional `targetAlias`; several aliases without it give 422 `multiple-aliases-exist`.
- Rules and decisions: `docs/EFATURA-MUKELLEF-SORGUSU.md`.

## Remaining credit (kontör): not available to our account
Every documented credit endpoint is on the "Partner Gateway", for a marketplace integrator and its sub-customers:
- `GET /api/invoice/partners/remaining-credit` — the partner's own remaining credit
  ([getRemainingCreditInfo](https://developers.trendyolefaturam.com/marketplace-docs/OpenApi/Kont%C3%B6r/get-remaining-credit-info)).
- `GET /api/invoice/partners/{partnerId}/credits/remaining/customers/{partnerCustomerId}` — a sub-customer's credit,
  `partnerId` must be the signed-in user's partner id
  ([getRemainingCreditByCustomerId](https://developers.trendyolefaturam.com/OpenApi/Di%C4%9Fer/get-remaining-credit-by-customer-id)).
  Answer: `{taxId, remainingCredit: int64 (adet), remainingCreditStatus: SUFFICIENT | LOW | RAN_OUT}`.
- `credit-transfer` (partner to sub-customer) is partner-only too.

The direct API documentation has no endpoint for an account's own credit, and our token has no partner id to call the
partner ones with. Checked 1 Nov 2026; ask entegrasyon@trendyolefaturam.com before building a credit display. An
insufficient balance surfaces only as 409 `…/gateway/insufficient-credit` on invoice creation.
Since the 6 Dec 2026 audit (B14A-04) that one 409 type on a creation request (from `api.trendyol.com` or a bare path) is
read as the provider's refusal: `EFATURAM_INSUFFICIENT_CREDIT`, invoice Rejected, nothing retried or read by itself, the
owner resends with the same UUID after loading credit (`TrendyolEFaturamErrorMapper.ForSubmission`). The docs list the
type and title only ("Credit insufficient", `:460`, `:1047`, `:1293`, `:1924`) and do not say whether an invoice was
created (`:3741-3752` is the partner guide's credit setup, not about this answer). So the attempt still counts as possibly
issued (`InvoiceBillingRules.MayHaveIssued`), its issue date kept. After an uncertain attempt (this one or a lost answer) a redraft under a
new UUID is made only on the owner's "Sağlayıcıda Fatura Yok" statement and his new approval (23 Dec 2026, `InvoiceReplacedDraftRead`), with
the old UUID (and any answered reference) read three times: before the old draft is set aside, right before the new one is sent, and once a day
for 30 days. Found once, only a CANCELLED (305) answer, or 29/405 on an e-Invoice (never on an e-Archive, `AllowsReissue`), opens the way, never a later 404.
A record closed on 29/405 is read once more right before the new invoice is sent (`ReadBeforeTheNewInvoice`). On a connection where E-Faturam keeps its own
reference (`INVOICE_PROVIDER_UUID_MISMATCH`) a 404 is no proof: there the statement must be a portal search by order number. Open question for
entegrasyon@trendyolefaturam.com: after a 409 insufficient-credit to createEArchive / createOutgoingEInvoice, is it
guaranteed that no invoice exists under the invoiceUuid sent? Every other 409 of the creation endpoints stays "outcome
unknown": the docs list their types and titles only (`:447-460`, `:1034-1049`, `:1910-1926`); `invoice-id-already-exists`
/ `invoice-cant-be-used` mean the UUID is taken.

## Invoice status codes and what the panel does with them (`efaturam-api-son.md:3516-3530`)
- 29 Döküman Hatası and 405 Hatalı: REJECTED. Since 6 Dec 2026 (B14A-05) the owner can close such a Rejected invoice and
  invoice the order anew ("Sağlayıcı Reddetti, Yeni Fatura Kes", the replace-cancelled-invoice endpoint), only after a
  fresh status read still answers 29 or 405 (`InvoiceProviderRejectionPolicy`); e-Invoices only in practice: for an
  e-Archive every documented gibStatus (REPORTED, READY_TO_BE_REPORTED, `:365`) and a missing one refuses it. 105 (the
  buyer rejected an issued commercial invoice) does not open it. Whether 29 / 405 are final is not documented (open with
  the provider): a replaced record is read once a day for 30 days by the invoice scan (`QueueRejectedReplacementWatch`,
  status reads only, chosen from the replacement audit record); a read that is neither refused nor cancelled puts it in
  the owner's review with a notice (`REMOTE_REJECTED_NOW_ACCEPTED`). A failed read changes nothing on a refused record
  and is repeated the next day; three failed days in a row tell the owner once (`INVOICE_REJECTED_WATCH_UNREADABLE`).
  A never-replaced refused invoice read as accepted continues as accepted, unless the order got a manual invoice document
  or a hand-set "uploaded" meanwhile (then owner review, no delivery).
- The status reads (`getEArchiveStatus` / `getOutgoingEInvoiceStatus`) answer only `status`, `gibStatus(Code)` and
  `invoiceUuid` (`:1094-1110`, `:1972-1988`): no issue date. A resend under a UUID an earlier attempt may have used keeps
  that attempt's date on the same Istanbul day; an older date stops the send for the owner, whose "Sağlayıcıda Fatura Yok"
  clears any stamp of an earlier day (B14A-06, `InvoiceIssueDatePolicy`). No read returns an outgoing invoice's issue
  date (the create answers carry `issuedAt`, `:380`, but a lost or 409 answer has none; `getSentReply`'s issuedAt is a
  reply's): an invoice found by a read after such a resend is held for the owner (`INVOICE_ISSUE_DATE_UNVERIFIED`).
- `deliveryInfo` is required on internet-sale e-Archives since 1 Jul 2024 (`:89`) and its `sentAt` ("Taşıma tarihi") is
  required within it (`:656-660`). The panel sends the package's first SHIPPED time, else the package's latest status
  time; invoicing before shipment stays allowed and the preview says which time is used (B14A-09, `FiscalSentAtNote`).

## Redirects
- The `TrendyolEFaturam` client follows none by itself (`MarketplaceRedirectHandler`): a read goes on without the token when the
  address changes; a POST is not followed. A 3xx to an invoice creation is an unknown outcome (`EFATURAM_REDIRECTED`, read back by
  the UUID), to a sign-in a plain retry. The docs name no redirect; the production paths answered 401/405 without one (26 Dec 2026).

## Permanent document URL and the marketplace invoice link (investigated 17 Nov 2026)
- `POST api/invoice/documents/download/permanent-url` ("getPermanentDocumentDownloadUrl", `efaturam-api-son.md:3280-3351`)
  takes `{companyId, documentUuid, documentType: EARCHIVE | EINVOICE, fileExtension: pdf}` and answers `text/plain`, a
  bare URL string (404 = document not found). The docs say nothing about the URL's host, shape, validity or whether it
  can change; `getTemporaryDocumentDownloadUrl` (`:3422`) is the short-lived variant and is not used.
- Shape seen on live (Hepsiburada package of invoice DAP2026000000005, 1 Nov 2026, kept in
  `InvoiceStuckDeliveryFixTests.K5Link`): `https://apigateway.trendyolecozum.com/api/invoice/documents/download/<number>`,
  the production API gateway host, no file extension, no query.
- It opens without authentication: `SafeRemoteDocumentDownloader.DownloadPdfAsync` fetches it with a bare GET (only
  `Accept: application/pdf`; the `TrendyolEFaturamDocument` client has no auth handler), https/443 only, host on the
  allow-list (the two gateway hosts + `TrendyolEFaturam:DocumentAllowedHosts`, env `MARKETPLACEHUB_EFATURAM_DOCUMENT_HOST`),
  public IPs only, up to 3 redirects, 20 MB, PDF signature `%PDF-` (a non-PDF answer = "not ready yet", retried in 2 min).
- Stored in `billing.invoice_documents.PermanentUrl` (varchar 4096, migration `F4InvoicePermanentDocumentUrl`) on the
  `PDF` row written by INVOICE_DOCUMENT_FETCH (`InvoiceDocumentFetchJob`) only after the download and the PDF
  checks passed. Until 17 Nov 2026 the row kept the URL after redirects (`FinalUrl`); since then it keeps the URL
  E-Faturam returned (identical when there is no redirect, as on live). A `MARKETPLACE_DELIVERY` row of the same table
  holds the panel's own public link (`InvoiceDocumentLink.Create`, `/api/v1/public/invoice-documents/{token}/content`,
  served by `InvoicingEndpoints` only for a row whose PermanentUrl is that exact path).
- What each marketplace takes as the link (sources in each marketplace file):
  - Trendyol `sendInvoiceLink`: string, no host or extension rule; must stay reachable for 10 years (legal note in
    `trendyol-api-son.md:7830`); 409 = package already has an invoice OR the link was used on another package.
  - Hepsiburada `PUT .../invoice`: string, no documented rule; the panel requires https and reads back until INVOICED.
  - n11 SaveLinkSellerInvoice: https, max 2048, path must end .pdf/.png/.jpeg (documented) - the provider URL has no
    extension, so n11 keeps the panel link (served as `.../invoice.pdf`).
  - Pazarama `order/invoice-link`: only a sample `https://faturaUrl.pdf` (`pazarama-api-son.md:3540-3590`); the adapter
    requires https, max 2048 and a document extension since phase 6, so Pazarama keeps the panel link too.
  - PTT AVM SaveInvoince: "url: Faturanın .pdf, html ve htm formatında url bilgisi" (`pttavm-api-son.md:1924`); the
    adapter requires https only. Whether PTT AVM takes a link without an extension: unknown, never tried, so PTT AVM
    keeps the panel link (owner, 17 Nov 2026: no live risk without proof).
- Before 17 Nov 2026 Trendyol, Hepsiburada and Shopify already received the provider URL (the latest document with a
  PermanentUrl is the PDF row); only n11, Pazarama and PTT AVM received the panel link. Verified on live 17 Nov 2026 by
  read-only SQL (coordinator): Hepsiburada invoices hold only the PDF row, host apigateway.trendyolecozum.com; Pazarama
  invoices hold the panel row.
- Since 17 Nov 2026 (`MarketplaceInvoiceLinkPolicy`, setting `Invoicing:MarketplaceInvoiceLink` = `Provider` default |
  `Panel`, set on the host by `MARKETPLACEHUB_INVOICE_LINK_SOURCE` in production.env and a redeploy; any value but `Panel`
  is the default): Trendyol, Hepsiburada and Shopify get the provider URL of the verified PDF row; n11, Pazarama and PTT AVM
  always the panel link, so the release changes no marketplace's delivered link. Each delivery stores the link it carried (`marketplace_delivery_states.InvoiceLink`); retries,
  the Hepsiburada exchange re-send, confirmation and link removal use that link, and a delivery recorded before the
  column keeps its old link (the panel row when one exists, else the latest document). A missing or unusable provider
  URL stops the delivery (INVOICE_PROVIDER_LINK_MISSING / _INVALID, MarketplaceFailed, Tekrar Gönder) without falling
  back to the panel link. Reconciliation accepts any link the panel stored for the invoice as its own.

## Invoice status codes (`efaturam-api-son.md:3510-3530`, "Fatura Statü Kodları")
- 10 İşleniyor, 20 Doküman Hazırlanıyor, 30 Oluşturuldu, 40 GİB'e Gönderildi, 50 Yanıt Bekleniyor (commercial invoices),
  100 Reddediliyor, 200 Onaylanıyor: in progress. 205 Onaylandı (final for e-Arşiv, basic and accepted commercial
  invoices), 305 İptal Edildi (e-Arşiv cancel), 29 Döküman Hatası and 405 Hatalı (the provider refused the document),
  105 Reddedildi ("Yanıt verilenler için": the buyer answered a commercial invoice with a rejection; the invoice was issued).
- Mapping: `TrendyolEFaturamStatusCatalog` (29/105/405 → REJECTED, stored as `REMOTE_STATUS_<code>`). Since 8 Dec 2026 a 105
  row and its notice say the invoice was issued and the buyer rejected it, and that the panel cuts no new one: the owner
  settles it with the buyer and adds the new invoice as a manual document (`InvoiceProblemNoticePolicy.BuyerRejectedCode`).

## E-Arşiv internet sale info (stage 5, 5 Nov 2026)
- `paymentInfo`: purchaseUrl (required, 2-255), paymentMeans (required: CREDIT_CARD, EFT, ON_DELIVERY, MEDIATOR,
  OTHER); paymentAgentName, paymentType, paymentDate optional (`efaturam-api-son.md:505-522`). The option is off by
  default (UI and CreateInvoiceCommand); the preview turns it off with the reason when it cannot be filled.
