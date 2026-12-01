import type { ApiAnswer } from '../../shared/api/api-answer'
import { useEffect, useState, type ReactNode } from 'react'
import { platformDisplayOrder } from '../../shared/platform-names'
import { Link } from 'react-router'
import { useMutation, useQueries, useQuery, useQueryClient } from '@tanstack/react-query'
import { backgroundPollHeaders, hubApi, type Me } from '../../shared/api'
import { newIdempotencyKey } from '../../shared/idempotency'
import { formatIstanbul } from '../../shared/format-date'
import { NoticeToast } from '../../shared/components/NoticeToast'
import { InvoiceGlyph } from '../../shared/ui/invoice-state-glyph'
import { RrLogo } from '../../shared/ui/rr-components'
import { isElevatedRole } from '../elevated-role'
import type { Connection } from '../marketplace/shared'
import { connectionAuthSummary } from '../marketplace/integrations/connection-auth-alert'
import { instantNotificationsQueryKey, type InstantNotificationStatus } from '../marketplace/instant-notification-status'
import { webhookCell } from './integration-health'
import './dashboard-sade.css'
import './integration-ack.css'
import { connectionQueries, queryKeys } from '../../shared/api/query-keys'

// Entegrasyon Durumu: one row per marketplace store with the last 7 days of each data flow, the webhook and the
// 24-hour job counts. Genel Bakış and İşlem Takibi › API Sağlık draw the same panel from the same queries.

export type DashboardMetrics = ApiAnswer<'getDashboardBootstrap'>['metrics']
/** What API Sağlık adds to a store's row: the automatic price/stock write state, a problem count and the order-source note (all as tooltips). */
export type StatusExtras = {
  write: { label: string; tone: 'on' | 'partial' | 'off'; title: string }
  problem: { text: string; tone: 'warn' | 'bad'; title: string } | null
  sourceHint: string
  attention: boolean
}
type MatrixRowAnswer = ApiAnswer<'getDashboardIntegrationMatrix'>[number]
// CONTRACT: the API declares a cell's state as a string; DashboardReadService writes ok, warn, bad or off.
export type MatrixCell = Omit<MatrixRowAnswer['cells'][string], 'state'> & { state: 'ok' | 'warn' | 'bad' | 'off' }
// What a cell's text and title read; lastFailureAt and acknowledged ("Görüldü Olarak İşaretle") may be missing.
type CellView = Pick<MatrixCell, 'state' | 'lastSuccessAt' | 'lastProblemAt'> & Partial<Pick<MatrixCell, 'lastFailureAt' | 'acknowledged' | 'nextAttemptAt'>>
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

/** "Görüldü Olarak İşaretle": the flows of a store shown as "Hata Var" by a failure, each with the newest failure time
 * shown (the mark covers that one and the older ones, a later failure shows again). A late flow or a retry still
 * running has no failure time: the mark is not offered for it. */
export function acknowledgeableFlows(row: MatrixRow) {
  return DATA_KEYS.flatMap(([flow]) => { const upTo = row.cells[flow]?.lastFailureAt; return upTo ? [{ flow, upTo }] : [] })
}

/** A cell's hover title: its state, why a late flow is late (its last success and its next try), and the owner's mark when
 * one covers an earlier failure of the week. */
export function matrixCellTitle(label: string, cell: CellView) {
  const late = cell.state === 'warn'
    ? `\nSon Başarılı: ${cell.lastSuccessAt ? minuteText(cell.lastSuccessAt) : 'Yok'} · ${cell.nextAttemptAt ? `Sıradaki Deneme: ${minuteText(cell.nextAttemptAt)}` : 'Beklenen aralıktan uzun süredir çalışmadı'}`
    : ''
  const title = `${label} · ${CELL_STATE[cell.state]}${late}`
  const seen = cell.acknowledged
  return seen ? `${title}\nSon Hata: ${minuteText(seen.upTo)} · Görüldü: ${seen.by ? `${seen.by}, ` : ''}${minuteText(seen.at)}` : title
}
const minuteText = (value: string) => formatIstanbul(value, { day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' })

export const storeLabel =(row: MatrixRow) => /^\d+$/.test(row.externalStoreId) ? `Mağaza ${row.externalStoreId}` : row.externalStoreId.length > 24 ? `Mağaza ${row.externalStoreId.slice(0, 8)}…` : row.externalStoreId

/** The matrix rows with each store's credentials and webhook as the integration page shows them, and whether it needs a look. */
export function useIntegrationHealth() {
  const matrix = useQuery({ queryKey: queryKeys.dashboard('integration-matrix'), queryFn: async ({ signal }) => readIntegrationMatrix(await hubApi<ApiAnswer<'getDashboardIntegrationMatrix'>>('/dashboard/integration-matrix', { ...poll, signal })), ...refresh, refetchInterval: 300_000, staleTime: 120_000 })
  const rows = (matrix.data ?? []).filter(row => MARKETPLACES.includes(row.platformCode.toUpperCase()))
  // The webhook status of a Trendyol or Shopify store asks the marketplace, so it is read again only every five minutes.
  const connections = useQuery({ ...connectionQueries.list<Connection>(), staleTime: 120_000 })
  const webhooks = useQueries({ queries: rows.map(row => ({ queryKey: instantNotificationsQueryKey(row.connectionId), queryFn: ({ signal }) => hubApi<InstantNotificationStatus>(`/connections/${row.connectionId}/instant-notifications`, { ...poll, signal }), staleTime: 300_000, refetchInterval: 300_000, refetchIntervalInBackground: false })) })
  const health = rows.map((row, index) => {
    const connection = connections.data?.items.find(item => item.id === row.connectionId)
    const auth = connection ? connectionAuthSummary(connection) : null
    const webhook = webhookCell(webhooks[index]?.data, Boolean(webhooks[index]?.isError), age, row.platformCode)
    const attention = Boolean(row.issue || auth || webhook.tone === 'bad' || webhook.tone === 'warn' || Object.values(row.cells).some(cell => cell.state === 'bad' || cell.state === 'warn'))
    return { row, auth, webhook, attention }
  })
  return { matrix, rows, health, attention: health.filter(item => item.attention).length }
}

export type IntegrationHealth = ReturnType<typeof useIntegrationHealth>

/** Where a store's "İncele" goes: its integration page for credentials or webhook trouble, its failed jobs otherwise. */
export function healthLink({ row, auth, webhook }: IntegrationHealth['health'][number]) {
  if (auth || (!row.issue && (webhook.tone === 'bad' || webhook.tone === 'warn'))) return `/integrations/${row.connectionId}`
  return row.issue || Object.values(row.cells).some(cell => cell.state === 'bad' || cell.state === 'warn') ? matrixJobsLink(row.platformCode) : null
}

const ACK_HINT = 'Bu mağazanın gösterilen hatalarını görüldü olarak işaretler; işlere dokunmaz, İşlem Takibi’nde kalırlar. Sonra yeni bir hata olursa yeniden kırmızı görünür.'
type AckNotice = { kind: 'success' | 'info' | 'error'; title: string; message: string }

/** "Görüldü Olarak İşaretle" (owner and administrators): one click marks the store's failed flows as seen up to the newest
 * failure shown, then the matrix is read again. */
function useAcknowledgeFailures() {
  const client = useQueryClient()
  const allowed = isElevatedRole(client.getQueryData<Me>(queryKeys.me())?.role)
  const [notice, setNotice] = useState<AckNotice | null>(null)
  useEffect(() => {
    if (!notice) return
    const timeout = window.setTimeout(() => setNotice(null), 5500)
    return () => window.clearTimeout(timeout)
  }, [notice])
  const mutation = useMutation({
    mutationFn: ({ row, items }: { row: MatrixRow; items: ReturnType<typeof acknowledgeableFlows> }) => hubApi<ApiAnswer<'postDashboardIntegrationAcknowledgements'>>('/dashboard/integration-acknowledgements', { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey('integration-ack') }, body: JSON.stringify({ connectionId: row.connectionId, items }) }),
    onSuccess: async (result, { row }) => {
      setNotice(result.acknowledged
        ? { kind: 'success', title: 'Görüldü Olarak İşaretlendi', message: `${row.displayName}: gösterilen hatalar görüldü olarak işaretlendi. İşler İşlem Takibi’nde kalır; yeni bir hata yeniden gösterilir.` }
        : { kind: 'info', title: 'Zaten İşaretli', message: `${row.displayName}: bu hatalar daha önce görüldü olarak işaretlenmiş.` })
      await client.invalidateQueries({ queryKey: queryKeys.dashboard('integration-matrix') })
    },
    onError: error => setNotice({ kind: 'error', title: 'İşaretlenemedi', message: error instanceof Error ? error.message : 'Hatalar görüldü olarak işaretlenemedi.' })
  })
  return {
    allowed,
    notice,
    dismiss: () => setNotice(null),
    pendingFor: mutation.isPending ? mutation.variables?.row.connectionId : undefined,
    mark: (row: MatrixRow, items: ReturnType<typeof acknowledgeableFlows>) => mutation.mutate({ row, items })
  }
}

export function IntegrationStatusPanel({ integration, extras, headerAction, onProblemOpen }: { integration?: IntegrationHealth; extras?: Record<string, StatusExtras>; headerAction?: ReactNode; onProblemOpen?: (connectionId: string) => void }) {
  const own = useIntegrationHealth()
  const { matrix, rows, health, attention: matrixAttention } = integration ?? own
  // The pill counts every store that needs a look: a marketplace signal or a price/stock send problem (the Sorun column), so it never says everything is fine over a row marked as a problem.
  const needing = health.filter(item => item.attention || extras?.[item.row.connectionId]?.attention)
  const attention = extras ? needing.length : matrixAttention
  const bootstrap = useQuery(dashboardBootstrapQuery)
  const metrics = bootstrap.data?.metrics
  const acknowledge = useAcknowledgeFailures()
  const loadingValue = (value: number | undefined) => { const known = knownCount(bootstrap.isLoading, value); return known === null ? '—' : known.toLocaleString('tr-TR') }
  return <section className="rr-panel"><div className="rr-panel-h"><div><h2>Entegrasyon Durumu</h2><p>Pazaryerleriyle bağlantının son 7 günü</p></div>{matrix.isLoading ? <span className="rr-hpill">Kontrol ediliyor…</span> : <span className={`rr-hpill${attention ? ' rr-attn' : ''}`} title={attention ? `Dikkat isteyenler: ${needing.map(item => item.row.displayName).join(', ')}` : undefined}><InvoiceGlyph kind={attention ? 'waiting' : 'done'} />{attention ? <><span className="rr-lbl-long">{`${attention} konu dikkatinizi bekliyor`}</span><span className="rr-lbl-short">{`${attention} Konu Bekliyor`}</span></> : 'Her şey yolunda'}</span>}{headerAction}</div>
    <div className="rr-mxwrap"><table className={`rr-mxt${extras ? ' rr-mxt-x' : ''}`}><thead><tr><th>Pazar Yeri</th>{DATA_KEYS.map(([, label]) => <th key={label}>{label}</th>)}<th>Webhook</th>{extras ? <><th>Otomatik Yazma</th><th>Sorun</th></> : null}<th /></tr></thead><tbody>
      {!rows.length && <tr><td colSpan={DATA_KEYS.length + 3 + (extras ? 2 : 0)}><span className="rr-lead">{matrix.isLoading ? 'Bağlantılar yükleniyor…' : 'Aktif pazar yeri bağlantısı bulunmuyor.'}</span></td></tr>}
      {health.map(item => { const { row, auth, webhook, attention: rowAttention } = item; const extra = extras?.[row.connectionId]; const link = auth || row.issue || webhook.tone === 'bad' || webhook.tone === 'warn' ? healthLink(item) : null; const seen = acknowledge.allowed ? acknowledgeableFlows(row) : []; const seenButton = (inline: boolean) => seen.length ? <button type="button" className={`rr-btn rr-link rr-mx-ack${inline ? ' rr-mx-inline' : ''}`} title={ACK_HINT} aria-label="Görüldü Olarak İşaretle" disabled={acknowledge.pendingFor === row.connectionId} onClick={() => acknowledge.mark(row, seen)}>{inline ? 'Görüldü' : <><span className="rr-mx-ack-long">Görüldü Olarak İşaretle</span><span className="rr-mx-ack-short">Görüldü</span></>}</button> : null; return <tr key={row.connectionId} className={rowAttention || extra?.attention ? 'rr-attn' : undefined}><td><span className="rr-mx-nm"><RrLogo code={row.platformCode} /><span><span className="rr-mx-title"><b>{row.displayName}</b>{link && <Link className="rr-btn rr-link rr-mx-inline" to={link}>İncele</Link>}{seenButton(true)}</span><small className={auth || row.issue ? 'rr-attn' : undefined} title={auth?.action ?? row.issue ?? undefined}>{auth?.title ?? row.issue ?? storeLabel(row)}</small></span></span></td>
        {DATA_KEYS.map(([key, label]) => { const cell: CellView = row.cells[key] ?? { state: 'off', lastSuccessAt: null, lastProblemAt: null }; return <td key={key} data-l={label}><span className={`rr-mx rr-${cell.state}`} title={matrixCellTitle(label, cell)}><i />{matrixCellText(cell)}</span></td> })}
        <td data-l="Webhook"><span className={`rr-mx rr-${webhook.tone}`} title={extra ? `${webhook.title}\n${extra.sourceHint}` : webhook.title}><i />{webhook.text}</span></td>
        {extras ? <><td data-l="Otomatik Yazma">{extra ? <span className={`psm-chip is-write-${extra.write.tone}`} title={extra.write.title}><i aria-hidden="true" />{extra.write.label}</span> : <span className="rr-mx rr-off">—</span>}</td>
          <td data-l="Sorun">{extra?.problem ? (onProblemOpen ? <button type="button" className={`rr-mx rr-${extra.problem.tone} rr-mx-open`} title={extra.problem.title} aria-haspopup="dialog" onClick={() => onProblemOpen(row.connectionId)}><i />{extra.problem.text}</button> : <span className={`rr-mx rr-${extra.problem.tone}`} title={extra.problem.title}><i />{extra.problem.text}</span>) : null}</td></> : null}
        <td className="rr-mx-act">{link && <Link className="rr-btn rr-link" to={link}>İncele</Link>}{seenButton(false)}</td></tr> })}
    </tbody></table></div>
    {acknowledge.notice && <NoticeToast kind={acknowledge.notice.kind} title={acknowledge.notice.title} message={acknowledge.notice.message} onClose={acknowledge.dismiss} durationMs={5500} />}
    <div className="rr-mx-foot"><span>Son 24 saatte <b className="rr-num">{loadingValue(metrics?.recentJobCount)}</b> istek · Açıkta kalan: <Link className="rr-mx-foot-link" to="/jobs?statu=DEAD&aralik=tum" title="Deneme hakkı dolan işler; İşlem Takibi’nde tüm zamanlarla açılır"><b className="rr-num">{loadingValue(metrics?.deadJobCount)}</b> tamamlanamayan</Link> · <Link className="rr-mx-foot-link" to="/jobs?statu=MANUAL_REVIEW&aralik=tum" title="Kararınızı bekleyen işler; İşlem Takibi’nde tüm zamanlarla açılır"><b className="rr-num">{loadingValue(metrics?.manualReviewJobCount)}</b> karar bekleyen iş</Link></span><span className="rr-legend"><span title="Son başarılı iş beklenen aralıkta"><i className="rr-mx-l rr-ok" />Güncel</span><span title="Son başarılı iş beklenen aralıktan eski, ya da bir iş hatadan sonra yeniden denenmeyi bekliyor; sırasını bekleyen bir iş (sipariş okuması, kota) 15 dakikayı aşmadıkça sayılmaz"><i className="rr-mx-l rr-warn" />Gecikiyor</span><span title="Tamamlanamayan, engellenen ya da kararınızı bekleyen iş var"><i className="rr-mx-l rr-bad" />Hata Var</span><span title="Son 7 günde bu akışta iş yok"><i className="rr-mx-l rr-off" />İşlem Yok</span></span></div>
  </section>
}
