import type { ApiAnswer } from '../../shared/api/api-answer'
import { useEffect, useRef, useState, type FormEvent } from 'react'
import './questions-design-system.css'
import { useRememberedHeight } from '../../shared/remembered-height'
import { unknownCount, useRememberedTabCounts } from '../../shared/tab-counts'
import { Link } from 'react-router'
import { keepPreviousData, useMutation, useQueries, useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi, hubPoll } from '../../shared/api'
import { cursorPageParams } from '../../shared/api/paging'
import { newIdempotencyKey, sendWithVersionedIdempotencyKey, versionedIdempotencyKey } from '../../shared/idempotency'
import { thumbnailSrcSet, thumbnailUrl } from '../../shared/product-thumbnail'
import { marketplaceProductSearchUrl } from './marketplace-product-link'
import { BottomBarMark, Button, EmptyState, LoadingState, Tabs, UiIcon, SearchInput, useConfirmDialog } from '../../shared/components'
import { ListEmptyState } from '../../shared/components/EmptyState'
import { platformLogoClass, platformLogoSource } from '../../shared/platform-logos'
import { platformDisplayNames, readsQuestions } from '../../shared/platform-names'
import { productImageFallbackUrls } from '../marketplace/product-image-lookups'
import { questionDeadline, questionDeadlineLabel } from './question-time'
import { visibleQuestionConversation, type QuestionConversation } from './question-conversation'
import { DateRangePicker } from '../../shared/DateRangePicker'
import { Modal, UnsavedChangesGuard } from '../../shared/components'
import { useUnsavedChangesGuard } from '../../shared/draft-edits'
import { hasUnsentAnswer, readAnswerDrafts, writeAnswerDrafts, type AnswerDrafts } from './answer-drafts'
import { MessageToast } from '../../shared/components/NoticeToast'
import { RrImagePreview, RrModal } from '../../shared/ui/rr-components'
import './questions-inbox.css'
import { viewTabLabel } from '../../shared/view-tabs'
import { formatIstanbul, istanbulDateKey, istanbulDayBoundary, toDateTimeLocal } from '../../shared/format-date'
import { scopedStorageKey } from '../../shared/storage-scope'
import { useDismissable } from '../../shared/hooks/useDismissable'
import { useLeaveEmptyPage } from '../../shared/list/useCursorPager'
import { lockPageScroll } from '../../shared/hooks/useScrollLock'
import { useMenuFlip } from '../../shared/hooks/useMenuFlip'
import { PanelSelect } from '../../shared/PanelSelect'
import { connectionQueries, queryKeys } from '../../shared/api/query-keys'
import { initialSort, rememberSort } from '../../shared/sticky-sort'
import { notPersonalField } from '../../shared/not-personal-field'
import { inSupportView } from '../../shared/support-view'
// The question routes let the same roles write as the mapping routes do (RoleAuthorizationMiddleware.OperationalRoles).
import { useCanSaveMappings as useCanAnswer } from '../elevated-role'
const questionSorts = ['NEWEST', 'OLDEST', 'UPDATED'] as const

// NOT_DELIVERED (answerSubmissionStatus): an earlier answer never reached the marketplace; pendingAnswerText is its text, kept as a draft.
type MarketplaceQuestion = ApiAnswer<'getQuestionsById'>
type Notice = { message: string; kind: 'success' | 'error' | 'info' | 'warning' }
// A question the seller still has to answer: a new one, or one whose answer the marketplace rejected.
// Hepsiburada's "rejected" is the question closed after the seller reported it; elsewhere a rejected answer may be
// rewritten until the question expires (the same rule as the server's IsOpenRejection).
export const isClosedRejection = (row: { status: string; platformCode: string; expiresAt?: string | null }, now = Date.now()) =>
  row.status === 'REJECTED' && (row.platformCode === 'HEPSIBURADA' || (row.expiresAt != null && new Date(row.expiresAt).getTime() <= now))
export const isAnswerable = (status: string, row?: { platformCode: string; expiresAt?: string | null }) =>
  status === 'WAITING_FOR_ANSWER' || (status === 'REJECTED' && !(row && isClosedRejection({ status, ...row })))
// The latest reason a marketplace gave for rejecting an answer to this question.
const rejectionReasonOf = (row: MarketplaceQuestion) => [...(row.conversations ?? [])].reverse().find(message => message.rejectionReason)?.rejectionReason ?? null
// Opening the page refreshes questions only when a store was not read for this long; the scheduled sync does the rest.
const autoSyncAfterMs = 15 * 60_000
export function questionSyncIsStale(states: Array<{ lastSuccessAt?: string | null; progressStatus: string }>, now: number) {
  return states.some(state => state.progressStatus !== 'INITIAL' && (!state.lastSuccessAt || now - new Date(state.lastSuccessAt).getTime() > autoSyncAfterMs))
}
type Template = ApiAnswer<'getQuestionTemplates'>[number]
type Connection = ApiAnswer<'getConnections'>['items'][number]
// The connections whose customer questions the panel reads: active Trendyol, Hepsiburada, N11 and Pazarama stores.
const questionConnections = (page: { items: Connection[] }) => page.items.filter(item => readsQuestions(item.platformCode) && ['ACTIVE', 'VERIFIED'].includes(item.status.toUpperCase()))
type SyncState = ApiAnswer<'getQuestionsSyncState'>[number]
type QuestionListPage = ApiAnswer<'getQuestions'>
type QuestionStatus = 'WAITING' | 'ANSWERED' | 'EXPIRED' | 'OTHER' | 'ALL'
// Hepsiburada has its own order questions; Pazarama marks a question that names an order. Trendyol and N11 only ask about products.
const ORDER_QUESTION_PLATFORMS = ['HEPSIBURADA', 'PAZARAMA']

type WorkspaceTab = 'PRODUCT' | 'ORDER'

type Glyph = 'done' | 'partial' | 'none' | 'bad' | 'running'
const statusFilters: Array<{ value: QuestionStatus; label: string; glyph: Glyph }> = [
  { value: 'WAITING', label: 'Cevap Bekleyenler', glyph: 'partial' }, { value: 'ANSWERED', label: 'Cevaplananlar', glyph: 'done' },
  { value: 'EXPIRED', label: 'Süresi Dolanlar', glyph: 'bad' }, { value: 'OTHER', label: 'Diğer Durumlar', glyph: 'none' }, { value: 'ALL', label: 'Tümü', glyph: 'none' },
]

// The shared state marks of the Sade layout: filled check, clock arc, dashed circle and a cross for rejections.
function StateGlyph({ state }: { state: Glyph }) {
  if (state === 'done') return <svg className="qi-glyph is-done" viewBox="0 0 16 16" aria-hidden="true"><circle cx="8" cy="8" r="7" fill="currentColor" /><path d="m5 8.2 2.1 2.1 3.9-4.2" fill="none" stroke="var(--rv-color-surface)" strokeWidth="1.7" strokeLinecap="round" strokeLinejoin="round" /></svg>
  if (state === 'partial') return <svg className="qi-glyph" viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round" aria-hidden="true"><circle cx="8" cy="8" r="6.2" opacity=".35" /><path d="M8 1.8a6.2 6.2 0 0 1 5.9 4.3" /><path d="M8 5.6v2.6l1.8 1.1" /></svg>
  // A transfer under way: an arc turning on a faint ring (still under reduced motion).
  if (state === 'running') return <svg className="qi-glyph is-running" viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" aria-hidden="true"><circle cx="8" cy="8" r="6.2" opacity=".25" /><path d="M8 1.8a6.2 6.2 0 0 1 6.2 6.2" /></svg>
  if (state === 'bad') return <svg className="qi-glyph is-bad" viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round" aria-hidden="true"><circle cx="8" cy="8" r="6.2" /><path d="m5.8 5.8 4.4 4.4M10.2 5.8l-4.4 4.4" /></svg>
  return <svg className="qi-glyph" viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.6" strokeDasharray="2.6 2.2" aria-hidden="true"><circle cx="8" cy="8" r="6.2" /></svg>
}


function answerWarning(platformCode: string): { title: string; message: string } | null {
  if (platformCode === 'N11') return { title: 'Cevap Bir Kez Gönderilir', message: 'N11’de bir soruya yalnızca bir kez cevap verilir ve sonradan değiştirilemez.' }
  if (platformCode === 'PAZARAMA') return { title: 'Cevap Pazarama Onayına Gider', message: 'Pazarama’da cevap önce Pazarama onayına düşer; onaylanmadan müşteriye görünmez ve reddedilebilir.' }
  return null
}

function questionStatus(status: string) {
  const normalized = status.toUpperCase()
  if (normalized === 'WAITING_FOR_ANSWER') return { label: 'Cevap Bekliyor', glyph: 'partial' as Glyph }
  if (normalized === 'ANSWER_SUBMITTED') return { label: 'Cevap Gönderildi (Doğrulanıyor)', glyph: 'partial' as Glyph }
  if (normalized === 'WAITING_FOR_APPROVE') return { label: 'Cevap Onay Bekliyor', glyph: 'partial' as Glyph }
  if (normalized === 'ANSWERED') return { label: 'Cevaplandı', glyph: 'done' as Glyph }
  if (normalized === 'EXPIRED' || normalized === 'UNANSWERED' || normalized === 'AUTOCLOSED') return { label: 'Süresi Doldu', glyph: 'none' as Glyph }
  if (normalized === 'REJECTED') return { label: 'Reddedildi', glyph: 'bad' as Glyph }
  if (normalized === 'REPORTED') return { label: 'İnceleniyor', glyph: 'partial' as Glyph }
  // The marketplace sent no status: unknown, never "waiting for an answer".
  if (normalized === 'UNKNOWN') return { label: 'Bilinmiyor', glyph: 'none' as Glyph }
  return { label: status, glyph: 'none' as Glyph }
}

function formatDate(value?: string | null) {
  if (!value) return '—'
  const date = new Date(value)
  return Number.isNaN(date.getTime()) ? '—' : formatIstanbul(date, { day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' })
}

// The sync strip is narrow: a date from this year leaves the year out (the full date stays in the tooltip).
// The sync strip keeps the height it had last time while the states load (placeholders in the same shape), so the inbox
// under it does not jump down when the cards arrive.
const syncCountKey = () => scopedStorageKey('rv-question-sync-count')
function rememberedSyncCount() { try { return Math.min(8, Math.max(1, Number(localStorage.getItem(syncCountKey())) || 4)) } catch { return 4 } }
function rememberSyncCount(count: number) { try { if (count > 0) localStorage.setItem(syncCountKey(), String(count)) } catch { /* storage unavailable */ } }

// The day, month and time are Istanbul's, whatever the browser's clock says.
export function formatShortDate(value?: string | null, now: Date = new Date()) {
  if (!value) return '—'
  const date = new Date(value)
  if (Number.isNaN(date.getTime())) return '—'
  const [day, time] = toDateTimeLocal(date).split('T')
  if (day.slice(0, 4) !== istanbulDateKey(now).slice(0, 4)) return formatDate(value)
  const [, month, dayOfMonth] = day.split('-')
  return `${dayOfMonth}.${month} ${time}`
}

// A question platform’s name; any other code reads as Trendyol, as the first question screen did.
function displayPlatform(code: string) { return readsQuestions(code) ? platformDisplayNames[code] : 'Trendyol' }
function QuestionProductImage({ src, connectionId, sku, barcode, modelCode, productName }: { src?: string | null; connectionId: string; sku?: string | null; barcode?: string | null; modelCode?: string | null; productName: string }) {
  // The CDN's small copy first, the original if that fails, then the panel's own product images.
  const sources = [...new Set([src ? thumbnailUrl(src) : null, src, ...productImageFallbackUrls([barcode, sku, modelCode], connectionId, productName), ...(productName.trim() ? productImageFallbackUrls([], connectionId, productName) : [])].filter((value): value is string => Boolean(value)))]
  const sourceKey = sources.join('\u0000')
  const [sourceIndex, setSourceIndex] = useState(0)
  useEffect(() => setSourceIndex(0), [sourceKey])
  const imageUrl = sources[sourceIndex]
  const [zoomed, setZoomed] = useState(false)
  // The thumbnail opens a large copy (the marketplace's original where there is one) in a window.
  const largeUrl = src && imageUrl === thumbnailUrl(src) ? src : imageUrl
  const zoomSrcSet = src && imageUrl === thumbnailUrl(src) ? thumbnailSrcSet(imageUrl, 40) : undefined
  return imageUrl
    ? <>
      <button type="button" className="qi-product-zoom" onClick={() => setZoomed(true)} aria-label={`${productName} görselini büyüt`} title="Görseli büyüt"><img src={imageUrl} srcSet={zoomSrcSet} sizes={zoomSrcSet ? "40px" : undefined} alt={`${productName} görseli`} width={40} height={56} loading="lazy" decoding="async" referrerPolicy="no-referrer" onError={() => setSourceIndex(current => current === sourceIndex ? current + 1 : current)} /></button>
      {zoomed && <RrImagePreview title={productName} sources={[largeUrl]} onClose={() => setZoomed(false)} />}
    </>
    : <span className="rv-question-product-placeholder" aria-label="Ürün görseli bulunamadı"><UiIcon name="image" size={20} /></span>
}

// The count follows the open tab: product questions on the product tab, order questions on the order tab.
// A store named differently from its marketplace also shows the marketplace; a passive connection says so.
function storeLabel(item: Connection) {
  const platform = displayPlatform(item.platformCode)
  const name = item.displayName.toLocaleLowerCase('tr-TR').includes(platform.toLocaleLowerCase('tr-TR')) ? item.displayName : `${item.displayName}, ${platform}`
  return item.status === 'ACTIVE' || item.status === 'VERIFIED' ? name : `${name} (pasif)`
}

// A failing sync is said first: a store whose history was imported once can still have stopped reading.
export function syncSummary(item: SyncState, tab: WorkspaceTab) {
  const count = (tab === 'ORDER' ? item.orderQuestionCount : item.productQuestionCount) ?? item.importedCount
  const records = count.toLocaleString('tr-TR')
  if (item.progressStatus === 'FAILED') return { records, state: 'Son aktarım başarısız', glyph: 'bad' as Glyph }
  if (item.historyImported) return { records, state: 'Geçmiş tamamlandı', glyph: 'done' as Glyph }
  if (item.progressStatus === 'INITIAL') return { records, state: 'Geçmiş aktarılıyor', glyph: 'running' as Glyph }
  if (item.progressStatus === 'QUEUED') return { records, state: 'İlk aktarım sırada', glyph: 'partial' as Glyph }
  return { records, state: 'İlk aktarım bekleniyor', glyph: 'none' as Glyph }
}

export function QuestionsPage() {
  const client = useQueryClient()
  // Accounting and read-only roles read the questions; the refresh, the answer and the quick replies answer them 403.
  const canAnswer = useCanAnswer()
  const [confirm, confirmDialog] = useConfirmDialog()
  const [tab, setTab] = useState<WorkspaceTab>('PRODUCT')
  const [templatesOpen, setTemplatesOpen] = useState(false)
  const [filtersOpen, setFiltersOpen] = useState(false)
  const filterToggle = useRef<HTMLButtonElement>(null)
  // On phones the open filter is a bottom sheet: the page is held still, Escape closes it and focus goes back to the Filtre button.
  useEffect(() => {
    if (!filtersOpen) return
    const unlock = lockPageScroll()
    const toggle = filterToggle.current
    const onKey = (event: KeyboardEvent) => { if (event.key === 'Escape') setFiltersOpen(false) }
    document.addEventListener('keydown', onKey)
    return () => { unlock(); document.removeEventListener('keydown', onKey); toggle?.focus() }
  }, [filtersOpen])
  const [statusOpen, setStatusOpen] = useState(false)
  const [selectedId, setSelectedId] = useState<string | null>(null)
  const [detailOpen, setDetailOpen] = useState(false)
  const statusRef = useRef<HTMLDivElement>(null)
  const [status, setStatus] = useState<QuestionStatus>('WAITING')
  const [connectionId, setConnectionId] = useState('ALL')
  const [dateFrom, setDateFrom] = useState('')
  const [dateTo, setDateTo] = useState('')
  // What is typed searches a moment after typing stops, not on every key.
  const [searchInput, setSearchInput] = useState('')
  const [search, setSearch] = useState('')
  useEffect(() => { const timer = window.setTimeout(() => setSearch(searchInput), 300); return () => window.clearTimeout(timer) }, [searchInput])
  const [sort, setSort] = useState<string>(() => initialSort('questions', questionSorts, 'NEWEST'))
  // The card's fields are typed first and applied with Filtrele (Enter too); the search alone follows the typing.
  const [draft, setDraft] = useState<{ connectionId?: string; dateFrom?: string; dateTo?: string; sort?: string }>({})
  const [deletingTemplate, setDeletingTemplate] = useState<Template | null>(null)
  // The page belongs to the filters it was chosen under: other filters read page 1 in the same render, so no request
  // ever carries new filters with an old page.
  const filterKey = JSON.stringify([tab, status, connectionId, dateFrom, dateTo, search, sort])
  const [pageState, setPageState] = useState({ key: filterKey, page: 1 })
  const page = pageState.key === filterKey ? pageState.page : 1
  const setPage = (value: number | ((current: number) => number)) => setPageState({ key: filterKey, page: typeof value === 'function' ? value(page) : value })
  // An answer typed and not sent stays per question in this tab (answer-drafts.ts): leaving the page and coming back finds it.
  const [answerDrafts, setAnswerDrafts] = useState<AnswerDrafts>(readAnswerDrafts)
  useEffect(() => writeAnswerDrafts(answerDrafts), [answerDrafts])
  const unsentAnswer = hasUnsentAnswer(answerDrafts)
  useUnsavedChangesGuard(unsentAnswer)
  // N11 and Pazarama answers cannot be taken back once sent; the panel's own dialog says why before sending.
  const [confirmAnswer, setConfirmAnswer] = useState<{ id: string; version: number; text: string; title: string; message: string } | null>(null)
  const [now, setNow] = useState(Date.now())
  const [notice, setNotice] = useState<Notice | null>(null)
  const fail = (error: unknown, fallback: string) => setNotice({ message: error instanceof Error ? error.message : fallback, kind: 'error' })
  const [templateTitle, setTemplateTitle] = useState('')
  // One key per new template: a double click or a resend after a lost answer creates it once; a saved template renews it.
  const [templateCreateKey, setTemplateCreateKey] = useState(() => newIdempotencyKey('question-template'))
  const [templateText, setTemplateText] = useState('')
  const [editingTemplate, setEditingTemplate] = useState<Template | null>(null)
  const requestedSync = useRef(false)
  const connections = useQuery({ ...connectionQueries.list<Connection>(), select: questionConnections, staleTime: 60_000 })
  const filters = new URLSearchParams({ kind: tab, status })
  if (connectionId !== 'ALL') filters.set('connectionId', connectionId)
  if (dateFrom) filters.set('dateFrom', istanbulDayBoundary(dateFrom))
  if (dateTo) filters.set('dateTo', istanbulDayBoundary(dateTo, true))
  if (search.trim()) filters.set('search', search.trim())
  filters.set('sort', sort)
  // Paging (PagingContract): the cursor where the order gives one (a page jump sends that page's cursor), NumberedPage
  // (page + pageSize) under Son Güncellenen, whose ties give no cursor. The same rows either way.
  if (sort === 'UPDATED') { filters.set('page', String(page)); filters.set('pageSize', '50') } else cursorPageParams(filters, page - 1, 50)
  // Questions arrive from the marketplaces every few minutes, so the inbox and its counts read the local copy every two
  // minutes (sync states every minute) instead of keeping the server busy.
  const questions = useQuery({ queryKey: queryKeys.questions(tab, status, connectionId, dateFrom, dateTo, search, sort, page), queryFn: ({ signal }) => hubPoll<QuestionListPage>(`/questions?${filters.toString()}`, { signal }), placeholderData: keepPreviousData, refetchInterval: 120_000, staleTime: 10_000 })
  useLeaveEmptyPage({ page, setPage }, 50, questions)
  // A count is keyed by the exact request it makes, so the tab's waiting count and the unfiltered status count (the same
  // request when no filter is set) share one cache entry and one request instead of two.
  const countPath = (countKind: string, countStatus: QuestionStatus, scoped: boolean) => {
    const params = new URLSearchParams({ kind: countKind, status: countStatus, limit: '1', sort })
    if (scoped) {
      if (connectionId !== 'ALL') params.set('connectionId', connectionId)
      if (dateFrom) params.set('dateFrom', istanbulDayBoundary(dateFrom))
      if (dateTo) params.set('dateTo', istanbulDayBoundary(dateTo, true))
      if (search.trim()) params.set('search', search.trim())
    }
    return `/questions?${params.toString()}`
  }
  const countQuery = (path: string) => ({ queryKey: queryKeys.questions('count', path), queryFn: ({ signal }: { signal: AbortSignal }) => hubPoll<QuestionListPage>(path, { signal }).then(result => result.totalCount), refetchInterval: 120_000, staleTime: 10_000 })
  const statusCounts = useQueries({ queries: statusFilters.map(item => countQuery(countPath(tab, item.value, true))) })
  const waitingCounts = useQueries({ queries: (['PRODUCT', 'ORDER'] as const).map(countKind => countQuery(countPath(countKind, 'WAITING', false))) })
  // The list and the chosen status's count ask the same question but were polled two minutes apart, so a question that
  // arrived or was answered in between showed "Cevap Bekleyenler 1" over an empty list. The list's total is the newer
  // answer: it becomes the count (the picker, its menu and, unfiltered, the tab share that cache entry), and a count
  // that moves on first makes the list read again.
  const shownCountPath = countPath(tab, status, true)
  const shownCountIndex = statusFilters.findIndex(item => item.value === status)
  const listTotal = questions.isSuccess && !questions.isPlaceholderData ? questions.data.totalCount : undefined
  const listUpdatedAt = questions.dataUpdatedAt
  useEffect(() => { if (listTotal !== undefined) client.setQueryData(queryKeys.questions('count', shownCountPath), listTotal) }, [client, shownCountPath, listTotal, listUpdatedAt])
  const shownCount = shownCountIndex >= 0 ? statusCounts[shownCountIndex]?.data : undefined
  const refetchList = questions.refetch
  useEffect(() => { if (shownCount !== undefined && listTotal !== undefined && shownCount !== listTotal) void refetchList() }, [shownCount]) // eslint-disable-line react-hooks/exhaustive-deps -- only a changed count reads the list again
  const formatCount = (value: number | undefined) => value === undefined ? undefined : value.toLocaleString('tr-TR')
  const templates = useQuery({ queryKey: queryKeys.questionTemplates(), queryFn: ({ signal }) => hubApi<Template[]>('/question-templates', { signal }), staleTime: 30_000 })
  const syncStates = useQuery({ queryKey: queryKeys.questions('sync-state'), queryFn: ({ signal }) => hubPoll<SyncState[]>('/questions/sync-state', { signal }), refetchInterval: 60_000 })
  useEffect(() => { if (syncStates.data) rememberSyncCount(syncStates.data.length) }, [syncStates.data])
  const syncHeight = useRememberedHeight<HTMLElement>('question-sync-chips', syncStates.isLoading)

  const sync = useMutation({
    mutationFn: (request: { kind: string; platformCode?: string }) => hubApi<ApiAnswer<'postQuestionsSync'>>('/questions/sync', { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey('question-sync') }, body: JSON.stringify(request) }),
    onSuccess: async () => { setNotice(null); await Promise.all([client.invalidateQueries({ queryKey: queryKeys.questions() }), client.invalidateQueries({ queryKey: queryKeys.questions('sync-state') })]) },
    onError: error => fail(error, 'Senkronizasyon kuyruğa alınamadı.'),
  })
  const startSync = sync.mutate
  const saveTemplate = useMutation({
    mutationFn: () => {
      const body = JSON.stringify({ title: templateTitle, text: templateText })
      if (editingTemplate) return hubApi<Template>(`/question-templates/${editingTemplate.id}`, { method: 'PUT', headers: { 'If-Match': `"v${editingTemplate.version}"` }, body })
      return sendWithVersionedIdempotencyKey(versionedIdempotencyKey('question-template', templateCreateKey, 0, body), key => hubApi<Template>('/question-templates', { method: 'POST', headers: { 'Idempotency-Key': key }, body }))
    },
    onSuccess: async () => { if (!editingTemplate) setTemplateCreateKey(newIdempotencyKey('question-template')); setTemplateTitle(''); setTemplateText(''); setEditingTemplate(null); setNotice(null); await client.invalidateQueries({ queryKey: queryKeys.questionTemplates() }) },
    onError: error => fail(error, 'Hazır cevap kaydedilemedi.'),
  })
  const deleteTemplate = useMutation({ mutationFn: (item: Template) => hubApi<void>(`/question-templates/${item.id}`, { method: 'DELETE', headers: { 'If-Match': `"v${item.version}"` } }), onSuccess: async () => { setNotice(null); setDeletingTemplate(null); await client.invalidateQueries({ queryKey: queryKeys.questionTemplates() }) }, onError: error => { setDeletingTemplate(null); fail(error, 'Hazır cevap silinemedi.') } })
  const sendAnswer = useMutation({
    mutationFn: async ({ id, version, text }: { id: string; version: number; text: string }) => {
      const post = (current: number) => { const body = JSON.stringify({ text, version: current }); return sendWithVersionedIdempotencyKey(versionedIdempotencyKey('question-answer', id, current, body), key => hubApi<ApiAnswer<'postQuestionsByIdAnswer'>>(`/questions/${id}/answer`, { method: 'POST', headers: { 'Idempotency-Key': key }, body })) }
      try { return await post(version) }
      catch (error) {
        // The question was refreshed in the background since it was opened: it is read again and, while it
        // still waits for an answer, the same text goes once more with the current version (the server checks
        // the marketplace before sending, so the customer never gets it twice).
        if ((error as { code?: string } | null)?.code !== 'QUESTION_STALE') throw error
        const fresh = await hubApi<MarketplaceQuestion>(`/questions/${id}`)
        if (!isAnswerable(fresh.status, fresh)) throw error
        return post(fresh.version)
      }
    },
    onSuccess: async (_data, variables) => { setNotice(null); setAnswerDrafts(current => ({ ...current, [variables.id]: '' })); await client.invalidateQueries({ queryKey: queryKeys.questions() }) },
    // The draft stays; the list is read again so the screen shows the question as it is now.
    onError: async error => { fail(error, 'Cevap gönderilemedi.'); await client.invalidateQueries({ queryKey: queryKeys.questions() }) },
  })

  useEffect(() => { const timer = window.setInterval(() => setNow(Date.now()), 30_000); return () => window.clearInterval(timer) }, [])
  // Opening the page asks for fresh questions only when a store has not been read for a while.
  useEffect(() => {
    if (!canAnswer || inSupportView() || requestedSync.current || !connections.isSuccess || !syncStates.isSuccess) return
    requestedSync.current = true
    if (questionSyncIsStale(syncStates.data, Date.now())) startSync({ kind: 'ALL' })
  }, [canAnswer, connections.isSuccess, syncStates.isSuccess, syncStates.data, startSync])

  useDismissable(statusOpen, [statusRef], () => setStatusOpen(false))
  useMenuFlip(statusOpen, statusRef, '.qi-status-menu')

  const rows = questions.data?.items ?? []
  const connectionNames = connections.data ?? []
  const shownConnection = draft.connectionId ?? connectionId
  const shownFrom = draft.dateFrom ?? dateFrom
  const shownTo = draft.dateTo ?? dateTo
  const shownSort = draft.sort ?? sort
  const canApplyFilters = shownConnection !== connectionId || shownFrom !== dateFrom || shownTo !== dateTo || shownSort !== sort || searchInput !== search
  const canClearFilters = shownConnection !== 'ALL' || shownFrom !== '' || shownTo !== '' || searchInput !== '' || connectionId !== 'ALL' || dateFrom !== '' || dateTo !== '' || search !== ''
  const applyFilters = (event?: FormEvent) => {
    event?.preventDefault()
    setConnectionId(shownConnection); setDateFrom(shownFrom); setDateTo(shownTo); rememberSort('questions', shownSort); setSort(shownSort); setSearch(searchInput); setDraft({}); setFiltersOpen(false)
  }
  const clearFilters = () => { setConnectionId('ALL'); setDateFrom(''); setDateTo(''); setSearchInput(''); setSearch(''); setDraft({}); setFiltersOpen(false) }
  // The open question stays open while the list refreshes: the first one is taken once, and a question that leaves
  // the current filter or page (answered, moved down by a new one) is read on its own instead of silently giving its
  // place to another question.
  if (selectedId === null && rows[0] && !questions.isPlaceholderData) setSelectedId(rows[0].id)
  const listedSelection = rows.find(item => item.id === selectedId)
  const pinned = useQuery({ queryKey: queryKeys.questions('detail', selectedId), queryFn: ({ signal }) => hubApi<MarketplaceQuestion>(`/questions/${selectedId}`, { signal }), enabled: Boolean(selectedId) && !listedSelection && questions.isSuccess, staleTime: 10_000 })
  const selected = listedSelection ?? (selectedId && pinned.data?.id === selectedId ? pinned.data : undefined) ?? (selectedId ? undefined : rows[0])
  // What the same customer asked this marketplace before (newest first), shown above the open question.
  const customerHistory = useQuery({ queryKey: queryKeys.questions('customer-history', selected?.id), queryFn: ({ signal }) => hubApi<MarketplaceQuestion[]>(`/questions/${selected!.id}/customer-history`, { signal }), enabled: Boolean(selected), staleTime: 60_000 })
  const totalCount = questions.data?.totalCount ?? 0
  const pageCount = Math.max(1, Math.ceil(totalCount / 50))
  const currentStatus = statusFilters.find(item => item.value === status) ?? statusFilters[0]
  const currentStatusIndex = statusFilters.indexOf(currentStatus)
  // The count on the status picker shows the last known number while it loads, so the picker does not shift when it arrives.
  const [statusCountItem] = useRememberedTabCounts('Soru durumu', [{ value: currentStatus.value, count: statusCounts[currentStatusIndex]?.isError ? unknownCount : formatCount(statusCounts[currentStatusIndex]?.data) }])
  const productHrefOf = (row: MarketplaceQuestion) => row.kind === 'PRODUCT' || row.platformCode === 'HEPSIBURADA' ? row.productUrl || marketplaceProductSearchUrl(row.platformCode, row.productBarcode, row.productSku, row.productModelCode, row.productName) : null
  // As an order line shows its product: model code first, then the stock code and barcode.
  const codesOf = (row: MarketplaceQuestion) => [row.productModelCode && `Model Kodu: ${row.productModelCode}`, row.productSku && `Stok Kodu: ${row.productSku}`, row.productBarcode && `Barkod: ${row.productBarcode}`].filter(Boolean).join(', ') || 'Ürün kodu bilgisi yok'
  const isSeller = (author: string) => author.toLowerCase().includes('merchant') || author.toLowerCase().includes('seller')
  const openQuestion = (id: string) => { setSelectedId(id); setDetailOpen(true) }
  // A quick reply takes the place of the text: what was typed by hand (not an untouched quick reply) goes only after a yes.
  const applyTemplate = async (id: string, typed: string, text: string) => {
    const untouched = !typed.trim() || typed === text || templates.data?.some(item => item.text === typed)
    if (!untouched && !await confirm({ title: 'Yazdığınız Cevap Silinsin mi?', message: 'Hazır cevap, yazdığınız metnin yerine geçer.', confirmLabel: 'Hazır Cevabı Kullan', destructive: true })) return
    setAnswerDrafts(current => ({ ...current, [id]: text }))
  }
  const nextWaiting = (id: string) => { const waiting = rows.filter(item => isAnswerable(item.status, item)); const index = waiting.findIndex(item => item.id === id); return waiting[index + 1] ?? waiting.find(item => item.id !== id) }

  const detail = (() => {
    if (!selected) return <div className="qi-empty"><EmptyState title="Soru Seçilmedi">{questions.isLoading ? 'Sorular yükleniyor…' : 'Soldan bir soru seçin.'}</EmptyState></div>
    const row = selected
    const state = questionStatus(row.status)
    const waiting = isAnswerable(row.status, row)
    const deadline = waiting ? questionDeadline(row.expiresAt, now) : null
    const previousMessages = visibleQuestionConversation(row.conversations ?? [], row.questionText)
    const productHref = productHrefOf(row)
    // An answer that never reached the marketplace comes back as the draft, so nothing has to be typed again.
    const draft = answerDrafts[row.id] ?? (row.answerSubmissionStatus === 'NOT_DELIVERED' ? row.pendingAnswerText ?? '' : '')
    const rejection = row.status === 'REJECTED' ? rejectionReasonOf(row) : null
    const minLength = row.platformCode === 'TRENDYOL' ? 10 : 1
    const length = draft.trim().length
    const send = () => { if (length >= minLength && length <= 2000 && !sendAnswer.isPending) { const warning = answerWarning(row.platformCode); if (warning) setConfirmAnswer({ id: row.id, version: row.version, text: draft, ...warning }); else sendAnswer.mutate({ id: row.id, version: row.version, text: draft }) } }
    const next = nextWaiting(row.id)
    const earlier = customerHistory.data && customerHistory.data.length > 0 && selected.id === row.id ? [...customerHistory.data].reverse() : []
    const thread = (message: QuestionConversation, key: string) => { const seller = isSeller(message.author); return <article className={`rv-question-thread-message ${seller ? 'is-seller' : 'is-customer'}`} key={key}><header><strong>{seller ? 'Satıcı Cevabı' : message.author || 'Müşteri'}</strong><time dateTime={message.createdAt ?? undefined}>{formatDate(message.createdAt)}</time></header><p>{message.text}</p>{message.rejectionReason && <small className="rv-question-rejection">Ret nedeni: {message.rejectionReason}</small>}</article> }
    return <article className="qi-detail" aria-label="Seçili soru">
      <div className="qi-detail-head">
        <button type="button" className="qi-back" onClick={() => setDetailOpen(false)}><UiIcon name="chevronLeft" size={16} />Sorular</button>
        <div className="qi-dcard">
          <div className="qi-product rv-question-product"><QuestionProductImage src={row.productImageUrl} connectionId={row.connectionId} sku={row.productSku} barcode={row.productBarcode} modelCode={row.productModelCode} productName={row.productName || 'Ürün'} /><div><strong>{productHref ? <a className="rv-question-product-link" href={productHref} target="_blank" rel="noopener noreferrer">{row.productName || 'Ürün'}</a> : row.productName || (row.kind === 'ORDER' ? 'Sipariş Sorusu' : 'Ürün bilgisi yok')}</strong><small>{codesOf(row)}</small></div><div className="qi-platform rv-question-platform-context"><img className={platformLogoClass(row.platformCode)} src={platformLogoSource(row.platformCode) ?? undefined} alt="" aria-hidden="true" /><span>{row.storeName || displayPlatform(row.platformCode)}</span></div></div>
          <dl className="qi-facts"><div><dt>Durum</dt><dd><span className="qi-tag"><StateGlyph state={state.glyph} />{state.label}</span></dd></div><div><dt>{deadline ? 'Kalan Süre' : 'Son Güncelleme'}</dt><dd className={deadline?.urgent ? 'is-urgent' : undefined}>{deadline ? <span className="rv-question-deadline" title={`Son cevap tarihi: ${formatDate(row.expiresAt)}`}>{deadline.text}</span> : formatDate(row.lastRemoteModifiedAt)}</dd></div><div><dt>{row.kind === 'ORDER' && row.externalOrderNumber ? 'Sipariş' : 'Soru No'}</dt><dd>{row.kind === 'ORDER' && row.externalOrderNumber ? <span className="rv-question-meta"><Link to={`/orders?search=${encodeURIComponent(row.externalOrderNumber)}`}>Sipariş #{row.externalOrderNumber}</Link></span> : `#${row.externalQuestionId}`}</dd></div><div><dt>Soru Tarihi</dt><dd className="rv-question-age">{formatDate(row.createdAt)}</dd></div></dl>
        </div>
      </div>
      <div className="qi-detail-body rv-question-content" aria-label="Soru ve konuşmalar">
        {earlier.length > 0 && <section className="qi-customer-history" aria-label="Müşterinin önceki soruları">
          <header><UiIcon name="clock" size={14} /><b>Müşterinin Önceki Soruları</b><span className="qi-count">{earlier.length}</span></header>
          {earlier.map(item => { const itemState = questionStatus(item.status); return <div className="qi-history-item" key={item.id}>
            <p className="qi-history-meta"><span title={item.productName || undefined}>{item.productName || (item.kind === 'ORDER' ? 'Sipariş Sorusu' : 'Ürün')}</span>{item.storeName !== row.storeName && <span>{item.storeName}</span>}<span className="qi-tag"><StateGlyph state={itemState.glyph} />{itemState.label}</span></p>
            {thread({ author: item.customerName || 'Müşteri', text: item.questionText, createdAt: item.createdAt }, `${item.id}-question`)}
            {visibleQuestionConversation(item.conversations ?? [], item.questionText).map((message, index) => thread(message, `${item.id}-${message.createdAt}-${index}`))}
          </div> })}
          <p className="qi-history-divider"><span>Yeni Soru</span></p>
        </section>}
        <div className="rv-question-thread-message is-customer is-question"><header><strong>{row.customerName || 'Müşteri Sorusu'}</strong><time dateTime={row.createdAt ?? undefined}>{formatDate(row.createdAt)}</time></header>{row.subject && <span className="qi-tag qi-subject" title="Müşterinin yazdığı konu">Konu: {row.subject}</span>}<p>{row.questionText}</p></div>
        {previousMessages.length > 0 && <div className="rv-question-conversation" aria-label="Konuşma geçmişi">{previousMessages.map((message, index) => thread(message, `${message.createdAt}-${index}`))}</div>}
        <p className="qi-note"><UiIcon name="info" size={14} />Cevabınız yalnızca soruyu soran müşteri tarafından görüntülenir.</p>
      </div>
      {waiting && !canAnswer ? <div className="qi-closed"><StateGlyph state={state.glyph} />Cevabı yalnız sahip, yönetici ya da işletme rolü yazabilir.</div>
        : waiting ? <div className="qi-composer rv-answer-composer" aria-label={`#${row.externalQuestionId} için cevap`}><BottomBarMark />
        {row.status === 'REJECTED' && <p className="qi-note rv-question-rejection" role="status"><UiIcon name="info" size={14} />Önceki cevabınız pazaryerince reddedildi{rejection ? `: ${rejection}` : ''}. Cevabı düzenleyip yeniden gönderebilirsiniz.</p>}
        {row.answerSubmissionStatus === 'NOT_DELIVERED' && <p className="qi-note" role="status"><UiIcon name="info" size={14} />Önceki cevabınız pazaryerine ulaşmadı; taslağınız geri yüklendi. Kontrol edip yeniden gönderebilirsiniz.</p>}
        <div className="qi-templates-row"><span>Hazır Cevap</span>{templates.data?.length ? <div className="rv-question-bubbles" aria-label="Hazır cevaplar">{templates.data.map(item => <button type="button" key={item.id} title={item.text} onClick={() => void applyTemplate(row.id, draft, item.text)}>{item.title}</button>)}</div> : <small>Kayıtlı hazır cevap yok</small>}<button type="button" className="qi-link" onClick={() => setTemplatesOpen(true)}><UiIcon name="edit" size={14} />Yönet</button></div>
        <textarea rows={2} maxLength={2000} value={draft} onChange={event => setAnswerDrafts(current => ({ ...current, [row.id]: event.target.value }))} onKeyDown={event => { if (event.key === 'Enter' && (event.ctrlKey || event.metaKey)) { event.preventDefault(); send() } }} placeholder="Cevabınızı yazın" aria-label="Soruya cevap" />
        <div className="qi-composer-foot">{row.platformCode === 'N11' && <span className="rv-answer-bar-meta">N11’de cevap bir kez verilir, değiştirilemez</span>}<div>{next &&<Button variant="secondary" onClick={() => setSelectedId(next.id)}>Sonraki Soru</Button>}<Button data-write onClick={send} loading={sendAnswer.isPending} disabled={length < minLength || length > 2000}>Gönder</Button></div></div>
        {sendAnswer.isError && sendAnswer.variables?.id === row.id && <p className="rv-question-send-error" role="alert">{sendAnswer.error instanceof Error ? sendAnswer.error.message : 'Cevap gönderilemedi.'}</p>}
      </div> : <div className="qi-closed"><StateGlyph state={state.glyph} />{state.label}{row.status === 'ANSWER_SUBMITTED' ? ', pazaryeri onayı bekleniyor' : ''}{isClosedRejection(row) ? `, pazaryerince kapatıldı${rejection ? ` (${rejection})` : ''}, cevap beklemiyor` : ''}</div>}
    </article>
  })()

  return <section className="content rv-questions-page qi-page">
    <UnsavedChangesGuard when={unsentAnswer} title="Gönderilmemiş Cevap" message="Yazdığınız cevap henüz gönderilmedi. Bu sekme açık kaldıkça taslak saklanır; soruya dönünce kaldığınız yerden devam edersiniz, sekmeyi kapatırsanız kaybolur." />
    <header className="qi-head rv-page-head"><div><p className="qi-crumb">Müşteri İletişimi</p><h1>Ürün Soruları</h1></div><div className="qi-acts"><Button variant="secondary" onClick={() => setTemplatesOpen(true)}><UiIcon name="list" size={16} />Hazır Cevaplar<span className="qi-count">{templates.isLoading ? '—' : templates.data?.length ?? 0}</span></Button>{canAnswer && <Button variant="secondary" onClick={() => sync.mutate({ kind: tab })} loading={sync.isPending}><UiIcon name="refresh" size={16} /> Yenile</Button>}</div></header>
    <section className="rv-questions-sync qi-sync" aria-label="Soru aktarım durumu" ref={syncHeight.ref} style={syncHeight.style}>
      {/* eslint-disable-next-line jsx-a11y/no-noninteractive-tabindex -- tooltip trigger: focusable so keyboards can read the sync details */}
      {(syncStates.data ?? []).filter(item => tab !== 'ORDER' || ORDER_QUESTION_PLATFORMS.includes(item.platformCode)).map(item => { const summary = syncSummary(item, tab); return <div className="rv-questions-sync-item" tabIndex={0} data-platform={item.platformCode.toLowerCase()} key={item.connectionId} data-detail={[`${summary.records} kayıt`, summary.state, item.lastSuccessAt ? `Son aktarım ${formatShortDate(item.lastSuccessAt)}` : item.lastError, item.historyStartedAt ? `Aktarım başlangıcı ${formatShortDate(item.historyStartedAt)}` : null].filter(Boolean).join(', ')}><img className={`rv-question-platform-logo ${platformLogoClass(item.platformCode)}`} src={platformLogoSource(item.platformCode) ?? undefined} alt="" aria-hidden="true" /><div><b><span className="qi-sync-name" title={item.storeName}>{item.storeName}</span> <em>{summary.records}<span className="qi-sync-unit"> kayıt</span></em></b><small className={`qi-sync-state is-${summary.glyph}`}><StateGlyph state={summary.glyph} /><span>{summary.state}</span></small><small className="qi-sync-time" title={item.lastSuccessAt ? `Son aktarım ${formatDate(item.lastSuccessAt)}` : item.lastError ?? undefined}>{item.lastSuccessAt ? `Son aktarım ${formatShortDate(item.lastSuccessAt)}` : item.lastError ?? ''}</small></div></div> })}
      {syncStates.isLoading && Array.from({ length: rememberedSyncCount() }, (_, index) => <div className="rv-questions-sync-item is-placeholder" aria-hidden="true" key={`placeholder-${index}`}><span className="rv-question-platform-logo" /><div><b>&nbsp;</b><small>&nbsp;</small><small className="qi-sync-time">&nbsp;</small></div></div>)}
      {!syncStates.isLoading && !syncStates.data?.length && <span className="qi-sync-empty">Soru geçmişi bağlantılarınızdan arka planda alınır. İlk senkronizasyon sonrası aktarım durumu burada görünür.</span>}
    </section>
    {confirmDialog}
    {notice && <MessageToast message={notice.message} kind={notice.kind} onClose={() => setNotice(null)} />}
    <form className={`qf-card${filtersOpen ? ' is-open' : ''}`} aria-label="Soru filtreleri" onSubmit={applyFilters}>
      <button type="button" ref={filterToggle} className="qf-toggle" aria-expanded={filtersOpen} onClick={() => setFiltersOpen(value => !value)}><UiIcon name="filter" size={14} />Filtre</button>
      {filtersOpen && <div className="qf-scrim" aria-hidden="true" onClick={() => setFiltersOpen(false)} />}
      <div className="qf-fields">
        <div className="qf-fld qf-search"><small>Arama</small><label className="rv-search-field"><UiIcon name="search" size={16} /><SearchInput nativeClear value={searchInput} onChange={event => setSearchInput(event.target.value)} onSearch={setSearch} placeholder="Soru, ürün, stok kodu veya sipariş no" aria-label="Metin ara" /></label></div>
        <div className="qf-fld"><small id="questions-store-label">Mağaza</small><PanelSelect id="questions-store-filter" ariaLabel="Mağaza" value={shownConnection} onChange={value => setDraft(current => ({ ...current, connectionId: value }))} options={[{ value: 'ALL', label: 'Tüm Mağazalar' }, ...connectionNames.filter(item => tab !== 'ORDER' || ORDER_QUESTION_PLATFORMS.includes(item.platformCode)).map(item => ({ value: item.id, label: storeLabel(item) }))]} /></div>
        <div className="qf-fld"><DateRangePicker className="qf-date" from={shownFrom} to={shownTo} onChange={range => setDraft(current => ({ ...current, dateFrom: range.from, dateTo: range.to }))} label="Tarih" placeholder="Başlangıç – Bitiş" /></div>
        <div className="qf-fld"><small>Sıralama</small><PanelSelect id="questions-sort-filter" ariaLabel="Sıralama" value={shownSort} onChange={value => setDraft(current => ({ ...current, sort: value }))} options={[{ value: 'NEWEST', label: 'En Yeni' }, { value: 'OLDEST', label: 'En Eski' }, { value: 'UPDATED', label: 'Son Güncellenen' }]} /></div>
        <div className="qf-actions"><button type="button" className="secondary" disabled={!canClearFilters} onClick={clearFilters}>Temizle</button><button type="submit" className="rv-button-primary" disabled={!canApplyFilters}>Filtrele</button></div>
      </div>
    </form>
    <div className={`qi-inbox${detailOpen ? ' is-detail' : ''}`}>
      <div className="qi-left">
        <Tabs className="rv-questions-tabs qi-tabs rv-view-tabs" ariaLabel="Soru türü" value={tab} onChange={value => { setTab(value as WorkspaceTab); setConnectionId('ALL'); setDraft({}); setStatus('WAITING'); setSelectedId(null); setDetailOpen(false) }} items={[{ value: 'PRODUCT', label: viewTabLabel('product', 'Ürün Soruları'), count: waitingCounts[0].isError ? unknownCount : formatCount(waitingCounts[0].data) }, { value: 'ORDER', label: viewTabLabel('order', 'Sipariş Soruları'), count: waitingCounts[1].isError ? unknownCount : formatCount(waitingCounts[1].data) }]} />
        <div className="qi-tools" aria-label="Soru filtreleri">
          <div className="qi-status" ref={statusRef}>
            <button type="button" className={`qi-status-btn${statusOpen ? ' is-on' : ''}`} aria-haspopup="listbox" aria-expanded={statusOpen} onClick={() => setStatusOpen(value => !value)}><StateGlyph state={currentStatus.glyph} /><b>{currentStatus.label}</b><span className={`qi-count${currentStatus.value === 'WAITING' && statusCounts[currentStatusIndex]?.data ? ' is-warn' : ''}`}>{statusCountItem.count ?? '…'}</span><UiIcon name="chevronDown" size={15} /></button>
            {statusOpen && <div className="qi-status-menu" role="listbox" aria-label="Soru durumu">{statusFilters.map((item, index) => <button type="button" role="option" aria-selected={status === item.value} className={status === item.value ? 'is-on' : ''} key={item.value} onClick={() => { setStatus(item.value); setStatusOpen(false); setSelectedId(null) }}><span><StateGlyph state={item.glyph} />{item.label}</span><span className={`qi-count${item.value === 'WAITING' && statusCounts[index]?.data ? ' is-warn' : ''}`}>{formatCount(statusCounts[index]?.data) ?? (statusCounts[index]?.isError ? unknownCount : '…')}</span></button>)}</div>}
          </div>
        </div>
        <div className="qi-list">
          {questions.isLoading ? <LoadingState>Sorular yükleniyor…</LoadingState> : questions.isError && !questions.data ? <EmptyState title="Sorular Alınamadı">Biraz sonra yeniden deneyin.</EmptyState> : rows.length === 0 ? <ListEmptyState icon="questions" noun="Soru" hasActiveFilters={canClearFilters || Boolean(statusCounts.at(-1)?.data)} onClear={canClearFilters ? clearFilters : undefined} filteredHint={canClearFilters ? 'Bu filtrelerle eşleşen soru yok.' : `${currentStatus.label} listesinde soru yok.`} emptyHint="Geçmiş aktarımı tamamlandıkça erişilebilen sorular listelenir." /> : rows.map(row => {
            const state = questionStatus(row.status)
            const deadline = isAnswerable(row.status, row) ? questionDeadline(row.expiresAt, now) : null
            return <div role="button" tabIndex={0} className={`qi-item rv-question-card${selected?.id === row.id ? ' is-on' : ''}`} key={row.id} aria-current={selected?.id === row.id ? 'true' : undefined} onClick={() => openQuestion(row.id)} onKeyDown={event => { if (event.target === event.currentTarget && (event.key === 'Enter' || event.key === ' ')) { event.preventDefault(); openQuestion(row.id) } }}>
              <span className="qi-item-logo"><img className={platformLogoClass(row.platformCode)} src={platformLogoSource(row.platformCode) ?? undefined} alt={displayPlatform(row.platformCode)} /></span>
              <span className="qi-item-top"><b>{row.customerName || 'Müşteri'}</b><span>{row.productName || (row.kind === 'ORDER' ? 'Sipariş Sorusu' : 'Ürün')}</span></span>
              <time dateTime={row.createdAt ?? undefined}>{formatShortDate(row.createdAt, new Date(now))}</time>
              <span className="qi-item-text">{row.questionText}</span>
              <span className="qi-item-meta">{deadline ? <span className={`qi-deadline${deadline.urgent ? ' is-urgent' : ''}`}><UiIcon name="clock" size={13} />{questionDeadlineLabel(deadline)}</span> : <span className="qi-item-state"><StateGlyph state={state.glyph} />{state.label}</span>}{row.kind === 'ORDER' && row.externalOrderNumber && <span>Sipariş #{row.externalOrderNumber}</span>}{(answerDrafts[row.id] ?? '').trim() && <span className="qi-draft">Taslak</span>}</span>
            </div>
          })}
        </div>
        <footer className="qi-foot"><span>{questions.isLoading ? 'Yükleniyor…' : !questions.data ? '— soru' : `${totalCount.toLocaleString('tr-TR')} soru${questions.isError ? ', liste yenilenemedi' : ''}`}</span>{totalCount > 50 && <nav className="rv-questions-pagination" aria-label="Soru sayfaları"><Button size="sm" variant="secondary" disabled={page <= 1} onClick={() => setPage(value => Math.max(1, value - 1))}>Önceki</Button><span>Sayfa {page} / {pageCount}</span><Button size="sm" variant="secondary" disabled={page >= pageCount} onClick={() => setPage(value => value + 1)}>Sonraki</Button></nav>}</footer>
      </div>
      <div className="qi-right">{detail}</div>
    </div>
    <Modal open={confirmAnswer !== null} title={confirmAnswer?.title ?? ''} description={confirmAnswer?.message} className="qi-confirm-modal" onClose={() => setConfirmAnswer(null)} footer={<><Button variant="secondary" onClick={() => setConfirmAnswer(null)}>Vazgeç</Button>
      <Button data-write onClick={() => { if (confirmAnswer) sendAnswer.mutate({ id: confirmAnswer.id, version: confirmAnswer.version, text: confirmAnswer.text }); setConfirmAnswer(null) }}>Cevabı Gönder</Button></>}>
      <p className="qi-confirm-text">{confirmAnswer?.text}</p>
    </Modal>
    {templatesOpen && <RrModal title="Hazır Cevaplar" overlayCloses={!templateTitle.trim() && !templateText.trim()} desc={`${templates.data?.length ?? 0} kayıtlı cevap`} hint="Hazır cevaplar tüm pazaryerlerinde ortak kullanılır." size="xl" modalClass="qi-templates-modal" onClose={() => { setTemplatesOpen(false); setEditingTemplate(null); setTemplateTitle(''); setTemplateText('') }}>
      <section className="rv-question-templates">
        {canAnswer && <div className="rv-question-template-editor"><h3>{editingTemplate ? 'Hazır Cevabı Düzenle' : 'Yeni Hazır Cevap'}</h3><label>Başlık<input {...notPersonalField} value={templateTitle} maxLength={120} onChange={event => setTemplateTitle(event.target.value)} placeholder="Örn. Ürün ölçü tablosu" /></label><label>Cevap Metni<textarea rows={4} maxLength={2000} value={templateText} onChange={event => setTemplateText(event.target.value)} placeholder="Müşteriye gönderilecek cevabı yazın" /><small>{templateText.length}/2000</small></label><div className="rv-question-template-actions"><button type="button" className="rr-btn" onClick={() => { setEditingTemplate(null); setTemplateTitle(''); setTemplateText('') }} disabled={!editingTemplate && !templateTitle && !templateText}>Temizle</button><button data-write type="button" className="rr-btn rr-primary" onClick={() => saveTemplate.mutate()} disabled={!templateTitle.trim() || !templateText.trim() || saveTemplate.isPending} aria-busy={saveTemplate.isPending || undefined}>{editingTemplate ? 'Değişiklikleri Kaydet' : 'Hazır Cevabı Oluştur'}</button></div></div>}
        <div className="rv-question-template-list"><header><h3>Kayıtlı Cevaplar</h3><span className="qi-count">{templates.data?.length ?? 0}</span></header>{templates.isLoading ? <LoadingState>Hazır cevaplar yükleniyor…</LoadingState> : templates.data?.length ? templates.data.map(item => <article className="rv-question-template-card" key={item.id}><div><strong>{item.title}</strong><p>{item.text}</p><small>Güncellendi: {formatDate(item.updatedAt)}</small></div>{canAnswer && <div><button type="button" className="rr-btn" onClick={() => { setEditingTemplate(item); setTemplateTitle(item.title); setTemplateText(item.text) }}>Düzenle</button><button type="button" className="rr-btn rr-danger" onClick={() => setDeletingTemplate(item)} disabled={deleteTemplate.isPending && deleteTemplate.variables?.id === item.id} aria-busy={(deleteTemplate.isPending && deleteTemplate.variables?.id === item.id) || undefined}>Sil</button></div>}</article>) : <EmptyState>Henüz hazır cevap oluşturulmadı.</EmptyState>}</div>
      </section>
    </RrModal>}
    {/* A quick reply is shared by everyone in the store, so it is removed only after a second click. */}
    <Modal open={deletingTemplate !== null} title="Hazır Cevap Silinsin mi?" description={deletingTemplate ? `“${deletingTemplate.title}” tüm pazaryerlerinde kullanılan hazır cevaplardan kaldırılacak.` : undefined} className="qi-confirm-modal qi-template-delete-modal" onClose={() => setDeletingTemplate(null)} footer={<><Button variant="secondary" onClick={() => setDeletingTemplate(null)}>Vazgeç</Button><Button data-write variant="danger" loading={deleteTemplate.isPending} onClick={() => { if (deletingTemplate) deleteTemplate.mutate(deletingTemplate) }}>Hazır Cevabı Sil</Button></>}>
      <p className="qi-confirm-text">{deletingTemplate?.text}</p>
    </Modal>
  </section>
}
