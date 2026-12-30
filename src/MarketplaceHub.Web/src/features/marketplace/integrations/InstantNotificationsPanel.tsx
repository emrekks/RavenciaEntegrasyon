import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi } from '../../../shared/api'
import { Busy, ErrorBox, TitleHint, FieldLabel } from '../../../shared/components'
import { copyText } from '../../../shared/copy-text'
import { newIdempotencyKey } from '../../../shared/idempotency'
import { webhookSetupText, type WebhookSetup } from '../webhook-setup'
import { instantNotificationsQueryKey, instantNotificationStateLabel, routeOnlyWebhookMessage, type InstantNotificationStatus } from '../instant-notification-status'
import { RrModal } from '../../../shared/ui/rr-components'
import { failureNotice } from '../../../shared/notifications'
import { formatIstanbul } from '../../../shared/format-date'
import { IntegrationFeedback } from '../shared'
import { IntegrationFeedbackToast } from './IntegrationFeedbackToast'

// Order notifications (webhook). Trendyol: turning them on registers the panel's address at
// Trendyol, so it is done only here, after the user confirms what will be registered.
// Hepsiburada registers by hand: the panel prepares the address and credentials and shows, once,
// the text the seller sends Hepsiburada; nothing is sent to Hepsiburada.
export function InstantNotificationsPanel({ connectionId, connectionActive, platformCode }: { connectionId: string; connectionActive: boolean; platformCode: string }) {
  const hepsiburada = platformCode === 'HEPSIBURADA'
  const shopify = platformCode === 'SHOPIFY'
  const marketplaceName = shopify ? 'Shopify' : hepsiburada ? 'Hepsiburada' : 'Trendyol'
  const [setup, setSetup] = useState<WebhookSetup | null>(null)
  const [clientSecret, setClientSecret] = useState('')
  const client = useQueryClient()
  const status = useQuery({ queryKey: instantNotificationsQueryKey(connectionId), queryFn: ({ signal }) => hubApi<InstantNotificationStatus>(`/connections/${connectionId}/instant-notifications`, { signal }), staleTime: 30_000 })
  // The text holds a password that is shown once: a copy the browser refuses must not look like one that worked.
  const copySetup = async (text: string) => setFeedback(await copyText(text)
    ? { kind: 'success', message: 'Metin kopyalandı.' }
    : { kind: 'error', message: 'Metin kopyalanamadı. Yukarıdaki metni seçip elle kopyalayın.' })
  const [confirm, setConfirm] = useState<'on' | 'off' | 'restore' | 'adopt' | null>(null)
  const [feedback, setFeedback] = useState<IntegrationFeedback | null>(null)
  const change = useMutation({
    mutationFn: (on: boolean) => hubApi<InstantNotificationStatus>(`/connections/${connectionId}/instant-notifications`, on
      ? { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() }, ...(shopify && clientSecret.trim() ? { body: JSON.stringify({ clientSecret: clientSecret.trim() }) } : {}) }
      : { method: 'DELETE', headers: { 'Idempotency-Key': newIdempotencyKey() } }),
    onSuccess: (next, on) => {
      client.setQueryData(instantNotificationsQueryKey(connectionId), { ...next, setup: null })
      setConfirm(null)
      setSetup(on ? next.setup ?? null : null)
      setClientSecret('')
      setFeedback({ kind: 'success', message: on
        ? hepsiburada ? 'Webhook bilgileri hazırlandı. Aşağıdaki metni Hepsiburada’ya iletin; şifre yalnız şimdi gösteriliyor.' : `Webhook açıldı. ${marketplaceName} yeni siparişleri ve durum değişikliklerini artık doğrudan panele gönderecek.`
        : 'Webhook kapatıldı. Siparişler düzenli kontrolle gelmeye devam ediyor.' })
    },
    onError: reason => { setConfirm(null); setFeedback(failureNotice(reason, 'Webhook ayarı değiştirilemedi.')) }
  })
  // Hepsiburada keeps the address and password it was given: a definition closed and prepared again before
  // Hepsiburada had the new one is made the active one again, so Hepsiburada need not set it up again.
  const restore = useMutation({
    // It names the definition the window showed: the server answers 409 when it would now restore another one.
    mutationFn: () => hubApi<InstantNotificationStatus>(
      `/connections/${connectionId}/instant-notifications`,
      { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() }, body: JSON.stringify({ restorePrevious: true, restorePreparedAt: status.data?.previousPreparedAt ?? null }) }
    ),
    onSuccess: next => {
      client.setQueryData(instantNotificationsQueryKey(connectionId), { ...next, setup: null })
      setConfirm(null)
      setSetup(null)
      setFeedback({ kind: 'success', message: 'Önceki tanım geri yüklendi. Hepsiburada’ya ilettiğiniz adres ve şifre yeniden geçerli.' })
    },
    onError: reason => { setConfirm(null); setFeedback(failureNotice(reason, 'Önceki tanım geri yüklenemedi.')); void status.refetch() }
  })
  // The definition a test (SIT) store was given, when Hepsiburada was asked to set that one up for the live store: it
  // moves here with its address, user and password; this connection's own unused definition is kept to restore.
  const adopt = useMutation({
    mutationFn: () => hubApi<InstantNotificationStatus>(`/connections/${connectionId}/instant-notifications`, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() }, body: JSON.stringify({ adoptFromInactive: true }) }),
    onSuccess: next => {
      client.setQueryData(instantNotificationsQueryKey(connectionId), { ...next, setup: null })
      setConfirm(null)
      setSetup(null)
      setFeedback({ kind: 'success', message: 'Test mağazasının tanımı bu bağlantıya taşındı. Hepsiburada’ya ilettiğiniz adres ve şifre artık bu bağlantıya bildirim getirir.' })
    },
    onError: reason => { setConfirm(null); setFeedback(failureNotice(reason, 'Tanım taşınamadı.')) }
  })
  const busy = change.isPending || restore.isPending || adopt.isPending
  const data = status.data
  // CALLED_WHILE_OFF comes with or without an open definition: only one with an opening date is registered.
  const calledWhileOff = data?.state === 'CALLED_WHILE_OFF'
  const registered = data != null && data.state !== 'OFF' && data.state !== 'UNSUPPORTED' && !(calledWhileOff && !data.registeredAt)
  const time = (value: string | null) => value ? formatIstanbul(value, { dateStyle: 'medium', timeStyle: 'short' }) : '—'
  return <section className="panel instant-notifications-panel">
    <div className="cs-sec-head"><h3>Webhook<TitleHint label="Webhook">{hepsiburada
      ? 'Hepsiburada webhook’u talebinizle tanımlar: panel adres ve giriş bilgilerini hazırlar, siz iletirsiniz. Düzenli kontrol yedek olarak sürer.'
      : `Açıkken ${marketplaceName} yeni sipariş ve durum değişikliklerini beklemeden panele bildirir. Düzenli kontrol yedek olarak sürer.`}</TitleHint></h3></div>
    {status.isLoading && <Busy />}
    {status.isError && <ErrorBox error={status.error} onRetry={() => void status.refetch()} />}
    {data && <>
      <div className="instant-notifications-status" data-state={data.state}>
        <div><small>Durum</small><strong><i aria-hidden="true" />{instantNotificationStateLabel(data.state, platformCode)}</strong></div>
        {data.state !== 'UNSUPPORTED' && <div className="instant-notifications-actions">
        {hepsiburada && data.adoptableFrom && <button type="button" className="secondary" disabled={!connectionActive || busy} onClick={() => setConfirm('adopt')}>Test Mağazasının Tanımını Kullan</button>}
        {hepsiburada && data.previousPreparedAt && <button type="button" className="secondary" disabled={!connectionActive || busy} onClick={() => setConfirm('restore')}>Önceki Tanımı Geri Yükle</button>}
        {registered
          ? <button type="button" className="secondary" disabled={busy} onClick={() => setConfirm('off')}>Webhook’u Kapat</button>
          : <button data-write type="button"
            disabled={
            !connectionActive || busy || !data.endpoint
          }
            title={
            !connectionActive ? 'Bağlantı aktif olmalı.' : !data.endpoint ? 'Panelin dışarıdan erişilen HTTPS adresi tanımlı değil.' : undefined
          }
            onClick={
            () => setConfirm('on')
          }>
            {hepsiburada ? 'Webhook Bilgilerini Hazırla' : 'Webhook’u Aç'}
          </button>
          }
      </div>}
      </div>
      {registered && <dl className="instant-notifications-facts">
        <div><dt>Açıldığı Tarih</dt><dd>{time(data.registeredAt)}</dd></div>
        <div><dt>Son Bildirim</dt><dd>{time(data.lastReceivedAt)}</dd></div>
        <div><dt>Son 24 Saat</dt><dd>{data.receivedLast24Hours.toLocaleString('tr-TR')} bildirim</dd></div>
        {data.lastRejectedAt && <div><dt>Son Reddedilen</dt><dd>{time(data.lastRejectedAt)}</dd></div>}
      </dl>}
      {registered && data.lastRejectedReason && !calledWhileOff && <p className="instant-notifications-message is-danger" role="alert">{data.lastRejectedReason}</p>}
      {registered && shopify && data.routeOnly && <p className="instant-notifications-message" role="note">{routeOnlyWebhookMessage}</p>}
      {data.message
        ? calledWhileOff
          // The marketplace calls an address the panel refuses: a warning, and the refusal record says the same once.
          ? <p className="instant-notifications-message is-danger" role="alert">{data.message}</p>
          : <p className="instant-notifications-message" role="status">{data.message}</p>
        : !registered && !connectionActive && data.state !== 'UNSUPPORTED' && <p className="instant-notifications-message">Webhook’u açmak için önce bağlantıyı aktif edin.</p>}
      {setup && <div className="instant-notifications-setup">
        <p>Bu metni Hepsiburada’ya (Satıcı Paneli → Yardım Merkezi → Talepler → “API ENTEGRASYON”) iletin. Şifre yeniden gösterilmez; kaybolursa webhook’u kapatıp yeniden hazırlayın.</p>
        <pre>{webhookSetupText(setup)}</pre>
        <button type="button" className="secondary" onClick={() => void copySetup(webhookSetupText(setup))}>Metni Kopyala</button>
      </div>}
    </>}
    {
      confirm === 'on' && data && hepsiburada && <RrModal title="Webhook Bilgilerini Hazırla"
        desc="Panel kendi tarafında bir adres ve giriş bilgisi üretecek; Hepsiburada’ya istek gönderilmez."
        size="sm"
        locked={
        change.isPending
      }
        onClose={
        () => setConfirm(null)
      }
        foot={
        <>
          <span className="rr-note" />
          <button type="button" className="rr-btn" disabled={change.isPending} onClick={() => setConfirm(null)}>Vazgeç</button>
          <button type="button" className="rr-btn rr-primary" disabled={change.isPending} onClick={() => change.mutate(true)}>{change.isPending ? 'Hazırlanıyor…' : 'Hazırla'}</button>
        </>
      }>
      <ul className="instant-notifications-terms">
        <li><strong>Adres:</strong> {data.endpoint}</li>
        <li><strong>Olaylar:</strong> yeni sipariş ve paket, iptal, paket bozma, kargoya verildi, teslim edildi, teslim edilemedi, adres değişikliği ve iade talepleri</li>
        <li>Hepsiburada önce test ortamında (SIT) tanımlar; test başarılı olunca canlı için aynı adımları tekrarlarsınız.</li>
        <li>İlk bildirim gelene kadar siparişler düzenli kontrolle gelmeye devam eder.</li>
      </ul>
    </RrModal>}
    {
      confirm === 'on' && data && shopify && <RrModal title="Webhook’u Aç"
        desc="Shopify’a sipariş bildirimi abonelikleri kaydedilecek."
        size="sm"
        locked={
        change.isPending
      }
        onClose={
        () => setConfirm(null)
      }
        foot={
        <>
          <span className="rr-note" />
          <button type="button" className="rr-btn" disabled={change.isPending} onClick={() => setConfirm(null)}>Vazgeç</button>
          <button data-write type="button" className="rr-btn rr-primary" disabled={change.isPending} onClick={() => change.mutate(true)}>{change.isPending ? 'Açılıyor…' : 'Webhook’u Aç'}</button>
        </>
      }>
      <ul className="instant-notifications-terms">
        <li><strong>Adres:</strong> {data.endpoint}</li>
        <li><strong>Olaylar:</strong> sipariş oluşturuldu, güncellendi, iptal edildi, gönderildi, kısmen gönderildi ve para iadesi</li>
        <li>Bildirim yalnız hangi siparişin değiştiğini söyler; panel o siparişi mevcut Shopify bağlantısıyla yeniden okur.</li>
        <li>Shopify başarısız gönderimlerden sonra bir aboneliği kaldırırsa panel dış yazma açıkken bir saat içinde yeniden oluşturur.</li>
      </ul>
      <label className="instant-notifications-secret">
        <FieldLabel text="Uygulama Gizli Anahtarı (İsteğe Bağlı)"
          helpId="shopify-webhook-secret-help"
          help="Girilirse panel Shopify bildirimlerinin imzasını da doğrular; önerilir. Boşsa bildirimler yalnız gizli adres ve mağaza adıyla kabul edilir. Uygulamanın API kimlik bilgilerindeki “API secret key” gerekir (API key veya Admin API token değil); yanlışsa bildirimler reddedilir. Şifreli saklanır." />
        <input type="password" autoComplete="off" value={clientSecret} onChange={event => setClientSecret(event.target.value)} placeholder="API secret key" aria-describedby="shopify-webhook-secret-help" />
      </label>
    </RrModal>}
    {
      confirm === 'on' && data && !hepsiburada && !shopify && <RrModal title="Webhook’u Aç"
        desc="Trendyol’a bir bildirim adresi kaydedilecek."
        size="sm"
        locked={
        change.isPending
      }
        onClose={
        () => setConfirm(null)
      }
        foot={
        <>
          <span className="rr-note" />
          <button type="button" className="rr-btn" disabled={change.isPending} onClick={() => setConfirm(null)}>Vazgeç</button>
          <button data-write type="button" className="rr-btn rr-primary" disabled={change.isPending} onClick={() => change.mutate(true)}>{change.isPending ? 'Açılıyor…' : 'Webhook’u Aç'}</button>
        </>
      }>
      <ul className="instant-notifications-terms">
        <li><strong>Adres:</strong> {data.endpoint}</li>
        <li><strong>Olaylar:</strong> tüm sipariş durumları (oluşturuldu, hazırlanıyor, faturalandı, kargoda, teslim edildi, teslim edilemedi, iptal, iade ve diğerleri)</li>
        <li><strong>Ülkeler:</strong> tüm vitrinler (Türkiye ve yurt dışı)</li>
        <li>Trendyol bildirimleri durdurursa (örneğin sunucu kapalıyken) panel dış yazma açıkken bir saat içinde yeniden açar; aradaki değişiklikler düzenli kontrolle alınır.</li>
      </ul>
    </RrModal>}
    {
      confirm === 'off' && <RrModal title="Webhook’u Kapat"
        desc={
        hepsiburada ? "Paneldeki adres ve giriş bilgileri geçersiz olacak; Hepsiburada’dan tanımı kaldırmasını da isteyin." : `${marketplaceName}’daki bildirim kaydı silinecek.`
      }
        size="sm"
        locked={
        change.isPending
      }
        onClose={
        () => setConfirm(null)
      }
        foot={
        <>
          <span className="rr-note" />
          <button type="button" className="rr-btn" disabled={change.isPending} onClick={() => setConfirm(null)}>Vazgeç</button>
          <button data-write type="button" className="rr-btn rr-primary" disabled={change.isPending} onClick={() => change.mutate(false)}>{change.isPending ? 'Kapatılıyor…' : 'Bildirimleri Kapat'}</button>
        </>
      }>
      {hepsiburada && data?.lastReceivedAt && <p>Bu tanıma Hepsiburada’dan bildirim geliyor (son: {time(data.lastReceivedAt)}); kapatılınca Hepsiburada’nın istekleri 404 ile reddedilir.</p>}
      <p>Siparişler ve durum değişiklikleri düzenli kontrolle (2 dakikada bir) gelmeye devam eder.</p>
    </RrModal>}
    {confirm === 'restore' && data?.previousPreparedAt && <RrModal title="Önceki Tanımı Geri Yükle" desc={data.previousLastReceivedAt
      ? `Son bildirimi ${time(data.previousLastReceivedAt)} tarihinde alan tanım (${time(data.previousPreparedAt)} tarihinde hazırlanan adres ve şifre) geri yüklenecek.`
      : `${time(data.previousPreparedAt)} tarihinde hazırlanan, hiç bildirim almamış tanımın adresi ve şifresi yeniden geçerli olur.`
      }
      size="sm"
      locked={
      restore.isPending
      }
      onClose={
      () => setConfirm(null)
      }
      foot={
      <>
        <span className="rr-note" />
        <button type="button" className="rr-btn" disabled={restore.isPending} onClick={() => setConfirm(null)}>Vazgeç</button>
        <button data-write type="button" className="rr-btn rr-primary" disabled={restore.isPending} onClick={() => restore.mutate()}>{restore.isPending ? 'Geri Yükleniyor…' : 'Geri Yükle'}</button>
      </>
      }>
      <ul className="instant-notifications-terms">
        {data.previousLastRefusedAt && <li><strong>Bu Adrese İstek Geliyor</strong> (son: {time(data.previousLastRefusedAt)}); isteği gönderenin kim olduğu doğrulanamaz. Geri yüklenince bu adrese gelen istekler kabul edilir.</li>}
        {data.previousClosedByHandAt && <li><strong>Bu tanımı {time(data.previousClosedByHandAt)} tarihinde siz kapattınız.</strong></li>}
        <li>Hepsiburada’ya ilettiğiniz bilgiler o tarihte hazırlananlarsa, Hepsiburada’nın yeniden tanımlama yapması gerekmez.</li>
        {registered && <li>Silinecek tanım: şu anki, {time(data.registeredAt)} tarihinde hazırlanan ve hiç bildirim almamış tanım; adresine gelen istekler reddedilir.</li>}
        <li>İlk bildirim gelene kadar siparişler düzenli kontrolle gelmeye devam eder.</li>
      </ul>
    </RrModal>}
    {
      confirm === 'adopt' && data?.adoptableFrom && <RrModal title="Test Mağazasının Tanımını Kullan"
        desc={
        `${data.adoptableFrom.connectionName} (${data.adoptableFrom.environment}) bağlantısında ${time(data.adoptableFrom.preparedAt)} tarihinde hazırlanan adres, kullanıcı adı ve şifre bu bağlantıya taşınır.`
      }
        size="sm"
        locked={
        adopt.isPending
      }
        onClose={
        () => setConfirm(null)
      }
        foot={
        <>
          <span className="rr-note" />
          <button type="button" className="rr-btn" disabled={adopt.isPending} onClick={() => setConfirm(null)}>Vazgeç</button>
          <button type="button" className="rr-btn rr-primary" disabled={adopt.isPending} onClick={() => adopt.mutate()}>{adopt.isPending ? 'Taşınıyor…' : 'Taşı'}</button>
        </>
      }>
      <ul className="instant-notifications-terms">
        <li>Hepsiburada’ya bu bilgileri ilettiyseniz, Hepsiburada’dan gelen bildirimler artık bu bağlantıya işlenir; yeniden tanımlama gerekmez.</li>
        {registered && <li>Şu anki tanım {time(data.registeredAt)} tarihinde hazırlandı ve hiç bildirim almadı; kapanır, “Önceki Tanımı Geri Yükle” ile geri alınabilir.</li>}
        <li>Test bağlantısındaki tanım oradan kalkar; test bağlantısı pasif kalır.</li>
        <li>İlk bildirim gelene kadar siparişler düzenli kontrolle gelmeye devam eder.</li>
      </ul>
    </RrModal>}
    <IntegrationFeedbackToast feedback={feedback} connectionId={connectionId} onClose={() => setFeedback(null)} />
  </section>
}
