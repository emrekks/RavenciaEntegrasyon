import { failedWithHttpAnswer, resendLeftOpen } from '../../shared/idempotency'

/** The end of "… kararı" for a decision the server follows itself (it reads the marketplace and updates the panel). */
export const decisionVerifying = ' doğrulanıyor'

/**
 * How a failed return decision reads when nobody knows yet whether the marketplace took it: the words after "… kararı", or null
 * for a refusal ("iletilemedi"). A 5xx with the marketplace's or the panel's own code was not applied (ReturnDecisionService); no
 * answer, a bare proxy answer, INTERNAL_ERROR, the server's own time limit, a request still running and an earlier decision still
 * without a result leave it open.
 */
export function openDecisionEnding(reason: unknown): string | null {
  const { status, code = '' } = (reason ?? {}) as { status?: number; code?: string }
  if (code === 'EXTERNAL_EFFECT_VERIFYING' || code === 'ACTION_QUEUED') return decisionVerifying
  return !failedWithHttpAnswer(reason) || resendLeftOpen(reason) || (!code && status! >= 500) || ['INTERNAL_ERROR', 'IDEMPOTENCY_IN_PROGRESS', 'IDEMPOTENCY_RESULT_UNKNOWN', 'RETURN_DECISION_IN_PROGRESS', 'INLINE_BUDGET_EXHAUSTED'].includes(code)
    ? 'nın sonucu bilinmiyor' : null
}
