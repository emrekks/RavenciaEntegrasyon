// Ayarlar › Güvenlik › Authenticator: "Sahip ve Yöneticiler İçin Zorunlu" (IND-002 b). Off by default; only the owner turns
// it on or off, with the password (and authenticator code) again, and only once his own authenticator is on: while it is
// on, an owner or administrator without one cannot change anything until they set it up (the server refuses, not this
// page). The server can force the same rule (Security:RequireMfaForElevatedRoles); the card says so.
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { useState, type FormEvent } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi } from '../../../shared/api'
import { queryKeys } from '../../../shared/api/query-keys'
import { Modal } from '../../../shared/components'
import { ReauthInputs, reauthBody, reauthReady } from '../../../shared/reauth'
import { SettingsGlyph, SettingsIcon } from '../settings-ui'

type SecurityPolicy = ApiAnswer<'getSettingsSecurityPolicy'>

export function securityPolicyAction(role: string | null | undefined, totpEnabled: boolean, enabled: boolean): { allowed: boolean; note: string } {
  if ((role ?? '').toUpperCase() !== 'OWNER') return { allowed: false, note: 'Bu ayarı yalnız hesap sahibi değiştirebilir.' }
  if (!enabled && !totpEnabled) return { allowed: false, note: 'Açmak için önce kendi hesabınızda Authenticator’ı etkinleştirin.' }
  return { allowed: true, note: '' }
}

export function SecurityPolicyCard({ role, totpEnabled }: { role: string | null | undefined; totpEnabled: boolean }) {
  const client = useQueryClient()
  const policy = useQuery({ queryKey: queryKeys.securityPolicy(), queryFn: ({ signal }) => hubApi<SecurityPolicy>('/settings/security-policy', { signal }) })
  const [target, setTarget] = useState<boolean | null>(null)
  const [password, setPassword] = useState('')
  const [factor, setFactor] = useState('')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  if (!policy.data) return null
  const enabled = policy.data.requireMfaForElevatedRoles
  const action = securityPolicyAction(role, totpEnabled, enabled)

  function open() { setTarget(!enabled); setPassword(''); setFactor(''); setError('') }
  async function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (target === null || !reauthReady(password, factor, totpEnabled)) return
    setBusy(true); setError('')
    try {
      const version = policy.data?.version ?? 0
      const next = await hubApi<SecurityPolicy>(
        '/settings/security-policy',
        { method: 'PUT', headers: version > 0 ? { 'If-Match': `"v${version}"` } : undefined, body: JSON.stringify({ requireMfaForElevatedRoles: target, ...reauthBody(password, factor) }) }
      )
      client.setQueryData(queryKeys.securityPolicy(), next)
      await client.invalidateQueries({ queryKey: queryKeys.me() })
      // Whether the person's own authenticator may be turned off (AuthenticatorSection) follows the switch.
      await client.invalidateQueries({ queryKey: queryKeys.security() })
      setTarget(null)
    } catch (reason) {
      setFactor('')
      setError(reason instanceof Error ? reason.message : 'Ayar kaydedilemedi.')
    } finally { setBusy(false) }
  }

  return <>
    <div className="ss-auth">
      <span className="ss-tile is-lg"><SettingsIcon name="lock" /></span>
      <div className="ss-auth-main">
        <h3>
          <span>Sahip ve Yöneticiler İçin Zorunlu</span> {enabled ? <span className="ss-tag is-ok"><SettingsGlyph state="done" />Açık</span> : <span className="ss-tag"><SettingsGlyph state="none" />Kapalı</span>}
          {policy.data.enforcedByServer && <span className="ss-tag is-ink">Sunucuda Açık</span>}
        </h3>
        <p className="ss-auth-copy">Açıkken sahip ve yöneticiler Authenticator kurmadan değişiklik yapamaz; giriş ve kurulum açık kalır.{action.note ? ` ${action.note}` : ''}</p>
      </div>
      <div className="ss-auth-side">{action.allowed && <button type="button" className={`ss-btn${enabled ? ' is-danger' : ''}`} onClick={open}><SettingsIcon name="lock" />{enabled ? 'Zorunluluğu Kaldır' : 'Zorunlu Kıl'}</button>}</div>
    </div>
    <Modal open={
      target !== null
    }
      title={
      target ? 'İki Adımlı Doğrulamayı Zorunlu Kıl' : 'Zorunluluğu Kaldır'
    }
      hint={
      target ? 'Sahip ve yöneticiler, Authenticator kurana kadar panelde değişiklik yapamaz.' : 'Sahip ve yöneticiler Authenticator olmadan da değişiklik yapabilir.'
    }
      className="ss-modal is-sm"
      onClose={
      () => { if (!busy) setTarget(null) }
    }
      footer={
        <>
          <button type="button" className="ss-btn" disabled={busy} onClick={() => setTarget(null)}>Vazgeç</button>
          <button type="submit"
            form="ss-security-policy"
            className={
            `ss-btn ${target ? 'is-primary' : 'is-danger is-solid'}`
          }
            disabled={
            busy || !reauthReady(password, factor, totpEnabled)
          }>
            {busy ? 'Kaydediliyor…' : target ? 'Zorunlu Kıl' : 'Zorunluluğu Kaldır'}
          </button>
        </>
      }>
      <form id="ss-security-policy" className="ss-stack" onSubmit={event => void save(event)}>
        <ReauthInputs idPrefix="ss-security-policy" password={password} onPassword={setPassword} factor={factor} onFactor={setFactor} mfa={totpEnabled} disabled={busy} fieldClassName="ss-fld" inputClassName="ss-in" captionClassName="ss-fld-cap" />
        {error && <span className="ss-ferr" role="alert"><SettingsGlyph state="bad" />{error}</span>}
      </form>
    </Modal>
  </>
}
