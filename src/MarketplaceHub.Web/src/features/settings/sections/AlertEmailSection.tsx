import type { ApiAnswer } from '../../../shared/api/api-answer'
import { useState } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { ApiRequestError, hubApi, settingsIfMatch } from '../../../shared/api'
import { FieldHelp, LoadingState } from '../../../shared/components'
import { SettingsNotice, type SettingsNoticeState } from '../SettingsNotifications'
import { queryKeys } from '../../../shared/api/query-keys'
import { useIsHostWorkspace } from '../../host-workspace'
import { useServerDraft } from '../../../shared/hooks/useServerDraft'
import { ReauthInputs, reauthBody, reauthReady } from '../../../shared/reauth'
import { formatSettingsDate, SettingsIcon, SettingsGlyph, SettingsPaneHead, SettingsBar } from '../settings-ui'
import { messageOf } from '../../../shared/message-of'

const maximumAlertRecipients = 5

type AlertEmailSettings = ApiAnswer<'getSettingsAlertEmail'>
type AlertEmailForm = { sender: string; recipients: string[]; password: string; changingPassword: boolean }
const alertEmailForm = (saved: AlertEmailSettings): AlertEmailForm => ({ sender: saved.senderAddress ?? '', recipients: saved.recipients.length ? saved.recipients : [''], password: '', changingPassword: !saved.appPasswordSaved })
const cleanAlertRecipients = (recipients: string[]) => recipients.map(value => value.trim().toLowerCase()).filter(Boolean)

// The Gmail account that sends the alerts (security plan Y1): the server's own on Admin Paneli › Sunucu › Alarm E-postası, another firm's
// on its Ayarlar › Alarm Bildirimleri.
// The app password is write-only: the server never returns it, the form shows "Kayıtlı" and "Değiştir". The host
// keeps a root-only copy for alerts while the panel is down (deploy/scripts/alert-settings-sync.sh).
// A save asks for the signed-in password (and authenticator code) again: it decides who hears of the server's alarms.
export function AlertEmailSettingsSection({ mfa }: { mfa: boolean }) {
  const client = useQueryClient()
  // The server's own alarms go to the installation's workspace; every workspace hears of its own (NewSignInNotice, AlertRecipientNotice).
  const isHost = useIsHostWorkspace()
  const title = isHost ? 'Alarm E-postası' : 'Alarm Bildirimleri'
  const query = useQuery({ queryKey: queryKeys.alertEmailSettings(), queryFn: ({ signal }) => hubApi<ApiAnswer<'getSettingsAlertEmail'>>('/settings/alert-email', { signal }), retry: false })
  const saved = query.data
  // The form starts from the saved settings, and again for every new version (a save here or elsewhere); a refetch of the
  // same version keeps it. The app password field always starts empty.
  const form = useServerDraft<AlertEmailSettings, AlertEmailForm>({
    server: saved ? { value: saved, version: saved.version } : null,
    onServerChange: 'replace',
    toDraft: alertEmailForm,
    initialDraft: () => ({ sender: '', recipients: [''], password: '', changingPassword: false }),
    isDirty: (draft, server) => draft.sender.trim().toLowerCase() !== (server.senderAddress ?? '') || cleanAlertRecipients(draft.recipients).join(',') !== server.recipients.join(',') || draft.password.trim().length > 0
  })
  const { sender, recipients, password, changingPassword } = form.draft
  const edit = (patch: Partial<AlertEmailForm> | ((current: AlertEmailForm) => Partial<AlertEmailForm>)) => form.setDraft(current => ({ ...current, ...(typeof patch === 'function' ? patch(current) : patch) }))
  const setSender = (value: string) => edit({ sender: value })
  const setPassword = (value: string) => edit({ password: value })
  const setChangingPassword = (value: boolean) => edit({ changingPassword: value })
  const setRecipients = (next: (current: string[]) => string[]) => edit(current => ({ recipients: next(current.recipients) }))
  const [busy, setBusy] = useState<'save' | 'test' | null>(null)
  const [notice, setNotice] = useState<SettingsNoticeState | null>(null)
  const [testResult, setTestResult] = useState<{ kind: 'done' | 'bad'; message: string } | null>(null)

  const [ownPassword, setOwnPassword] = useState('')
  const [factor, setFactor] = useState('')

  const cleanRecipients = cleanAlertRecipients(recipients)
  const dirty = form.dirty
  const confirmed = reauthReady(ownPassword, factor, mfa)
  const configured = !!saved?.senderAddress && saved.recipients.length > 0 && saved.appPasswordSaved

  async function save() {
    if (!saved) return
    setBusy('save'); setNotice(null); setTestResult(null)
    try {
      const next = await hubApi<ApiAnswer<'putSettingsAlertEmail'>>(
        '/settings/alert-email',
        { method: 'PUT', headers: settingsIfMatch(saved.version), body: JSON.stringify({ senderAddress: sender.trim(), recipients: cleanRecipients, appPassword: changingPassword ? password : null, ...reauthBody(ownPassword, factor) }) }
      )
      client.setQueryData(queryKeys.alertEmailSettings(), next)
      setOwnPassword('')
      setNotice({ kind: 'success', message: isHost ? 'Alarm e-postası ayarları kaydedildi. Sunucu sonraki alarmda bu ayarları kullanır.' : 'Alarm e-postası ayarları kaydedildi. Sonraki uyarı bu ayarlarla gönderilir.' })
    } catch (reason) {
      setNotice({ kind: 'error', message: messageOf(reason, 'Alarm e-postası ayarları kaydedilemedi.') })
    } finally { setBusy(null); setFactor('') }
  }
  async function sendTest() {
    setBusy('test'); setTestResult(null)
    try {
      const result = await hubApi<ApiAnswer<'postSettingsAlertEmailTest'>>('/settings/alert-email/test', { method: 'POST' })
      setTestResult({ kind: 'done', message: `Test e-postası gönderildi: ${result.recipients.join(', ')}. Gelen kutusunu (ve spam klasörünü) kontrol edin.` })
    } catch (reason) {
      setTestResult({ kind: 'bad', message: messageOf(reason, 'Test e-postası gönderilemedi.') })
    } finally { setBusy(null) }
  }

  const forbidden = query.error instanceof ApiRequestError && query.error.status === 403
  const bar = <SettingsBar own title={title} dirty={dirty} copy={dirty ? 'Kaydedilmemiş değişiklikler var' : saved?.updatedAt ? `Son kayıt ${formatSettingsDate(saved.updatedAt)}` : 'Henüz kaydedilmedi'}>
    <button data-write type="button" className="ss-btn is-primary" disabled={!dirty || busy !== null || !confirmed} title={dirty && !confirmed ? 'Kaydetmek için parolanızı girin.' : undefined}
      onClick={() => void save()}><SettingsIcon name="save" />{busy === 'save' ? 'Kaydediliyor…' : 'Ayarları Kaydet'}</button>
  </SettingsBar>

  return <>
    {notice && <SettingsNotice notice={notice} />}
    <SettingsPaneHead title={title} description={isHost
      ? 'Sağlık izleme, yedek, deploy ve geri alma alarmları bu Gmail hesabından e-postayla gönderilir.'
      : 'Çalışma alanınızın güvenlik uyarıları (yeni cihazdan giriş, alıcı değişikliği) bu Gmail hesabından e-postayla gönderilir.'} />
    <div className="ss-body">
      {
        query.isPending ? <LoadingState>Alarm ayarları yükleniyor…</LoadingState> : forbidden ? <div className="ss-callout"
          role="alert">
          <SettingsIcon name="lock" />
          <span>{isHost ? 'Alarm e-postasını yalnız kurulumun yöneticisi görür ve değiştirir.' : 'Alarm bildirimlerini yalnız hesap sahibi ve yöneticiler görür ve değiştirir.'}</span>
        </div> : query.isError || !saved ? <div className="ss-callout is-danger"
          role="alert">
          <SettingsIcon name="alert" />
          <span>Alarm ayarları alınamadı.</span>
        </div> : <>
        <div className="ss-pair">
          <label className="ss-fld">
            <small>Gönderen Gmail Adresi</small>
            <input className="ss-in" type="email" inputMode="email" autoComplete="off" spellCheck={false} value={sender} maxLength={254} placeholder="ornek.alarm@gmail.com" onChange={event => setSender(event.target.value)} />
          </label>
          <div className="ss-fld">
            <small>Uygulama Şifresi<FieldHelp label="Uygulama Şifresi">
                <b>İki Adımlı Doğrulama</b> açıkken <a href="https://myaccount.google.com/apppasswords"
                  target="_blank"
                  rel="noreferrer">myaccount.google.com/apppasswords</a> sayfasında “Ravencia” adıyla şifre oluşturup 16 harfi yapıştırın. Google hesap şifrenizi girmeyin.</FieldHelp>
            </small>
            {saved.appPasswordSaved && !changingPassword
            ? <div className="ss-in ss-secret">
              <span className="ss-secret-dots" aria-hidden="true">••••••••••••••••</span>
              <span className="ss-secret-state"><SettingsGlyph state="done" />Kayıtlı</span>
              <button type="button" className="ss-btn is-xs" onClick={() => setChangingPassword(true)}>Değiştir</button>
            </div>
            : <div className="ss-alert-row ss-secret-edit">
              <input className="ss-in"
                type="password"
                autoComplete="new-password"
                spellCheck={
                false
              }
                aria-label="Uygulama Şifresi"
                value={
                password
              }
                maxLength={
                40
              }
                placeholder="abcd efgh ijkl mnop"
                onChange={
                event => setPassword(event.target.value)
              } />
              {saved.appPasswordSaved && <button type="button" className="ss-btn is-xs" onClick={() => { setPassword(''); setChangingPassword(false) }}>Vazgeç</button>}
            </div>
            }
          </div>
        </div>
        <div className="ss-fld ss-alert-list" role="group" aria-label="Alıcılar"><small>Alıcılar</small>
          {recipients.map((recipient, index) => <div key={index} className="ss-alert-row">
            <input className="ss-in"
              type="email"
              inputMode="email"
              autoComplete="off"
              spellCheck={
              false
            }
              aria-label={
              `${index + 1}. Alıcı`
            }
              value={
              recipient
            }
              maxLength={
              254
            }
              placeholder="ornek@example.com"
              onChange={
              event => setRecipients(current => current.map((value, position) => position === index ? event.target.value : value))
            } />
            {
              recipients.length > 1 && <button type="button"
                className="ss-btn is-xs is-quiet"
                aria-label={
                `${index + 1}. Alıcıyı Kaldır`
              }
                onClick={
                () => setRecipients(current => current.filter((_, position) => position !== index))
              }>
                <SettingsIcon name="trash" />
              </button>
            }
          </div>)}
        </div>
        <div className="ss-alert-row">
          {recipients.length < maximumAlertRecipients && <button type="button" className="ss-btn" onClick={() => setRecipients(current => [...current, ''])}><SettingsIcon name="plus" />Alıcı Ekle</button>}
          <button data-write type="button" className="ss-btn" disabled={!configured || dirty || busy !== null} onClick={() => void sendTest()}><SettingsIcon name="bell" />{busy === 'test' ? 'Gönderiliyor…' : 'Test E-postası Gönder'}</button>
          {testResult ? <span role="status" className="ss-help"><SettingsGlyph state={testResult.kind} />{testResult.message}</span>
            : <span className="ss-help">{dirty ? 'Test için önce değişiklikleri kaydedin.' : configured ? '' : 'Test için önce gönderen adresi, alıcıları ve uygulama şifresini kaydedin.'}</span>}
        </div>
        {dirty && <div className="ss-pair">
          <ReauthInputs idPrefix="ss-alert" password={ownPassword} onPassword={setOwnPassword} factor={factor} onFactor={setFactor} mfa={mfa}
            disabled={busy !== null} fieldClassName="ss-fld" inputClassName="ss-in" captionClassName="ss-fld-cap" />
        </div>}
      </>}
    </div>
    {saved && !forbidden ? bar : null}
  </>
}
