import { useId, useRef, useState, type FormEvent } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { ApiRequestError, hubApi, isSignedOutProblem, type Me } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import type { ChangePasswordRequest } from '../../../shared/api/generated/api-types'
import { queryKeys } from '../../../shared/api/query-keys'
import { Modal } from '../../../shared/components'
import { UiIcon } from '../../../shared/components/UiIcon'
import { refreshPush } from '../../../shared/native-push'
import { dropPushConfirmation } from '../../../shared/native-push-device'
import { offerPasswordToPhone, offerToSavePassword } from '../../../shared/save-password'
import { SettingsNotice, type SettingsNoticeState } from '../SettingsNotifications'
import { SettingsGlyph, SettingsIcon, SettingsPaneHead } from '../settings-ui'

const formId = 'ss-password-form'

// Ayarlar › Güvenlik ve Oturumlar › Parola, for every role: the signed-in person changes their own password.
export function PasswordSection() {
  const [open, setOpen] = useState(false)
  const [notice, setNotice] = useState<SettingsNoticeState | null>(null)
  return <>
    {notice && <SettingsNotice {...notice} />}
    <SettingsPaneHead section="password" />
    <div className="ss-body">
      <div className="ss-auth">
        <span className="ss-tile is-lg"><SettingsIcon name="lock" /></span>
        <div className="ss-auth-main">
          <h3>Hesap Parolası</h3>
          <p className="ss-auth-copy">Değiştirdiğinizde diğer cihazlardaki oturumlarınız kapanır.</p>
        </div>
        <div className="ss-auth-side">
          <button type="button" className="ss-btn is-primary" onClick={() => { setNotice(null); setOpen(true) }}><SettingsIcon name="lock" />Parolayı Değiştir</button>
        </div>
      </div>
    </div>
    {open && <PasswordWindow onClose={() => setOpen(false)}
      onChanged={() => { setOpen(false); setNotice({ kind: 'success', message: 'Parolanız değiştirildi. Diğer cihazlardaki oturumlar kapatıldı.' }) }} />}
  </>
}

/** What can be told without the server; it judges the rest (common words, the person's own name, the kinds of characters). */
function refusedHere(current: string, next: string, confirm: string) {
  if (next !== confirm) return 'Yeni parola ile tekrarı aynı değil.'
  if (next.length < 15 || next.length > 64) return 'Yeni parola 15-64 karakter olmalı.'
  return next === current ? 'Yeni parola geçerli paroladan farklı olmalı.' : ''
}

/** No answer of the panel's came (a dropped connection, a time-out, a gateway's 502): the server may have changed it all the same. */
const outcomeUnknown = (reason: unknown) => !(reason instanceof ApiRequestError) || reason.status === 0 || reason.status >= 500

function changeErrorMessage(reason: unknown) {
  if (!(reason instanceof ApiRequestError) || outcomeUnknown(reason)) return 'Yanıt alınamadı; parolanız değişmiş olabilir. Bağlantınızı kontrol edip yeniden deneyin.'
  // hubApi has opened the sign-in window.
  if (isSignedOutProblem(reason.status, reason.code)) return ''
  return reason.status === 429 ? 'Çok fazla deneme yapıldı. Bir dakika bekleyip yeniden deneyin.' : reason.message
}

/**
 * The server takes every phone of the account off its list with the change: this one is off here at once and is registered
 * again without a question. If that fails it stays off, and the next return to the app tries again (keepPushCurrent).
 */
function renewPhone() {
  dropPushConfirmation()
  refreshPush().catch(() => undefined)
}

function PasswordWindow({ onClose, onChanged }: { onClose: () => void; onChanged: () => void }) {
  const client = useQueryClient()
  const email = client.getQueryData<Me>(queryKeys.me())?.email ?? ''
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  // Read at once, also by a second submit that comes before the buttons are drawn disabled.
  const sending = useRef(false)

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (sending.current) return
    const form = event.currentTarget
    const data = new FormData(form)
    const [current, next, confirm] = ['current', 'next', 'confirm'].map(name => String(data.get(name)))
    const refusal = refusedHere(current, next, confirm)
    setError(refusal)
    if (refusal) return
    sending.current = true
    setBusy(true)
    let state: string
    try {
      const body: ChangePasswordRequest = { currentPassword: current, newPassword: next }
      state = (await hubApi<ApiAnswer<'postAuthChangePassword'>>('/auth/change-password', { method: 'POST', body: JSON.stringify(body) })).state
    } catch (reason) {
      setError(changeErrorMessage(reason))
      // A phone the server still has is simply accepted again. After a change whose new cookie was lost the session has ended:
      // the phone stays off and hubApi opens the sign-in window, as any next request would.
      if (outcomeUnknown(reason)) renewPhone()
      setBusy(false)
      sending.current = false
      return
    }
    offerToSavePassword(form)
    offerPasswordToPhone(email, next, { changed: true })
    // While the second factor is still asked the phone would be refused; the workspace registers it as it opens again.
    if (state === 'ACTIVE') renewPhone()
    else dropPushConfirmation()
    onChanged()
    // MFA_CHALLENGE: this read brings the second-factor screen. The sessions come after it: that state may not read them.
    await client.invalidateQueries({ queryKey: queryKeys.me() })
    await client.invalidateQueries({ queryKey: queryKeys.sessions() })
  }

  return <Modal open title="Parolayı Değiştir" className="ss-modal is-sm" keepOpenOnOutsideClick onClose={() => { if (!busy) onClose() }} footer={<>
    <button type="button" className="ss-btn" disabled={busy} onClick={onClose}>Vazgeç</button>
    <button type="submit" form={formId} className="ss-btn is-primary" disabled={busy}>{busy ? 'Değiştiriliyor…' : 'Parolayı Değiştir'}</button>
  </>}>
    <form id={formId} className="ss-stack" onSubmit={event => void submit(event)}>
      {/* Out of sight, for password managers: which saved account the new password belongs to. */}
      <input className="ss-pw-user" name="username" type="text" autoComplete="username" value={email} readOnly tabIndex={-1} aria-hidden="true" />
      <PasswordField name="current" label="Geçerli Parola" autoComplete="current-password" readOnly={busy} first />
      <PasswordField name="next" label="Yeni Parola" autoComplete="new-password" readOnly={busy} hint="15-64 karakter; büyük ve küçük harf, rakam, simge." />
      <PasswordField name="confirm" label="Yeni Parola (Tekrar)" autoComplete="new-password" readOnly={busy} />
      {error && <span className="ss-ferr" role="alert"><SettingsGlyph state="bad" />{error}</span>}
    </form>
  </Modal>
}

/** readOnly while the answer is awaited, not disabled: the form is read once more then, for the password manager. */
function PasswordField({ name, label, autoComplete, readOnly, hint, first }: { name: string; label: string; autoComplete: string; readOnly: boolean; hint?: string; first?: boolean }) {
  const id = useId()
  const [shown, setShown] = useState(false)
  return <div className="ss-fld">
    <label className="ss-fld-cap" htmlFor={id}>{label}</label>
    <div className="ss-pw">
      <input id={id} className="ss-in" name={name} type={shown ? 'text' : 'password'} autoComplete={autoComplete} required readOnly={readOnly}
        data-autofocus={first || undefined} aria-describedby={hint ? `${id}-hint` : undefined} />
      <button type="button" aria-label={`${label.replace('Parola', 'Parolayı')} ${shown ? 'Gizle' : 'Göster'}`} onClick={() => setShown(value => !value)}><UiIcon name={shown ? 'eye' : 'eyeOff'} size={18} /></button>
    </div>
    {hint && <p id={`${id}-hint`} className="ss-help">{hint}</p>}
  </div>
}
