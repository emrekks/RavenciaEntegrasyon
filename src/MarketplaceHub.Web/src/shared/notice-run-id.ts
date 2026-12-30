// On its own: the bell's rows ask only this, and the records' own words (run-results.ts) come with the opened notice.
import { backgroundRunPrefix } from './notifications'

/** The run a "background-run:{id}" notice ends, by the notice's key; null: another notice. */
export function noticeRunId(noticeKey: string): string | null {
  const id = noticeKey.startsWith(backgroundRunPrefix) ? noticeKey.slice(backgroundRunPrefix.length) : ''
  return /^[0-9a-z-]{8,40}$/iu.test(id) ? id : null
}
