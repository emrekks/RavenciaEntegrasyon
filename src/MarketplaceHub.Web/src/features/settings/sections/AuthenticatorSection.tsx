import { Suspense, useEffect, useState } from 'react'
import { useSearchParams } from 'react-router'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { lazyPage } from '../../../shared/lazy-page'
import { SettingsNotice, type SettingsNoticeState } from '../SettingsNotifications'
import { SettingsGlyph, SettingsIcon } from '../settings-ui'
import type { Purpose } from './AuthenticatorWindows'

const windows = () => import('./AuthenticatorWindows')
const AuthenticatorWindow = lazyPage(() => windows().then(module => ({ default: module.AuthenticatorWindow })))
const TurnOffWindow = lazyPage(() => windows().then(module => ({ default: module.TurnOffWindow })))

type SecurityStatus = ApiAnswer<'getAuthSecurityStatus'>

/** Ayarlar › Güvenlik ve Oturumlar › Authenticator, for every role: the signed-in person's own second factor. */
export function AuthenticatorSection({ status }: { status: SecurityStatus }) {
  const [searchParams, setSearchParams] = useSearchParams()
  const [purpose, setPurpose] = useState<Purpose | null>(null)
  const [turningOff, setTurningOff] = useState(false)
  const [notice, setNotice] = useState<SettingsNoticeState | null>(null)
  const enabled = status.totpState === 'ENABLED'
  // The two-factor reminder's link (MfaReminder, /settings?kurulum=authenticator) opens the setup window at once.
  const setupRequested = searchParams.get('kurulum') === 'authenticator'
  useEffect(() => {
    if (!setupRequested) return
    setSearchParams({}, { replace: true })
    if (!enabled) setPurpose('setup')
  }, [setupRequested, enabled, setSearchParams])
  function open(next: Purpose) { setNotice(null); setPurpose(next) }

  return <>
    {notice && <SettingsNotice notice={notice} />}
    <div className="ss-auth">
      <span className="ss-tile is-lg"><SettingsIcon name="shield" /></span>
      <div className="ss-auth-main">
        <h3><span>Authenticator Uygulaması</span> <span className={`ss-tag${enabled ? ' is-ok' : ''}`}><SettingsGlyph state={enabled ? 'done' : 'none'} />{enabled ? 'Etkin' : 'Kapalı'}</span></h3>
        <p className="ss-auth-copy">Girişte telefonunuzdaki doğrulama uygulamasından kod istenir.{enabled && status.mfaRequired ? ' Hesabınız için zorunlu olduğundan kapatılamaz.' : ''}</p>
      </div>
      <div className="ss-auth-side">{enabled
        ? <>
          <button type="button" className="ss-btn" onClick={() => open('replace')}><SettingsIcon name="shield" />Authenticator’ı Değiştir</button>
          {!status.mfaRequired && <button type="button" className="ss-btn is-danger" onClick={() => { setNotice(null); setTurningOff(true) }}>Kapat</button>}
        </>
        : <button type="button" className="ss-btn is-primary" onClick={() => open('setup')}><SettingsIcon name="shield" />Authenticator’ı Etkinleştir</button>}</div>
    </div>
    {enabled && <div className="ss-auth">
      <span className="ss-tile is-lg"><SettingsIcon name="lock" /></span>
      <div className="ss-auth-main">
        <h3>Kurtarma Kodları</h3>
        <p className="ss-auth-copy">Telefonunuz yanınızda değilken kod yerine girilir, kalan kurtarma kodu <b>{status.recoveryCodesRemaining}</b></p>
      </div>
      <div className="ss-auth-side"><button type="button" className="ss-btn" onClick={() => open('renew')}><SettingsIcon name="reset" />Kurtarma Kodlarını Yenile</button></div>
    </div>}
    <Suspense fallback={null}>
      {purpose && <AuthenticatorWindow purpose={purpose} onNotice={setNotice} onClose={() => setPurpose(null)} />}
      {turningOff && <TurnOffWindow onClose={() => setTurningOff(false)}
        onDone={() => { setTurningOff(false); setNotice({ kind: 'success', message: 'İki adımlı doğrulama kapatıldı. Diğer cihazlardaki oturumlar kapatıldı.' }) }} />}
    </Suspense>
  </>
}
