import { useCallback, useEffect, useState, type FormEvent } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { ApiRequestError, hubApi, isSignedOutProblem } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import type { PushApnsRequest, PushKindsRequest } from '../../../shared/api/generated/api-types'
import { queryKeys } from '../../../shared/api/query-keys'
import { FieldHelp, LoadingState, Modal } from '../../../shared/components'
import { isNativeApp } from '../../../shared/native-app'
import { disablePush, enablePush, pushPermission, PushRegistrationError, type PushPermission } from '../../../shared/native-push'
import { pushTurnedOn } from '../../../shared/native-push-device'
import { SettingsGlyph, SettingsIcon, SettingsPaneHead, SettingsSwitch } from '../settings-ui'

/** apnsKeyId: the stored key's id, sent to the owner only. The key itself never comes back. */
type PushSettings = ApiAnswer<'getNotificationsPush'>

/** The server's sentence or the panel's own; a dropped connection or the phone says why in English, so the fallback stands in. An ended session says nothing here: hubApi has opened the sign-in window. */
function messageOf(reason: unknown, fallback: string) {
  if (reason instanceof ApiRequestError && isSignedOutProblem(reason.status, reason.code)) return ''
  return (reason instanceof ApiRequestError || reason instanceof PushRegistrationError) && reason.message ? reason.message : fallback
}
const Failure = ({ message }: { message: string }) => message ? <span className="ss-ferr" role="alert"><SettingsGlyph state="bad" />{message}</span> : null

// Ayarlar › Güvenlik ve Oturumlar › Telefon Bildirimleri, for every role: this phone (in the iOS app only), which kinds
// the signed-in person's phones get, and for the owner the key the server sends with.
export function PushNotificationsSection({ role }: { role: string | null | undefined }) {
  const settings = useQuery({ queryKey: queryKeys.pushSettings(), queryFn: ({ signal }) => hubApi<PushSettings>('/notifications/push', { signal }) })
  return <>
    <SettingsPaneHead section="push" description="Seçtiğiniz bildirimler, uygulama kapalıyken de iPhone’unuza gelir." />
    <div className="ss-body">
      {settings.isPending ? <LoadingState>Telefon bildirimleri yükleniyor…</LoadingState> : !settings.data ? <div role="alert" className="ss-callout is-danger"><SettingsIcon name="alert" /><span>Telefon bildirimleri alınamadı.</span></div> : <>
        <PhoneCard configured={settings.data.configured} />
        <KindSwitches kinds={settings.data.kinds} />
        {(role ?? '').toUpperCase() === 'OWNER' && <ApnsKeyBlock settings={settings.data} />}
      </>}
    </div>
  </>
}

/** What the phone's row says. Permission is null until iOS has answered. */
function phoneNote(permission: PushPermission | null, on: boolean, configured: boolean) {
  if (!isNativeApp()) return 'Bildirimler iPhone uygulamasından açılır.'
  if (permission === 'unavailable') return 'Bildirimler için uygulamayı güncelleyin.'
  if (permission === 'denied') return 'iPhone Ayarları › Bildirimler › Ravencia bölümünden izin verin.'
  if (!configured) return 'Bildirim gönderimi henüz kurulmadı.'
  return on ? 'Seçtiğiniz bildirimler bu telefona gelir.' : 'Açınca seçtiğiniz bildirimler bu telefona gelir.'
}

function PhoneCard({ configured }: { configured: boolean }) {
  const [permission, setPermission] = useState<PushPermission | null>(null)
  const [on, setOn] = useState(pushTurnedOn)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const read = useCallback(() => { pushPermission().then(setPermission).catch(() => undefined) }, [])
  // Read again on the way back from iPhone Ayarları, where the person may have changed the permission.
  useEffect(() => {
    read()
    document.addEventListener('visibilitychange', read)
    return () => document.removeEventListener('visibilitychange', read)
  }, [read])
  async function change() {
    setBusy(true); setError('')
    try {
      if (on) await disablePush()
      else setPermission(await enablePush())
    } catch (reason) {
      setError(messageOf(reason, on ? 'Bildirimler kapatılamadı.' : 'Bildirimler açılamadı.'))
    } finally {
      setOn(pushTurnedOn())
      setBusy(false)
    }
  }
  const known = permission !== null && permission !== 'unavailable'
  const active = on && permission === 'granted'
  // A phone that is on can always be turned off; turning on needs iOS's leave and a server that sends.
  const offered = known && (on || configured && permission !== 'denied')
  return <>
    <div className="ss-auth">
      <span className="ss-tile is-lg"><SettingsIcon name="phone" /></span>
      <div className="ss-auth-main">
        <h3><span>{isNativeApp() ? 'Bu Telefon' : 'iPhone Uygulaması'}</span>{known && <span className={`ss-tag${active ? ' is-ink' : ''}`}><SettingsGlyph state={active ? 'done' : 'none'} />{active ? 'Açık' : 'Kapalı'}</span>}</h3>
        <p className="ss-auth-copy">{phoneNote(permission, on, configured)}</p>
      </div>
      {offered && <div className="ss-auth-side">
        <button type="button" className={`ss-btn${on ? '' : ' is-primary'}`} disabled={busy} onClick={() => void change()}><SettingsIcon name="bell" />{on ? 'Bildirimleri Kapat' : 'Bildirimleri Aç'}</button>
      </div>}
    </div>
    <Failure message={error} />
  </>
}

function KindSwitches({ kinds }: { kinds: PushSettings['kinds'] }) {
  const client = useQueryClient()
  const save = useMutation({
    mutationFn: ({ kind, enabled }: { kind: string; enabled: boolean }) => hubApi<PushSettings>('/notifications/push/kinds', { method: 'PUT', body: JSON.stringify({ kinds: { [kind]: enabled } } satisfies PushKindsRequest) }),
    onSuccess: next => client.setQueryData(queryKeys.pushSettings(), next)
  })
  // The switch being saved shows its new value until the server answers; an error lets the old one show again.
  const saving = save.isPending ? save.variables : null
  return <div className="ss-fld" role="group" aria-label="Bildirim Türleri">
    <small>Bildirim Türleri</small>
    <div className="ss-pair">{kinds.map(item => {
      const own = saving?.kind === item.kind
      return <SettingsSwitch key={item.kind} label={item.label} checked={own ? saving.enabled : item.enabled} disabled={saving !== null && !own} onChange={enabled => { if (!saving) save.mutate({ kind: item.kind, enabled }) }} />
    })}</div>
    <Failure message={save.error ? messageOf(save.error, 'Bildirim türü kaydedilemedi.') : ''} />
  </div>
}

/** The key Apple gives the owner for sending. The file is read only for the request: its text is never kept or shown. */
function ApnsKeyBlock({ settings }: { settings: PushSettings }) {
  const client = useQueryClient()
  const [keyId, setKeyId] = useState('')
  const [teamId, setTeamId] = useState('')
  const [file, setFile] = useState<File | null>(null)
  const [confirming, setConfirming] = useState(false)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const complete = keyId.trim() !== '' && teamId.trim() !== '' && file !== null
  async function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (!complete || busy) return
    setBusy(true); setError('')
    try {
      const body = JSON.stringify({ keyId: keyId.trim(), teamId: teamId.trim(), privateKey: await file.text() } satisfies PushApnsRequest)
      const next = await hubApi<PushSettings>('/notifications/push/apns', { method: 'PUT', body })
      setKeyId(''); setTeamId(''); setFile(null)
      client.setQueryData(queryKeys.pushSettings(), next)
    } catch (reason) { setError(messageOf(reason, 'APNs anahtarı kaydedilemedi.')) } finally { setBusy(false) }
  }
  async function remove() {
    setBusy(true); setError('')
    try {
      await hubApi('/notifications/push/apns', { method: 'DELETE' })
      await client.invalidateQueries({ queryKey: queryKeys.pushSettings() })
    } catch (reason) { setError(messageOf(reason, 'APNs anahtarı kaldırılamadı.')) } finally { setBusy(false); setConfirming(false) }
  }
  return <div className="ss-fld" role="group" aria-label="APNs Anahtarı">
    <small>APNs Anahtarı<FieldHelp label="APNs Anahtarı">Apple Developer hesabındaki Keys sayfasında oluşturulan anahtar; bildirimler bununla gönderilir. Şifreli saklanır; ekranda ve kayıtlarda görünmez.</FieldHelp></small>
    {settings.configured ? <div className="ss-auth">
      <span className="ss-tile is-lg"><SettingsIcon name="lock" /></span>
      <div className="ss-auth-main">
        <h3><span className="ss-tag is-ink"><SettingsGlyph state="done" />Kurulu</span></h3>
        {settings.apnsKeyId && <p className="ss-auth-copy">Key ID <b>{settings.apnsKeyId}</b></p>}
      </div>
      <div className="ss-auth-side"><button type="button" className="ss-btn is-danger" disabled={busy} onClick={() => setConfirming(true)}><SettingsIcon name="trash" />Kaldır</button></div>
    </div> : <form className="ss-pair" onSubmit={event => void save(event)}>
      <label className="ss-fld"><small>Key ID</small><input className="ss-in" autoComplete="off" spellCheck={false} maxLength={20} value={keyId} onChange={event => setKeyId(event.target.value)} /></label>
      <label className="ss-fld"><small>Team ID</small><input className="ss-in" autoComplete="off" spellCheck={false} maxLength={20} value={teamId} onChange={event => setTeamId(event.target.value)} /></label>
      <label className="ss-fld"><small>.p8 Dosyası</small><input className="ss-in ss-push-file" type="file" accept=".p8" onChange={event => setFile(event.target.files?.[0] ?? null)} /></label>
      <div className="ss-alert-row"><button type="submit" className="ss-btn is-primary" disabled={!complete || busy}><SettingsIcon name="save" />{busy ? 'Kaydediliyor…' : 'Kaydet'}</button></div>
    </form>}
    <Failure message={error} />
    <Modal open={confirming} title="APNs Anahtarını Kaldır" className="ss-modal is-sm" onClose={() => { if (!busy) setConfirming(false) }} footer={<>
      <button type="button" className="ss-btn" disabled={busy} onClick={() => setConfirming(false)}>Vazgeç</button>
      <button type="button" className="ss-btn is-danger is-solid" disabled={busy} onClick={() => void remove()}>{busy ? 'Kaldırılıyor…' : 'Kaldır'}</button>
    </>}>
      <div className="ss-callout is-warn"><SettingsIcon name="alert" /><span><b>Telefonlara bildirim gönderimi durur.</b> Yeniden başlatmak için anahtar dosyasını tekrar yüklemeniz gerekir.</span></div>
    </Modal>
  </div>
}
