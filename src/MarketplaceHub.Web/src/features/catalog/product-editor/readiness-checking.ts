import type { QueryClient, QueryKey } from '@tanstack/react-query'

type Answer = { isPending: boolean; isPlaceholderData: boolean; isError: boolean; fetchStatus: string }

/**
 * Whether a readiness answer may not be chosen or sent by yet. The rule of the publish window (use-send-check.tsx): Yayınla goes only by
 * an answer to exactly the question on screen, about the saved state as this panel last wrote it. So it waits when there is no answer,
 * when the one shown answered another question (placeholder data), when it was marked out of date (every save that can change it does
 * that) and while a failed read is tried again. It does not wait for a background read of the same question while the answer stands: that
 * read is asked because the answer is some seconds old, not because anything was saved, and closing Yayınla for its moment lost the
 * press that fell on it. What another session changed meanwhile neither answer knows; the send checks again.
 */
export function answerAwaited(client: QueryClient, queryKey: QueryKey, query: Answer) {
  if (query.isPending || query.isPlaceholderData) return true
  return query.fetchStatus !== 'idle' && (query.isError || client.getQueryState(queryKey)?.isInvalidated === true)
}

/** An answer is awaited and its request waits for the internet connection (react-query's paused fetch): it is not running. */
export const waitsForConnection = (awaited: boolean, query: Pick<Answer, 'fetchStatus'>) => awaited && query.fetchStatus === 'paused'

// What Yayınla waits for on a store: its check runs, or cannot run without a connection.
export type CheckingState = 'checking' | 'offline'

/** Why Yayınla waits for the chosen stores, in words; null when it does not. `short`: for the phone's bar. */
export function checkingReason(states: readonly (CheckingState | undefined)[]) {
  if (states.includes('offline')) return { text: 'İnternet bağlantısı yok; bağlantı gelince yayın kontrolü kendiliğinden sürer.', short: 'Bağlantı Yok, Kontrol Bekliyor' }
  return states.includes('checking') ? { text: 'Seçilen platformların yayın kontrolü sürüyor.', short: 'Yayın Kontrolü Sürüyor' } : null
}

/** What a submit that comes while a chosen store is still being checked answers; null when none is. */
export function submitHeld(states: readonly (CheckingState | undefined)[]) {
  const waiting = checkingReason(states)
  return waiting && `${waiting.text} Bir şey kaydedilmedi ve gönderilmedi; kontrol bitince Yayınla'ya yeniden basın.`
}
