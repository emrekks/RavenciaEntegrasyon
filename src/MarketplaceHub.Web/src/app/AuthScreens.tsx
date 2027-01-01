import { useEffect, useState, type FormEvent, type ReactNode } from 'react'
import { useLocation, useNavigate } from 'react-router'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { api, ApiRequestError, hubApi, type Me, type TenantOption } from '../shared/api'
import type { ApiAnswer } from '../shared/api/api-answer'
import { queryKeys } from '../shared/api/query-keys'
import { BrandSymbol } from '../shared/components/BrandSymbol'
import { BrandWordmark } from '../shared/components/BrandWordmark'
import { UiIcon } from '../shared/components/UiIcon'
import { useScrollLock } from '../shared/hooks/useScrollLock'
import { useMediaQuery } from '../shared/hooks/useMediaQuery'
import { readVisualThemePreference, switchVisualThemeSmoothly, type VisualTheme } from '../features/settings/visual-theme'
import { readStoredItem, removeStoredItem, writeStoredItem } from '../shared/local-storage'
import { focusOnMount } from '../shared/focus'
import { notPersonalField } from '../shared/not-personal-field'
import { PanelSelect } from '../shared/PanelSelect'
import { signOut } from '../shared/sign-out'
import { confirmQuerySnapshotScope, forgetPreviousSession } from '../shared/query-snapshot'
import { offerPasswordToPhone, offerSignInPassword, offerToSavePassword } from '../shared/save-password'
import { landingPath, touchSessionHint } from '../shared/boot'
import { isNativeApp } from '../shared/native-app'
import { formatIstanbul } from '../shared/format-date'
import { missingCodeMessage, userRoleLabel } from '../features/settings/user-management'
import { forgottenPasswordMessage, noWorkspaceMessage } from './no-workspace'
import { SignInError } from './SignInError'
import './auth-steps.css'
import { messageOf } from '../shared/message-of'

// The sign-in screens (Giriş, the first password change, the second factor), loaded only when a sign-in is due: a browser with
// a session never runs them, so they stay off the first load of the workspace (App.tsx starts this download at once when the
// browser holds no session hint). Their styles stay in the main stylesheet; only the steps' alignment (auth-steps.css) comes with them.

// Callback ref for a PanelSelect wrapper: focuses its trigger once when it appears.
const focusFirstControl = (element: HTMLElement | null) => focusOnMount(element?.querySelector('button') ?? null)

const authPlatforms = [
  { id: 'trendyol', name: 'Trendyol' },
  { id: 'hepsiburada', name: 'Hepsiburada' },
  { id: 'shopify', name: 'Shopify' },
  { id: 'n11', name: 'N11' },
] as const

const authActivity = [
  { id: 'order', platform: 'Trendyol', message: 'Yeni sipariş alındı', time: 'Az önce', tone: 'trendyol' },
  { id: 'stock', platform: 'Hepsiburada', message: 'Stok senkronize edildi', time: '1 dk', tone: 'hepsiburada' },
  { id: 'product', platform: 'Shopify', message: 'Ürün aktarımı tamamlandı', time: '2 dk', tone: 'shopify' },
  { id: 'invoice', platform: 'N11', message: 'Fatura durumu güncellendi', time: '3 dk', tone: 'n11' },
  { id: 'shipment', platform: 'Trendyol', message: 'Kargo etiketi oluşturuldu', time: '5 dk', tone: 'trendyol' },
  { id: 'price', platform: 'Hepsiburada', message: 'Fiyat listesi senkronize edildi', time: '8 dk', tone: 'hepsiburada' },
] as const

// The same query as the phone sign-in rules in styles/responsive.css.
const authFitsOneScreen = '(max-width: 640px) and (min-height: 560px)'

export type AuthStep = 'login' | 'password' | 'mfa' | 'invitation'

const authFrames = {
  login: { ariaLabel: 'Ravencia operasyon merkezi girişi', accessLabel: 'Güvenli Erişim', accessMeta: 'Oturum korumalı', footerMeta: 'Ravencia Workspace' },
  password: { ariaLabel: 'Ravencia parola yenileme', accessLabel: 'Güvenlik Adımı', accessMeta: '2 / 3', footerMeta: 'Parola politikası etkin' },
  mfa: { ariaLabel: 'Ravencia iki adımlı doğrulama', accessLabel: 'Kimlik Doğrulama', accessMeta: '3 / 3', footerMeta: 'Doğrulama koruması etkin' },
  invitation: { ariaLabel: 'Ravencia çalışma alanı daveti', accessLabel: 'Çalışma Alanı Daveti', accessMeta: 'Oturum korumalı', footerMeta: 'Ravencia Workspace' }
}

// One frame for every sign-in step: App.tsx draws this in one place of its tree, so going from the password to the code
// changes the card's content only; the background, the orbit animations and the notification strip run on.
export function AuthFlow({ step, notice }: { step: AuthStep; notice?: string }) {
  return <AuthPageFrame step={step} {...authFrames[step]}>{step === 'invitation' ? <WorkspaceInvitation /> : step === 'mfa' ? <MfaChallenge /> : step === 'password' ? <ChangePassword /> : <Login notice={notice} />}</AuthPageFrame>
}

function CardHead({ cardTitle, cardDescription, progressStep = 1 }: { cardTitle: string; cardDescription: string; progressStep?: 1 | 2 | 3 }) {
  return <>
    <header className="rv-auth-login-header"><div><h2>{cardTitle}</h2><span>{cardDescription}</span></div></header>
    <div className={`rv-auth-progress rv-auth-progress-step-${progressStep}`} aria-hidden="true"><span /></div>
  </>
}

function AuthPageFrame({ step, ariaLabel, accessLabel, accessMeta, children, footerMeta }: { step: AuthStep; ariaLabel: string; accessLabel: string; accessMeta: string; children: ReactNode; footerMeta: string }) {
  // Phones where the sign-in screen fits one screen: it holds the page still through the one counted page lock, which
  // is released for sure when the screen goes (iOS Safari kept an html:has(.rv-auth-page) lock after signing in).
  useScrollLock(useMediaQuery(authFitsOneScreen), false, { root: true })
  // Not left out by CSS: a style sheet hides the travelling dots, but they would go on moving.
  const still = useMediaQuery('(prefers-reduced-motion: reduce)')
  // The sign-in screens take the saved light or dark theme too, and switch it from their header.
  const [theme, setTheme] = useState<VisualTheme>(readVisualThemePreference)
  useEffect(() => {
    document.documentElement.dataset.theme = theme
    document.documentElement.dataset.themeMode = theme
  }, [theme])
  const switchTheme = () => { const next = theme === 'light' ? 'dark' : 'light'; switchVisualThemeSmoothly(next); setTheme(next) }
  return <main className="rv-auth-page rv-auth-single">
    <div className="rv-auth-atmosphere" aria-hidden="true">
      <span className="auth-aurora auth-aurora-primary" />
      <span className="auth-aurora auth-aurora-accent" />
      <div className="auth-signal-scene">
        <svg className="auth-signal-routes" viewBox="0 0 940 940" preserveAspectRatio="xMidYMid meet">
          <defs><filter id="auth-signal-packet-glow" x="-120%" y="-120%" width="340%" height="340%"><feGaussianBlur stdDeviation="2.5" result="blur" /><feMerge><feMergeNode in="blur" /><feMergeNode in="SourceGraphic" /></feMerge></filter></defs>
          <g className="auth-signal-orbits">
            <ellipse className="auth-signal-orbit auth-signal-orbit-primary" cx="470" cy="470" rx="356" ry="164" />
            <ellipse className="auth-signal-orbit auth-signal-orbit-accent" cx="470" cy="470" rx="356" ry="236" transform="rotate(60 470 470)" />
            <ellipse className="auth-signal-orbit auth-signal-orbit-primary" cx="470" cy="470" rx="356" ry="236" transform="rotate(-60 470 470)" />
          </g>
          <g className="auth-signal-route-lines">
            <path id="auth-route-line-core-left" className="auth-route-line" d="M470 470 C410 445 325 372 88 280" />
            <path id="auth-route-line-core-right" className="auth-route-line" d="M470 470 C540 435 650 375 850 316" />
            <path id="auth-route-line-core-bottom-left" className="auth-route-line" d="M470 470 C405 515 300 605 108 674" />
            <path id="auth-route-line-core-bottom-right" className="auth-route-line" d="M470 470 C545 520 655 618 844 710" />
            <path id="auth-route-line-platform-top" className="auth-route-line auth-route-line-platform" d="M88 280 C300 145 645 145 850 316" />
            <path id="auth-route-line-platform-bottom" className="auth-route-line auth-route-line-platform" d="M108 674 C300 820 645 820 844 710" />
          </g>
          {!still && <g filter="url(#auth-signal-packet-glow)">
            <circle className="auth-route-packet auth-route-packet-primary" r="3.25"><animateMotion dur="9.2s" begin="-1.4s" repeatCount="indefinite"><mpath href="#auth-route-line-core-left" /></animateMotion></circle>
            <circle className="auth-route-packet auth-route-packet-accent" r="3"><animateMotion dur="10.8s" begin="-5.2s" repeatCount="indefinite"><mpath href="#auth-route-line-core-right" /></animateMotion></circle>
            <circle className="auth-route-packet auth-route-packet-primary" r="2.75"><animateMotion dur="9.8s" begin="-7.6s" repeatCount="indefinite"><mpath href="#auth-route-line-core-bottom-left" /></animateMotion></circle>
            <circle className="auth-route-packet auth-route-packet-accent" r="3.25"><animateMotion dur="11.6s" begin="-3.1s" repeatCount="indefinite"><mpath href="#auth-route-line-core-bottom-right" /></animateMotion></circle>
            <circle className="auth-route-packet auth-route-packet-platform" r="2.5"><animateMotion dur="14s" begin="-4.8s" repeatCount="indefinite"><mpath href="#auth-route-line-platform-top" /></animateMotion></circle>
            <circle className="auth-route-packet auth-route-packet-platform" r="2.5"><animateMotion dur="15.4s" begin="-9.3s" repeatCount="indefinite"><mpath href="#auth-route-line-platform-bottom" /></animateMotion></circle>
          </g>}
        </svg>
        <span className="auth-signal-core" />
        {authPlatforms.map(platform => <span className={`auth-orbit-tag auth-orbit-tag-${platform.id}`} key={platform.id}><i /><b>{platform.name}</b><small>bağlı</small></span>)}
      </div>
    </div>
    <header className="rv-auth-header">
      <div className="rv-auth-header-start"><span className="rv-auth-system-status"><i /> Sistem Hazır</span></div>
      <span className="rv-auth-context"><UiIcon name="layers" /> Operasyon Merkezi</span>
      <button type="button" className="rv-auth-theme" aria-pressed={theme === 'dark'} aria-label={theme === 'light' ? 'Koyu temaya geç' : 'Açık temaya geç'} onClick={switchTheme}><UiIcon name={theme === 'light' ? 'moon' : 'sun'}
        size={16} /><span>{theme === 'light' ? 'Koyu Tema' : 'Açık Tema'}</span></button>
    </header>
    <section className="rv-auth-stage" data-step={step} aria-label={ariaLabel}>
      <div className="auth-focus-column">
        <div className="rv-auth-hero-brand">
          <BrandSymbol large className="rv-auth-hero-symbol" />
          <BrandWordmark className="rv-auth-hero-wordmark" />
        </div>
        <div className="rv-auth-login-shell">
          <div className="rv-auth-login-top"><span><i /> {accessLabel}</span><span>{accessMeta}</span></div>
          <div className="rv-auth-card">
            <div className="rv-auth-card-glow" aria-hidden="true" />
            {children}
            <footer className="rv-auth-footer"><span><i /> TLS Şifreli Bağlantı</span><small>{footerMeta}</small></footer>
          </div>
        </div>
      </div>
    </section>
    <div className="auth-notification-center" aria-label="Canlı entegrasyon bildirimleri">
      <div className="auth-notification-label"><UiIcon name="bell" size={17} /><span><strong>Bildirim Merkezi</strong><small><i /> Canlı Akış</small></span></div>
      <div className="auth-notification-viewport"><div className="auth-notification-marquee">{[0, 1].map(copy => <div className="auth-notification-events" key={copy}
        aria-hidden={copy === 1 ? true : undefined}>{authActivity.map(item => <span className={`auth-notification-event event-${item.tone}`} key={item.id}><i /><b>{item.platform}</b><span>{item.message}</span><time>{item.time}</time>
        </span>)}</div>)}</div></div>
      <span className="auth-notification-count">3 yeni</span>
    </div>
  </main>
}

function Login({ notice }: { notice?: string }) {
  const navigate = useNavigate()
  const location = useLocation()
  const client = useQueryClient()
  const rememberedEmail = readStoredItem('ravencia.rememberedEmail') ?? ''
  const [email, setEmail] = useState(rememberedEmail)
  // "Beni Hatırla" is on unless it was switched off on this device: without it a session ends after 30 idle minutes.
  // In the iOS app it always starts on: a session cookie does not survive iOS closing the app.
  const [rememberMe, setRememberMe] = useState(isNativeApp() || readStoredItem('ravencia.rememberMe') !== '0')
  const [showPw, setShowPw] = useState(false)
  const [error, setError] = useState('')
  const [loading, setLoading] = useState(false)
  const [tenantOptions, setTenantOptions] = useState<TenantOption[]>([])
  const [tenantId, setTenantId] = useState('')

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    setError('')
    setLoading(true)
    const form = event.currentTarget
    const data = new FormData(form)
    try {
      const answer = await api<ApiAnswer<'postAuthLogin'>>('/login', { method: 'POST', body: JSON.stringify({ email: email.trim(), password: data.get('password'), tenantId: tenantId || null, rememberMe }) })
      offerToSavePassword(form)
      offerSignInPassword(answer, email.trim(), String(data.get('password')))
      const currentUser = await api<Me>('/me')
      if (rememberMe) { writeStoredItem('ravencia.rememberedEmail', email.trim()); removeStoredItem('ravencia.rememberMe') }
      else { removeStoredItem('ravencia.rememberedEmail'); writeStoredItem('ravencia.rememberMe', '0') }
      // Nothing read under the previous session (perhaps another account or workspace) is shown to this one.
      forgetPreviousSession(client)
      confirmQuerySnapshotScope(client, currentUser.tenantId, currentUser.id)
      client.setQueryData(queryKeys.me(), currentUser)
      if (currentUser.state === 'ACTIVE' && currentUser.tenantId) touchSessionHint()
      if (location.pathname === '/' || location.pathname === '') navigate(landingPath, { replace: true })
    } catch (reason) {
      if (reason instanceof ApiRequestError && reason.code === 'TENANT_SELECTION_REQUIRED') { setTenantOptions(reason.tenants ?? []); setError('Bir çalışma alanı seçip girişe devam edin.') }
      else if (reason instanceof ApiRequestError && reason.status === 401) setError('E-posta veya parola hatalı. Art arda başarısız denemelerde bu ağdan giriş bir süre engellenir.')
      else if (reason instanceof ApiRequestError && reason.status === 429) setError('Çok fazla giriş denemesi yapıldı. Bir dakika bekleyip yeniden deneyin.')
      else if (reason instanceof ApiRequestError && reason.code === 'TENANT_NOT_AVAILABLE') setError(noWorkspaceMessage)
      else if (reason instanceof ApiRequestError && reason.status === 400) setError('Güvenlik doğrulaması tamamlanamadı. Sayfayı yenileyip tekrar deneyin.')
      else setError('Giriş servisine ulaşılamadı. Bağlantınızı kontrol edip yeniden deneyin.')
    } finally {
      setLoading(false)
    }
  }

  return <>
          <CardHead cardTitle="Hesabınıza Giriş Yapın" cardDescription="Ravencia çalışma alanınıza güvenli erişim." />
          <form className="rv-auth-form" onSubmit={submit}>
            {notice && !error && <div className="rv-auth-error" role="status"><i /><span>{notice}</span></div>}
            <div className="rv-auth-field"><label htmlFor="login-email">E-posta Adresi</label><div className="rv-auth-control"><UiIcon name="mail" size={18} /><input id="login-email" name="email" type="email" value={email}
              onChange={event => setEmail(event.target.value)} required autoComplete="username" placeholder="ornek@example.com" ref={focusOnMount} /></div></div>
            <div className="rv-auth-field"><div className="rv-auth-label-row"><label htmlFor="login-password">Parola</label><button type="button"
              onClick={() => setError(forgottenPasswordMessage)}>Parolamı Unuttum</button></div><div className="rv-auth-control"><UiIcon name="lock" size={18} /><input id="login-password" name="password"
              type={showPw ? 'text' : 'password'} required autoComplete="current-password" placeholder="Parolanızı girin" /><button type="button" className="rv-auth-password-toggle" aria-label={showPw ? 'Parolayı gizle' : 'Parolayı göster'}
              onClick={() => setShowPw(value => !value)}><UiIcon name={showPw ? 'eye' : 'eyeOff'} size={18} /></button></div></div>
            {tenantOptions.length > 0 && <div className="rv-auth-field"><label id="login-tenant-label" htmlFor="login-tenant">Çalışma Alanı</label><PanelSelect id="login-tenant" ariaLabelledBy="login-tenant-label" value={tenantId}
              onChange={setTenantId} placeholder="Çalışma Alanı Seçin" options={tenantOptions.map(option => ({ value: option.id, label: option.displayName }))} /></div>}
            <label className="rv-auth-remember"><input type="checkbox" checked={rememberMe} onChange={event => setRememberMe(event.target.checked)} /><span>Beni Hatırla (30 gün)</span></label>
            {error && <div className="rv-auth-error" role="alert"><i /><span><SignInError text={error} /></span></div>}
            <button className="rv-auth-submit" type="submit" disabled={loading}>{loading ? <><i /> Oturum Doğrulanıyor…</> : <><span>Güvenli Giriş Yap</span><UiIcon name="arrowRight" /></>}</button>
          </form>
  </>
}

function ChangePassword() {
  const client = useQueryClient()
  const [error, setError] = useState('')
  const [loading, setLoading] = useState(false)
  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    setError('')
    setLoading(true)
    const data = new FormData(event.currentTarget)
    if (data.get('next') !== data.get('confirm')) {
      setError('Yeni parola ile tekrarı aynı değil.')
      setLoading(false)
      return
    }
    try {
      await api('/change-password', { method: 'POST', body: JSON.stringify({ currentPassword: data.get('current'), newPassword: data.get('next') }) })
      offerPasswordToPhone(client.getQueryData<Me>(queryKeys.me())?.email ?? '', String(data.get('next')), { changed: true })
      await client.invalidateQueries({ queryKey: queryKeys.me() })
    } catch (reason) {
      setError(passwordChangeErrorMessage(reason))
    } finally {
      setLoading(false)
    }
  }
  return <>
    <CardHead cardTitle="Yeni Parolanızı Belirleyin" cardDescription="İlk giriş güvenlik adımını tamamlayın." progressStep={2} />
    <form className="rv-auth-form" onSubmit={submit}>
      <div className="rv-auth-field"><label htmlFor="current-password">Geçerli Parola</label><div className="rv-auth-control"><UiIcon name="lock" /><input id="current-password" name="current" type="password"
        autoComplete="current-password" required ref={focusOnMount} placeholder="Geçerli parolanız" /></div></div>
      <div className="rv-auth-field"><label htmlFor="new-password">Yeni Parola</label><div className="rv-auth-control"><UiIcon name="lock" /><input id="new-password" name="next" type="password" autoComplete="new-password" minLength={15}
        maxLength={64} required placeholder="En az 15 karakter" /></div><small
        className="rv-auth-hint">15–64 karakter; büyük ve küçük harf, rakam ve simge içeren, yaygın kelimelerden, adınızdan ve e-postanızdan oluşmayan bir parola kullanın.</small></div>
      <div className="rv-auth-field"><label htmlFor="confirm-password">Yeni Parola (Tekrar)</label><div className="rv-auth-control"><UiIcon name="lock" /><input id="confirm-password" name="confirm" type="password"
        autoComplete="new-password" minLength={15} maxLength={64} required placeholder="Yeni parolayı tekrar girin" /></div></div>
      {error && <div className="rv-auth-error" role="alert"><i /><span><SignInError text={error} /></span></div>}
      <button className="rv-auth-submit" type="submit" disabled={loading}>{loading ? <><i /> Parola Güncelleniyor…</> : <><span>Parolayı Güncelle</span><UiIcon name="arrowRight" /></>}</button>
    </form>
  </>
}

// The server's reason, said plainly (W30): a wrong current password, a new password the rules refuse, too many tries.
function passwordChangeErrorMessage(reason: unknown) {
  if (!(reason instanceof ApiRequestError)) return 'Parola değiştirilemedi. Bağlantınızı kontrol edip yeniden deneyin.'
  if (reason.code === 'CURRENT_PASSWORD_INVALID') return 'Mevcut parola doğrulanamadı. Art arda hatalı denemelerde bu ağdan giriş bir süre engellenir.'
  if (reason.status === 429) return 'Çok fazla deneme yapıldı. Bir dakika bekleyip yeniden deneyin.'
  if (reason.code === 'PASSWORD_POLICY_FAILED' || reason.code === 'PASSWORD_CHANGE_FAILED') return reason.message
  return reason.message || 'Parola değiştirilemedi.'
}

function mfaChallengeErrorMessage(reason: unknown, mode: 'code' | 'recovery') {
  if (reason instanceof ApiRequestError && reason.code === 'MFA_ATTEMPTS_EXCEEDED') return 'Çok fazla hatalı kod girildi; güvenliğiniz için oturum kapatıldı. Giriş ekranına dönüp yeniden giriş yapın.'
  if (reason instanceof ApiRequestError && reason.status === 429) return 'Çok fazla deneme yapıldı. Bir dakika bekleyip yeniden deneyin.'
  if (reason instanceof ApiRequestError && reason.code === 'TENANT_NOT_AVAILABLE') return noWorkspaceMessage
  if (reason instanceof ApiRequestError && reason.code === 'MFA_SECRET_MISSING') return reason.message
  if (reason instanceof ApiRequestError && reason.status >= 500) return 'Doğrulama servisine ulaşılamadı. Kısa süre sonra yeniden deneyin.'
  if (!(reason instanceof ApiRequestError)) return 'Doğrulama servisine ulaşılamadı. Bağlantınızı kontrol edip yeniden deneyin.'
  return mode === 'code' ? 'Doğrulama kodu geçersiz veya süresi dolmuş.' : 'Kurtarma kodu geçersiz veya daha önce kullanılmış.'
}

function MfaChallenge() {
  const client = useQueryClient()
  const [mode, setMode] = useState<'code' | 'recovery'>('code')
  const [error, setError] = useState('')
  const [loading, setLoading] = useState(false)
  const [leaving, setLeaving] = useState(false)
  // An account with several workspaces learns their names only after the second factor (G8): the server then answers
  // TENANT_SELECTION_REQUIRED and the next request names the workspace instead of sending a code again.
  const [tenantOptions, setTenantOptions] = useState<TenantOption[]>([])
  const [tenantId, setTenantId] = useState('')
  const choosingTenant = tenantOptions.length > 0
  async function backToLogin() {
    setLeaving(true)
    await signOut()
  }
  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    setError('')
    setLoading(true)
    const data = new FormData(event.currentTarget)
    try {
      const body = choosingTenant
        ? { code: null, recoveryCode: null, tenantId: tenantId || null }
        : { code: mode === 'code' ? data.get('code') : null, recoveryCode: mode === 'recovery' ? data.get('recovery') : null }
      await api('/mfa/challenge', { method: 'POST', body: JSON.stringify(body) })
      await client.invalidateQueries({ queryKey: queryKeys.me() })
    } catch (reason) {
      if (reason instanceof ApiRequestError && reason.code === 'TENANT_SELECTION_REQUIRED') { setTenantOptions(reason.tenants ?? []); setError(choosingTenant ? 'Listeden bir çalışma alanı seçin.' : '') }
      else setError(mfaChallengeErrorMessage(reason, mode))
    } finally {
      setLoading(false)
    }
  }
  return <>
    <div className="rv-auth-card-top-action">
      <button type="button" className="rv-auth-back" onClick={() => void backToLogin()} disabled={leaving}><UiIcon name="arrowLeft" size={16} />{leaving ? 'Giriş Ekranına Dönülüyor…' : 'Giriş Ekranına Dön'}</button>
    </div>
    <CardHead cardTitle="Erişiminizi Doğrulayın" cardDescription={mode === 'code' ? 'Authenticator uygulamanızdaki 6 haneli kodu girin.' : 'Tek kullanımlık kurtarma kodlarınızdan birini girin.'} progressStep={3} />
    {!choosingTenant && <div className="rv-auth-choice" role="tablist" aria-label="Doğrulama yöntemi"><button type="button" role="tab" aria-selected={mode === 'code'} className={mode === 'code' ? 'is-active' : ''}
      onClick={() => { setMode('code'); setError('') }}>Authenticator Kodu</button><button type="button" role="tab" aria-selected={mode === 'recovery'} className={mode === 'recovery' ? 'is-active' : ''}
      onClick={() => { setMode('recovery'); setError('') }}>Kurtarma Kodu</button></div>}
    <form className="rv-auth-form rv-auth-mfa-form" onSubmit={submit}>
      {choosingTenant ? <div className="rv-auth-field"><label id="mfa-tenant-label" htmlFor="mfa-tenant">Çalışma Alanı</label><div ref={focusFirstControl}><PanelSelect id="mfa-tenant" ariaLabelledBy="mfa-tenant-label" value={tenantId}
        onChange={setTenantId} placeholder="Çalışma Alanı Seçin" options={tenantOptions.map(option => ({ value: option.id, label: option.displayName }))} /></div></div> : mode === 'code' ? <div className="rv-auth-field"><label
        htmlFor="mfa-code">6 Haneli Doğrulama Kodu</label><div className="rv-auth-control"><UiIcon name="shield" /><input id="mfa-code" name="code" inputMode="numeric" autoComplete="one-time-code" pattern="[0-9]{6}" minLength={6}
        maxLength={6} required ref={focusOnMount} placeholder="000000" /></div></div> : <div className="rv-auth-field"><label htmlFor="mfa-recovery">Kurtarma Kodu</label><div className="rv-auth-control"><UiIcon name="lock" /><input
        id="mfa-recovery" name="recovery" autoComplete="off" required ref={focusOnMount} placeholder="Kurtarma kodunu girin" /></div></div>}
      {error && <div className="rv-auth-error" role="alert"><i /><span><SignInError text={error} /></span></div>}
      <button className="rv-auth-submit" type="submit" disabled={loading}>{loading ? <><i /> Doğrulanıyor…</> : <><span>{choosingTenant ? 'Çalışma Alanına Gir' : 'Erişimi Doğrula'}</span><UiIcon name="arrowRight" /></>}</button>
    </form>
  </>
}

// Signed in with no workspace of one's own: a new workspace's owner, or an account whose only workspace was closed. The server
// answers such a session its invitations and nothing else; accepting one, with the code its sender told, opens that workspace in this same session.
function WorkspaceInvitation() {
  const client = useQueryClient()
  const invitations = useQuery({ queryKey: queryKeys.myInvitations(), queryFn: ({ signal }) => hubApi<ApiAnswer<'getAuthInvitations'>>('/auth/invitations', { signal }), staleTime: Infinity, retry: false })
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  async function answer(id: string, accept: boolean, code = '') {
    if (accept && !code) { setError(missingCodeMessage); return }
    setBusy(true); setError('')
    try {
      await hubApi(`/auth/invitations/${id}/${accept ? 'accept' : 'decline'}`, { method: 'POST', ...(accept && { body: JSON.stringify({ code }) }) })
      if (accept) { await client.invalidateQueries({ queryKey: queryKeys.me() }); return }
    } catch (reason) {
      setError(messageOf(reason, 'Davet yanıtlanamadı.'))
    } finally {
      setBusy(false)
    }
    await client.invalidateQueries({ queryKey: queryKeys.myInvitations() })
  }
  const waiting = invitations.data ?? []
  return <>
    <div className="rv-auth-card-top-action">
      <button type="button" className="rv-auth-back" onClick={() => void signOut()} disabled={busy}><UiIcon name="arrowLeft" size={16} />Oturumu Kapat</button>
    </div>
    <CardHead cardTitle="Çalışma Alanı Daveti" cardDescription={waiting.length ? 'Davet edildiğiniz çalışma alanına katılın.' : 'Yanıt bekleyen davetiniz yok.'} progressStep={3} />
    <div className="rv-auth-form">
      {waiting.map(invitation => <section className="rv-auth-invitation" key={invitation.id} aria-label={`${invitation.workspaceName} daveti`}>
        <h3>{invitation.workspaceName}</h3>
        <dl>
          <dt>Davet Eden</dt><dd>{invitation.invitedBy}</dd>
          <dt>Rol</dt><dd>{userRoleLabel(invitation.role)}</dd>
          <dt>Son Geçerlilik</dt><dd>{formatIstanbul(invitation.expiresAt, { day: 'numeric', month: 'long', year: 'numeric' })}</dd>
        </dl>
        <form className="rv-auth-invitation" onSubmit={event => { event.preventDefault(); void answer(invitation.id, true, String(new FormData(event.currentTarget).get(notPersonalField.name) ?? '').trim()) }}>
          <div className="rv-auth-field"><label htmlFor={`invitation-${invitation.id}`}>Davet Kodu</label><div className="rv-auth-control"><UiIcon name="shield" /><input {...notPersonalField} id={`invitation-${invitation.id}`} maxLength={16}
            autoCapitalize="characters" spellCheck={false} placeholder="ABCD-EFGH" /></div><small className="rv-auth-hint">Kodu sizi davet eden kişi iletir.</small></div>
          <button type="submit" className="rv-auth-submit" disabled={busy}><span>Kabul Et</span><UiIcon name="arrowRight" /></button>
        </form>
        <button type="button" className="rv-auth-back" disabled={busy} onClick={() => void answer(invitation.id, false)}>Reddet</button>
      </section>)}
      {invitations.isSuccess && !waiting.length && <div className="rv-auth-error" role="status"><i /><span><SignInError text={noWorkspaceMessage} /></span></div>}
      {(error || invitations.isError) && <div className="rv-auth-error" role="alert"><i /><span>{error || 'Davetler okunamadı. Oturumu kapatıp yeniden giriş yapın.'}</span></div>}
    </div>
  </>
}
