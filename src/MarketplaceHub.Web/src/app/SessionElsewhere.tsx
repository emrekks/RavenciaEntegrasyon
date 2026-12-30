import { useEffect, useEffectEvent, useRef, useState } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { api, ApiRequestError, backgroundPollHeaders, type Me } from '../shared/api'
import { leaveForAnotherAccount } from '../shared/query-snapshot'
import { endSupport } from '../shared/support-leave'
import { onSessionChange, supportEndedCode } from '../shared/support-view'
import type { RrModal } from '../shared/ui/rr-modal'
import { resumeSession } from './resume-session'

// This page waits because another tab changed who the browser is signed in as. It asks now and then who that is, and goes on by itself, with
// what was typed into it, once the browser is back in this page's account. opened, a name: the administrator opened that firm's panel
// (support view), so there is nothing to sign in to and this window stands in place of Başka Hesap Açıldı. Window: as in
// SessionExpiredDialog.
const lookEveryMs = 10_000

export function SessionElsewhere({ Window, me, opened, onOpened, onResumed }: { Window: typeof RrModal; me: Me; opened: boolean | string; onOpened: (opened: string | true) => void; onResumed: () => void }) {
  const client = useQueryClient()
  const [leaving, setLeaving] = useState(false)
  const supportEndAsked = useRef(false)
  // Sent as a background poll: a page that waits keeps nobody's session alive. The first look only names the firm; a page the server has
  // just refused goes on at a later one.
  const look = useEffectEvent(async (first: boolean) => {
    try {
      const current = await api<Me>('/me', { headers: backgroundPollHeaders })
      if (current.id !== me.id || current.tenantId !== me.tenantId) onOpened(current.support?.tenantName ?? true)
      else if (!first && current.state === 'ACTIVE') await resumeSession(client, current, onResumed)
    } catch (reason) {
      // The firm's panel was closed without the way back: his own session is asked for once.
      if (!(reason instanceof ApiRequestError) || reason.code !== supportEndedCode || supportEndAsked.current) return
      supportEndAsked.current = true
      if (await endSupport().catch(() => false)) await look(false)
    }
  })
  useEffect(() => {
    void look(true)
    const again = () => { if (document.visibilityState === 'visible') void look(false) }
    const timer = window.setInterval(again, lookEveryMs)
    const stop = onSessionChange(() => void look(false))
    window.addEventListener('focus', again)
    document.addEventListener('visibilitychange', again)
    return () => { window.clearInterval(timer); stop(); window.removeEventListener('focus', again); document.removeEventListener('visibilitychange', again) }
  }, [])

  function leave() {
    setLeaving(true)
    leaveForAnotherAccount()
    // With an unsaved form behind the window the browser asks before it leaves: after "stay" the button works again.
    window.setTimeout(() => setLeaving(false), 2_000)
  }
  if (typeof opened !== 'string') return null
  return <Window title={`${opened} Paneli Açık`} crumb="Admin Paneli" size="sm" locked closeButton={false} role="alertdialog" modalClass="rv-session-expired" describedBy="session-elsewhere-text" onClose={() => undefined}
    foot={<><span className="rr-note" /><button type="button" className="rr-btn rr-primary" disabled={leaving} onClick={leave}>Yenile</button></>}>
    <div className="rv-session-expired-form"><p id="session-elsewhere-text">Bu tarayıcıda {opened} firmasının paneli açık. Kendi panelin, firmanın panelinden dönünce burada devam eder.</p>
      <p>Yenile, firmanın panelini bu sekmede de açar.</p></div>
  </Window>
}
