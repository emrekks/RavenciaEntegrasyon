import { useCallback, useEffect, useRef, useState, type FormEvent, type ReactNode } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { hubApi } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { queryKeys } from '../../../shared/api/query-keys'
import { Modal } from '../../../shared/components'
import { PasswordOwnerField, reauthBody } from '../../../shared/reauth'
import type { SettingsNoticeState } from '../SettingsNotifications'
import { mfaErrorMessage, outcomeUnknown, SettingsCallout, SettingsError, SettingsGlyph, SettingsIcon } from '../settings-ui'

type MfaSetup = ApiAnswer<'postAuthMfaSetup'>
/** What the window is open for: the first set-up, another app in place of the current one, new recovery codes alone, or no second factor. */
export type Purpose = 'setup' | 'replace' | 'renew' | 'off'
type Step = 'password' | 'verify' | 'recovery'

const steps: Array<{ key: Step; label: string; hint: string }> = [
  { key: 'password', label: 'Parola', hint: 'Hesabı doğrula' },
  { key: 'verify', label: 'QR Kod', hint: 'Uygulamaya ekle' },
  { key: 'recovery', label: 'Kurtarma Kodları', hint: 'Güvenle sakla' }
]
const setupLost = 'Güvenli kurulum başlatılamadı.'
/** first and confirm: the button of the password step and of the code step; lost: what is said when no answer to the password step came. */
const words: Record<Purpose, { title: string; size: string; first: string; lost: string; confirm?: string; done?: string; note?: ReactNode }> = {
  setup: { title: 'Authenticator Kurulumu', size: 'is-lg ss-mfa', first: 'Devam Et', confirm: 'Etkinleştir', lost: setupLost },
  replace: {
    title: 'Authenticator’ı Değiştir', size: 'is-lg ss-mfa', first: 'Devam Et', confirm: 'Değiştir', lost: setupLost,
    done: 'Authenticator değiştirildi. Diğer cihazlardaki oturumlar kapatıldı.',
    note: 'Yeni uygulamanın kodu doğrulanana kadar bugünkü Authenticator geçerli kalır. Sonra diğer oturumlarınız kapanır, eski kurtarma kodları geçersiz olur.'
  },
  renew: {
    title: 'Kurtarma Kodlarını Yenile', size: 'is-md ss-mfa', first: 'Kodları Yenile', done: 'Kurtarma kodları yenilendi.',
    lost: 'Yanıt alınamadı; kodlarınız yenilenmiş olabilir. Bağlantınızı kontrol edip yeniden yenileyin.',
    note: 'Eski kurtarma kodlarınızın hepsi geçersiz olur.'
  },
  off: {
    title: 'Authenticator’ı Kapat', size: 'is-sm', first: 'Authenticator’ı Kapat', done: 'İki adımlı doğrulama kapatıldı. Diğer cihazlardaki oturumlar kapatıldı.',
    lost: 'Yanıt alınamadı; doğrulama kapanmış olabilir. Sayfayı yenileyip kontrol edin.',
    note: <><b>Girişte yalnız parolanız sorulur.</b> Kurtarma kodları geçersiz olur, diğer oturumlarınız kapanır; o oturumlardan kayıtlı telefonlara bildirim gitmez.</>
  }
}
const confirmLost = 'Yanıt alınamadı; yeni Authenticator etkinleşmiş olabilir. Sayfayı yenileyin; etkinse kurtarma kodlarını yenileyin.'
const hints: Record<Step, string> = {
  password: 'Önce hesabın size ait olduğunu doğrulayın. Parolanız yalnız bu işlem için doğrulanır; kaydedilmez.',
  verify: 'QR kodu Google Authenticator, Microsoft Authenticator veya uyumlu uygulamanızla tarayın ve üretilen 6 haneli kodu girin.',
  recovery: 'Kurtarma kodlarını şimdi güvenli bir yerde saklayın.'
}
const post = <T,>(path: string, body: object) => hubApi<T>(`/auth/${path}`, { method: 'POST', body: JSON.stringify(body) })

/** The password, and with an authenticator on a code, as the request takes them; a code works once, so its box is emptied. */
function takeProof(form: HTMLFormElement) {
  const data = new FormData(form)
  const body = reauthBody(String(data.get('password')), String(data.get('factor') ?? ''))
  const factor = form.querySelector<HTMLInputElement>('input[name="factor"]')
  if (factor) factor.value = ''
  return body
}

/** The windows of Ayarlar › Authenticator (AuthenticatorSection), downloaded when one is opened. */
export function AuthenticatorWindow({ purpose, onNotice, onClose }: { purpose: Purpose; onNotice: (notice: SettingsNoticeState) => void; onClose: () => void }) {
  const client = useQueryClient()
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const [step, setStep] = useState<Step>('password')
  const [setup, setSetup] = useState<MfaSetup | null>(null)
  const [recoveryCodes, setRecoveryCodes] = useState<string[]>([])
  const [otp, setOtp] = useState<string[]>([])
  // Read at once, also by a second submit that comes before the buttons are drawn disabled.
  const sending = useRef(false)
  const text = words[purpose]
  const off = purpose === 'off'
  const shownSteps = purpose === 'renew' ? steps.filter(item => item.key !== 'verify') : steps
  const index = shownSteps.findIndex(item => item.key === step)

  // The account's state on this page and the list of sessions the server has just ended, and in the reminder strip (me). After a change it is
  // read only when the window goes: a read that fails, or draws the page anew, must not take the codes off the screen. After a lost answer this
  // page's part is read at once, me only as the window goes too: its failure takes the place of the whole panel, and of what is said here.
  const changed = useRef(false)
  const refresh = useCallback(() => [queryKeys.security(), queryKeys.sessions()].forEach(queryKey => void client.invalidateQueries({ queryKey })), [client])
  useEffect(() => () => {
    if (!changed.current) return
    refresh()
    void client.invalidateQueries({ queryKey: queryKeys.me() })
  }, [client, refresh])

  function showCodes(answer: { recoveryCodes: string[] }) { changed.current = true; setRecoveryCodes(answer.recoveryCodes); setStep('recovery') }
  function finish() {
    if (text.done) onNotice({ kind: 'success', message: text.done })
    onClose()
  }
  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (sending.current) return
    const verifying = step === 'verify'
    const code = otp.join('')
    if (verifying && !/^[0-9]{6}$/.test(code)) { setError('6 haneli doğrulama kodunu girin.'); return }
    const body = verifying ? { code } : takeProof(event.currentTarget)
    sending.current = true
    setBusy(true); setError('')
    try {
      if (verifying) showCodes(await post<ApiAnswer<'postAuthMfaConfirm'>>('mfa/confirm', body))
      else if (purpose === 'renew') showCodes(await post<ApiAnswer<'postAuthRecoveryCodesRegenerate'>>('recovery-codes/regenerate', body))
      else if (off) { await post('mfa/disable', body); changed.current = true; finish() }
      else { setSetup(await post<MfaSetup>('mfa/setup', body)); setOtp(Array<string>(6).fill('')); setStep('verify') }
    } catch (reason) {
      const lost = verifying ? confirmLost : text.lost
      if (outcomeUnknown(reason)) { setError(lost); changed.current = true; refresh() } else setError(mfaErrorMessage(reason, lost))
    } finally { sending.current = false; setBusy(false) }
  }
  // The recovery codes are shown once: Escape or a click outside does not close this step, only "Kodları Sakladım".
  function close() {
    if (busy) return
    if (step === 'recovery') setError('Kurtarma kodlarını sakladıktan sonra “Kodları Sakladım” ile kapatın; bu kodlar yeniden gösterilmez.')
    else onClose()
  }
  async function copy() {
    try {
      await navigator.clipboard.writeText(recoveryCodes.join('\n'))
      onNotice({ kind: 'success', message: 'Kurtarma kodları panoya kopyalandı.' })
    } catch { onNotice({ kind: 'error', message: 'Kurtarma kodları kopyalanamadı; kodları elle not alın.' }) }
  }

  const button = (label: ReactNode, onClick: () => void, look = '') => <button type="button" className={`ss-btn${look}`} disabled={busy} onClick={onClick}>{label}</button>
  const send = (label: ReactNode) => <button type="submit" form="ss-mfa-form" className={`ss-btn ${off ? 'is-danger is-solid' : 'is-primary'}`} disabled={busy}>{label}</button>
  const note = !off && <span className="ss-modal-note">Adım {index + 1} / {shownSteps.length}</span>
  const problem = <SettingsError>{error}</SettingsError>
  const form = (className: string, children: ReactNode) => <form key={step} id="ss-mfa-form" className={className} onSubmit={event => void submit(event)}>{children}</form>
  const [pane, footer] = step === 'password' ? [
    form('ss-stack', <>
      {text.note && <SettingsCallout icon={off ? 'alert' : 'info'} tone={off && 'warn'}>{text.note}</SettingsCallout>}
      <PasswordOwnerField />
      <label className="ss-fld"><small>Mevcut Parola</small>
        <input className="ss-in" name="password" type="password" autoComplete="current-password" required readOnly={busy} data-autofocus placeholder="••••••••" /></label>
      {purpose !== 'setup' && <label className="ss-fld"><small>Doğrulama Kodu</small>
        <input className="ss-in" name="factor" inputMode="text" autoComplete="one-time-code" required readOnly={busy} maxLength={20} placeholder="123456 ya da kurtarma kodu" /></label>}
      {off && problem}
    </>),
    <>{note}{button('Vazgeç', onClose)}{send(!busy ? text.first : off ? 'Kapatılıyor…' : 'Doğrulanıyor…')}</>
  ] : step === 'verify' ? [
    form('ss-qrrow', <>
      <div className="ss-qr"><img src={`data:image/svg+xml;utf8,${encodeURIComponent(setup?.qrSvg ?? '')}`} alt="Authenticator QR kodu" /></div>
      <div className="ss-qr-copy"><details className="ss-man"><summary>Kurulum Anahtarını Elle Göster</summary><code>{setup?.secret}</code></details>
        <div className="ss-fld"><small>6 Haneli Doğrulama Kodu</small><OtpInput digits={otp} onChange={setOtp} /></div></div>
    </>),
    <>{note}{button(<><SettingsIcon name="back" />Geri</>, () => { setError(''); setStep('password') })}{send(busy ? 'Kontrol Ediliyor…' : text.confirm)}</>
  ] : [
    <><div className="ss-codes">{recoveryCodes.map(code => <code key={code}>{code}</code>)}</div>
      <SettingsCallout tone="warn"><b>Bu kodlar yalnızca bir kez gösterilir.</b> Her kod tek kullanımlıktır; telefonunuza erişemediğinizde giriş için kullanılır.</SettingsCallout></>,
    <>{button(<><SettingsIcon name="copy" />Kopyala</>, () => void copy(), ' is-quiet')}<span className="ss-modal-note" />{button('Kodları Sakladım', finish, ' is-primary')}</>
  ]
  return <Modal open title={text.title} hint={off ? undefined : hints[step]} className={`ss-modal ${text.size}`} onClose={close} footer={footer}>
    {off ? pane : <div className="ss-mfa-split">
      <nav className="ss-mfa-rail" aria-label="Kurulum adımları">{shownSteps.map((item, at) => <div key={item.key} className={`ss-mfa-step${at === index ? ' is-on' : at < index ? ' is-done' : ''}`} aria-current={at === index ? 'step' : undefined}>
        <SettingsGlyph state={at < index ? 'done' : at === index ? 'pending' : 'none'} /><span>{item.label}</span><small>{item.hint}</small></div>)}</nav>
      <div className="ss-mfa-pane">{pane}{problem}</div>
    </div>}
  </Modal>
}

function OtpInput({ digits, onChange }: { digits: string[]; onChange: (digits: string[]) => void }) {
  const refs = useRef<Array<HTMLInputElement | null>>([])
  function fill(start: number, text: string) {
    const clean = text.replace(/\D/g, '').slice(0, digits.length - start)
    const next = [...digits]
    if (!clean) {
      next[start] = ''
      onChange(next)
      return
    }
    clean.split('').forEach((digit, offset) => { next[start + offset] = digit })
    onChange(next)
    refs.current[Math.min(digits.length - 1, start + clean.length)]?.focus()
  }
  return <div className="ss-otp" role="group" aria-label="6 haneli doğrulama kodu">{digits.map((digit, index) => <input key={index} ref={element => { refs.current[index] = element }}
    inputMode="numeric" autoComplete={index === 0 ? 'one-time-code' : 'off'} data-autofocus={index === 0 || undefined} maxLength={6} value={digit} aria-label={`${index + 1}. hane`}
    onChange={event => { const raw = event.target.value; fill(index, raw.length > 1 && digit ? raw.replace(digit, '') : raw) }}
    onKeyDown={event => { if (event.key === 'Backspace' && !digit && index > 0) refs.current[index - 1]?.focus() }}
    onPaste={event => { event.preventDefault(); fill(index, event.clipboardData.getData('text')) }} />)}</div>
}
