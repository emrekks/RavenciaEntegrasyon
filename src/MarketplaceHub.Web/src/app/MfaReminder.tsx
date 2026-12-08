// IND-002 (a): an owner or administrator without an authenticator sees this strip above every page, with one click to the
// Authenticator setup (Ayarlar › Güvenlik opens its setup window). "Gizle" hides it for this user in this browser for good
// (localStorage, the user id in the key, kept at sign-out): the owner decides on a second factor himself (6 Dec 2026), and
// Ayarlar › Güvenlik keeps showing its state. When the second factor is required (the server or the owner's switch),
// changes are refused until it is set up, so the strip cannot be hidden.
import { useState } from 'react'
import { Link, useLocation } from 'react-router'
import type { Me } from '../shared/api'
import { readStoredItem, writeStoredItem } from '../shared/local-storage'
import './mfa-reminder.css'

export const mfaSetupHref = '/settings?kurulum=authenticator'
// One key per user: another person signing in on the same browser still gets their own reminder.
export const mfaReminderHiddenKey = (userId: string) => `rv-mfa-reminder-hidden:${userId}`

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
  const key = mfaReminderHiddenKey(me.id)
  const [hidden, setHidden] = useState(() => readStoredItem(key) === '1')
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
      {!required && <button type="button" className="rv-mfa-reminder-btn" onClick={() => { writeStoredItem(`rv-mfa-reminder-hidden:${me.id}`, '1'); setHidden(true) }}>Gizle</button>}
    </span>
  </div>
}
