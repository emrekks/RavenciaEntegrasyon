import { useCallback, useEffect, useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { ApiRequestError, hubApi, isSignedOutProblem } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import type { PushKindsRequest } from '../../../shared/api/generated/api-types'
import { queryKeys } from '../../../shared/api/query-keys'
import { LoadingState } from '../../../shared/components'
import { isNativeApp } from '../../../shared/native-app'
import { disablePush, enablePush, pushPermission, PushRegistrationError, settledPushTurnedOn, type PushPermission } from '../../../shared/native-push'
import { pushTurnedOn } from '../../../shared/native-push-device'
import { SettingsGlyph, SettingsIcon, SettingsPaneHead, SettingsSwitch } from '../settings-ui'

/** configured: the server can send notifications at all. */
type PushSettings = ApiAnswer<'getNotificationsPush'>

/** The server's sentence or the panel's own; a dropped connection or the phone says why in English, so the fallback stands in. An ended session says nothing here: hubApi has opened the sign-in window. */
function messageOf(reason: unknown, fallback: string) {
  if (reason instanceof ApiRequestError && isSignedOutProblem(reason.status, reason.code)) return ''
  return (reason instanceof ApiRequestError || reason instanceof PushRegistrationError) && reason.message ? reason.message : fallback
}
const Failure = ({ message }: { message: string }) => message ? <span className="ss-ferr" role="alert"><SettingsGlyph state="bad" />{message}</span> : null

// Ayarlar › Güvenlik ve Oturumlar › Telefon Bildirimleri, for every role: this phone (in the iOS app only) and which kinds
// the signed-in person's phones get.
export function PushNotificationsSection() {
  const settings = useQuery({ queryKey: queryKeys.pushSettings(), queryFn: ({ signal }) => hubApi<PushSettings>('/notifications/push', { signal }) })
  return <>
    <SettingsPaneHead section="push" description="Seçtiğiniz bildirimler, uygulama kapalıyken de iPhone’unuza gelir." />
    <div className="ss-body">
      {settings.isPending ? <LoadingState>Telefon bildirimleri yükleniyor…</LoadingState> : !settings.data ? <div role="alert" className="ss-callout is-danger"><SettingsIcon name="alert" /><span>Telefon bildirimleri alınamadı.</span></div> : <>
        <PhoneCard configured={settings.data.configured} />
        <KindSwitches kinds={settings.data.kinds} />
      </>}
    </div>
  </>
}

/** What the phone's row says. Permission is null until iOS has answered. */
function phoneNote(permission: PushPermission | null, on: boolean, configured: boolean) {
  if (!configured) return 'Telefon bildirimleri bu kurulumda henüz açılmadı.'
  if (!isNativeApp()) return 'Bildirimler iPhone uygulamasından açılır.'
  if (permission === 'unavailable') return 'Bildirimler için uygulamayı güncelleyin.'
  if (permission === 'denied') return 'iPhone Ayarları › Bildirimler › Ravencia bölümünden izin verin.'
  return on ? 'Seçtiğiniz bildirimler bu telefona gelir.' : 'Açınca seçtiğiniz bildirimler bu telefona gelir.'
}

function PhoneCard({ configured }: { configured: boolean }) {
  const [permission, setPermission] = useState<PushPermission | null>(null)
  const [on, setOn] = useState(pushTurnedOn)
  // Until a registration under way has ended, a phone that is not on yet is not called off either.
  const [settled, setSettled] = useState(false)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const read = useCallback(() => {
    pushPermission().then(setPermission).catch(() => undefined)
    void settledPushTurnedOn().then(now => { setOn(now); setSettled(true) })
  }, [])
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
  const known = permission !== null && permission !== 'unavailable' && (on || settled)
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
