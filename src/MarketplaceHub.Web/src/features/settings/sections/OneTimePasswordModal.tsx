import { useState } from 'react'
import { Modal } from '../../../shared/components'
import { SettingsCallout, SettingsError, SettingsIcon } from '../settings-ui'

export type OneTimePassword = { title: string; email: string | null; password: string }

// The one-time password is shown once: Escape, the backdrop and X do not close it, only “Parolayı Not Aldım” does
// (scan 25 Nov 2026, D-5; as the MFA recovery codes' “Kodları Sakladım”).
export function OneTimePasswordModal({ oneTime, onCopy, onClose }: { oneTime: OneTimePassword | null; onCopy: () => void; onClose: () => void }) {
  const [note, setNote] = useState('')
  return <Modal open={
    !!oneTime
  }
    title={
    oneTime?.title ?? ''
  }
    description={
    oneTime?.email ?? undefined
  }
    className="ss-modal is-sm"
    onClose={
    () => setNote('Parolayı not aldıktan sonra “Parolayı Not Aldım” ile kapatın; bu parola yeniden gösterilmez.')
  }
    footer={
    <>
      <button type="button" className="ss-btn is-quiet" onClick={onCopy}><SettingsIcon name="copy" />Kopyala</button>
      <span className="ss-modal-note" />
      <button type="button" className="ss-btn is-primary" onClick={() => { setNote(''); onClose() }}>Parolayı Not Aldım</button>
    </>
  }>
    {
      oneTime && <>
        <div className="ss-codes ss-users-otp"><code>{oneTime.password}</code></div>
        <SettingsCallout tone="warn"><b>Bu parola yalnız şimdi gösterilir.</b> Kullanıcıya güvenli bir yoldan iletin; ilk girişte kendi parolasını belirlemesi istenir.</SettingsCallout>
        <SettingsError>{note}</SettingsError>
      </>
    }
  </Modal>
}
