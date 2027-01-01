import { useState, type FormEvent } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { hubApi } from '../../shared/api'
import { notPersonalField } from '../../shared/not-personal-field'
import { queryKeys } from '../../shared/api/query-keys'
import { FieldHelp, Modal } from '../../shared/components'
import { isFinishedEarlier, newIdempotencyKey, sendWithVersionedIdempotencyKey, versionedIdempotencyKey } from '../../shared/idempotency'
import type { SettingsNoticeState } from '../settings/SettingsNotifications'
import type { OneTimePassword } from '../settings/sections/OneTimePasswordModal'
import { ReauthFields, SettingsError, SettingsIcon } from '../settings/settings-ui'
import { isEmailAddress, reauthBody } from '../settings/user-management'
import { isShortName, shortNameFrom, type OwnerGiven } from './platform-tenants'
import { messageOf } from '../../shared/message-of'

const invited = (email: string, code: string | null) =>
  `${email} adresinin hesabı zaten var; Sahip daveti gönderildi. ${code ? `Davet kodu ${code}: kodu kişiye siz iletin. ` : ''}Kişi kendi hesabıyla girip bu kodla kabul edince çalışma alanı onun olur.`

/** Yeni Firma, and Sahip Ata for a workspace whose owner never came (tenant). */
export function NewTenantWindow({ tenant, onClose, onDone, onPassword }: { tenant?: { id: string; displayName: string }; onClose: () => void; onDone: (notice: SettingsNoticeState) => void; onPassword: (password: OneTimePassword) => void }) {
  const client = useQueryClient()
  const [displayName, setDisplayName] = useState('')
  // Follows the company's name until it is typed by hand.
  const [typedShortName, setTypedShortName] = useState<string | null>(null)
  const [ownerName, setOwnerName] = useState('')
  const [ownerEmail, setOwnerEmail] = useState('')
  const [reason, setReason] = useState('')
  const [password, setPassword] = useState('')
  const [factor, setFactor] = useState('')
  const [error, setError] = useState('')
  const [busy, setBusy] = useState(false)
  // One key per window: a double click or a resend after a lost answer opens one workspace.
  const [key] = useState(() => newIdempotencyKey('tenant'))
  const shortName = typedShortName ?? shortNameFrom(displayName)

  async function submit(event: FormEvent) {
    event.preventDefault()
    if (!tenant && !isShortName(shortName)) { setError('Kısa ad 3-40 karakter olmalı; yalnız küçük harf (a-z), rakam ve aralarda tek tire içerebilir.'); return }
    if (!isEmailAddress(ownerEmail)) { setError('Geçerli bir e-posta adresi girin.'); return }
    setBusy(true); setError('')
    const email = ownerEmail.trim()
    const what = { ...(tenant ? {} : { displayName: displayName.trim(), shortName }), ownerName: ownerName.trim(), ownerEmail: email, reason: reason.trim() }
    try {
      const given = await sendWithVersionedIdempotencyKey(versionedIdempotencyKey('tenant', key, 0, JSON.stringify(what)), sent =>
        hubApi<OwnerGiven>(tenant ? `/platform/tenants/${tenant.id}/owner` : '/platform/tenants', { method: 'POST', headers: { 'Idempotency-Key': sent }, body: JSON.stringify({ ...what, ...reauthBody(password, factor) }) }))
      await client.invalidateQueries({ queryKey: queryKeys.platformTenants() })
      onClose()
      if (given.temporaryPassword) onPassword({ title: tenant ? 'Sahip Atandı' : 'Firma Açıldı', email, password: given.temporaryPassword })
      else onDone({ kind: 'success', message: invited(email, given.invitationCode) })
    } catch (failure) {
      if (isFinishedEarlier(failure)) {
        await client.invalidateQueries({ queryKey: queryKeys.platformTenants() })
        onClose()
        onDone({ kind: 'info', message: 'İşlem ilk denemede tamamlanmıştı. Tek kullanımlık parola yeniden gösterilmez; görmediyseniz listeden Yönet ile sahibin parolasını sıfırlayın.' })
        return
      }
      // The server may have used the code up, and a code works once: the next try needs a fresh one.
      setFactor('')
      setError(messageOf(failure, 'İşlem tamamlanamadı.'))
    } finally { setBusy(false) }
  }

  const label = tenant ? 'Sahip Ata' : 'Yeni Firma'
  const hint = tenant ? undefined : 'Firma için boş bir çalışma alanı açılır. Sizin ürünleriniz, siparişleriniz ve ayarlarınız ona geçmez; onunkileri de siz görmezsiniz.'
  return <Modal open title={label} description={tenant?.displayName} hint={hint} className="ss-modal is-md" onClose={() => { if (!busy) onClose() }}
    footer={<>
      <button type="button" className="ss-btn" disabled={busy} onClick={onClose}>Vazgeç</button>
      <button type="submit" form="pt-new" className="ss-btn is-primary" disabled={busy}><SettingsIcon name={tenant ? 'user' : 'plus'} />{busy ? 'Kaydediliyor…' : tenant ? 'Sahibi Ata' : 'Firmayı Aç'}</button>
    </>}>
    <form id="pt-new" className="ss-stack pt-form" onSubmit={event => void submit(event)}>
      {!tenant && <div className="ss-pair">
        <label className="ss-fld"><small>Firma Adı</small>
          <input {...notPersonalField} className="ss-in" required maxLength={160} value={displayName} onChange={event => setDisplayName(event.target.value)} placeholder="Ada Moda" data-autofocus /></label>
        <label className="ss-fld"><small>Kısa Ad<FieldHelp label="Kısa Ad">Kurulumda firmayı ayıran tek ad. Sonradan değişmez, firma görmez.</FieldHelp></small>
          <input {...notPersonalField} className="ss-in" required maxLength={40} spellCheck={false} autoCapitalize="none" value={shortName} onChange={event => setTypedShortName(event.target.value)} placeholder="ada-moda" /></label>
      </div>}
      <div className="ss-pair">
        <label className="ss-fld"><small>Sahibinin Adı Soyadı</small>
          <input {...notPersonalField} className="ss-in" required maxLength={160} value={ownerName} onChange={event => setOwnerName(event.target.value)} data-autofocus={tenant ? true : undefined} /></label>
        <label className="ss-fld"><small>Sahibinin E-postası<FieldHelp label="Sahibinin E-postası">Hesabı yoksa bir kez görünen parola üretilir. Hesabı varsa Sahip daveti gider, parolası değişmez; size bir davet kodu gösterilir.</FieldHelp></small>
          <input className="ss-in" type="email" inputMode="email" required maxLength={256} autoComplete="off" spellCheck={false} value={ownerEmail} onChange={event => setOwnerEmail(event.target.value)} placeholder="ad@firma.com" /></label>
      </div>
      <label className="ss-fld"><small>Neden</small>
        <input {...notPersonalField} className="ss-in" required maxLength={512} value={reason} onChange={event => setReason(event.target.value)} placeholder="Örneğin: Ocak 2027 anlaşması" /></label>
      <ReauthFields password={password} onPassword={setPassword} factor={factor} onFactor={setFactor} mfa />
      <SettingsError>{error}</SettingsError>
    </form>
  </Modal>
}
