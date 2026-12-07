// IND-002 (a): an owner or administrator without an authenticator sees this strip above every page, with one click to the
// Authenticator setup (Ayarlar › Güvenlik opens its setup window). "Bu Oturumda Gizle" hides it in this tab until
// sign-out (sessionStorage, cleared by clearPersonalStorage); a new tab or sign-in shows it again. When the second factor
// is required (the server or the owner's switch), changes are refused until it is set up, so the strip cannot be hidden.
import { useState } from 'react'
import { Link, useLocation } from 'react-router'
import type { Me } from '../shared/api'
import { readSessionItem, writeSessionItem } from '../shared/local-storage'
import { scopedStorageKey } from '../shared/storage-scope'
import './mfa-reminder.css'

export const mfaSetupHref = '/settings?kurulum=authenticator'
const laterKey = 'rv-mfa-reminder-later'

export function needsMfaReminder(me: Pick<Me, 'role' | 'state' | 'twoFactorEnabled'>) {
  const role = (me.role ?? '').toUpperCase()
  return me.state === 'ACTIVE' && (role === 'OWNER' || role === 'ADMINISTRATOR') && me.twoFactorEnabled === false
}

// Ayarlar › Güvenlik › Authenticator shows the setup card itself (and the window the link opens): the strip would repeat it.
export function isSetupScreen(pathname: string, search: string) {
  if (pathname !== '/settings') return false
  const tab = new URLSearchParams(search).get('tab')
  return !tab || tab === 'auth' || tab === 'security'
}

export function MfaReminder({ me }: { me: Me }) {
  const key = scopedStorageKey(laterKey)
  const [hidden, setHidden] = useState(() => readSessionItem(key) === '1')
  const location = useLocation()
  const required = me.mfaRequired === true
  if (!needsMfaReminder(me) || (hidden && !required) || isSetupScreen(location.pathname, location.search)) return null
  return <div className={`rv-mfa-reminder${required ? ' is-required' : ''}`} role={required ? 'alert' : 'status'}>
    <span className="rv-mfa-reminder-text">
      <b>{required ? 'İki Adımlı Doğrulama Zorunlu' : 'İki Adımlı Doğrulama Kapalı'}</b>
      <span>{required ? 'Değişiklik yapabilmek için hesabınızda Authenticator’ı etkinleştirin.' : 'Parolanız ele geçirilirse panelin tamamına erişilebilir; telefonunuzdaki kod ikinci bir kilit olur.'}</span>
    </span>
    <span className="rv-mfa-reminder-actions">
      <Link className="rv-mfa-reminder-btn is-primary" to={mfaSetupHref}>Authenticator’ı Kur</Link>
      {!required && <button type="button" className="rv-mfa-reminder-btn" onClick={() => { writeSessionItem(key, '1'); setHidden(true) }}>Bu Oturumda Gizle</button>}
    </span>
  </div>
}
