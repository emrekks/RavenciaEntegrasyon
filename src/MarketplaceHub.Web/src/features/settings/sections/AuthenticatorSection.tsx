import { Suspense, useEffect, useState } from 'react'
import { useSearchParams } from 'react-router'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { lazyPage } from '../../../shared/lazy-page'
import { SettingsNotice, type SettingsNoticeState } from '../SettingsNotifications'
import { SettingsCard, SettingsIcon, SettingsOnOff } from '../settings-ui'
import type { Purpose } from './AuthenticatorWindows'

const AuthenticatorWindow = lazyPage(() => import('./AuthenticatorWindows').then(module => ({ default: module.AuthenticatorWindow })))

type SecurityStatus = ApiAnswer<'getAuthSecurityStatus'>

/** Ayarlar › Güvenlik ve Oturumlar › Authenticator, for every role: the signed-in person's own second factor. */
export function AuthenticatorSection({ status }: { status: SecurityStatus }) {
  const [searchParams, setSearchParams] = useSearchParams()
  const [purpose, setPurpose] = useState<Purpose | null>(null)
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
    <SettingsCard icon="shield" title="Authenticator Uygulaması" tag={<SettingsOnOff on={enabled} label={enabled ? 'Etkin' : 'Kapalı'} />}
      copy={<>Girişte telefonunuzdaki doğrulama uygulamasından kod istenir.{enabled && status.mfaRequired ? ' Hesabınız için zorunlu olduğundan kapatılamaz.' : ''}</>}>
      {enabled
        ? <>
          <button type="button" className="ss-btn" onClick={() => open('replace')}><SettingsIcon name="shield" />Authenticator’ı Değiştir</button>
          {!status.mfaRequired && <button type="button" className="ss-btn is-danger" onClick={() => open('off')}>Kapat</button>}
        </>
        : <button type="button" className="ss-btn is-primary" onClick={() => open('setup')}><SettingsIcon name="shield" />Authenticator’ı Etkinleştir</button>}
    </SettingsCard>
    {enabled && <SettingsCard icon="lock" title="Kurtarma Kodları" copy={<>Telefonunuz yanınızda değilken kod yerine girilir, kalan kurtarma kodu <b>{status.recoveryCodesRemaining}</b></>}>
      <button type="button" className="ss-btn" onClick={() => open('renew')}><SettingsIcon name="reset" />Kurtarma Kodlarını Yenile</button>
    </SettingsCard>}
    <Suspense fallback={null}>{purpose && <AuthenticatorWindow purpose={purpose} onNotice={setNotice} onClose={() => setPurpose(null)} />}</Suspense>
  </>
}
