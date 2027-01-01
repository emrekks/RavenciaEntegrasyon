import { useEffect, useRef } from 'react'
import { useLocation, useNavigate } from 'react-router'
import { useQueryClient } from '@tanstack/react-query'
import { hubApi } from '../../shared/api'
import { LoadingState } from '../../shared/components'
import { clearFirstRun, firstRunPending, readGoogleCallback, type OffsiteBackupView } from './offsite-backup'
import { queryKeys } from '../../shared/api/query-keys'
import { messageOf } from '../../shared/message-of'

// Google sends the person back here (the redirect URI registered in the owner's OAuth client) after "Google ile Bağlan".
// The code and state go to the server with this session and its CSRF token, which checks that the state is the one this
// user started, unexpired and unused; then Admin Paneli › Sunucu › Yedek opens with the outcome. The code never stays in the address bar.
export function GoogleDriveCallbackPage() {
  const location = useLocation()
  const navigate = useNavigate()
  const client = useQueryClient()
  const sent = useRef(false)
  useEffect(() => {
    if (sent.current) return
    sent.current = true
    const { code, state, error } = readGoogleCallback(location.search)
    const done = (kind: 'success' | 'error', message: string) => { navigate('/admin/sunucu?bolum=yedek', { replace: true, state: { offsiteNotice: { kind, message } } }) }
    hubApi<OffsiteBackupView>('/settings/offsite-backup/google/complete', { method: 'POST', body: JSON.stringify({ code, state, error }) })
      .then(view => {
        client.setQueryData(queryKeys.offsiteBackup(), view)
        const account = view.account ? `: ${view.account}` : ''
        // The one-button setup asked for the first copy before leaving; it starts now, the same way as "Şimdi Gönder".
        if (!firstRunPending()) return done('success', `Google Drive bağlandı${account}. “Bağlantıyı Test Et” ile deneyebilirsiniz.`)
        return hubApi('/settings/offsite-backup/run', { method: 'POST' })
          .then(() => done('success', `Google Drive bağlandı${account}. İlk yedek gönderiliyor; durum burada güncellenir.`))
          .catch(() => { clearFirstRun(); done('success', `Google Drive bağlandı${account}. İlk yedek başlatılamadı; “Şimdi Gönder”e basın.`) })
      })
      // A refused or failed connection starts no first copy: the flag goes, so a later plain connect does not send one.
      .catch((reason: unknown) => { clearFirstRun(); done('error', messageOf(reason, 'Google Drive bağlanamadı.')) })
  }, [client, location.search, navigate])
  return <section className="content"><LoadingState>Google Drive bağlanıyor…</LoadingState></section>
}
