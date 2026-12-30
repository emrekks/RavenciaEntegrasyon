import { useState, type FormEvent } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { api, ApiRequestError, type Me } from '../shared/api'
import type { ApiAnswer } from '../shared/api/api-answer'
import { queryKeys } from '../shared/api/query-keys'
import { focusOnMount } from '../shared/focus'
import { readStoredItem } from '../shared/local-storage'
import { offerSignInPassword } from '../shared/save-password'
import { signOut } from '../shared/sign-out'
import { leaveForAnotherAccount, resumeQuerySnapshot } from '../shared/query-snapshot'
import { RrModal } from '../shared/ui/rr-modal'
import { noWorkspaceMessage } from './no-workspace'
import { SignInError } from './SignInError'
import './session-expired.css'

// Scan 25 Nov 2026 (D-7): the session ended while the panel was open (idle timeout, revoked elsewhere). The workspace
// stays where it is, behind this window: a half-filled form, an open editor and the lists keep what they hold in memory.
// Signing in again here, as the same person in the same workspace, closes the window and the screens read their data
// again; nothing that failed is sent again by itself (the person presses Kaydet once more). Another account signing in
// gets a fresh page, never this one's data. The password is sent once to the server and kept nowhere; in the
// iOS app iOS may ask to save it, as after any sign-in.
type SessionResumeResult = 'resumed' | 'other-account'

function sessionResumeResult(before: Pick<Me, 'id' | 'tenantId'>, after: Pick<Me, 'id' | 'tenantId'>): SessionResumeResult {
  return before.id === after.id && before.tenantId === after.tenantId ? 'resumed' : 'other-account'
}

function signInErrorMessage(reason: unknown, step: 'password' | 'code', recovery: boolean) {
  if (reason instanceof ApiRequestError && reason.code === 'MFA_ATTEMPTS_EXCEEDED') return 'Çok fazla hatalı kod girildi; güvenliğiniz için oturum kapatıldı. Parolanızla yeniden deneyin.'
  if (reason instanceof ApiRequestError && reason.status === 429) return 'Çok fazla deneme yapıldı. Bir dakika bekleyip yeniden deneyin.'
  if (reason instanceof ApiRequestError && reason.status === 401 && step === 'password') return 'Parola hatalı. Art arda başarısız denemelerde bu ağdan giriş bir süre engellenir.'
  if (reason instanceof ApiRequestError && reason.status === 401) return recovery ? 'Kurtarma kodu geçersiz ya da daha önce kullanılmış.' : 'Doğrulama kodu geçersiz veya süresi dolmuş.'
  if (reason instanceof ApiRequestError && reason.code === 'MFA_SECRET_MISSING') return reason.message
  if (reason instanceof ApiRequestError && reason.code === 'TENANT_NOT_AVAILABLE') return noWorkspaceMessage
  if (reason instanceof ApiRequestError && reason.status === 400) return 'Güvenlik doğrulaması tamamlanamadı. Yeniden deneyin.'
  return 'Giriş servisine ulaşılamadı. Bağlantınızı kontrol edip yeniden deneyin.'
}

// elsewhere: the session did not end, another tab of this browser signed in as someone else or into another workspace. Nothing of this
// page can be saved there; signing in again as this person takes the browser back, the other button opens the account that is signed in.
export function SessionExpiredDialog({ me, elsewhere = false, onResumed }: { me: Me; elsewhere?: boolean; onResumed: () => void }) {
  const client = useQueryClient()
  const [step, setStep] = useState<'password' | 'code'>('password')
  // The phone is not always at hand: a recovery code opens the session here too, as on the sign-in screen (39-5).
  const [recovery, setRecovery] = useState(false)
  const [error, setError] = useState('')
  const [busy, setBusy] = useState(false)
  const [leaving, setLeaving] = useState(false)

  async function finish() {
    const current = await api<Me>('/me')
    if (current.state === 'MFA_CHALLENGE') { setStep('code'); return }
    if (current.state !== 'ACTIVE' || sessionResumeResult(me, current) === 'other-account') {
      // Another account or a further sign-in step: a fresh page, so nothing of this workspace is shown to it.
      leaveForAnotherAccount()
      return
    }
    // An older question still on its way may name the account that was open before.
    await client.cancelQueries({ queryKey: queryKeys.me() })
    client.setQueryData(queryKeys.me(), current)
    // The reload snapshot is written again for this session (it stopped when the session ended).
    resumeQuerySnapshot(client, current.tenantId, current.id)
    onResumed()
    // The screens read what the server holds again; a write that failed is not sent again by itself.
    void client.invalidateQueries({ predicate: query => query.queryKey[0] !== 'me', refetchType: 'active' })
  }

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    const data = new FormData(event.currentTarget)
    setBusy(true); setError('')
    try {
      if (step === 'password') {
        const answer = await api<ApiAnswer<'postAuthLogin'>>('/login', { method: 'POST', body: JSON.stringify({ email: me.email, password: data.get('password'), tenantId: me.tenantId, rememberMe: readStoredItem('ravencia.rememberMe') !== '0' }) })
        offerSignInPassword(answer, me.email, String(data.get('password')))
      } else {
        await api('/mfa/challenge', { method: 'POST', body: JSON.stringify({ code: recovery ? null : data.get('code'), recoveryCode: recovery ? data.get('code') : null }) })
      }
      await finish()
    } catch (reason) {
      if (reason instanceof ApiRequestError && reason.code === 'MFA_ATTEMPTS_EXCEEDED') setStep('password')
      setError(signInErrorMessage(reason, step, recovery))
    } finally { setBusy(false) }
  }

  async function leave() {
    setLeaving(true)
    if (elsewhere) leaveForAnotherAccount()
    else await signOut()
    // With an unsaved form behind the window the browser asks before it leaves: after "stay" the buttons work again.
    window.setTimeout(() => setLeaving(false), 2_000)
  }

  return <RrModal title={elsewhere ? 'Başka Hesap Açıldı' : 'Oturum Doldu'} crumb="Güvenli Erişim" size="sm" locked closeButton={false}
    role="alertdialog" modalClass="rv-session-expired" describedBy="session-expired-text" onClose={() => undefined}
    foot={
      <>
        <span className="rr-note" />
        <button type="button" className="rr-btn" disabled={busy || leaving} onClick={() => void leave()}>{elsewhere ? 'Açık Hesaba Geç' : leaving ? 'Çıkılıyor…' : 'Çıkış Yap'}</button>
        <button type="submit" form="session-expired-form" className="rr-btn rr-primary" disabled={busy || leaving}>{busy ? 'Doğrulanıyor…' : step === 'password' ? 'Giriş Yap' : 'Doğrula'}</button>
      </>
    }>
    <form id="session-expired-form" className="rv-session-expired-form" onSubmit={event => void submit(event)}>
      {elsewhere ? <p id="session-expired-text">Bu tarayıcıda başka bir hesapla ya da firmayla giriş yapıldı; bu sayfada artık kayıt yapılamaz.
        Bu hesapla devam etmek için yeniden giriş yapın: kaydedilmemiş bilgileriniz bu pencerenin arkasında duruyor.</p>
        : <p id="session-expired-text">Oturum doldu, yeniden giriş yapın. Açık sayfanız ve kaydedilmemiş bilgileriniz bu pencerenin arkasında duruyor; giriş yapınca kaldığınız yerden devam edersiniz.</p>}
      <label className="rr-fld"><small>E-Posta</small><input className="rr-in" type="email" name="email" value={me.email} readOnly autoComplete="username" /></label>
      {step === 'password'
        ? <label className="rr-fld"><small>Parola</small><input key="password" className="rr-in" type="password" name="password" required autoComplete="current-password" ref={focusOnMount} /></label>
        : <>
          <label className="rr-fld">
            <small>{recovery ? 'Kurtarma Kodu' : '6 Haneli Doğrulama Kodu'}</small>
            {recovery
              ? <input key="recovery" className="rr-in" name="code" required autoComplete="off" ref={focusOnMount} />
              : <input key="code" className="rr-in" name="code" inputMode="numeric" pattern="[0-9]{6}" minLength={6} maxLength={6} required autoComplete="one-time-code" ref={focusOnMount} />}
          </label>
          <button type="button" className="rr-btn" disabled={busy} onClick={() => { setRecovery(!recovery); setError('') }}>{recovery ? 'Doğrulama Kodu Gir' : 'Kurtarma Kodu Gir'}</button>
        </>}
      {error && <em className="rr-err" role="alert"><SignInError text={error} /></em>}
    </form>
  </RrModal>
}
