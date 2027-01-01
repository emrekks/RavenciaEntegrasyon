import { Fragment, useState, type ReactNode } from 'react'
import { Link, useSearchParams } from 'react-router'
import { keepPreviousData, useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi, hubPoll } from '../../shared/api'
import type { ApiAnswer } from '../../shared/api/api-answer'
import { queryKeys } from '../../shared/api/query-keys'
import { problemCountsQuery } from './problem-counts'
import { StatusBadge, useConfirmDialog } from '../../shared/components'
import { formatDateTime } from '../../shared/format-date'
import { newIdempotencyKey } from '../../shared/idempotency'
import { notificationLinks } from '../../shared/notifications'
import { PanelSelect } from '../../shared/PanelSelect'
import { platformDisplayName, platformDisplayOrder } from '../../shared/platform-names'
import { RrLogo, RrModal } from '../../shared/ui/rr-components'
import { useLacksElevatedRole } from '../elevated-role'
import { UnreadableOrdersLink } from '../marketplace/orders/UnreadableOrdersLink'
import { JobAckControl } from './JobAckControl'
import { problemsStart } from './jobs-url-state'
import { Body, OpenJob, PAGE_SIZE, PagedFoot, openProduct, qs, useClampPage } from './monitor-detail-parts'
import { isListedOnly, OTHER_KIND, PROBLEM_KINDS, problemKindName, problemSpan, problemState, problemSubject, UNMATCHED_KIND, type Problem, type ProblemTab, type ProblemsPage } from './problems'
import { groupProblems, type ProblemGroup } from './problem-groups'
import './monitor-detail.css'

// İşlem Takibi › Sorunlar and the Sorun cell's window (one connection): the problem records with their actions. Nothing
// here sends to a marketplace or retries a job: "Görüldü" takes a problem off the counters (it stays open), "Çözüldü
// İşaretle" closes a review the owner settled, "Eşleştirmeyi Kaldır" marks a lost link removed (undoable).

const TABS: Array<{ value: ProblemTab; label: string }> = [{ value: 'open', label: 'Açık' }, { value: 'seen', label: 'Görülenler' }, { value: 'history', label: 'Geçmiş' }]

function useProblemActions(onUnlinked: (connectionId: string, variantId: string) => void) {
  const client = useQueryClient()
  // The line above the list speaks of the last action only: the next one starts without it.
  const [error, setError] = useState<unknown>(null)
  const lastAction = { onMutate: () => setError(null), onError: setError }
  const refresh = () => Promise.all([client.invalidateQueries({ queryKey: queryKeys.operationalIssues() }), client.invalidateQueries({ queryKey: queryKeys.priceStockMonitor() }), client.invalidateQueries({ queryKey: queryKeys.jobs() })])
  const ack = useMutation({
    // A grouped row marks its sizes one after the other: a refused one does not hold the others, its reason is said at the end.
    mutationFn: async ({ ids, clear, noun }: { ids: string[]; clear: boolean; noun?: ProblemGroup['noun'] }) => {
      const refused: unknown[] = []
      for (const id of ids) {
        await hubApi<ApiAnswer<'postOperationalIssuesByIssueIdAcknowledge'>>(
          `/operational-issues/${id}/acknowledge${clear ? '/clear' : ''}`,
          { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey(clear ? 'issue-ack-clear' : 'issue-ack') }, body: '{}' }
        ).catch((reason: unknown) => { refused.push(reason) })
      }
      if (refused.length && noun) {
        const left = `${ids.length.toLocaleString('tr-TR')} ${noun === 'beden' ? 'bedenden' : 'varyanttan'} ${refused.length.toLocaleString('tr-TR')} tanesi`
        throw new Error(`${left} ${clear ? 'geri alınamadı' : 'işaretlenemedi'}: ${refused[0] instanceof Error ? refused[0].message : 'İşlem yapılamadı.'}`)
      }
      if (refused.length) throw refused[0]
    },
    ...lastAction,
    onSettled: refresh
  })
  const resolve = useMutation({
    ...lastAction,
    mutationFn: (id: string) => hubApi<ApiAnswer<'postOperationalIssuesByIssueIdResolve'>>(`/operational-issues/${id}/resolve`, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey('issue-resolve') }, body: '{}' }),
    onSuccess: refresh
  })
  // "Sorun Yok" on an unsendable offer: only the panel's record closes; it comes back once the offer's values change.
  const noProblem = useMutation({
    ...lastAction,
    mutationFn: ({
      connectionId,
      variantId
    }: {
      connectionId: string;
      variantId: string
    }) => hubApi<ApiAnswer<'postPriceStockMonitorByConnectionIdInvalidOffersNoProblem'>>(
      `/price-stock-monitor/${connectionId}/invalid-offers/no-problem`,
      { method: 'POST', body: JSON.stringify({ variantIds: [variantId] }) }
    ),
    onSuccess: refresh
  })
  const unlink = useMutation({
    ...lastAction,
    mutationFn: ({
      connectionId,
      variantId,
      undo
    }: {
      connectionId: string;
      variantId: string;
      undo: boolean
    }) => hubApi<ApiAnswer<'postPriceStockMonitorByConnectionIdLostLinksUnlink'>>(
      `/price-stock-monitor/${connectionId}/lost-links/unlink${undo ? '/undo' : ''}`,
      { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey(undo ? 'lost-link-relink' : 'lost-link-unlink') }, body: JSON.stringify({ variantIds: [variantId] }) }
    ),
    onSuccess: (_, { connectionId, variantId, undo }) => { if (!undo) onUnlinked(connectionId, variantId); return refresh() }
  })
  return { fail: setError, ack, resolve, unlink, noProblem, pending: ack.isPending || resolve.isPending || unlink.isPending || noProblem.isPending, error }
}

const seenTitle = (problem: Problem) => problem.acknowledgedAt ? `Görüldü: ${problem.acknowledgedByName ? `${problem.acknowledgedByName}, ` : ''}${formatDateTime(problem.acknowledgedAt)}` : ''

/** The problem list: tabs Açık / Görülenler / Geçmiş, a marketplace and a kind filter, a row per problem. */
export function ProblemsList({ connectionId, start, onOpenJob, links }: { connectionId?: string; start?: { kind: string; platform: string }; onOpenJob?: (jobId: string) => void; links?: ReactNode }) {
  const [tab, setTab] = useState<ProblemTab>('open')
  const [platform, setPlatform] = useState(start?.platform ?? ''); const [kind, setKind] = useState(start?.kind ?? ''); const [page, setPage] = useState(1)
  const [undo, setUndo] = useState<{ connectionId: string; variantId: string } | null>(null)
  const [opened, setOpened] = useState<readonly string[]>([])
  const canAct = !useLacksElevatedRole()
  const [confirm, confirmDialog] = useConfirmDialog()
  const query = useQuery({
    queryKey: queryKeys.operationalIssues('list', tab, platform, kind, connectionId ?? '', page),
    placeholderData: keepPreviousData,
    // Read as often as the menu badge (problem-counts.ts), so the list and the number beside it tell the same.
    refetchInterval: problemCountsQuery.refetchInterval,
    refetchOnWindowFocus: true,
    queryFn: ({ signal }) => hubPoll<ProblemsPage>(`/operational-issues?${qs({ tab, platform, kind, connectionId: connectionId ?? '', page, pageSize: PAGE_SIZE })}`, { signal })
  })
  const data = query.data
  useClampPage(data, data?.totalCount, page, setPage)
  const actions = useProblemActions((connection, variantId) => setUndo({ connectionId: connection, variantId }))
  // The tab numbers: the whole set (the menu badge's number) or, in a connection's window, that connection's.
  const scoped = connectionId ? data?.counts.connections.find(item => item.connectionId === connectionId) : undefined
  const tabCount = (value: ProblemTab) => !data ? undefined : value === 'history' ? (
    connectionId ? undefined : data.counts.history
  ) : connectionId ? (
    value === 'open' ? scoped?.open ?? 0 : scoped?.seen ?? 0
  ) : value === 'open' ? data.counts.open : data.counts.seen
  const rows = groupProblems(data?.items ?? [])
  const pick = (next: ProblemTab) => { setTab(next); setPage(1) }
  // The two questions' texts are downloaded with the press: this view has a size budget. A failed download is said on the line
  // above the list (a replaced build reloads the page by itself, listenForPreloadErrors).
  const ask = (name: 'resolveQuestion' | 'unlinkQuestion', problem: Problem) => import('./problem-confirms').then(
    texts => { actions.fail(null); return confirm(texts[name](problemSubject(problem))) },
    () => { actions.fail(new Error('Pencere yüklenemedi. Bağlantını kontrol edip yeniden dene.')); return false })
  const confirmResolve = async (problem: Problem) => { if (await ask('resolveQuestion', problem)) actions.resolve.mutate(problem.id) }
  const confirmUnlink = async (problem: Problem) => {
    if (await ask('unlinkQuestion', problem) && problem.connectionId && problem.subject) actions.unlink.mutate({ connectionId: problem.connectionId, variantId: problem.subject, undo: false })
  }
  // The button stays until the undo went through.
  const undoUnlink = () => { if (undo) actions.unlink.mutate({ ...undo, undo: true }, { onSuccess: () => setUndo(null) }) }
  const kindOptions = [{ value: '', label: 'Tüm Türler' }, ...PROBLEM_KINDS.map(value => ({ value, label: problemKindName(value) })), { value: UNMATCHED_KIND, label: 'Eşleşmeyen Ürün (Bilgi)' }, { value: OTHER_KIND, label: 'Diğer (Sayılmaz)' }]
  const platformOptions = [{ value: '', label: 'Tüm Pazaryerleri' }, ...platformDisplayOrder.map(code => ({ value: code, label: platformDisplayName(code) }))]
  const row = (problem: Problem, member = false) => <ProblemRow key={problem.id} problem={problem} member={member} showStore={!connectionId} canAct={canAct} pending={actions.pending} onOpenJob={onOpenJob}
    onAck={clear => actions.ack.mutate({ ids: [problem.id], clear })}
    onResolve={() => void confirmResolve(problem)}
    onUnlink={() => void confirmUnlink(problem)}
    onNoProblem={() => problem.connectionId && problem.subject && actions.noProblem.mutate({ connectionId: problem.connectionId, variantId: problem.subject })} />
  return <>
    {confirmDialog}
    <div className="md-tabs"
      role="tablist"
      aria-label="Sorun durumu">
      {
        TABS.map(item => {
          const count = tabCount(item.value);
          return <button key={
            item.value
          }
            type="button"
            role="tab"
            aria-selected={
            item.value === tab
          }
            className={
            item.value === tab ? 'md-on' : undefined
          }
            onClick={
            () => pick(item.value)
          }>
            {item.label}
            {count !== undefined && <span className="rr-num">{count.toLocaleString('tr-TR')}</span>}
          </button>
        })
      }
    </div>
    <div className="md-filters">
      {!connectionId && <label className="rr-fld"><small>Pazaryeri</small><PanelSelect ariaLabel="Pazaryeri" value={platform} onChange={value => { setPlatform(value); setPage(1) }} options={platformOptions} /></label>}
      <label className="rr-fld"><small>Tür</small><PanelSelect ariaLabel="Sorun türü" value={kind} onChange={value => { setKind(value); setPage(1) }} options={kindOptions} /></label>
      <span className="pb-links">{links}{!connectionId && <UnreadableOrdersLink />}</span>
    </div>
    {actions.error && <p className="rr-lead md-error" role="alert">{actions.error instanceof Error ? actions.error.message : 'İşlem yapılamadı.'}</p>}
    {
      canAct && undo && <p className="rr-lead md-undo"
        role="status">Eşleştirme kaldırıldı; bu varyanta gönderim yapılmaz.{' '}
        <button type="button" className="rr-btn rr-link" disabled={actions.pending} onClick={undoUnlink}>Geri Al</button>
      </p>
    }
    {kind === UNMATCHED_KIND && <p className="rr-lead md-lead">
      Bunlar sorun sayılmaz. Eşlemek için: Hepsiburada ve Shopify’da ürün kartındaki Pazaryeri Kodları’na kodunu yaz;
      ötekilerde stok kodunu ya da barkodu pazaryerindekiyle aynı yapıp Ürünler’de Eşleştirmeyi Dene’ye bas.
    </p>}
    <Body query={query} empty={!data?.items.length}>{data && <>
      <div className="md-wrap">
        <table className="md-tbl pb-tbl"><thead><tr>{!connectionId && <th scope="col">Pazaryeri</th>}<th scope="col" className="pb-th-kind">Tür</th><th scope="col">Sorun</th><th scope="col">Durum</th><th scope="col" /></tr></thead><tbody>
        {rows.map(item => {
          if (!('problems' in item)) return row(item)
          const open = opened.includes(item.key)
          return <Fragment key={item.key}>
            <GroupRow group={item} open={open} showStore={!connectionId} canAct={canAct} pending={actions.pending}
              onToggle={() => setOpened(current => open ? current.filter(key => key !== item.key) : [...current, item.key])}
              onAck={clear => actions.ack.mutate({ ids: item.problems.map(problem => problem.id), clear, noun: item.noun })} />
            {open && item.problems.map(problem => row(problem, true))}
          </Fragment>
        })}
      </tbody></table></div>
      {/* The server pages Açık and Görülenler by these rows, Geçmiş and Diğer by their records. */}
      <PagedFoot page={data.page} pageSize={data.pageSize} total={data.totalCount} shown={tab === 'history' || isListedOnly(kind) ? data.items.length : rows.length} onPage={setPage} />
    </>}</Body>
  </>
}

const StoreCell = ({ problem }: { problem: Problem }) => <td className="pb-cell-store">
  <span className="pb-store"><RrLogo code={problem.platformCode} /><span className="pb-store-name">{problem.connectionName ?? (problem.platformCode ? platformDisplayName(problem.platformCode) : 'Panel')}</span></span>
</td>

/** The sizes of one product with the same error: one row, one Görüldü for all; opened, each size is its own row below. */
function GroupRow({ group, open, showStore, canAct, pending, onToggle, onAck }: {
  group: ProblemGroup; open: boolean; showStore: boolean; canAct: boolean; pending: boolean; onToggle: () => void; onAck: (clear: boolean) => void
}) {
  const [first] = group.problems
  const state = problemState(first)
  const oldest = group.problems.reduce((left, right) => (right.reopenedAt ?? right.firstSeenAt) < (left.reopenedAt ?? left.firstSeenAt) ? right : left)
  const ids = group.problems.map(problem => problem.id)
  const seen = Boolean(first.acknowledgedAt)
  return <tr className={seen && first.status !== 'Resolved' ? 'md-seen' : undefined}>
    {showStore && <StoreCell problem={first} />}
    <td className="md-nowrap pb-cell-kind">{problemKindName(first.kind)}</td>
    <td className="pb-cell-what">
      <span className="md-err pb-what">
        <b>{group.subject}</b>
        <span>{group.headline}</span>
        {first.nextStep && <span>{first.nextStep}</span>}
        <small><span className="pb-kind">{problemKindName(first.kind)}: </span>{group.values ? `${group.values}; ` : ''}{problemSpan(oldest, Date.now())}</small>
      </span>
    </td>
    <td className="md-nowrap pb-cell-state"><StatusBadge tone={state.tone} title={state.label === 'Görüldü' ? seenTitle(first) : undefined}>{state.label}</StatusBadge></td>
    <td className="md-act"><div className="pb-acts">
      {first.status !== 'Resolved' && !isListedOnly(first.kind)
        && <JobAckControl allowed={canAct} pending={pending} unseen={seen ? [] : ids} seen={seen ? ids : []} seenTitle={seenTitle(first)} onMark={() => onAck(false)} onClear={() => onAck(true)} />}
      <span className="pb-acts-links">
        <button type="button" className="rr-btn rr-link" aria-expanded={open} onClick={onToggle}>{group.noun === 'beden' ? 'Bedenleri' : 'Varyantları'} {open ? 'Gizle' : 'Göster'}</button>
        {openProduct(first.productId)}
      </span>
    </div></td>
  </tr>
}

function ProblemRow({
  problem,
  member,
  showStore,
  canAct,
  pending,
  onOpenJob,
  onAck,
  onResolve,
  onUnlink,
  onNoProblem
}: {
  problem: Problem;
  /** One size of an opened group: its row is set in under the group's. */
  member: boolean;
  showStore: boolean;
  canAct: boolean;
  pending: boolean;
  onOpenJob?: (jobId: string) => void;
  onAck: (clear: boolean) => void;
  onResolve: () => void;
  onUnlink: () => void;
  onNoProblem: () => void
}) {
  const state = problemState(problem)
  // "Diğer" rows are the older writers' records: listed only, their writers keep their state (no action here).
  const open = problem.status !== 'Resolved' && !isListedOnly(problem.kind)
  const offer = problem.kind === 'OFFER_UNSENDABLE'
  const job = problem.kind === 'JOB_FAILED' || problem.kind === 'JOB_PARTIAL'
  const listing = problem.kind === 'LISTING_MISSING'
  return <tr className={[problem.acknowledgedAt && open ? 'md-seen' : '', member ? 'pb-member' : ''].join(' ').trim() || undefined}>
    {showStore && <StoreCell problem={problem} />}
    <td className="md-nowrap pb-cell-kind">{problemKindName(problem.kind)}</td>
    <td className="pb-cell-what">
      <span className="md-err pb-what">
        <b>{problemSubject(problem)}</b>
        <span>{problem.headline}</span>
        {problem.nextStep && <span>{problem.nextStep}</span>}
        <small><span className="pb-kind">{problemKindName(problem.kind)}: </span>{problemSpan(problem, Date.now())}{problem.errorCode ? `, ${problem.errorCode}` : ''}</small>
      </span>
    </td>
    <td className="md-nowrap pb-cell-state"><StatusBadge tone={state.tone} title={state.label === 'Görüldü' ? seenTitle(problem) : undefined}>{state.label}</StatusBadge></td>
    <td className="md-act"><div className="pb-acts">
      {
        open && <JobAckControl allowed={
          canAct
        }
          pending={
          pending
        }
          unseen={
          problem.acknowledgedAt ? [] : [problem.id]
        }
          seen={
          problem.acknowledgedAt ? [problem.id] : []
        }
          seenTitle={
          seenTitle(problem)
        }
          onMark={
          () => onAck(false)
        }
          onClear={
          () => onAck(true)
        } />
      }
      <span className="pb-acts-links">
      {open && canAct && problem.canResolve && <button type="button" className="rr-btn rr-link" disabled={pending} onClick={onResolve}>Çözüldü İşaretle</button>}
      {open && canAct && listing && problem.linkHealth !== 'UNLINKED' && problem.connectionId && <button type="button" className="rr-btn rr-link" disabled={pending} onClick={onUnlink}>Eşleştirmeyi Kaldır</button>}
      {job && problem.lastJobId && <OpenJob jobId={problem.lastJobId} onOpenJob={onOpenJob} />}
      {
        open && canAct && offer && problem.connectionId && <button type="button"
          className="rr-btn rr-link"
          disabled={
          pending
        }
          title="Yalnız paneldeki kayıt kapanır; teklifin değerleri değişip yine gönderilemezse geri gelir."
          onClick={
          onNoProblem
        }>Sorun Yok</button>
      }
      {(listing || offer) && openProduct(problem.productId)}
      {problem.kind === UNMATCHED_KIND && (problem.productId ? openProduct(problem.productId)
        : problem.modelCode && <Link className="rr-btn rr-link" to={`/products?q=${encodeURIComponent(problem.modelCode)}`} target="_blank" rel="noopener noreferrer">Panelde Ara</Link>)}
      {(problem.kind === 'SYNC_FAILING' || problem.kind === 'READ_STALLED') && problem.connectionId && <Link className="rr-btn rr-link" to={notificationLinks.connection(problem.connectionId, 'akis')}>Bağlantıya Git</Link>}
      {problem.kind === 'RECONCILE_OPEN_DIFF' && problem.connectionId && <Link className="rr-btn rr-link" to={`${notificationLinks.connection(problem.connectionId, 'akis')}&ac=tam-uzlastirma`}>Teklifleri Gör</Link>}
      {(problem.kind === 'RECONCILE_STALLED' || problem.kind === 'RECONCILE_CAPPED') && problem.connectionId
        && <Link className="rr-btn rr-link" to={`${notificationLinks.connection(problem.connectionId, 'akis')}&ac=tam-uzlastirma`}>Kontrolü Aç</Link>}
      </span>
    </div></td>
  </tr>
}

/** The Sorun cell's window: one connection's problems. */
export function ProblemsDialog({ connectionId, displayName, onClose, onOpenJob, links }: { connectionId: string; displayName: string; onClose: () => void; onOpenJob?: (jobId: string) => void; links?: ReactNode }) {
  return <RrModal crumb="API Sağlık" title={`Sorunlar: ${displayName}`} size="xl" modalClass="md-modal" onClose={onClose} foot={<button type="button" className="rr-btn" onClick={onClose}>Kapat</button>}>
    <ProblemsList connectionId={connectionId} onOpenJob={onOpenJob} links={links} />
  </RrModal>
}

/** İşlem Takibi › Sorunlar. */
export default function ProblemsView({ onOpenJob }: { onOpenJob?: (jobId: string) => void }) {
  const [params] = useSearchParams()
  const start = problemsStart(params)
  return <div className="rr pb-page"><section className="rr-panel"><ProblemsList key={start && start.kind + start.platform} start={start} onOpenJob={onOpenJob} /></section></div>
}
