import { allReported, shortReasons, type FollowedJob, type JobOutcome } from './job-outcome'
import type { ToastReport, ToastReportRow, ToastReportStatus } from './toast-report'

// The second toast of a product save (what the marketplace answered to the jobs the first toast named) in the same
// block-per-marketplace form as the first one (toast-report.ts, ToastReportView): short rows, the long reason behind a
// toggle. The facts are those of jobOutcome / outcomeLines; nothing is added and no state is guessed.

/** A reason that fits next to its short sentence is shown there; a longer one waits behind the toggle. */
const inlineReasonMax = 40
const replacedLine = 'Daha yeni güncelleme bunun yerine gönderildi; sonuç onunla bildirilecek.'

const capitalise = (text: string) => text ? text.charAt(0).toLocaleUpperCase('tr-TR') + text.slice(1) : text
const row = (text: string, extra: Omit<ToastReportRow, 'text'> = {}): ToastReportRow => ({ text: capitalise(text), ...extra })
const withReason = (text: string, reason: string, extra: Omit<ToastReportRow, 'text' | 'detail'> = {}) =>
  reason.length <= inlineReasonMax ? row(`${text}: ${reason}`, extra) : row(text, { ...extra, detail: reason })

/** The refusals of several jobs as one list: the same reason from every colour card is one entry with all its variant codes. */
function mergeRefusals(outcomes: readonly JobOutcome[]) {
  const groups = new Map<string, string[]>()
  for (const outcome of outcomes) for (const refusal of outcome.refusals ?? []) {
    const codes = groups.get(refusal.reason) ?? []
    for (const code of refusal.codes) if (!codes.includes(code)) codes.push(code)
    groups.set(refusal.reason, codes)
  }
  return [...groups].map(([reason, codes]) => ({ reason, codes }))
}

/** A short pointer for a reason that names an image by its place ("3. görsel"): where Hepsiburada counted it, nothing about what it holds. */
function refusalHint(reason: string) {
  const place = /(\d+)\.\s*görsel/u.exec(reason)?.[1]
  return place ? `Gönderilen görsel sırasındaki ${place}. görselin linki; kartın görsellerini aynı sırayla kontrol edin` : undefined
}

/** "7 rengin tamamı" when every colour of the product went, "3 renk" when only some did. */
function colourCount(count: number, total: number | undefined) {
  return total !== undefined && total > 1 && count === total ? `${count} rengin tamamı` : `${count} renk`
}

/** A job's own line without its marketplace prefix, cut at the dash into the short sentence and the reason. */
function lineRow(platformName: string, line: string): ToastReportRow {
  const text = line.startsWith(`${platformName}: `) ? line.slice(platformName.length + 2) : line
  const cut = text.indexOf(' — ')
  if (cut < 0) return row(text)
  return withReason(text.slice(0, cut), text.slice(cut + 3).replace(/\.$/u, ''))
}

function statusOf(outcomes: readonly JobOutcome[]): ToastReportStatus | undefined {
  const states = outcomes.map(outcome => outcome.state).filter(state => state !== 'replaced')
  if (!states.length) return undefined
  const has = (...wanted: string[]) => states.some(state => wanted.includes(state))
  if (has('failed', 'partial', 'review')) {
    if (has('succeeded', 'partial')) return 'partial'
    // Hepsiburada's reported refusals only (read again later): sent and refused by its report, not "Gönderilmedi".
    if (allReported(outcomes.filter(outcome => outcome.state === 'failed'))) return 'reported'
    return has('failed') ? 'not-sent' : 'review'
  }
  if (has('running', 'scheduled')) return 'sending'
  if (states.every(state => state === 'succeeded')) return 'done'
  return undefined
}

/** The colour cards of one marketplace and one kind of send (publish or update) are one product: one row says how many colours. */
function cardRows(members: ReadonlyArray<{ job: FollowedJob; outcome: JobOutcome }>): ToastReportRow[] {
  const update = Boolean(members[0].job.update)
  const doneWord = update ? 'güncellendi' : 'aktarıldı'
  const failedWord = update ? 'güncellenemedi' : 'aktarılamadı'
  const total = members[0].job.colours
  const done = members.filter(member => member.outcome.state === 'succeeded')
  const replaced = members.filter(member => member.outcome.state === 'replaced')
  const bad = members.filter(member => member.outcome.state === 'failed' || member.outcome.state === 'partial')
  const other = members.filter(member => !done.includes(member) && !replaced.includes(member) && !bad.includes(member))
  const rows: ToastReportRow[] = []
  if (replaced.length === members.length) return [row(replacedLine)]
  if (done.length) rows.push(row(done.length > 1 || bad.length || other.length ? `${colourCount(done.length, total)} ${doneWord}` : `Ürün ${doneWord}`))
  if (bad.length) {
    const names = bad.map(member => member.job.card || 'Renksiz kart')
    // Hepsiburada's reported refusal is its report, read again later (job-outcome.ts reportedRefusal), so the colours are
    // not said to be not updated; the sub-line says when it is read again or how the reads ended.
    const reported = allReported(bad.map(member => member.outcome))
    const badText = reported ? `${colourCount(bad.length, total)} için Hepsiburada ret bildirdi` : `${colourCount(bad.length, total)} ${failedWord}`
    const refusals = mergeRefusals(bad.map(member => member.outcome))
    if (refusals.length) {
      // The reasons come from the jobs' per-variant answers: one row per reason with how many variants it hit, the codes behind the toggle.
      rows.push(row(badText, { hint: reported?.note, items: names, itemsLabel: 'Renkleri' }))
      for (const refusal of refusals) rows.push(row(`${refusal.codes.length} varyant: ${refusal.reason}`, { hint: refusalHint(refusal.reason), items: refusal.codes, itemsLabel: 'Varyantları' }))
    } else {
      const reasons = shortReasons(bad.map(member => member.outcome.reason?.trim() || 'nedeni kaydedilmedi'))
      rows.push(withReason(badText, reasons, { hint: reported?.note, items: names, itemsLabel: 'Renkleri' }))
    }
  }
  for (const member of other) rows.push(lineRow(member.job.platformName, member.outcome.line))
  return rows
}

/** The followed jobs' outcomes as one block per marketplace. */
export function jobOutcomeReport(outcomes: readonly JobOutcome[], jobs: readonly FollowedJob[]): ToastReport {
  const byPlatform = new Map<string, Array<{ job: FollowedJob; outcome: JobOutcome }>>()
  jobs.forEach((job, index) => {
    const outcome = outcomes[index]
    if (!outcome) return
    byPlatform.set(job.platformName, [...(byPlatform.get(job.platformName) ?? []), { job, outcome }])
  })
  const blocks = [...byPlatform].map(([name, members]) => {
    const rows: ToastReportRow[] = []
    const cardGroups = new Map<boolean, Array<{ job: FollowedJob; outcome: JobOutcome }>>()
    for (const member of members) {
      if (member.job.card === undefined) { rows.push(lineRow(name, member.outcome.line)); continue }
      const kind = Boolean(member.job.update)
      cardGroups.set(kind, [...(cardGroups.get(kind) ?? []), member])
    }
    for (const group of cardGroups.values()) rows.unshift(...cardRows(group))
    const seen = new Set<string>()
    const unique = rows.filter(next => { const key = `${next.text}\n${next.hint ?? ''}`; if (seen.has(key)) return false; seen.add(key); return true })
    return { name, status: statusOf(members.map(member => member.outcome)), rows: unique }
  })
  return { notes: [], blocks }
}
