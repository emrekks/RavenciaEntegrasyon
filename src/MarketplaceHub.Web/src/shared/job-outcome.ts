import type { ApiAnswer } from './api/api-answer'
import { hubPoll } from './api'
import { jobOutcomeReport } from './job-outcome-report'
import type { ToastReport } from './toast-report'

// What a send to a marketplace (Yayınla, Platformlarda Güncelle, Hızlı Güncelle) really ended in. Owner, 7 Nov 2026:
// RYP003T showed a success toast while its update job stopped 1.3 s later. Most of these jobs settle in seconds, so the
// screen says "Aktarım başladı…", follows the job and then says what happened: aktarıldı, aktarılamadı (with the
// reason), partly, or waiting for review. A job still running after the short wait is said to be running and its result
// still reaches the notification center; nothing reads as a success before the job says so.

export type FollowedJobDetail = {
  job: {
    id: string
    status: string
    lastErrorCode: string | null
    lastErrorSummary: string | null
    nextRetryAt?: string | null
    waiting?: boolean
  }
  variantResults?: { source: string; items: Array<{ barcode: string | null; stockCode: string | null; status: string; reason: string | null }> } | null
}

/** One job the screen follows: which marketplace and what it carries ("ürün bilgisi", "fiyat-stok", "ürün"). */
export type FollowedJob = { jobId: string; platformName: string; what: string; /** The record it is about (a product title), for a summary of many jobs. */ label?: string
  /** Set when the job is one colour card of a model ("Bordo", '' when unnamed): the result then speaks of the product once per marketplace, not once per card. */
  card?: string
  /** With `card`: how many colours the product has on that marketplace, so the result can say "7 rengin tamamı" when every one went. */
  colours?: number
  /** An update (not a first publish) of the card: the grouped lines then say güncellendi / güncellenemedi. */
  update?: boolean }

export type JobOutcomeState = 'running' | 'scheduled' | 'succeeded' | 'unconfirmed' | 'partial' | 'failed' | 'review' | 'cancelled' | 'replaced' | 'none' | 'unknown'
/** The refused variants of one job grouped by the marketplace's own reason (read from the job's per-variant answers, not from its sentence). */
export type JobRefusal = { reason: string; codes: string[] }
export type JobOutcome = { state: JobOutcomeState; line: string; /** Why it did not go through, for a summary of many jobs. */ reason?: string; refusals?: JobRefusal[]
  /** A failed job that is Hepsiburada's reported refusal, read again later: what is known about it (reportedRefusal). */
  reported?: ReportedRefusal }

// A Hepsiburada product update refusal (13 Dec 2026, SLR007: answered MEDIA REJECTED at the first poll, yet the pictures
// went up). The server reads the answer again at about +15 min and +1 h (ProductJobService.HepsiburadaLateRead) and leads
// the job's text with "Hepsiburada ret bildirdi": the screens say what Hepsiburada reported, never that nothing was updated.
export type ReportedRefusal = { /** The sub-line: when it is read again, or how the reads ended. */ note: string }
export const reportedRefusalTitle = 'Hepsiburada Ret Bildirdi'
export const reportedRefusalPendingNote = "Sonuç +15 dk ve +1 sa'te yeniden okunacak"
const reportedLead = 'Hepsiburada ret bildirdi'

/** The reported refusal every one of these outcomes is (the first one's), else undefined (none at all included). */
export const allReported = (outcomes: readonly JobOutcome[]) => outcomes.every(outcome => outcome.reported) ? outcomes[0]?.reported : undefined

/** The reported refusal a job's text leads with, and its sub-line; undefined for any other text. */
export function reportedRefusal(summary: string | null | undefined): ReportedRefusal | undefined {
  const text = summary?.trim() ?? ''
  if (!text.startsWith(reportedLead)) return undefined
  return { note: text.includes('yeniden okunacak') ? reportedRefusalPendingNote : text.split('.')[0].replace(/ \((tüm|bazı) varyantlar\)/u, '') }
}

// The job code of an update a newer update of the same product replaced (MarketplaceJobProcessor, PRODUCT_UPDATE_SUPERSEDED):
// it was stopped before any call to the marketplace and the newer job gives the result, so it is no failure (owner, 15 Nov 2026).
const replacedErrorCodes = new Set(['PRODUCT_UPDATE_SUPERSEDED'])
export const replacedUpdateLine = 'Daha yeni güncelleme bunun yerine gönderildi; sonuç onunla bildirilecek.'

// A job that ended well without learning its result: the server's rule and words for the bell (RunningSendNoticeText.EndedUnknown),
// so the open tab says the same. A create batch that did not list every variant, or a sale status request the marketplace
// took and the panel could not read back.
export const incompleteResultCode = 'PRODUCT_BATCH_RESULT_INCOMPLETE'
export const saleStatusUnconfirmedSuffix = '_SALE_STATUS_UNCONFIRMED'
export const unknownResultWords = 'gönderildi ama sonucu bilinmiyor'
const endedUnknown = (code: string) => code === incompleteResultCode || code.endsWith(saleStatusUnconfirmedSuffix)

const failedVariantStatuses = new Set(['REJECTED', 'NOT_SENT'])
const sentVariantStatuses = new Set(['SENT', 'APPROVED', 'PENDING'])

// A variant left out because it is already live (JobVariantResultPolicy.AlreadyLiveReason / AlreadyOnMarketplaceReason)
// was not refused: only its missing siblings were sent (RYP006, 11 Nov 2026: 3 sent, 18 already live). Nor was one the
// marketplace still reviews (AwaitingApprovalReason) or one whose last send got no answer (ResultUnknownReason): the
// first waits, the second is not known, so a job that left one of those out does not read as fully done (L37-04).
const alreadyLiveReasons = ['Daha önceki bir yayınla zaten yayında', 'Pazaryerinde zaten var (eşleşmiş)']
const awaitingReasons = ['Pazaryerinde onay bekliyor']
const unansweredReasons = ['Önceki gönderiminin sonucu bilinmiyor']
const leftOutFor = (reasons: readonly string[]) => (item: { status: string; reason: string | null }) => item.status === 'NOT_SENT' && reasons.some(reason => item.reason?.trim().startsWith(reason))
const isLeftOut = leftOutFor([...alreadyLiveReasons, ...awaitingReasons, ...unansweredReasons])

function variantName(item: { barcode: string | null; stockCode: string | null }) {
  return item.stockCode?.trim() || item.barcode?.trim() || 'bir varyant'
}

/** "RYP003T-T19: desi eksik; RYP003T-T20: …" — the first three refused variants and their reasons. */
function variantReasons(items: ReadonlyArray<{ barcode: string | null; stockCode: string | null; reason: string | null }>) {
  const shown = items.slice(0, 3).map(item => `${variantName(item)}: ${item.reason?.trim().replace(/\.$/u, '') || 'neden bildirilmedi'}`)
  return `${shown.join('; ')}${items.length > 3 ? ` ve ${items.length - 3} varyant daha` : ''}`
}

/** The refused variants as reason -> variant codes, in the order they came (one reason, one group: 42 variants refused alike are one). */
function refusalsOf(items: ReadonlyArray<{ barcode: string | null; stockCode: string | null; reason: string | null }>): JobRefusal[] | undefined {
  const groups = new Map<string, string[]>()
  for (const item of items) {
    const reason = item.reason?.trim().replace(/\.$/u, '') || 'neden bildirilmedi'
    const codes = groups.get(reason) ?? []
    codes.push(variantName(item))
    groups.set(reason, codes)
  }
  return groups.size ? [...groups].map(([reason, codes]) => ({ reason, codes })) : undefined
}

/** Reasons said once each and kept short: a sentence the server cut or repeated seven times does not fill the toast ("… +2 neden daha"). */
export function shortReasons(reasons: readonly string[], max = 3, each = 240) {
  const unique = [...new Set(reasons.map(reason => reason.trim()).filter(Boolean))]
  const shown = unique.slice(0, max).map(reason => reason.length > each ? `${reason.slice(0, reason.lastIndexOf(' ', each) > 0 ? reason.lastIndexOf(' ', each) : each)} …` : reason)
  return `${shown.join('; ')}${unique.length > max ? ` … +${unique.length - max} neden daha` : ''}`
}

function reasonOf(job: FollowedJobDetail['job']) {
  return job.lastErrorSummary?.trim().replace(/\.$/u, '') || 'nedeni kaydedilmedi'
}

/** The result of one job as one line of the toast, by its status and its per-variant answers. */
export function jobOutcome(followed: FollowedJob, detail: FollowedJobDetail | null | undefined): JobOutcome {
  const name = followed.platformName
  if (!detail) return { state: 'unknown', line: `${name}: ${followed.what} sonucu okunamadı; sonuç henüz bilinmiyor, İşlem Takibi'nden kontrol edin.` }
  const job = detail.job
  const status = job.status.trim().toUpperCase()
  const items = detail.variantResults?.items ?? []
  const refused = items.filter(item => failedVariantStatuses.has(item.status) && !isLeftOut(item))
  const live = items.filter(leftOutFor(alreadyLiveReasons)).length
  const waiting = items.filter(leftOutFor(awaitingReasons)).length
  const unanswered = items.filter(leftOutFor(unansweredReasons)).length
  const leftOut = [live && `${live} varyant zaten yayında`, waiting && `${waiting} varyant onay bekliyor`, unanswered && `${unanswered} varyantın önceki gönderim sonucu bilinmiyor`].filter(Boolean).join(', ')
  const leftOutNote = leftOut && `; ${leftOut}`
  const sent = items.filter(item => sentVariantStatuses.has(item.status))
  if (status === 'SUCCEEDED') {
    if (refused.length && sent.length) {
      const line = `${name}: ${sent.length} varyant aktarıldı${leftOutNote}, ${refused.length} varyant aktarılamadı — ${variantReasons(refused)}.`
      return { state: 'partial', line, reason: variantReasons(refused), refusals: refusalsOf(refused) }
    }
    if (refused.length) return { state: 'failed', line: `${name}: aktarılamadı — ${variantReasons(refused)}.`, reason: variantReasons(refused), refusals: refusalsOf(refused) }
    if (endedUnknown(job.lastErrorCode?.trim() ?? '')) return { state: 'unconfirmed', line: `${name}: ${followed.what} ${unknownResultWords}.` }
    // Every variant was left out: nothing went, so nothing is said to have been transferred.
    if (leftOut && !unanswered && items.every(isLeftOut)) return { state: 'none', line: `${name}: ${leftOut}; yeni gönderim yapılmadı.` }
    if (unanswered) return { state: 'review', line: `${name}: ${sent.length ? `${sent.length} varyant aktarıldı; ` : ''}${leftOut}.` }
    if (leftOut && sent.length) return { state: 'succeeded', line: `${name}: ${sent.length} varyant aktarıldı${leftOutNote}.` }
    return { state: 'succeeded', line: `${name}: ${followed.what} aktarıldı.` }
  }
  if (replacedErrorCodes.has(job.lastErrorCode?.trim().toUpperCase() ?? '') && (status === 'BLOCKED' || status === 'DEAD' || status === 'CANCELLED')) return { state: 'replaced', line: `${name}: ${replacedUpdateLine}` }
  const why = refused.length ? variantReasons(refused) : reasonOf(job)
  if (status === 'MANUAL_REVIEW') return { state: 'review', line: `${name}: inceleme bekliyor — ${why}.`, reason: why, refusals: refusalsOf(refused) }
  const reported = status === 'BLOCKED' ? reportedRefusal(job.lastErrorSummary) : undefined
  if (reported) {
    // Without per-variant answers the reason is the job text after its lead ("Reddedilen: …"), not the lead said twice.
    const told = refused.length ? why : job.lastErrorSummary?.trim().replace(/^[^.]*\.\s*/u, '').replace(/\.$/u, '') || why
    return { state: 'failed', line: `${name}: ret bildirdi — ${told}. ${reported.note}.`, reason: told, refusals: refusalsOf(refused), reported }
  }
  if (status === 'BLOCKED' || status === 'DEAD') return { state: 'failed', line: `${name}: aktarılamadı — ${why}.`, reason: why, refusals: refusalsOf(refused) }
  if (status === 'CANCELLED') return { state: 'cancelled', line: `${name}: aktarım durduruldu; ${followed.what} gönderilmedi.` }
  // A retry after an error (a quota wait, a busy marketplace) is scheduled for later, not done.
  if (status === 'RETRY_SCHEDULED' && !job.waiting && job.lastErrorSummary) {
    const at = job.nextRetryAt ? new Date(job.nextRetryAt).toLocaleTimeString('tr-TR', { timeZone: 'Europe/Istanbul', hour: '2-digit', minute: '2-digit' }) : null
    return { state: 'scheduled', line: `${name}: sırada — ${reasonOf(job)}${at ? `; ${at}'de yeniden denenecek` : ''}.`, reason: reasonOf(job) }
  }
  return { state: 'running', line: `${name}: ${followed.what} ${followed.update ? 'güncellemesi' : 'aktarımı'} sürüyor; sonuç gelince bildirilecek.` }
}

const settledStates: ReadonlySet<JobOutcomeState> = new Set(['succeeded', 'unconfirmed', 'partial', 'failed', 'review', 'cancelled', 'replaced', 'none'])
export const isSettledOutcome = (outcome: JobOutcome) => settledStates.has(outcome.state)

export type JobOutcomeFeedback = {
  title: string; kind: 'success' | 'error' | 'info' | 'warning'; lines: string[]; settled: boolean
  /** The same result as one block per marketplace (toast-report.ts); only when FollowOptions.report asks for it. */
  report?: ToastReport
  /** A final result nobody learnt: said as information, and still kept in the history as the server's bell would keep it. */
  unconfirmed?: true
}

const joinColours = (names: readonly string[]) => names.length < 2 ? names.join('') : `${names.slice(0, -1).join(', ')} ve ${names[names.length - 1]}`

/**
 * The lines of a toast: one per job, except that the colour cards of one marketplace (FollowedJob.card) are one
 * product (owner, 14 Nov 2026): all through is "Ürün Shopify’a aktarıldı.", a part through names only the colours that
 * failed, and everything refused says the reason once.
 */
export function outcomeLines(outcomes: readonly JobOutcome[], jobs?: readonly FollowedJob[]) {
  const platforms = new Set((jobs ?? []).map(job => job.platformName))
  const lines: string[] = []
  const done = new Set<string>()
  outcomes.forEach((outcome, index) => {
    const job = jobs?.[index]
    if (!job || job.card === undefined) { lines.push(outcome.line); return }
    const key = `${job.platformName}|${job.update ? 'u' : 'p'}`
    if (done.has(key)) return
    done.add(key)
    const members = outcomes.flatMap((member, at) => jobs?.[at]?.platformName === job.platformName && !jobs[at].update === !job.update && jobs[at].card !== undefined ? [{ outcome: member, card: jobs[at].card ?? '' }] : [])
    const bad = members.filter(member => member.outcome.state === 'failed' || member.outcome.state === 'partial')
    const replaced = members.filter(member => member.outcome.state === 'replaced')
    const other = members.filter(member => !bad.includes(member) && member.outcome.state !== 'succeeded' && member.outcome.state !== 'replaced')
    const prefix = platforms.size > 1 ? `${job.platformName}: ` : ''
    const to = job.update ? locative(job.platformName) : dative(job.platformName)
    const doneWord = job.update ? 'güncellendi' : 'aktarıldı'
    const failedWord = job.update ? 'güncellenemedi' : 'aktarılamadı'
    if (bad.length === 0 && other.length === 0) {
      // Only replaced cards: the newer job answers. Replaced cards next to finished ones just do not count.
      if (replaced.length === members.length) { lines.push(replacedUpdateLine); return }
      const counted = members.length - replaced.length
      lines.push(`Ürün ${to}${counted > 1 ? ` ${counted} renk ile` : ''} ${doneWord}.`)
      return
    }
    if (bad.length) {
      const reasons = shortReasons(bad.map(member => member.outcome.reason?.trim() || 'nedeni kaydedilmedi'))
      const all = bad.length === members.length
      const reported = allReported(bad.map(member => member.outcome))
      const who = all ? reported ? job.platformName : `Ürün ${to}` : joinColours(bad.map(member => member.card || 'Renksiz kart'))
      lines.push(`${all ? '' : prefix}${who} ${reported ? 'ret bildirdi' : failedWord}: ${reasons}.${reported ? ` ${reported.note}.` : ''}`)
    }
    // Next to a card whose result is not known, the ones that did go are still said.
    const went = bad.length ? 0 : members.filter(member => member.outcome.state === 'succeeded').length
    if (went && other.some(member => member.outcome.state === 'unconfirmed')) lines.push(`${prefix}${went} renk ${doneWord}.`)
    lines.push(...new Set(other.map(member => member.outcome.line)))
  })
  return lines
}

/** The toast for several followed jobs: titled by the worst one, one line each (a model's colour cards as one). */
export function jobOutcomeFeedback(outcomes: readonly JobOutcome[], target: string, jobs?: readonly FollowedJob[]): JobOutcomeFeedback {
  const lines = outcomeLines(outcomes, jobs)
  // An update press (every followed job is an update) is titled "güncellendi", a first publish "aktarıldı" (owner, 14 Nov 2026).
  const updating = !!jobs?.length && jobs.every(job => job.update)
  const names = [...new Set((jobs ?? []).map(job => job.platformName))]
  const where = names.length === 1 ? locative(names[0]) : `${names.length} Platformda`
  const has = (state: JobOutcomeState) => outcomes.some(outcome => outcome.state === state)
  const settled = outcomes.every(isSettledOutcome)
  if (has('failed') || has('partial') || has('review')) {
    const anyDone = has('succeeded') || has('partial')
    // Partly done or waiting for review is a warning; only a transfer that did not happen at all is an error.
    if (anyDone) return { title: updating ? `${where} Kısmen Güncellendi` : `${target} Kısmen Aktarıldı`, kind: 'warning', lines, settled }
    // Only Hepsiburada's reported refusals, read again later: its report, a warning, not "Güncellenemedi".
    if (allReported(outcomes.filter(outcome => outcome.state === 'failed'))) return { title: reportedRefusalTitle, kind: 'warning', lines, settled }
    if (!has('failed')) return { title: 'İnceleme Bekliyor', kind: 'warning', lines, settled }
    return { title: updating ? `${where} Güncellenemedi` : `${target} Aktarılamadı`, kind: 'error', lines, settled }
  }
  if (!settled) {
    const scheduled = has('scheduled') && !has('running') && !has('unknown')
    return { title: has('unknown') ? 'Sonuç Henüz Bilinmiyor' : scheduled ? 'Aktarım Sırada' : 'Aktarım Sürüyor', kind: 'info', lines, settled }
  }
  if (has('unconfirmed')) {
    // As the bell (RunningSendNoticeText.For): part done is a warning, nothing but unknown is information.
    if (has('succeeded')) return { title: updating ? `${where} Kısmen Güncellendi` : `${target} Kısmen Aktarıldı`, kind: 'warning', lines, settled, unconfirmed: true }
    return { title: updating ? 'Güncelleme Sonucu Bilinmiyor' : 'Aktarım Sonucu Bilinmiyor', kind: 'info', lines, settled, unconfirmed: true }
  }
  // Every job was replaced by a newer update: a quiet note, never an error (the newer job's result follows).
  if (outcomes.every(outcome => outcome.state === 'replaced')) return { title: 'Güncelleme Yenisiyle Değişti', kind: 'info', lines, settled }
  if (has('none') && !has('succeeded')) return { title: 'Yeni Gönderim Yapılmadı', kind: 'info', lines, settled }
  if (has('cancelled')) return { title: 'Aktarım Durduruldu', kind: 'info', lines, settled }
  return { title: updating ? 'Güncellendi' : `${target} Aktarıldı`, kind: 'success', lines, settled }
}

/** Every followed marketplace by name ("Trendyol", "Trendyol ve N11", "3 Platforma"). */
export function outcomeTarget(jobs: readonly FollowedJob[]) {
  const names = [...new Set(jobs.map(job => job.platformName))]
  if (names.length === 1) return dative(names[0])
  return `${names.length} Platforma`
}

// "Trendyol’a", "Hepsiburada’ya", "N11’e", "PttAVM’ye": the suffix by the name's last vowel (a digit by how it is read).
export function dative(name: string) {
  const spoken = name.replace(/11$/u, 'onbir').replace(/AVM$/u, 'aveme').replace(/ify$/iu, 'ifay')
  const lastVowel = spoken.toLocaleLowerCase('tr-TR').match(/[aeıioöuü](?=[^aeıioöuü]*$)/u)?.[0]
  if (!lastVowel) return `${name} Platformuna`
  const back = 'aıou'.includes(lastVowel)
  const buffer = /[aeıioöuü]$/u.test(spoken.toLocaleLowerCase('tr-TR')) ? 'y' : ''
  return `${name}’${buffer}${back ? 'a' : 'e'}`
}

// "Trendyol’da", "N11’de", "Hepsiburada’da", "PttAVM’de": the locative by the last vowel and a hard final consonant.
export function locative(name: string) {
  const spoken = name.replace(/11$/u, 'onbir').replace(/AVM$/u, 'aveme').replace(/ify$/iu, 'ifay').toLocaleLowerCase('tr-TR')
  const lastVowel = spoken.match(/[aeıioöuü](?=[^aeıioöuü]*$)/u)?.[0]
  if (!lastVowel) return `${name} Platformunda`
  const hard = /[pçtkfhsş]$/u.test(spoken)
  return `${name}’${hard ? 't' : 'd'}${'aıou'.includes(lastVowel) ? 'a' : 'e'}`
}

export type FollowOptions = {
  /** Read one job; the default reads /jobs/{id}. A failed read counts as not known yet. */
  readJob?: (jobId: string) => Promise<FollowedJobDetail>
  /** Read many jobs at once (by id); the default reads /jobs?ids=… in parts of 200 when more than three are followed. */
  readJobs?: (jobIds: readonly string[]) => Promise<ReadonlyMap<string, FollowedJobDetail>>
  /** The toast for the outcomes; the default has one line per job, groupedOutcomeFeedback one per marketplace. */
  summarize?: (outcomes: readonly JobOutcome[]) => JobOutcomeFeedback
  /** Adds the result as one block per marketplace (the product editor's toast), drawn instead of the lines. */
  report?: boolean
  /** How long the screen waits for the result before saying the transfer is still running. */
  shortWaitMs?: number
  /** How long the result is still followed after that, more slowly. */
  longWaitMs?: number
  pollMs?: number
  slowPollMs?: number
  sleep?: (ms: number) => Promise<void>
  now?: () => number
}

const defaultSleep = (ms: number) => new Promise<void>(resolve => setTimeout(resolve, ms))
const defaultRead = (jobId: string) => hubPoll<ApiAnswer<'getJobsById'>>(`/jobs/${jobId}`)

// How many ended jobs are read one by one for their per-variant answers, and how many at a time.
const variantDetailJobs = 200
const variantDetailReads = 4
const unreadDetailLine = (count: number) => `${count} işin varyant ayrıntısı okunmadı; atlanan ya da reddedilen varyant olup olmadığını İşlem Takibi'nden kontrol edin.`

/** Many jobs in one read per 200: the list API answers with the jobs' summaries (no per-variant answers). */
export async function readJobsByIds(jobIds: readonly string[]) {
  const found = new Map<string, FollowedJobDetail>()
  for (let start = 0; start < jobIds.length; start += 200) {
    const part = jobIds.slice(start, start + 200)
    const rows = await hubPoll<Array<FollowedJobDetail['job']>>(`/jobs?ids=${part.join(',')}&limit=200`)
    for (const row of rows) found.set(row.id, { job: row })
  }
  return found
}

/**
 * Follows the jobs until all have settled. onUpdate gets the feedback once after the short wait if they still run
 * (interim: true), and once at the end (interim: false) — the settled result, or after the long wait what is known.
 */
export async function followJobOutcomes(jobs: readonly FollowedJob[], target: string, onUpdate: (feedback: JobOutcomeFeedback, interim: boolean) => void, options: FollowOptions = {}) {
  const read = options.readJob ?? defaultRead
  const readMany = options.readJobs ?? (jobs.length > 3 && !options.readJob ? readJobsByIds : null)
  const summarize = options.summarize ?? ((outcomes: readonly JobOutcome[]) => {
    const feedback = jobOutcomeFeedback(outcomes, target, jobs)
    return options.report ? { ...feedback, report: jobOutcomeReport(outcomes, jobs) } : feedback
  })
  const sleep = options.sleep ?? defaultSleep
  const now = options.now ?? Date.now
  const shortWaitMs = options.shortWaitMs ?? 25_000
  const longWaitMs = options.longWaitMs ?? 30 * 60_000
  const started = now()
  let interimShown = false
  let outcomes: JobOutcome[] = []
  // The list answer names no variants: once all have ended, the ones that read as through are each read for the ones left
  // out (L37-01). What stays unread (over the ceiling, or a read that failed) is said, never taken as nothing left out.
  const withVariantDetails = async (listed: JobOutcome[]) => {
    const through = readMany && !options.readJobs ? listed.flatMap((outcome, index) => outcome.state === 'succeeded' || outcome.state === 'unconfirmed' ? [index] : []) : []
    const detailed = [...listed]
    let next = 0
    let unread = Math.max(0, through.length - variantDetailJobs)
    const readNext = async () => {
      while (next < Math.min(through.length, variantDetailJobs)) {
        const index = through[next++]
        await read(jobs[index].jobId).then(detail => { detailed[index] = jobOutcome(jobs[index], detail) }, () => { unread++ })
      }
    }
    await Promise.all(Array.from({ length: variantDetailReads }, readNext))
    return { detailed, unread }
  }
  const tell = (listed: readonly JobOutcome[], unread: number): JobOutcomeFeedback => {
    const feedback = summarize(listed)
    if (!unread) return feedback
    const line = unreadDetailLine(unread)
    return { ...feedback, lines: [...feedback.lines, line], report: feedback.report && { ...feedback.report, notes: [...feedback.report.notes, line] } }
  }
  for (;;) {
    if (readMany) {
      const details = await readMany(jobs.map(job => job.jobId)).catch(() => new Map<string, FollowedJobDetail>())
      outcomes = jobs.map(job => jobOutcome(job, details.get(job.jobId)))
    } else {
      outcomes = await Promise.all(jobs.map(job => read(job.jobId).then(detail => jobOutcome(job, detail), () => jobOutcome(job, null))))
    }
    let feedback = summarize(outcomes)
    if (feedback.settled) {
      const { detailed, unread } = await withVariantDetails(outcomes)
      feedback = tell(detailed, unread)
    }
    const elapsed = now() - started
    if (feedback.settled) { onUpdate(feedback, false); return feedback }
    if (elapsed >= shortWaitMs + longWaitMs) {
      // Unknown stays unknown: what is still open is said to be open, never done.
      const open = outcomes.map(outcome => isSettledOutcome(outcome) ? outcome : {
        state: 'unknown' as const,
        line: outcome.line.replace(/(?:aktarımı|güncellemesi) sürüyor; sonuç gelince bildirilecek\./u, "sonucu henüz bilinmiyor; İşlem Takibi'nden ya da ürün kartından kontrol edin.")
      })
      const { detailed, unread } = await withVariantDetails(open)
      const last = tell(detailed, unread)
      onUpdate(last, false)
      return last
    }
    if (!interimShown && elapsed >= shortWaitMs) { interimShown = true; onUpdate(feedback, true) }
    await sleep(elapsed >= shortWaitMs ? options.slowPollMs ?? 15_000 : options.pollMs ?? 1_500)
  }
}

const outcomeWords: Record<JobOutcomeState,
string> = { succeeded: 'aktarıldı', unconfirmed: unknownResultWords, partial: 'kısmen aktarıldı', failed: 'aktarılamadı', review: 'inceleme bekliyor', cancelled: 'durduruldu', replaced: 'yenisiyle değişti',
  none: 'için yeni gönderim yapılmadı', scheduled: 'sırada', running: 'sürüyor', unknown: 'sonucu bilinmiyor' }
const outcomeOrder: JobOutcomeState[] = ['succeeded', 'partial', 'failed', 'review', 'unconfirmed', 'scheduled', 'running', 'unknown', 'cancelled', 'replaced', 'none']

/**
 * The toast for many jobs (Toplu Yayın, a store-wide push): one line per marketplace with how many ended which way,
 * then the first refusals by record and reason. Titled like jobOutcomeFeedback, by the worst outcome.
 */
export function groupedOutcomeFeedback(jobs: readonly FollowedJob[], outcomes: readonly JobOutcome[], target: string, noun = 'ürün'): JobOutcomeFeedback {
  const base = jobOutcomeFeedback(outcomes, target, jobs)
  const byPlatform = new Map<string, Map<JobOutcomeState, number>>()
  outcomes.forEach((outcome, index) => {
    const name = jobs[index]?.platformName ?? 'Pazaryeri'
    const counts = byPlatform.get(name) ?? new Map<JobOutcomeState, number>()
    counts.set(outcome.state, (counts.get(outcome.state) ?? 0) + 1)
    byPlatform.set(name, counts)
  })
  const lines = [...byPlatform].map(([name, counts]) => `${name}: ${outcomeOrder.filter(state => counts.get(state)).map(state => `${counts.get(state)} ${noun} ${outcomeWords[state]}`).join(', ')}.`)
  const problems = outcomes.flatMap((outcome, index) => outcome.reason && outcome.state !== 'scheduled' ? [`${jobs[index]?.platformName ?? 'Pazaryeri'} (${jobs[index]?.label ?? noun}): ${outcome.reason}.`] : [])
  lines.push(...problems.slice(0, 5))
  if (problems.length > 5) lines.push(`${problems.length - 5} sorun daha var; İşlem Takibi'nde listelenir.`)
  return { ...base, lines }
}
