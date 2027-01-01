import { useState, type FormEvent } from 'react'
import { useMutation } from '@tanstack/react-query'
import { ApiRequestError, hubApi } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { newIdempotencyKey } from '../../../shared/idempotency'
import { failureNotice, notificationError, notificationPlatformName } from '../../../shared/notifications'
import { platformDisplayName } from '../../../shared/platform-names'
import type { Connection, IntegrationFeedback } from '../shared'
import { connectionCreatedFeedback } from './connection-opening'
import { credentialRequestBody, credentialSavedUnverifiedCode, credentialSaveFailureTitle, credentialSaveFeedback } from './integration-helpers'

interface CredentialSave { form: HTMLFormElement; platformCode: string; version: number; opensItself: boolean }

// Saving credentials has its own pending state (the test and other actions keep theirs). The save bumps the connection's version, so both the
// card list and this connection are re-read; otherwise the next change on the card would send the old version and get 412 (W10). The secret
// fields are cleared once the server took them. The server checks the new keys with the connection test in the same request: an active store
// stays active, a new one is opened (owner, 31 Dec 2026), so no Test Et or Aktifleştir step after it. Keys the marketplace refused or could
// not check are not saved over working ones; the marketplace's answer is shown. When nothing worked before they are kept, not active.
export function useCredentialSave(id: string, connection: Connection | undefined, reload: () => Promise<unknown>, setFeedback: (feedback: IntegrationFeedback) => void,
  ask: (go: () => void) => void) {
  // The boxes the refused save points at, over those of the connection's last test (ConnectionView.check).
  const [refusedFields, setRefusedFields] = useState<string[] | null>(null)
  const saveCredential = useMutation({
    mutationFn: (request: CredentialSave) => hubApi<ApiAnswer<'putConnectionsByIdCredential'>>(`/connections/${id}/credential`, {
      method: 'PUT',
      headers: { 'Idempotency-Key': newIdempotencyKey(), 'If-Match': `"v${request.version}"` },
      body: JSON.stringify(credentialRequestBody(request.platformCode, new FormData(request.form)))
    }),
    onSuccess: async (saved, request) => {
      request.form.reset()
      setRefusedFields(null)
      setFeedback(request.opensItself && saved.status === 'ACTIVE'
        ? connectionCreatedFeedback(platformDisplayName(request.platformCode), { ...saved, check: null })
        : credentialSaveFeedback(notificationPlatformName(request.platformCode) ?? 'Pazaryeri', saved?.status, saved?.opensItself))
      await reload()
    },
    onError: async (reason, request) => {
      const failure = notificationError(reason, 'Kimlik bilgisi kaydedilemedi.')
      const keptUnverified = failure.code === credentialSavedUnverifiedCode
      setRefusedFields(reason instanceof ApiRequestError && reason.fieldErrors ? Object.keys(reason.fieldErrors) : null)
      if (keptUnverified) request.form.reset()
      const notice = failureNotice(reason, 'Kimlik bilgisi kaydedilemedi.')
      setFeedback({ ...notice, title: credentialSaveFailureTitle(failure.code) ?? notice.title })
      if (keptUnverified) await reload()
    }
  })
  function submitCredential(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (!connection || saveCredential.isPending) return
    const form = event.currentTarget
    ask(() => saveCredential.mutate({ form, platformCode: connection.platformCode, version: connection.version, opensItself: connection.opensItself }))
  }
  return { saveCredential, refusedFields, submitCredential }
}
