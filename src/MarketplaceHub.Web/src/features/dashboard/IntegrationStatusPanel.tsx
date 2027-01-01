import type { ApiAnswer } from '../../shared/api/api-answer'
import type { ReactNode, RefObject } from 'react'
import { platformDisplayOrder } from '../../shared/platform-names'
import { Link } from 'react-router'
import { useQueries, useQuery } from '@tanstack/react-query'
import { backgroundPollHeaders, hubApi } from '../../shared/api'
import { formatIstanbul } from '../../shared/format-date'
import { InvoiceGlyph } from '../../shared/ui/invoice-state-glyph'
import { RrLogo } from '../../shared/ui/rr-components'
import type { Connection } from '../marketplace/shared'
import { notificationLinks } from '../../shared/notifications'
import { connectionAuthSummary } from '../marketplace/integrations/connection-auth-alert'
import { instantNotificationsQueryKey, type InstantNotificationStatus } from '../marketplace/instant-notification-status'
import { webhookCell } from './integration-health'
import { useProblemCounts, type ProblemCounts } from '../operations/problem-counts'
import './dashboard-sade.css'
import { connectionQueries, queryKeys } from '../../shared/api/query-keys'
import { useLacksElevatedRole } from '../elevated-role'

/** İşlem Takibi on the jobs a count of open ones stands for: of all time, the ones marked as seen left out (the count leaves them out too). */
export const openJobsLink = (status: 'DEAD' | 'MANUAL_REVIEW') => `/jobs?statu=${status}&aralik=tum&gorulen=gizle`

// Entegrasyon Durumu: one row per marketplace store with the last 7 days of each data flow, the webhook and the
// 24-hour job counts. Genel Bakış and İşlem Takibi › API Sağlık draw the same panel from the same queries.

export type DashboardMetrics = ApiAnswer<'getDashboardBootstrap'>['metrics']
/** What API Sağlık adds to a store's row: the automatic price/stock write state, a problem count and the order-source note (all as tooltips). */
export type StatusExtras = {
  write: { label: string; tone: 'on' | 'partial' | 'off'; title: string }
  /** tone 'off': only problems marked "Görüldü" are open (a calm cell, no attention). */
  problem: { text: string; tone: 'warn' | 'bad' | 'off'; title: string } | null
  sourceHint: string
  attention: boolean
}
type MatrixRowAnswer = ApiAnswer<'getDashboardIntegrationMatrix'>[number]
// CONTRACT: the API declares a cell's state as a string; DashboardReadService writes ok, warn, bad or off.
export type MatrixCell = Omit<MatrixRowAnswer['cells'][string], 'state'> & { state: 'ok' | 'warn' | 'bad' | 'off' }
// What a cell's text and title read; nextAttemptAt may be missing.
type CellView = Pick<MatrixCell, 'state' | 'lastSuccessAt' | 'lastProblemAt'> & Partial<Pick<MatrixCell, 'nextAttemptAt'>>
export type MatrixRow = Omit<MatrixRowAnswer, 'cells'> & { cells: Record<string, MatrixCell> }
const cellStates: ReadonlySet<string> = new Set<MatrixCell['state']>(['ok', 'warn', 'bad', 'off'])
const isMatrixCell = (cell: MatrixRowAnswer['cells'][string]): cell is MatrixCell => cellStates.has(cell.state)

// The matrix as the panel reads it: a cell in a state the panel does not know is left out (shown as no data), never
// shown as another state.
export function readIntegrationMatrix(rows: ApiAnswer<'getDashboardIntegrationMatrix'>): MatrixRow[] {
  return rows.map(row => ({ ...row, cells: Object.fromEntries(Object.entries(row.cells).filter((entry): entry is [string, MatrixCell] => isMatrixCell(entry[1]))) }))
}

// Only marketplaces: invoicing providers are connections too, but they carry no orders, stock or prices.
const MARKETPLACES: readonly string[] = platformDisplayOrder
const DATA_KEYS: Array<[string, string]> = [['orders', 'Sipariş'], ['products', 'Ürün'], ['stock', 'Stok'], ['price', 'Fiyat'], ['returns', 'İade'], ['invoices', 'Fatura']]
const CELL_STATE = { ok: 'Güncel', warn: 'Gecikiyor', bad: 'Hata var', off: 'Son 7 günde işlem yok' }
// Refreshed while the page is on screen only; the polls say they are automatic so they do not keep an idle session alive.
const refresh = { refetchInterval: 60_000, refetchIntervalInBackground: false, refetchOnWindowFocus: true, staleTime: 30_000 } as const
const poll = { headers: backgroundPollHeaders }

export const dashboardBootstrapQuery = { queryKey: queryKeys.dashboardBootstrap(), queryFn: ({ signal }: { signal: AbortSignal }) => hubApi<ApiAnswer<'getDashboardBootstrap'>>('/dashboard/bootstrap', { ...poll, signal }), ...refresh }

export function age(timestamp: string | null) {
  if (!timestamp) return null
  const minutes = Math.max(0, Math.floor((Date.now() - new Date(timestamp).getTime()) / 60_000))
  if (minutes < 1) return 'Az önce'
  if (minutes < 60) return `${minutes} dk önce`
  const hours = Math.floor(minutes / 60)
  return hours < 48 ? `${hours} sa önce` : `${Math.floor(hours / 24)} gün önce`
}

// What a matrix cell says: its own state first, the time of the last success after it.
export function matrixCellText(cell: CellView) {
  const when = age(cell.lastSuccessAt)
  if (cell.state === 'off') return 'İşlem Yok'
  if (cell.state === 'bad') return 'Hata Var'
  // A late flow shows only its time; the amber dot and the hover title say it is late ("Gecikiyor · 2 gün önce" did not fit a phone cell).
  if (cell.state === 'warn') return when || 'Gecikiyor'
  return when ?? 'Güncel'
}

// A count the page could not read (still loading, the request failed, the field is missing) is unknown and shows "—":
// a wrong number on screen is worse than a missing one, so it never falls back to 0.
export function knownCount(loading: boolean, value: number | null | undefined) {
  return loading || value == null ? null : value
}

// The integration matrix covers the last 7 days of one store: its "İncele" opens İşlem Takibi's failed jobs over the
// same 7 days, filtered to that marketplace.
export function matrixJobsLink(platformCode: string) {
  return `/jobs?${new URLSearchParams({ durum: 'hata', aralik: '7g', platform: platformCode.toLowerCase() })}`
}

/** A cell's hover title: its state, and why a late flow is late (its last success and its next try). Failed jobs marked
 * as seen in İşlem Takibi do not count (the server leaves them out). */
export function matrixCellTitle(label: string, cell: CellView) {
  const late = cell.state === 'warn'
    ? `\nSon Başarılı: ${cell.lastSuccessAt ? minuteText(cell.lastSuccessAt) : 'Yok'}\n${cell.nextAttemptAt ? `Sıradaki Deneme: ${minuteText(cell.nextAttemptAt)}` : 'Beklenen aralıktan uzun süredir çalışmadı'}`
    : ''
  return `${label}: ${CELL_STATE[cell.state]}${late}`
}
const minuteText = (value: string) => formatIstanbul(value, { day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' })

export const storeLabel =(row: MatrixRow) => /^\d+$/.test(row.externalStoreId) ? `Mağaza ${row.externalStoreId}` : row.externalStoreId.length > 24 ? `Mağaza ${row.externalStoreId.slice(0, 8)}…` : row.externalStoreId

/** The matrix rows with each store's credentials and webhook as the integration page shows them, and whether it needs a look.
 * `read` false asks for nothing yet (Genel Bakış, until the panel comes near the screen); what is already known still shows. */
export function useIntegrationHealth(read = true) {
  const matrix = useQuery({
    queryKey: queryKeys.dashboard('integration-matrix'),
    queryFn: async ({ signal }) => readIntegrationMatrix(await hubApi<ApiAnswer<'getDashboardIntegrationMatrix'>>('/dashboard/integration-matrix', { ...poll, signal })),
    ...refresh,
    enabled: read,
    refetchInterval: 300_000,
    staleTime: 120_000
  })
  const rows = (matrix.data ?? []).filter(row => MARKETPLACES.includes(row.platformCode.toUpperCase()))
  // The webhook status of a Trendyol or Shopify store asks the marketplace, so it is read again only every five minutes.
  const connections = useQuery({ ...connectionQueries.list<Connection>(), staleTime: 120_000 })
  const webhooks = useQueries({
    queries: rows.map(row => (
      {
        queryKey: instantNotificationsQueryKey(row.connectionId),
        queryFn: ({ signal }) => hubApi<InstantNotificationStatus>(`/connections/${row.connectionId}/instant-notifications`, { ...poll, signal }),
        enabled: read,
        staleTime: 300_000,
        refetchInterval: 300_000,
        refetchIntervalInBackground: false
      }
    ))
  })
  const health = rows.map((row, index) => {
    const connection = connections.data?.items.find(item => item.id === row.connectionId)
    const auth = connection ? connectionAuthSummary(connection) : null
    const webhook = webhookCell(webhooks[index]?.data, Boolean(webhooks[index]?.isError), age, row.platformCode)
    const attention = Boolean(row.issue || auth || webhook.tone === 'bad' || webhook.tone === 'warn' || Object.values(row.cells).some(cell => cell.state === 'bad' || cell.state === 'warn'))
    return { row, auth, webhook, attention }
  })
  return { read, matrix, rows, health, attention: health.filter(item => item.attention).length }
}

export type IntegrationHealth = ReturnType<typeof useIntegrationHealth>

/** What needs a look (review 3 Dec 2026): the unseen open problems (the one count) and the stores whose row the matrix marks
 * (credentials, webhook, a late or failing flow, the row's issue) with no unseen problem of their own, so nothing is counted
 * twice. "Her şey yolunda" only when both are zero. Sorunlu Bağlantı is the stores in either. Unknown (null) until read. */
export function attentionSummary(health: IntegrationHealth['health'], counts: ProblemCounts | undefined) {
  if (!counts) return null
  const open = new Map(counts.connections.map(item => [item.connectionId, item.open]))
  const seen = new Map(counts.connections.map(item => [item.connectionId, item.seen]))
  // A store whose problems were all marked "Görüldü" keeps only its credential and webhook signals: a late or failing flow
  // there is the seen problem itself (a failing read keeps its flow late), so it never stands for a new topic (review 3 Dec 2026).
  const flagged = (item: IntegrationHealth['health'][number]) => Boolean(item.auth) || item.webhook.tone === 'bad' || item.webhook.tone === 'warn' || (item.attention && !(seen.get(item.row.connectionId) ?? 0))
  const marked = health.filter(item => flagged(item) && !(open.get(item.row.connectionId) ?? 0)).map(item => item.row.connectionId)
  const stores = new Set([...counts.connections.filter(item => item.open > 0).map(item => item.connectionId), ...marked])
  const names = health.filter(item => stores.has(item.row.connectionId)).map(item => item.row.displayName)
  return { topics: counts.open + marked.length, stores: stores.size, names }
}

/** Where a store's "İncele" goes: its integration page for credentials or webhook trouble, its failed jobs otherwise. */
export function healthLink({ row, auth, webhook }: IntegrationHealth['health'][number]) {
  if (auth || (!row.issue && (webhook.tone === 'bad' || webhook.tone === 'warn'))) return notificationLinks.connection(row.connectionId, auth ? 'magaza' : 'akis')
  return row.issue || Object.values(row.cells).some(cell => cell.state === 'bad' || cell.state === 'warn') ? matrixJobsLink(row.platformCode) : null
}

/** `reservedHeight`: the panel's height on the last visit, held until its rows are read, so they do not make the page longer. */
export function IntegrationStatusPanel({ integration, extras, headerAction, onProblemOpen, panelRef, reservedHeight }: {
  integration?: IntegrationHealth; extras?: Record<string, StatusExtras>; headerAction?: ReactNode
  onProblemOpen?: (connectionId: string) => void; panelRef?: RefObject<HTMLElement | null>; reservedHeight?: number
}) {
  const own = useIntegrationHealth(!integration)
  const { read, matrix, rows, health } = integration ?? own
  // The pill: the unseen open problems (the one count the Sorun cells, the menu badge and İşlem Takibi › Sorunlar read) plus
  // the stores the matrix marks without a problem of their own (attentionSummary). Unknown while read: never "Her şey yolunda" then.
  const problemCounts = useProblemCounts()
  // The matrix failed and no earlier answer is held: which stores there are and how they do is unknown, not "none" or "well".
  const matrixUnread = matrix.isError && !matrix.data
  const summary = attentionSummary(health, problemCounts.data)
  const attention = summary?.topics ?? 0
  const needing = summary?.names ?? []
  const bootstrap = useQuery(dashboardBootstrapQuery)
  const metrics = bootstrap.data?.metrics
  const loadingValue = (value: number | undefined) => { const known = knownCount(bootstrap.isLoading, value); return known === null ? '—' : known.toLocaleString('tr-TR') }
  // data-waits-near: nothing is read yet; the visual tools scroll here first (tests/visual/settle.mjs readWaitingPanels).
  return <section className="rr-panel" ref={panelRef} data-waits-near={read ? undefined : ''} style={matrix.isPending && reservedHeight ? { minHeight: reservedHeight } : undefined}>
    <div className="rr-panel-h">
      <div><h2>Entegrasyon Durumu</h2><p>Pazaryerleriyle bağlantının son 7 günü</p></div>
      {
        matrix.isPending || problemCounts.isPending ? <span className="rr-hpill">Kontrol ediliyor…</span> : problemCounts.isError ? null : matrixUnread && !attention ? <span className="rr-hpill">Bağlantılar okunamadı</span> : <span className={
          `rr-hpill${attention ? ' rr-attn' : ''}`
        }
          title={
          attention
            ? `Dikkat isteyen: ${(problemCounts.data?.open ?? 0).toLocaleString('tr-TR')} görülmemiş sorun${attention > (problemCounts.data?.open ?? 0) ? `, ${(attention - (problemCounts.data?.open ?? 0)).toLocaleString('tr-TR')} bağlantı uyarısı` : ''}${needing.length ? ` (${needing.join(', ')})` : ''}.`
            : undefined
        }>
          <InvoiceGlyph kind={attention ? 'waiting' : 'done'} />
          {attention ? <><span className="rr-lbl-long">{`${attention} konu dikkatinizi bekliyor`}</span><span className="rr-lbl-short">{`${attention} Konu`}<span className="rr-lbl-wait"> Bekliyor</span></span></> : 'Her şey yolunda'}
        </span>
      }
      {headerAction}
    </div>
    <div className="rr-mxwrap">
      <table className={
        `rr-mxt${extras ? ' rr-mxt-x' : ''}`
      }>
        <thead>
          <tr>
            <th scope="col">Pazar Yeri</th>
            {DATA_KEYS.map(([, label]) => <th scope="col" key={label}>{label}</th>)}
            <th scope="col">Webhook</th>
            {extras ? <><th scope="col">Otomatik Yazma</th><th scope="col">Sorun</th></> : null}
            <th scope="col" />
          </tr>
        </thead>
        <tbody>
      {!rows.length && <tr><td colSpan={DATA_KEYS.length + 3 + (extras ? 2 : 0)}>
        <span className="rr-lead">{matrix.isPending ? 'Bağlantılar yükleniyor…' : matrixUnread ? 'Pazar yeri bağlantıları okunamadı.' : 'Aktif pazar yeri bağlantısı bulunmuyor.'}</span></td></tr>}
      {
        health.map(item => {
          const { row, auth, webhook, attention: rowAttention } = item;
          const extra = extras?.[row.connectionId];
          const link = auth || row.issue || webhook.tone === 'bad' || webhook.tone === 'warn' ? healthLink(item) : null;
          return <tr key={
            row.connectionId
          }
            className={
            rowAttention || extra?.attention ? 'rr-attn' : undefined
          }>
            <td>
              <span className="rr-mx-nm">
                <RrLogo code={row.platformCode} />
                <span>
                  <span className="rr-mx-title"><b>{row.displayName}</b>{link && <Link className="rr-btn rr-link rr-mx-inline" to={link}>İncele</Link>}</span>
                  <small className={auth || row.issue ? 'rr-attn' : undefined} title={auth?.action ?? row.issue ?? undefined}>{auth?.title ?? row.issue ?? storeLabel(row)}</small>
                </span>
              </span>
            </td>
        {
          DATA_KEYS.map(([
            key,
            label
          ]) => {
            const cell: CellView = row.cells[key] ?? { state: 'off', lastSuccessAt: null, lastProblemAt: null };
            return <td key={key} data-l={label}><span className={`rr-mx rr-${cell.state}`} title={matrixCellTitle(label, cell)}><i />{matrixCellText(cell)}</span></td>
          })
        }
        <td data-l="Webhook"><span className={`rr-mx rr-${webhook.tone}`} title={extra ? `${webhook.title}\n${extra.sourceHint}` : webhook.title}><i />{webhook.text}</span></td>
        {extras ? <><td data-l="Otomatik Yazma">{extra ? <span className={`psm-chip is-write-${extra.write.tone}`} title={extra.write.title}><i aria-hidden="true" />{extra.write.label}</span> : <span className="rr-mx rr-off">—</span>}</td>
          <td data-l="Sorun">
            {
              extra?.problem ? (
                onProblemOpen ? <button type="button"
                  className={
                  `rr-mx rr-${extra.problem.tone} rr-mx-open`
                }
                  title={
                  extra.problem.title
                }
                  aria-haspopup="dialog"
                  onClick={
                  () => onProblemOpen(row.connectionId)
                }>
                  <i />
                  {extra.problem.text}
                </button> : <span className={
                  `rr-mx rr-${extra.problem.tone}`
                }
                  title={
                  extra.problem.title
                }>
                  <i />
                  {extra.problem.text}
                </span>
              ) : null
            }
          </td>
          </> : null
          }
        <td className="rr-mx-act">{link && <Link className="rr-btn rr-link" to={link}>İncele</Link>}</td></tr> })}
    </tbody></table></div>
    <div className="rr-mx-foot">
      <span>Son 24 saatte <b className="rr-num">
          {loadingValue(metrics?.recentJobCount)}
        </b> iş, Açıkta kalan: <Link className="rr-mx-foot-link"
          to={openJobsLink('DEAD')}
          title="Deneme hakkı dolan, görülmemiş ve sonrasında düzelmemiş işler; İşlem Takibi’nde tüm zamanlarla açılır">
          <b className="rr-num">{loadingValue(metrics?.deadJobCount)}</b> tamamlanamayan</Link>, <Link className="rr-mx-foot-link"
          to={openJobsLink('MANUAL_REVIEW')}
          title="Kararınızı bekleyen, görülmemiş ve sonrasında düzelmemiş işler; İşlem Takibi’nde tüm zamanlarla açılır">
          <b className="rr-num">{loadingValue(metrics?.manualReviewJobCount)}</b> karar bekleyen iş</Link>
        <NightlyCheckFoot read={read} />
      </span>
      <span className="rr-legend">
        <span title="Son başarılı iş beklenen aralıkta"><i className="rr-mx-l rr-ok" />Güncel</span>
        <span title="Son başarılı iş beklenen aralıktan eski, ya da bir iş hatadan sonra yeniden denenmeyi bekliyor; sırasını bekleyen bir iş (sipariş okuması, kota) 15 dakikayı aşmadıkça sayılmaz"><i className="rr-mx-l rr-warn" />Gecikiyor</span>
        <span title="Tamamlanamayan, engellenen ya da kararınızı bekleyen iş var"><i className="rr-mx-l rr-bad" />Hata Var</span>
        <span title="Son 7 günde bu akışta iş yok"><i className="rr-mx-l rr-off" />İşlem Yok</span>
      </span>
    </div>
  </section>
}

/** The morning summary of the nightly stock and price check in one line (phase A4): the open problem records' counts (the
 * ones Sorunlar shows) and, apart from them, the lines the last nights could not prove; each store's line in the title. Owner
 * and administrators only; null until read or when no store has run a scheduled nightly check. */
export function nightlyCheckLine(summary: ApiAnswer<'getConnectionsFullStockReconcileNightly'> | undefined) {
  const ran = (summary ?? []).filter(item => item.lastRun?.nightly && item.line)
  if (!ran.length) return null
  const open = (summary ?? []).reduce((sum, item) => sum + (item.openDiffProblem ?? 0), 0)
  const notProven = ran.reduce((sum, item) => sum + (item.lastRun?.nightly?.notProven ?? 0), 0)
  return { open, notProven, title: ran.map(item => `${item.displayName}: ${item.line}`).join('\n') }
}

function NightlyCheckFoot({ read }: { read: boolean }) {
  const lacksRole = useLacksElevatedRole()
  const summary = useQuery({
    queryKey: queryKeys.dashboard('nightly-check'),
    queryFn: ({ signal }) => hubApi<ApiAnswer<'getConnectionsFullStockReconcileNightly'>>('/connections/full-stock-reconcile/nightly', { ...poll, signal }),
    ...refresh,
    enabled: read && !lacksRole
  })
  const line = nightlyCheckLine(summary.data)
  if (!line) return null
  return <>, Gece kontrolü: <Link className="rr-mx-foot-link"
      to={
      line.open > 0 ? '/jobs?sekme=sorunlar' : '/integrations'
    }
      title={
      line.title
    }>
      {line.open > 0 ? <><b className="rr-num">{line.open.toLocaleString('tr-TR')}</b> kapanmayan fark</> : 'kapanmayan fark yok'}
      {line.notProven > 0 ? <>, <b className="rr-num">{line.notProven.toLocaleString('tr-TR')}</b> kanıtlanamadı</> : null}
    </Link>
  </>
}
