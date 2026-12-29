import type { ApiAnswer } from '../../../shared/api/api-answer'
import { useState } from 'react'
import { Link } from 'react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi } from '../../../shared/api'
import { TitleHint, useConfirmDialog } from '../../../shared/components'
import { newIdempotencyKey } from '../../../shared/idempotency'
import { useJobOutcomeNotice } from '../../../shared/job-outcome-notice'
import { failureNotice } from '../../../shared/notifications'
import { useLacksElevatedRole } from '../../elevated-role'
import { IntegrationFeedback } from '../shared'
import { PanelSelect } from '../../../shared/PanelSelect'
import { queryKeys } from '../../../shared/api/query-keys'
import { IntegrationFeedbackToast } from './IntegrationFeedbackToast'
import { notPersonalField } from '../../../shared/not-personal-field'
import type { ClosedPriceStockFlow } from './integration-helpers'

export function PazaramaSaleStatusPanel({ connectionId, writesEnabled, connectionActive }: { connectionId: string; writesEnabled: boolean; connectionActive: boolean }) {
  const [barcodes, setBarcodes] = useState('')
  const [feedback, setFeedback] = useState<IntegrationFeedback | null>(null)
  const followJobs = useJobOutcomeNotice()
  const codes = barcodes.split(/[\s,;]+/).map(code => code.trim()).filter(Boolean)
  const send = useMutation({
    mutationFn: (close: boolean) => hubApi<ApiAnswer<'postConnectionsByConnectionIdSaleStatusJobs'>>(
      `/connections/${connectionId}/sale-status-jobs`,
      { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() }, body: JSON.stringify({ barcodes: codes, close }) }
    ),
    onSuccess: (result, close) => {
      setFeedback({ kind: 'info', title: close ? 'Satışa Kapatma Başladı' : 'Satışa Açma Başladı', message: `${codes.length} barkod için aktarım sürüyor; sonuç gelince bildirilecek.` })
      if (result?.jobId) followJobs([{ jobId: result.jobId, platformName: 'Pazarama', what: `satışa ${close ? 'kapatma' : 'açma'}` }], { operation: 'Satışa Aç / Kapat', connectionId, platformCode: 'PAZARAMA' }, { listedInCalisanlar: true })
    },
    onError: reason => setFeedback(failureNotice(reason, 'Satışa açma/kapatma başlatılamadı.'))
  })
  // The server lets only the owner and administrators do this, as on the products page (RoleAuthorizationMiddleware.IsSaleStatusChange).
  const closedReason = useLacksElevatedRole()
    ? 'Yalnız hesap sahibi ve yöneticiler değiştirebilir.'
    : !connectionActive
      ? 'İşlem için bağlantı aktif veya doğrulanmış olmalı.'
      : writesEnabled ? undefined : 'İşlem için yukarıdaki dış yazma anahtarını açın.'
  const blocked = closedReason !== undefined || codes.length === 0 || codes.length > 100 || send.isPending
  const [confirm, confirmDialog] = useConfirmDialog()
  const confirmAndSend = async (close: boolean) => {
    const accepted = await confirm(close
      ? { title: 'Ürünler Satışa Kapatılsın mı?', message: `${codes.length} ürün Pazarama’da satışa kapatılacak. Kapalı ürün sipariş almaz.`, confirmLabel: 'Satışa Kapat', destructive: true }
      : { title: 'Ürünler Satışa Açılsın mı?', message: `${codes.length} ürün Pazarama’da satışa açılacak.`, confirmLabel: 'Satışa Aç' })
    if (accepted) send.mutate(close)
  }
  return <section className="panel n11-price-stock-send">{confirmDialog}
    <h2>Pazarama’da Satışa Aç / Kapat<TitleHint label="Pazarama’da Satışa Aç / Kapat">Bir varyanta bağlı Pazarama barkodlarını girin; en fazla 100, boşluk, virgül veya satır sonuyla ayırın.</TitleHint></h2>
    {closedReason && <p>{closedReason}</p>}
    <label>Barkodlar<textarea value={barcodes} onChange={event => setBarcodes(event.target.value)} rows={3} placeholder="Örn. 1101010103531" autoComplete="off" /></label>
    <div className="n11-price-stock-send-actions">
      <button type="button" className="secondary" disabled={blocked} title={closedReason} onClick={() => void confirmAndSend(true)}>Satışa Kapat</button>
      <button type="button" disabled={blocked} title={closedReason} onClick={() => void confirmAndSend(false)}>Satışa Aç</button>
    </div>
    <IntegrationFeedbackToast feedback={feedback} connectionId={connectionId} onClose={() => setFeedback(null)} />
  </section>
}
// closedFlow: the connection's price or stock flow is off and the server refuses this send for it
// (InventoryService.EnqueuePriceInventorySyncAsync: N11; the Pazarama and PttAVM sends do not read the two flows). needsPermit: this workspace may not
// switch them on yet (AutomaticWritePermit).
type PriceStockSendPanelProps = { connectionId: string; writesEnabled: boolean; connectionActive: boolean; platformName: string; closedFlow?: ClosedPriceStockFlow | null; needsPermit?: boolean }
export function PriceStockSendPanel({ connectionId, writesEnabled, connectionActive, platformName, closedFlow = null, needsPermit = false }: PriceStockSendPanelProps) {
  const [feedback, setFeedback] = useState<IntegrationFeedback | null>(null)
  const followJobs = useJobOutcomeNotice()
  const send = useMutation({
    mutationFn: () => hubApi<ApiAnswer<'postConnectionsByConnectionIdPriceInventorySyncJobs'>>(`/connections/${connectionId}/price-inventory-sync-jobs`, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() }, body: '{}' }),
    onSuccess: result => {
      setFeedback({ kind: 'info', title: `${platformName} Aktarımı Başladı`, message: 'Değişen tüm fiyat ve stoklar gönderiliyor; sonuç gelince bildirilecek.' })
      if (result?.jobId) followJobs([{ jobId: result.jobId, platformName, what: 'fiyat-stok' }], { operation: 'Fiyat ve Stok Gönder', connectionId }, { listedInCalisanlar: true })
    },
    onError: reason => setFeedback(failureNotice(reason, 'Fiyat-stok gönderimi başlatılamadı.'))
  })
  const closedReason = !connectionActive
    ? 'Gönderim için bağlantı aktif veya doğrulanmış olmalı.'
    : !writesEnabled
      ? platformName === 'Pazarama' || platformName === 'PttAVM'
        ? 'Gönderim için yukarıdaki dış yazma anahtarını açın.'
        : 'Gönderim için yukarıdaki dış yazma anahtarını ve fiyat-stok akışını açın.'
      : closedFlow
        ? needsPermit ? 'Otomatik gönderim izni bekleniyor; o zamana kadar Ürünler ekranından ürün seçerek gönderebilirsiniz.' : `${closedFlow} gönderimi kapalı. Pazaryerine Yazma bölümünde Otomatik Dış Yazmalar’ı açın.`
        : null
  const suffix = platformName === 'Pazarama' ? 'ya' : platformName === 'PttAVM' ? 'ye' : 'e'
  return <section className="panel n11-price-stock-send">
    <h2>{platformName}’{suffix} Fiyat ve Stok Gönder<TitleHint label={`${platformName}’${suffix} Fiyat ve Stok Gönder`}>Fiyatı veya stoğu değişen ürünler {platformName}’{suffix} gönderilir.</TitleHint></h2>
    {closedReason && <p>{closedReason}</p>}
    <div className="n11-price-stock-send-actions">
      <button type="button" disabled={closedReason !== null || send.isPending} title={closedReason ?? undefined} onClick={() => send.mutate()}>{send.isPending ? 'Kuyruğa Alınıyor…' : 'Değişen Tüm Ürünleri Gönder'}</button>
    </div>
    <IntegrationFeedbackToast feedback={feedback} connectionId={connectionId} onClose={() => setFeedback(null)} />
  </section>
}
// Hepsiburada SIT certification (STAGE connection only): uploads the price and stock of the products Hepsiburada
// loaded into the SIT account (imported hbSku links with an active offer). The job's detail in İşlem Takibi shows
// the inventoryUploadId as its external id.
export function HepsiburadaSitPriceStockPanel({ connectionId, connectionReady }: { connectionId: string; connectionReady: boolean }) {
  const [feedback, setFeedback] = useState<IntegrationFeedback | null>(null)
  const [jobId, setJobId] = useState<string | null>(null)
  const followJobs = useJobOutcomeNotice()
  const send = useMutation({
    mutationFn: () => hubApi<ApiAnswer<'postConnectionsByConnectionIdPriceInventorySyncJobs'>>(`/connections/${connectionId}/price-inventory-sync-jobs`, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() }, body: '{}' }),
    onSuccess: result => {
      setJobId(result.jobId ?? null)
      setFeedback({ kind: 'info', title: 'Stok ve Fiyat Yüklemesi Başladı', message: 'Sonuç gelince bildirilecek. Pazaryerinin yükleme numarasını İşlem Takibi’nde görebilirsiniz.' })
      if (result.jobId) followJobs([{ jobId: result.jobId, platformName: 'Hepsiburada', what: 'stok ve fiyat yüklemesi' }], { operation: 'Stok ve Fiyat Gönder', connectionId, platformCode: 'HEPSIBURADA' }, { listedInCalisanlar: true })
    },
    onError: reason => setFeedback(failureNotice(reason, 'Stok ve fiyat yüklemesi başlatılamadı.'))
  })
  return <section className="panel n11-price-stock-send">
    <h2>Stok ve Fiyat Gönder (SIT)<TitleHint label="Stok ve Fiyat Gönder (SIT)">Hepsiburada SKU’su eşleşmiş, aktif teklifi olan ürünlerin fiyat ve stoğu SIT hesabına tek yüklemeyle gönderilir; her gönderim yeni bir yükleme açar.</TitleHint></h2>
    {!connectionReady && <p>Gönderim için bağlantı aktif veya doğrulanmış olmalı ve son bağlantı testi hatasız tamamlanmalı.</p>}
    <div className="n11-price-stock-send-actions">
      <button type="button" disabled={!connectionReady || send.isPending} onClick={() => send.mutate()}>{send.isPending ? 'Kuyruğa Alınıyor…' : 'Stok ve Fiyat Gönder (SIT)'}</button>
    </div>
    {jobId && <p>İşlem kimliği: <code>{jobId}</code>. <Link to="/jobs">İşlem Takibi’nde Aç</Link></p>}
    <IntegrationFeedbackToast feedback={feedback} connectionId={connectionId} onClose={() => setFeedback(null)} />
  </section>
}
export function N11PublishSettingsPanel({
  connectionId,
  displayName,
  version,
  shipmentTemplate,
  preparingDay
}: {
  connectionId: string;
  displayName: string;
  version: number;
  shipmentTemplate: string | null | undefined;
  preparingDay: number | null | undefined
}) {
  const client = useQueryClient()
  const [template, setTemplate] = useState(shipmentTemplate ?? '')
  const [days, setDays] = useState(String(preparingDay ?? 3))
  const [feedback, setFeedback] = useState<IntegrationFeedback | null>(null)
  const templates = useQuery({ queryKey: queryKeys.n11ShipmentTemplates(connectionId), queryFn: ({ signal }) => hubApi<string[]>(`/connections/${connectionId}/n11-shipment-templates`, { signal }), staleTime: 5 * 60_000, retry: false })
  const templateChoices = templates.data ?? []
  const parsedDays = Number(days)
  const daysValid = Number.isInteger(parsedDays) && parsedDays >= 1 && parsedDays <= 30
  const save = useMutation({
    mutationFn: () => hubApi<ApiAnswer<'patchConnectionsById'>>(
      `/connections/${connectionId}`,
      { method: 'PATCH', headers: { 'If-Match': `"v${version}"` }, body: JSON.stringify({ displayName, n11ShipmentTemplate: template.trim(), n11PreparingDay: parsedDays }) }
    ),
    onSuccess: async result => {
      client.setQueryData(queryKeys.connection(connectionId), result);
      await client.invalidateQueries({ queryKey: queryKeys.connections() });
      setFeedback({ kind: 'success', message: 'N11 ürün açma ayarları kaydedildi.' })
    },
    onError: reason => setFeedback(failureNotice(reason, 'N11 ürün açma ayarları kaydedilemedi.'))
  })
  return <section className="panel n11-price-stock-send">
    <h2>N11 Ürün Açma Ayarları<TitleHint label="N11 Ürün Açma Ayarları">N11’e açılan her yeni ürüne bu kargo şablonu uygulanır. Hazırlık süresi ürün kartındaki Teslimat Süresi’nden gelir; bu değer yalnız süresi girilmemiş eski kartlarda kullanılır.</TitleHint>
    </h2>
    <form onSubmit={event => { event.preventDefault(); if (daysValid) save.mutate() }}>
      <label>Kargo Şablonu{
          templateChoices.length ? <PanelSelect ariaLabel="Kargo Şablonu"
            value={
            template
          }
            onChange={
            setTemplate
          }
            options={
            [{ value: '', label: 'Şablon Seçin' }, ...(template && !templateChoices.includes(template) ? [{ value: template, label: `${template} (N11’de bulunamadı)` }] : []), ...templateChoices.map(name => ({ value: name, label: name }))]
          } /> : <input {...notPersonalField} value={
            template
          }
            onChange={
            event => setTemplate(event.target.value)
          }
            maxLength={
            100
          }
            placeholder={
            templates.isLoading ? 'N11’deki şablonlar yükleniyor…' : 'N11 satıcı panelindeki şablon adı'
          } />
        }
        {templates.isError && <small className="connection-settings-field-help">N11’deki şablonlar okunamadı; adı elle yazabilirsiniz.</small>}
        {templates.isSuccess && !templateChoices.length && <small className="connection-settings-field-help">N11 panelinde kargo şablonu bulunamadı; önce N11’de bir şablon oluşturun.</small>}
      </label>
      <label>Hazırlık Süresi (Gün)<input type="number" min={1} max={30} value={days} onChange={event => setDays(event.target.value)} /></label>
      <div className="n11-price-stock-send-actions">
        <button type="submit" disabled={!daysValid || save.isPending}>{save.isPending ? 'Kaydediliyor…' : 'Ayarları Kaydet'}</button>
      </div>
    </form>
    <IntegrationFeedbackToast feedback={feedback} connectionId={connectionId} onClose={() => setFeedback(null)} />
  </section>
}
