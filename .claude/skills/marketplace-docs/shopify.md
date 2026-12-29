# Shopify

Docs: https://shopify.dev/docs/api/admin-graphql (Context7 or the Shopify MCP can also answer schema questions).
Numbers below were not re-checked on the web on 2026-10-31.

Code: `Adapters/Shopify/` — `ShopifyHttpClient.cs` (+ the `ShopifyHttpClient.*.cs` partials: Catalog, Connection, Invoices, OrderMapping, Orders, PriceInventory, ProductWrites, Returns, Shipments, Transport, Webhooks), `ShopifyAuthenticationHandler.cs`,
`ShopifyWebhookVerifier.cs`, `ShopifyOptions.cs`, `ShopifyOrderHistoryPolicy.cs`.

## Connection
- `https://{shop}.myshopify.com/admin/api/{ApiVersion}/graphql.json`, ApiVersion `2026-10`.
- `X-Shopify-Access-Token`. A connection stores either the lasting token of an older app or the Client ID and Client Secret of a
  Dev Dashboard app (new apps get no lasting token); with the latter the code asks for a token
  (POST `https://{shop}.myshopify.com/admin/oauth/access_token`, `grant_type=client_credentials`, cached). A 429 there is
  `SHOPIFY_TOKEN_RATE_LIMITED` (no request of the action left the panel), a 5xx `SHOPIFY_TOKEN_SERVICE_UNAVAILABLE`
  (`ShopifyAuthenticationHandler.TokenServiceFailure`). The token lives 86399 s and carries the scopes the store granted the app
  (no scope parameter). It works only for a store of the app's own Shopify organization: else 400 `shop_not_permitted`
  (`SHOPIFY_SHOP_NOT_PERMITTED`); an unknown Client ID answers `application_cannot_be_found` (`SHOPIFY_APP_NOT_FOUND`).
  Source: shopify.dev, "Client credentials grant", read 28 Dec 2026. Not yet seen with a real store of another organization.

## Limits
- GraphQL cost: on `THROTTLED` wait (requested − currentlyAvailable) / restoreRate, ≥ 1 s, default 5 s.
- GraphQL errors come in a 200 body; every entry of `errors` is read. `THROTTLED` anywhere is a rate limit,
  `INTERNAL_SERVER_ERROR` (Shopify's own 500, "retry the request" per the response-codes guide) is a retryable
  Remote5xx (`SHOPIFY_INTERNAL_ERROR`, 30 s); then MAX_COST_EXCEEDED, ACCESS_DENIED, the first message.
  (`ShopifyHttpClient.GraphQlError`, 2026-11-05)
  Repo doc: Standard 100 points/s, Advanced 200, Plus 1000.
- No shared request bucket (unlike the other marketplaces): the GraphQL Admin limit is calculated query cost by plan, a
  leaky bucket of points, not a request count (offline `shopify-rehberler-son.md`, "Rate limits by API" and "The leaky
  bucket algorithm"). Queue phase 3 (28 Nov 2026) therefore kept the THROTTLED / 429 waits instead of inventing a request
  limit; a cost-aware bucket would need each query's cost before it is sent.
- HTTP 429 → `SHOPIFY_RATE_LIMITED`, Retry-After or 5 s (a Retry-After of 0 or a past date counts as none, `RetryAfterHeader.Delay`, ADAPTOR-TY-HB-7). Single-query cost ceiling 1000; on `MAX_COST_EXCEEDED`
  the page size is quartered down to 1. Timeout 45 s.

## Windows and paging
- Cursor paging, `first` ≤ 250 (setting 100), filter `updated_at:>='…Z'` in UTC.
- One query pages through at most 25,000 results — the code restarts after 200 pages from the latest `updatedAt` seen,
  only when that is later than the query's start (orders since 7 Dec 2026, `ShopifyOrderHistoryPolicy.Next`; returns
  already did); otherwise it keeps paging with the cursor instead of reading the same 200 pages again.
- Returns (RETURN_SYNC, read since 6 Nov 2026; before that no RETURNS policy existed for Shopify and no return was
  ever read): `orders(sortKey:UPDATED_AT)` with `updated_at:>=` and each order's `returns(first:20)`. Scheduled at
  the common return cadence (10 min at most, `ReturnCadencePolicy`, thins out while none is open) and queued full on
  activation. First or full read 180 days back, later reads from the last completed read's start − 15 min; a failed
  run resumes its saved query and never widens the read. Restarts its query from the latest order `updatedAt` after
  200 pages (25k cap), like orders (`MarketplaceJobProcessor.SyncShopifyReturns`, `NextShopifyReturnPage`).
  Needs `read_returns` or `read_marketplace_returns` (live token has it, RETURN_READ verified 29 Oct 2026).
  Approve/decline stays behind RETURN_WRITE.
- Nested lists (B-10, 26 Nov 2026): an order's `lineItems(first:250)` and each fulfillment's
  `fulfillmentLineItems(first:250)` are read on through `order(id)` / `fulfillment(id)` with `after:` until
  `hasNextPage` is false; a catalog product's `variants(first:250)` through `product(id)` (`ReadWholeOrderAsync`,
  `ReadWholeProductEdgeAsync`). A continuation that cannot be read whole fails the page
  (SHOPIFY_ORDER_CONTINUATION_INCOMPLETE, SHOPIFY_PRODUCT_VARIANTS_INCOMPLETE). A product write refuses an existing
  product with more than 250 variants (SHOPIFY_PRODUCT_VARIANT_LIST_INCOMPLETE): productSet would delete the unread ones.
  `locations` and `inventoryLevels` (first:250) refuse the write when more follow. Still not paged: `events(first:50)`,
  `refunds(first:100)`.
- First read 3 months, daily baseline re-read, watermark − 10 min. Without `read_all_orders` only the last 60 days
  are visible.

## Time
UTC, ISO with Z.

## Operations
- Queries: `orders`, `order`, `products`, `productVariants`, `productByIdentifier`, `locations`, `publications`,
  `return`.
- Mutations: `productSet` (synchronous), `productVariantsBulkUpdate` (price), `inventorySetQuantities` (needs an
  `@idempotent` key since 2026-04; see below), `publishablePublish`, `metafieldsSet`, `fulfillmentTrackingInfoUpdate`,
  `returnApproveRequest`, `returnDeclineRequest`, `webhookSubscriptionCreate` / `Delete`.
- Idempotency key: Shopify's fingerprint of a key covers **all input fields** unless the mutation's description names an
  exception (`inventorySetQuantities` names none), and the same key with any other value is refused with the user error
  `IDEMPOTENCY_KEY_PARAMETER_MISMATCH`. So the stock write's key also names `changeFromQuantity`
  (`ShopifyHttpClient.InventoryKeySource`). Source: shopify.dev "Implementing idempotency"
  (docs/apps/build/apis/graphql-admin/implementing-idempotency), read 23 Dec 2026; not observed on live.
- Categories are the store's own product types (`productTypes` query, read_products; a flat list read from the
  store's products, so a store without products answers an empty list). Publication sends the product type the panel
  category is mapped to on Eşleştirmeler › Kategori Eşleme › Shopify as `productType`; without that mapping the
  publication/update is refused with CATEGORY_MAPPING_REQUIRED and nothing is mapped on the way (owner decision
  14 Nov 2026; before that the panel category name went out). A type typed on Eşleştirmeler that the store does not hold
  yet joins the CATEGORIES list and stays in it on a refresh while a mapping uses it; the first productSet creates it.
  "Birebir Eşle" maps unmapped panel categories to the store type of the same name (Turkish case-insensitive), never
  changing a mapping. Product import still creates and maps categories itself (`ShopifyProductPublicationComposer`,
  `ReferenceDataService.ExactMatchShopifyCategoriesAsync`, `MarketplaceJobProcessor.SyncReferences`).

## Sale state (T2-D30, 2026-11-05)
- Product `status` (ACTIVE/DRAFT/ARCHIVED) "controls visibility across all sales channels" (offline reference). DRAFT
  and ARCHIVED are closed. ACTIVE only lets a channel show it ("For products to be visible in a channel, they must have an
  active ProductStatus", publishablePublish ~58285). Since 19 Dec 2026 the catalog read asks
  `publishedOnPublication(publicationId:<Online Store>)` (the publication the panel publishes to, read_publications):
  ACTIVE + listed there = ON_SALE; ACTIVE not listed there, or the publications unreadable (a lasting refusal waits 1 h, a throttle, network or 5xx fault is asked again), stays
  unknown, since another channel may still sell it. Code: `ShopifyCatalogSaleState`. A comparison read (hourly Stok ve
  Fiyat Kontrolü) records it on the links (`PlatformProfile.ListsVariantSaleState`). Live before: 2,892 links, all
  ACTIVE, none with a state (19 Dec 08:30Z).

## Sale open/close from the panel (owner 17 Dec, built 18 Dec 2026)
- Closing = product status DRAFT ("Taslağa al"), opening = ACTIVE, with
  `productUpdate(product:{id:"gid://shopify/Product/{n}",status})` returning `product{id status}` and `userErrors`
  (offline `shopify-admin-graphql-referans-son.md` "productUpdate" ~47685, write_products). Synchronous: the answer is the
  result (`ShopifySaleStatus`, `SaleStatusAnswers`); a status other than the one asked is unclear, userErrors a refusal.
- One Shopify product is the whole model (every colour card), so the unit is the product number from the card's product
  link or the model link (`SaleStatusPlatform.ProductNumber`; a stored gid is read as its number, 64-bit).
- `products(query:)` filters by a variant's `barcode:` and `sku:` (Admin GraphQL reference, products query filters); the answer is
  the whole product (`ProductReadFilter.Barcode`, `.Sku`).
- Read-back by `products(query:"id:{n}")`: DRAFT → OFF_SALE/DRAFT is the switch's closing; ACTIVE carries no state, so
  only the job's read takes a product whose own status reads ACTIVE as open (`OpenWhenUnmarked`, `RemoteCatalogVariant.ListedActive`,
  review of 18 Dec 2026); UNLISTED or any other status stays unknown, and stored states stay unknown. DRAFT takes the product
  off every sales channel (Online Store, POS and the rest), which the window says. The read keeps ACTIVE as the link's reason
  beside no state (`ListingSaleState.ListedActive`), so a card shows an opening done only then; UNLISTED keeps it shown.
- Price and stock writes do not touch the status: they keep flowing to a draft. productSet sends `"status":"ACTIVE"`, so
  a product closed from the panel is published without `status` ("Any omitted fields will remain unchanged", offline
  "productSet" ~48148; `ShopifySaleStatus.KeepSaleState`) and the answer may then show DRAFT (`WrittenAsAsked`).
- Online Store visibility (owner, 23 Dec 2026): `publishablePublish` runs only in the send that creates the product, or a send after one
  that stopped at its publication and was never finished (`PublishOnlyKey`, `FinishPublicationKey`, `ShopifyPublicationHistory`). A product already in Shopify keeps its visibility on Yayınla and Güncelle, and the
  status check only tells it is hidden (`publishedOnPublication` false → `RemotePublicationStatus.Hidden`, job note `SHOPIFY_PRODUCT_HIDDEN`).
  A create whose answer was lost finds the product already there, so it is not published by the next send either.

## Statuses
- Fulfillment: CANCELLED → CANCELLED; OPEN/PENDING/IN_PROGRESS → PROCESSING; SUCCESS/FULFILLED → SHIPPED;
  ERROR/FAILURE → FULFILLMENT_FAILED; a DELIVERED event → DELIVERED.
- Refund from `displayFinancialStatus`: REFUNDED, PARTIALLY_REFUNDED, NOT_REFUNDED.
- Status set by hand in the panel (`ShopifyManualStatusPolicy`, history rows `MANUAL_SHOPIFY_STATUS:*`): the row records
  the marketplace status the order had then. The panel status holds while that marketplace status stays the same (a note
  or tag change does not revert it) or while the marketplace has not changed the order since. When the marketplace
  changes the order but not that status, a new history row repeats the manual status at the marketplace's time (the
  Manual lists read "not older than the last marketplace change"); `order_status_history` is append-only, so the manual
  row is never moved (moving it was refused at save and dropped the whole order page; fixed 9 Dec 2026). A different
  marketplace status ends it and the order follows the marketplace again.

## Quirks
- One product per model family, every colour and size a variant: Yayınla sends the family's `productSet` again and a new
  colour (RYP006 Mürdüm, 11.11.2026) is added to the existing product as new variants. `productSet` list fields create
  new entries, update existing ones and delete the ones left out, so the whole variant list always goes. Source:
  offline `shopify-admin-graphql-referans-son.md` ~48148 (productSet).
- Since 2026-07 `Order.fulfillments` is a plain list.
- A line item without `id`, quantity or `originalUnitPriceSet` is counted on its package (unreadable line), never
  stops the page; an order that still cannot be mapped is skipped with an issue and read again by id; a line without
  a SKU keeps none (no "SHOPIFY-LINE" code since 5 Nov 2026) (`ShopifyHttpClient.PollAsync`, `MapOrder`).
- Catalog shape: Shopify keeps a model as one product with every colour and size; the panel keeps one card per colour
  (Trendyol shape). Ürün Eşleme links each Shopify variant to its panel variant by barcode / stock code without a
  product link and records no review issue. From 5 Nov to 14 Nov 2026 such products counted as "Çakışma" and were
  never linked (`MarketplaceJobProcessor.MapExistingCatalogProduct`).
- `returnDeclineRequest` notifies the customer only with `notifyCustomer: true`.
- A return is approved or declined as a whole (`shopify-rehberler-son.md:18614`): the panel locks the line choice
  (`ReturnDecisionScope`, as Hepsiburada). A claim left at PARTIAL_LINE_DECISION_PENDING by the older line choice
  follows Shopify's status on the next read (5 Nov 2026).
- Webhooks: stale `X-Shopify-Triggered-At` deliveries (over 5 min either way) are answered 200 and dropped; 8
  consecutive failures delete the subscription. Since 13 Nov 2026 a stale `products/delete` of this store still queues
  the link check (LISTING_VERIFY, one per connection per 10 min) at once, so a product deleted during a deploy is not
  shown live until the nightly scan (`MarketplaceWebhookService.StaleStartsListingVerify`). Since 25 Nov 2026 (scan
  B-10) stale order and refund topics are processed, not dropped: the ingest reads the order by id and the upsert is
  idempotent (`ShopifyWebhookVerifier.DropsWhenStale`).
- Webhook opening makes one subscription per topic. A topic whose `webhookSubscriptionCreate` times out or answers a
  server fault is looked up in `webhookSubscriptions` (topic + uri) and kept when Shopify made it; otherwise the topics
  made so far are removed (`ShopifyHttpClient.CreateWebhookAsync`, 13 Nov 2026). The panel settles an address left
  unclear against the list: every topic there is adopted, an incomplete set is removed.
- Shopify signs webhooks with the oldest Client Secret of the app that is not revoked. A delivery is accepted with the secret its
  webhook was opened with or the one the connection holds now, and a webhook opened anew keeps the former (`ShopifyAppSecret`).
  Source: shopify.dev, "Manage your app credentials", read 28 Dec 2026.
- No passive state for webhook subscriptions: with the external writes on, Pasife Al removes them and activation makes them again (with the secret
  they were signed with). Because 8 failed deliveries in a row remove a subscription, activation and the hourly upkeep
  check the panel's open registration against `webhookSubscriptions`: missing topics are made again, and when none is
  listed (`SHOPIFY_WEBHOOKS_REMOVED`) the row is closed and the registration opened anew, so the panel never shows as
  open one Shopify removed (`InstantNotificationService.EnsureShopifyRegisteredAsync`, 13 Nov 2026).
- Invoice data lives in order metafields `ravencia.invoice_number` and `ravencia.invoice_pdf_url`.
- No label API.
- Line VAT: `LineItem.taxLines { rate }` is a list; each `rate` is a fraction (0.2 = 20%). The panel sums the rates
  into the line's VAT % (offline docs `shopify-admin-graphql-referans-son.md:32611-32712`, sample `"rate": 0.06`). A
  line with an empty list (`taxable: true, taxLines: []` happens in the docs' sample) or a tax line without a rate is
  "KDV unknown": product card VAT, else the invoice stops (`InvoiceIssuePolicy`, SHOPIFY path `taxLines.rate`).
- `Order.taxesIncluded`: true when line prices and subtotal include tax (`shopify-admin-graphql-referans-son.md:6665`);
  `currentTotalPriceSet` holds the tax either way. When false, the adapter adds each line's tax to its unit price and
  grosses the reported discounts up by the lines' tax share, so the stored line price is what the customer paid
  (raw line snapshot keeps Shopify's pre-tax price) (`ShopifyHttpClient.MapOrder`).
- Publication check by SKU (report item 13, 5 Nov 2026): product `status` ACTIVE → APPROVED, DRAFT → PENDING_APPROVAL
  (waits like an unapproved product), ARCHIVED → ARCHIVED (review), any other (UNLISTED, new) → UNKNOWN (review)
  (`ShopifyHttpClient.MapSkuPublicationStatus`). A create answer that leaves a SKU out waits the same 30-minute grace
  as the other marketplaces, then the approval check reads it (report item 14).
- A 200 whose body is not JSON is a contract error (SHOPIFY_RESPONSE_NOT_JSON); a 403 HTML page is a gateway block
  (SHOPIFY_GATEWAY_BLOCKED, 15 min) (`ShopifyHttpClient.QueryAsync`, `MapHttpError`, report items 15-16).
- Webhook `X-Shopify-Shop-Domain` is the store's myshopify.com domain (`shopify-rehberler-son.md:7299`). A delivery
  naming another store is answered 200, recorded (WEBHOOK_MERCHANT_MISMATCH) and dropped; on a subscription opened
  without the app secret (ROUTE_TOKEN, nothing signed) the header is required. A topic the panel does not subscribe to
  (only orders/create, updated, cancelled, fulfilled, partially_fulfilled, refunds/create, products/delete) is recorded
  as WEBHOOK_UNKNOWN_EVENT and not processed (`MarketplaceWebhookService`, `ShopifyWebhookVerifier.ResourceType`,
  report item 17). The webhook card asks for the secret key on a route-only subscription.

- Webhook writes (`webhookSubscriptionCreate`, `webhookSubscriptionDelete`) obey the external write switches as
  Trendyol's do: with the server flag or the connection's switch off nothing is created or removed, the
  buttons answer `EXTERNAL_WRITES_DISABLED`, the hourly check only reads `webhookSubscriptions` and leaves a note. Only
  Bağlantıyı Sil removes with the switches off (`InstantNotificationService.WebhookWritesClosed`).
- Order export CSV (help.shopify.com/en/manual/fulfillment/managing-orders/exporting-orders, read 22 Dec 2026): 71
  documented columns, "Phone" listed twice (2nd and 67th); an order's further line items are on rows of their own with most
  columns blank. The decimal format is not stated by Shopify, and no real export file was checked. The panel takes only
  digits with a decimal point and refuses a row with more cells than the header (`ShopifyOrderCsvParser`); the documented header is a fixture in `ShopifyOrderCsvParserTests`. The
  file's amounts are written once, on import; every later API read writes its own, a real 0 included.
- `originalUnitPriceSet` is the price before discounts: on the 3 discounted packages prices x units are the gross, not the amount paid. All 25 stored cancelled
  lines have it at 0 (live read-only SQL, 27 Dec 2026); why is not known, so such a price says nothing of what was paid.
- Order amounts (`currentTotalPriceSet`, `currentTotalDiscountsSet`, `totalDiscountsSet`, `totalRefundedSet`): one that came without
  a readable `amount` refuses the order (`ORDER_TOTAL_UNREADABLE`, `ORDER_DISCOUNT_UNREADABLE` or `ORDER_REFUND_UNREADABLE` in a page, `SHOPIFY_ORDER_CONTRACT_INVALID` in a read by id),
  never 0; a line without a readable `originalUnitPriceSet` is left out and counted on its package
  (`ShopifyHttpClient.MoneyAmount`, `IsReadableOrderLine`).

## Job types
SHOPIFY_CONNECTION_TEST, _PRODUCT_SYNC, _ORDER_SYNC, _ORDER_RECOVERY_SYNC, _ORDER_STATUS_SYNC, _ORDER_RECONCILIATION,
_ORDER_INVOICE_RECONCILIATION, _WEBHOOK_INGEST, _ORDER_CSV_IMPORT. Returns use the shared RETURN_SYNC.

## Returns, invoices, buyer (stage 5, 5 Nov 2026)
- ReturnStatus REQUESTED waits for the seller (ActionRequired); OPEN approved, CLOSED completed, DECLINED rejected,
  CANCELED cancelled; anything else Unknown. An `UnverifiedReturnLineItem` (no fulfillmentLineItem) is reported as an
  issue instead of being dropped.
- Buyer kind: no flag and no tax-id field. A billing `company` without a tax number stops the invoice for the owner;
  no company means an individual buyer.
- E-Arşiv internet sale: the order query also reads `paymentGatewayNames` (Order) and `shop { primaryDomain { url } }`
  (`shopify-admin-graphql-referans-son.md:41841`), kept on the customer snapshot as `paymentGatewayNames` and
  `shopPrimaryDomainUrl`. Means: cash on delivery ON_DELIVERY, bank deposit, bank transfer
  and money order (any name with "transfer", "havale" or "eft") EFT, card gateways (Shopify Payments,
  iyzico, PayTR, Stripe) CREDIT_CARD, others OTHER. The carrier is known only after a fulfillment.
- Returns page sort (11 Nov 2026): `ReturnClaim.RequestedAt` is the claim request date the İadeler page sorts by (default "En Yeni İade Talebi"); a claim without it lists last, never guessed. Shopify: the Return's `createdAt` (ISO with offset, `MapShopifyReturn`).

## Model link (Model Kaydı Faz 2, 14 Nov 2026)
- Model-level id = the Shopify product id (a multi-colour model is one product, which no colour card's link holds).
  Live: 190 rows. Publication still upserts by handle (`ShopifyHandle`: the workspace's code, then the model or the card; the vendor of a card without a brand is the workspace's name); the model link is not read by the writer.
