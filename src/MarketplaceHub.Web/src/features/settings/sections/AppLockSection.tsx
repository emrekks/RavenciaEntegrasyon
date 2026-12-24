// Ayarlar › Güvenlik › Authenticator, in the iOS app only: "Uygulama Kilidi" (shared/native-lock.ts). The choice belongs to
// this phone, not to the account: the app keeps it, nothing goes to the server.
import { useEffect, useState } from 'react'
import { nativeHas } from '../../../shared/native-app'
import { readAppLock, setAppLock, type AppLock } from '../../../shared/native-lock'
import { SettingsNotice, type SettingsNoticeState } from '../SettingsNotifications'
import { SettingsIcon, SettingsSwitch } from '../settings-ui'

export function AppLockSection() {
  return nativeHas('biometric') ? <AppLockCard /> : null
}

function AppLockCard() {
  const [lock, setLock] = useState<AppLock | 'loading' | 'unknown'>('loading')
  const [busy, setBusy] = useState(false)
  const [notice, setNotice] = useState<SettingsNoticeState | null>(null)
  useEffect(() => { readAppLock().then(setLock, () => setLock('unknown')) }, [])

  async function change(enabled: boolean) {
    setBusy(true); setNotice(null)
    try {
      // The state after the call, not the wish: a cancelled Face ID prompt leaves the lock off and is no failure.
      setLock(await setAppLock(enabled))
    } catch { setNotice({ kind: 'error', message: 'Kilit ayarı değiştirilemedi.' }) } finally { setBusy(false) }
  }

  const known = typeof lock === 'object' ? lock : null
  return <>
    {notice && <SettingsNotice notice={notice} />}
    <div className="ss-auth">
      <span className="ss-tile is-lg"><SettingsIcon name="lock" /></span>
      <div className="ss-auth-main">
        <h3>Uygulama Kilidi</h3>
        <p className="ss-auth-copy">Uygulama açıldığında ve arka planda en az bir dakika kaldıktan sonra dönüldüğünde Face ID ya da telefon parolası sorulur.</p>
        {known?.available === false && <p className="ss-auth-copy">Bu telefonda Face ID ya da parola ayarlı değil.</p>}
        {lock === 'unknown' && <p className="ss-auth-copy" role="alert">Kilit durumu alınamadı.</p>}
      </div>
      {known && <div className="ss-auth-side"><div>
        <SettingsSwitch label="Face ID İle Kilitle" checked={known.enabled} disabled={busy || !known.available} onChange={enabled => void change(enabled)} />
      </div></div>}
    </div>
  </>
}
