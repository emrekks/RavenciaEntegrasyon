// The only reads a load may send ahead (index.html's boot script, shared/boot.ts): the GETs an address made as it opened
// are kept for its next load only when their path is listed here. Each one was read in the API source as a plain database
// read: no marketplace call (no .LiveMarketplaceRead(), no port), no write (nothing marked seen or recorded, no job, no
// cursor, no cache row). BootReadAllowlistTests (tests/MarketplaceHub.Application.Tests) fails when a path here is not
// one GET route, is declared a live read, or makes a database write or a marketplace call for a signed-in owner.
// Left out on purpose: /auth/me and /auth/csrf (the sign-in check goes first on its own), /dashboard/bootstrap (builds a
// missing dashboard snapshot once), /jobs/attention (records its notices in the notification center),
// /connections/{id}/instant-notifications and /orders/product-image (live marketplace reads), every path with an id.
// A change of this list changes bootReadsVersion: index.html's <meta name="rv-boot-reads"> must carry the new value
// (boot-script.test.ts names it), and the reads kept under the old list are then never sent again.
export const bootReadPaths: readonly string[] = [
  // WorkspaceInvitationEndpoints.ListAsync: an AsNoTracking join of the person's open invitations and their tenants.
  '/api/v1/auth/invitations',
  // ProductTagService.ListAsync: an AsNoTracking read of the tenant's tags.
  '/api/v1/catalog/product-tags',
  // MarketplaceConnectionService.ListAsync -> ConnectionViews.ListAsync: the stored connections, one page.
  '/api/v1/connections',
  // FullStockReconcileService.NightlyAsync: AsNoTracking reads of the scheduled runs and their modes.
  '/api/v1/connections/full-stock-reconcile/nightly',
  // DashboardReadService.CancellationsAsync / PerformanceAsync (AppDbContext and TimeProvider only).
  '/api/v1/dashboard/cancellations',
  '/api/v1/dashboard/performance',
  // DashboardIntegrationMatrixReader.QueryAsync -> DashboardIntegrationMatrix.QueryAsync(db).
  '/api/v1/dashboard/integration-matrix',
  // InvoiceWorkspaceReader.WorkspaceSummaryAsync: counts over the stored packages and invoices.
  '/api/v1/invoice-workspace/summary',
  // BackgroundRunService.ActiveAsync / RunningSendsAsync: AsNoTracking reads of runs, items and open send jobs.
  '/api/v1/notifications/background-runs',
  '/api/v1/notifications/running-sends',
  // PanelNotificationService.NewOrdersAsync: the shared notice rows with this person's read marks, only read.
  '/api/v1/notifications/new-orders',
  // OperationalProblems.CountsAsync(db): counts of the open problems.
  '/api/v1/operational-issues/counts',
  // OrderQuarantineActions.CountAsync: two counts of the quarantined orders.
  '/api/v1/order-quarantine/count',
  // OrderQueryService.OrdersAsync / OrderFacetsAsync / OrderSummaryAsync (answers cached in the process, not in the database).
  '/api/v1/orders',
  '/api/v1/orders/facets',
  '/api/v1/orders/summary',
  // CatalogProductQueryService.ListProductsAsync / ProductSummaryAsync (a count cached in IMemoryCache).
  '/api/v1/products',
  '/api/v1/products/summary',
  // MarketplaceQuestionService.ListAsync: the stored questions (its question port serves the sync and the answer, not the list).
  '/api/v1/questions',
  // AdReportService.LatestAsync, PayoutsService.SummaryAsync, ReportsService.SalesAsync (ReportCache is in the process).
  '/api/v1/reports/ad-report',
  '/api/v1/reports/payouts',
  '/api/v1/reports/sales',
  // SettingsEndpoints -> TenantSettingStore.ReadAsync: one AsNoTracking setting row each.
  '/api/v1/settings/appearance',
  '/api/v1/settings/resend-reminder',
  '/api/v1/settings/shipping-label',
]

// Built on first use: a call at module level is a side effect to the bundler, which then keeps an empty chunk of
// shared/api for every lazy page that reads the API (job-outcome.js grew past its budget by that import).
let allowed: Set<string> | undefined

/** Whether a GET of this URL may be sent ahead on a load: its path is one of bootReadPaths. */
export const isBootRead = (url: string) => (allowed ??= new Set(bootReadPaths)).has(url.split(/[?#]/, 1)[0])

// FNV-1a of the list: the reads kept under another list are not sent (index.html compares it with its meta tag).
function fnv1a(text: string) {
  let hash = 0x811c9dc5
  for (let index = 0; index < text.length; index++) hash = Math.imul(hash ^ text.charCodeAt(index), 0x01000193) >>> 0
  return hash.toString(16).padStart(8, '0')
}

let version: string | undefined
/** The list's version (index.html's meta tag rv-boot-reads carries the same). */
export const bootReadsVersion = () => (version ??= fnv1a(bootReadPaths.join('\n')))
