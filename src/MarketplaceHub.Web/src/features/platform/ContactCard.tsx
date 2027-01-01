import { useState, type FormEvent } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi } from '../../shared/api'
import type { ApiAnswer } from '../../shared/api/api-answer'
import { queryKeys } from '../../shared/api/query-keys'
import { notPersonalField } from '../../shared/not-personal-field'
import { RrModal } from '../../shared/ui/rr-modal'
import type { SettingsNoticeState } from '../settings/SettingsNotifications'
import { SettingsCard, SettingsError } from '../settings/settings-ui'
import { messageOf } from '../../shared/message-of'

type Contact = ApiAnswer<'getPlatformContact'>

// How the firms reach whoever runs the panel: one line for the whole installation, shown with every text that sends them there.
export function ContactCard({ onDone }: { onDone: (notice: SettingsNoticeState) => void }) {
  const [open, setOpen] = useState(false)
  const contact = useQuery({ queryKey: queryKeys.platformContactSetting(), queryFn: ({ signal }) => hubApi<Contact>('/platform/contact', { signal }), retry: false })
  return <div className="ss-body">
    <SettingsCard icon="phone" title="İletişim Bilgisi" copy={contact.isError ? 'İletişim bilgisi alınamadı.' : contact.data?.text ?? 'Yazılmadı. Yazınca firmalar size nasıl ulaşacağını giriş ekranında ve Paketim bölümünde görür.'}>
      <button type="button" className="ss-btn" disabled={!contact.data} onClick={() => setOpen(true)} aria-label="İletişim bilgisini düzenle">Düzenle</button>
    </SettingsCard>
    {open && contact.data && <ContactWindow contact={contact.data} onClose={() => setOpen(false)} onDone={onDone} />}
  </div>
}

function ContactWindow({ contact, onClose, onDone }: { contact: Contact; onClose: () => void; onDone: (notice: SettingsNoticeState) => void }) {
  const client = useQueryClient()
  const [text, setText] = useState(contact.text ?? '')
  const [error, setError] = useState('')
  const [busy, setBusy] = useState(false)

  async function submit(event: FormEvent) {
    event.preventDefault()
    setBusy(true); setError('')
    try {
      await hubApi('/platform/contact', { method: 'PUT', headers: contact.version > 0 ? { 'If-Match': `"v${contact.version}"` } : undefined, body: JSON.stringify({ text: text.trim() }) })
      await Promise.all([client.invalidateQueries({ queryKey: queryKeys.platformContactSetting() }), client.invalidateQueries({ queryKey: queryKeys.platformContact() })])
      onClose()
      onDone({ kind: 'success', message: text.trim() ? 'İletişim bilgisi kaydedildi.' : 'İletişim bilgisi kaldırıldı.' })
    } catch (failure) { setError(messageOf(failure, 'İletişim bilgisi kaydedilemedi.')) } finally { setBusy(false) }
  }

  return <RrModal title="İletişim Bilgisi" size="sm" locked={busy} container={document.querySelector('main')} layerClass="ss-page pt-layer" onClose={onClose}
    foot={<><span className="rr-note" /><button type="button" className="ss-btn" disabled={busy} onClick={onClose}>Vazgeç</button>
      <button type="submit" form="pt-contact" className="ss-btn is-primary" disabled={busy}>{busy ? 'Kaydediliyor…' : 'Kaydet'}</button></>}>
    <form id="pt-contact" className="ss-stack" onSubmit={event => void submit(event)}>
      <label className="ss-fld"><small>Telefon ya da E-posta</small>
        <input {...notPersonalField} className="ss-in" maxLength={120} data-autofocus value={text} onChange={event => setText(event.target.value)} aria-describedby="pt-contact-public" /></label>
      <p id="pt-contact-public" className="ss-faint">Giriş ekranında herkese görünür. Boş bırakırsanız gösterilmez.</p>
      <SettingsError>{error}</SettingsError>
    </form>
  </RrModal>
}
