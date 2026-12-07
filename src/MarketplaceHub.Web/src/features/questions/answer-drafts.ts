// UX-010: an answer typed under a question is kept per question in this tab's sessionStorage, so going to another page and coming
// back finds it again; sending it (or emptying the box) drops it, and signing out removes it (storage-scope.ts).
import { readSessionItem, writeSessionItem } from '../../shared/local-storage'
import { scopedStorageKey } from '../../shared/storage-scope'

export type AnswerDrafts = Record<string, string>

const baseKey = 'rv-answer-drafts'

export function readAnswerDrafts(): AnswerDrafts {
  try {
    const parsed: unknown = JSON.parse(readSessionItem(scopedStorageKey(baseKey)) ?? '{}')
    if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) return {}
    return Object.fromEntries(Object.entries(parsed).filter((entry): entry is [string, string] => typeof entry[1] === 'string' && entry[1] !== ''))
  } catch { return {} }
}

/** Only the questions that have text are kept. */
export function writeAnswerDrafts(drafts: AnswerDrafts) {
  const kept = Object.fromEntries(Object.entries(drafts).filter(([, text]) => text !== ''))
  writeSessionItem(scopedStorageKey(baseKey), JSON.stringify(kept))
}

/** Whether any question holds an answer that was typed and not sent. */
export const hasUnsentAnswer = (drafts: AnswerDrafts) => Object.values(drafts).some(text => text.trim() !== '')
