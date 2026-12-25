import { useEffect, useRef, useState, type FormEvent } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { hubApi } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { queryKeys } from '../../../shared/api/query-keys'
import { Modal } from '../../../shared/components'
import { reauthBody } from '../../../shared/reauth'
import type { SettingsNoticeState } from '../SettingsNotifications'
import { mfaErrorMessage, outcomeUnknown, SettingsGlyph, SettingsIcon } from '../settings-ui'

// The windows of Ayarlar › Authenticator (AuthenticatorSection), downloaded when one is opened.
type MfaSetup = ApiAnswer<'postAuthMfaSetup'>
/** What the step window is open for: the first set-up, another app in place of the current one, or new recovery codes alone. */
export type Purpose = 'setup' | 'replace' | 'renew'
type Step = 'password' | 'verify' | 'recovery'

const steps: Array<{ key: Step; label: string; hint: string }> = [
  { key: 'password', label: 'Parola', hint: 'Hesabı doğrula' },
  { key: 'verify', label: 'QR Kod', hint: 'Uygulamaya ekle' },
  { key: 'recovery', label: 'Kurtarma Kodları', hint: 'Güvenle sakla' }
]
const words = {
  setup: { title: 'Authenticator Kurulumu', first: 'Devam Et', confirm: 'Etkinleştir', done: '', note: '' },
  replace: {
    title: 'Authenticator’ı Değiştir', first: 'Devam Et', confirm: 'Değiştir', done: 'Authenticator değiştirildi. Diğer cihazlardaki oturumlar kapatıldı.',
    note: 'Yeni uygulamanın kodu doğrulanana kadar bugünkü Authenticator geçerli kalır. Sonra diğer oturumlarınız kapanır, eski kurtarma kodları geçersiz olur.'
  },
  renew: {
    title: 'Kurtarma Kodlarını Yenile', first: 'Kodları Yenile', confirm: '', done: 'Kurtarma kodları yenilendi.',
    note: 'Eski kurtarma kodlarınızın hepsi geçersiz olur.'
  }
}
const hints: Record<Step, string> = {
  password: 'Önce hesabın size ait olduğunu doğrulayın. Parolanız yalnız bu işlem için doğrulanır; kaydedilmez.',
  verify: 'QR kodu Google Authenticator, Microsoft Authenticator veya uyumlu uygulamanızla tarayın ve üretilen 6 haneli kodu girin.',
  recovery: 'Kurtarma kodlarını şimdi güvenli bir yerde saklayın.'
}
const emptyOtp = ['', '', '', '', '', '']

/** One request at a time, read at once also by a second submit that comes before the buttons are drawn disabled. */
function useStep() {
  const client = useQueryClient()
  const sending = useRef(false)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  // The account's state on this page, in the reminder strip (me) and in the list of sessions the server has just ended.
  const refresh = () => Promise.all([queryKeys.security(), queryKeys.me(), queryKeys.sessions()].map(queryKey => client.invalidateQueries({ queryKey })))
  async function run(work: () => Promise<void>, unknown: string) {
    if (sending.current) return
    sending.current = true
    setBusy(true); setError('')
    try { await work() } catch (reason) {
      const lost = outcomeUnknown(reason)
      setError(lost ? unknown : mfaErrorMessage(reason, unknown))
      if (lost) void refresh()
    } finally { sending.current = false; setBusy(false) }
  }
  return { busy, error, setError, run, refresh }
}

/** The password, and with an authenticator on a code, as the request takes them; a code works once, so its box is emptied. */
function takeProof(form: HTMLFormElement) {
  const data = new FormData(form)
  const body = reauthBody(String(data.get('password')), String(data.get('factor') ?? ''))
  const factor = form.querySelector<HTMLInputElement>('input[name="factor"]')
  if (factor) factor.value = ''
  return body
}

function ProofFields({ withCode, busy }: { withCode: boolean; busy: boolean }) {
  return <>
    <label className="ss-fld"><small>Mevcut Parola</small><input className="ss-in" name="password" type="password" autoComplete="current-password" required readOnly={busy} data-autofocus placeholder="••••••••" /></label>
    {withCode && <label className="ss-fld"><small>Doğrulama Kodu</small><input className="ss-in" name="factor" inputMode="text" autoComplete="one-time-code" required readOnly={busy} maxLength={20} placeholder="123456 ya da kurtarma kodu" /></label>}
  </>
}

function StepError({ children }: { children: string }) {
  return children ? <span className="ss-ferr" role="alert"><SettingsGlyph state="bad" />{children}</span> : null
}

export function AuthenticatorWindow({ purpose, onNotice, onClose }: { purpose: Purpose; onNotice: (notice: SettingsNoticeState) => void; onClose: () => void }) {
  const { busy, error, setError, run, refresh } = useStep()
  const [step, setStep] = useState<Step>('password')
  const [setup, setSetup] = useState<MfaSetup | null>(null)
  const [recoveryCodes, setRecoveryCodes] = useState<string[]>([])
  const [otp, setOtp] = useState<string[]>(emptyOtp)
  const text = words[purpose]
  const shownSteps = purpose === 'renew' ? steps.filter(item => item.key !== 'verify') : steps
  const index = shownSteps.findIndex(item => item.key === step)

  // The account is read again only when the window goes: a read that fails, or draws the page anew, must not take the codes off the screen.
  const changed = useRef(false)
  const refreshNow = useRef(refresh)
  useEffect(() => { refreshNow.current = refresh })
  useEffect(() => () => { if (changed.current) void refreshNow.current() }, [])
  function showCodes(codes: string[]) { changed.current = true; setRecoveryCodes(codes); setStep('recovery') }
  function start(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    const form = event.currentTarget
    void run(async () => {
      const body = JSON.stringify(takeProof(form))
      if (purpose === 'renew') return showCodes((await hubApi<ApiAnswer<'postAuthRecoveryCodesRegenerate'>>('/auth/recovery-codes/regenerate', { method: 'POST', body })).recoveryCodes)
      setSetup(await hubApi<MfaSetup>('/auth/mfa/setup', { method: 'POST', body }))
      setOtp(emptyOtp); setStep('verify')
    }, purpose === 'renew' ? 'Yanıt alınamadı; kodlarınız yenilenmiş olabilir. Bağlantınızı kontrol edip yeniden yenileyin.' : 'Güvenli kurulum başlatılamadı.')
  }
  function confirm(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    const code = otp.join('')
    if (!/^[0-9]{6}$/.test(code)) { setError('6 haneli doğrulama kodunu girin.'); return }
    void run(
      async () => showCodes((await hubApi<ApiAnswer<'postAuthMfaConfirm'>>('/auth/mfa/confirm', { method: 'POST', body: JSON.stringify({ code }) })).recoveryCodes),
      'Yanıt alınamadı; yeni Authenticator etkinleşmiş olabilir. Sayfayı yenileyin; etkinse kurtarma kodlarını yenileyin.'
    )
  }
  // The recovery codes are shown once: Escape or a click outside does not close this step, only "Kodları Sakladım".
  function close() {
    if (busy) return
    if (step === 'recovery') setError('Kurtarma kodlarını sakladıktan sonra “Kodları Sakladım” ile kapatın; bu kodlar yeniden gösterilmez.')
    else onClose()
  }
  function saved() {
    if (text.done) onNotice({ kind: 'success', message: text.done })
    onClose()
  }
  async function copy() {
    try {
      await navigator.clipboard.writeText(recoveryCodes.join('\n'))
      onNotice({ kind: 'success', message: 'Kurtarma kodları panoya kopyalandı.' })
    } catch { onNotice({ kind: 'error', message: 'Kurtarma kodları kopyalanamadı; kodları elle not alın.' }) }
  }

  const note = <span className="ss-modal-note">Adım {index + 1} / {shownSteps.length}</span>
  const footer = {
    password: <>{note}<button type="button" className="ss-btn" disabled={busy} onClick={onClose}>Vazgeç</button>
      <button type="submit" form="ss-mfa-password" className="ss-btn is-primary" disabled={busy}>{busy ? 'Doğrulanıyor…' : text.first}</button></>,
    verify: <>{note}<button type="button" className="ss-btn" disabled={busy} onClick={() => { setError(''); setStep('password') }}><SettingsIcon name="back" />Geri</button>
      <button type="submit" form="ss-mfa-verify" className="ss-btn is-primary" disabled={busy}>{busy ? 'Kontrol Ediliyor…' : text.confirm}</button></>,
    recovery: <><button type="button" className="ss-btn is-quiet" onClick={() => void copy()}><SettingsIcon name="copy" />Kopyala</button><span className="ss-modal-note" />
      <button type="button" className="ss-btn is-primary" onClick={saved}>Kodları Sakladım</button></>
  }[step]
  return <Modal open title={text.title} hint={hints[step]} className={`ss-modal ${purpose === 'renew' ? 'is-md' : 'is-lg'} ss-mfa`} onClose={close} footer={footer}>
    <div className="ss-mfa-split">
      <nav className="ss-mfa-rail" aria-label="Kurulum adımları">{shownSteps.map((item, at) => <div key={item.key} className={`ss-mfa-step${at === index ? ' is-on' : at < index ? ' is-done' : ''}`} aria-current={at === index ? 'step' : undefined}>
        <SettingsGlyph state={at < index ? 'done' : at === index ? 'pending' : 'none'} /><span>{item.label}</span><small>{item.hint}</small></div>)}</nav>
      <div className="ss-mfa-pane">
        {step === 'password' && <form id="ss-mfa-password" className="ss-stack" onSubmit={start}>
          {text.note && <div className="ss-callout"><SettingsIcon name="info" /><span>{text.note}</span></div>}
          <ProofFields withCode={purpose !== 'setup'} busy={busy} />
        </form>}
        {step === 'verify' && setup && <form id="ss-mfa-verify" className="ss-qrrow" onSubmit={confirm}>
          <div className="ss-qr"><img src={`data:image/svg+xml;utf8,${encodeURIComponent(setup.qrSvg)}`} alt="Authenticator QR kodu" /></div>
          <div className="ss-qr-copy"><details className="ss-man"><summary>Kurulum Anahtarını Elle Göster</summary><code>{setup.secret}</code></details>
            <div className="ss-fld"><small>6 Haneli Doğrulama Kodu</small><OtpInput digits={otp} onChange={setOtp} /></div></div>
        </form>}
        {step === 'recovery' && <><div className="ss-codes">{recoveryCodes.map(code => <code key={code}>{code}</code>)}</div>
          <div className="ss-callout is-warn"><SettingsIcon name="alert" /><span><b>Bu kodlar yalnızca bir kez gösterilir.</b> Her kod tek kullanımlıktır; telefonunuza erişemediğinizde giriş için kullanılır.</span></div></>}
        <StepError>{error}</StepError>
      </div>
    </div>
  </Modal>
}

export function TurnOffWindow({ onClose, onDone }: { onClose: () => void; onDone: () => void }) {
  const { busy, error, run, refresh } = useStep()
  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    const form = event.currentTarget
    void run(async () => {
      await hubApi('/auth/mfa/disable', { method: 'POST', body: JSON.stringify(takeProof(form)) })
      onDone()
      await refresh()
    }, 'Yanıt alınamadı; doğrulama kapanmış olabilir. Sayfayı yenileyip kontrol edin.')
  }
  return <Modal open title="Authenticator’ı Kapat" className="ss-modal is-sm" onClose={() => { if (!busy) onClose() }} footer={<>
    <button type="button" className="ss-btn" disabled={busy} onClick={onClose}>Vazgeç</button>
    <button type="submit" form="ss-mfa-off" className="ss-btn is-danger is-solid" disabled={busy}>{busy ? 'Kapatılıyor…' : 'Authenticator’ı Kapat'}</button>
  </>}>
    <form id="ss-mfa-off" className="ss-stack" onSubmit={submit}>
      <div className="ss-callout is-warn"><SettingsIcon name="alert" /><span><b>Girişte yalnız parolanız sorulur.</b> Kurtarma kodları geçersiz olur, diğer oturumlarınız kapanır; o oturumlardan kayıtlı telefonlara bildirim gitmez.</span></div>
      <ProofFields withCode busy={busy} />
      <StepError>{error}</StepError>
    </form>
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
