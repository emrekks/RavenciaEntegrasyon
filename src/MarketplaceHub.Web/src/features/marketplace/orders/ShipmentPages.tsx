// Gönderi ayrıntısı (/shipments/:id); the old /shipments list redirects to the Kargoda tab of Siparişler.
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { Fragment, useEffect, useRef, useState, type FormEvent } from 'react'
import { Link, useParams } from 'react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi } from '../../../shared/api'
import { PanelSelect } from '../../../shared/PanelSelect'
import { Busy, ErrorBox, TitleHint, UiIcon, useConfirmDialog } from '../../../shared/components'
import { sendWithVersionedIdempotencyKey, versionedIdempotencyKey } from '../../../shared/idempotency'
import { MessageToast } from '../../../shared/components/NoticeToast'
import { statusLabel } from '../../../shared/status-labels'
import { appendNotification, notificationError, notificationLinks, sentenceTitle } from '../../../shared/notifications'
import { formatDate } from '../../../shared/format-date'
import { formatMoney } from '../../../shared/format-money'
import { formatPackageLabel } from '../../../shared/package-label'
import { Badge, DateText, useKindedNotice } from '../shared'
import { titleTr } from '../../../shared/ui/rr-components'
import { queryKeys } from '../../../shared/api/query-keys'
import { readFormCount, readFormMeasure } from '../../../shared/form-numbers'

// First controlled N11 write: one stock code at a time, then everything that
// changed. Both go through the regular price-stock job and its N11 task check.
// Every Pazarama package action changes the live store; the dialog says what it will do before it is queued.
function pazaramaActionWarning(action: string) {
  switch (action) {
    case 'PICKING': return 'Sipariş Pazarama’da “Hazırlanıyor (12)” durumuna alınacak. Anlaşmalı kargo süreci başlar; kargoya verilmezse otomatik iade olur ve satıcı puanı düşer.'
    case 'NOT_SUPPLIED': return 'Ürünler “Tedarik Edilemedi” olarak işaretlenecek ve müşteriye para iadesi yapılacak. Bu işlem geri alınamaz.'
    case 'CANCEL_APPROVE': return 'Siparişin karar bekleyen iptal talepleri onaylanacak; müşteriye para iadesi yapılır.'
    case 'CANCEL_REJECT': return 'Siparişin karar bekleyen iptal talepleri reddedilecek; talep Pazarama yönetimine düşer.'
    default: return 'Bu işlem Pazarama’ya gönderilecek.'
  }
}
type PazaramaFinance = ApiAnswer<'getOrdersByIdFinance'>
// Pazarama finance of one order (commission, allowance, transfer date): a live read when asked for, never stored.
export function PazaramaFinancePanel({ orderId }: { orderId: string }) {
  const [requested, setRequested] = useState(false)
  const finance = useQuery({ queryKey: queryKeys.pazaramaFinance(orderId), queryFn: ({ signal }) => hubApi<PazaramaFinance>(`/orders/${orderId}/finance`, { signal }), enabled: requested, retry: false, staleTime: 60_000 })
  const money = (value: number) => formatMoney(value, 'TRY')
  const day = (value: string | null) => value ? formatDate(value) : '—'
  return <article className="panel">
    <h2>Pazarama Finans<TitleHint label="Pazarama Finans">Komisyon, hakediş ve aktarım tarihi Pazarama’dan o anda okunur; panelde saklanmaz.</TitleHint></h2>
    {!requested && <button type="button" onClick={() => setRequested(true)}>Finans Bilgisini Getir</button>}
    {requested && finance.isLoading && <Busy />}
    {requested && finance.isError && <ErrorBox error={finance.error} onRetry={() => void finance.refetch()} />}
    {finance.data && (finance.data.transactions.length === 0
      ? <p role="status">Pazarama bu sipariş için henüz finans hareketi döndürmedi.</p>
      : <dl className="details">{finance.data.transactions.map(row => <Fragment key={row.transactionCode}>
        <dt>{row.status}, {day(row.transactionDate)}</dt>
        <dd>Tutar {money(row.amount)}, Komisyon {row.commission === null ? '—' : money(row.commission)}, Hakediş {money(row.allowance)}, Aktarım {row.transferredDate ? day(row.transferredDate) : 'bekliyor'}<br /><small>Kargo {money(row.cargoDebt)}, Entegrasyon {money(row.integrationAmount)}, Stopaj {money(row.stoppage)}, Kupon {money(row.couponDiscount)}</small></dd>
      </Fragment>)}</dl>)}
    {finance.data && finance.data.commissionInvoices.length > 0 && <>
      <h3>Komisyon Faturaları</h3>
      <ul className="plain-list">{finance.data.commissionInvoices.map(invoice => <li key={invoice.invoiceNumber ?? invoice.orderNumber}><strong>{invoice.invoiceNumber ?? '—'}</strong><span>{[invoice.operationStatus, `Toplam ${money(invoice.vatAmount)}`, day(invoice.invoiceDate)].filter(Boolean).join(', ')}</span></li>)}</ul>
    </>}
  </article>
}
export function ShipmentDetailPage() {
  const { id = '' } = useParams(); const client = useQueryClient(); const [notice, setNotice] = useKindedNotice(); const [selectedCargoShortName, setSelectedCargoShortName] = useState(''); const [actionChoice, setActionChoice] = useState(''); const [labelFormat, setLabelFormat] = useState(''); const [probeCapability, setProbeCapability] = useState('LABEL_READ'); const query = useQuery({ queryKey: queryKeys.shipment(id), queryFn: ({ signal }) => hubApi<ApiAnswer<'getShipmentsById'>>(`/shipments/${id}`, { signal }) })
  const carriers = useQuery({ queryKey: queryKeys.shipmentCarriers(id), queryFn: ({ signal }) => hubApi<ApiAnswer<'getShipmentsByIdChangeableCargoCompanies'>>(`/shipments/${id}/changeable-cargo-companies`, { signal }), enabled: query.data?.platformCode === 'HEPSIBURADA' && query.data.allowedActions.includes('CHANGE_CARGO_PROVIDER'), retry: false })
  useEffect(() => { if (carriers.data?.length && !carriers.data.some(item => item.shortName === selectedCargoShortName)) setSelectedCargoShortName(carriers.data[0].shortName) }, [carriers.data, selectedCargoShortName])
  const shipmentRef = useRef(query.data)
  // The failed request's own title and code, kept until its notice is recorded.
  const noticeFailureRef = useRef<{ title?: string; code?: string } | null>(null)
  useEffect(() => { shipmentRef.current = query.data })
  useEffect(() => {
    if (!notice) return
    const { kind } = notice
    // Every notice of this page is about this package: its number, its order and its marketplace.
    const shipment = shipmentRef.current
    const failure = noticeFailureRef.current
    noticeFailureRef.current = null
    appendNotification({ message: notice.message, kind, title: failure?.title, code: failure?.code, operation: 'Paket işlemi', platformCode: shipment?.platformCode, subject: shipment ? { kind: 'package', id: shipment.package.id, label: `${formatPackageLabel(shipment.package.externalPackageId) ? `Paket ${formatPackageLabel(shipment.package.externalPackageId)}, ` : ''}Sipariş #${shipment.package.orderNumber.replace(/^#+/u, '')}`, href: notificationLinks.package(shipment.package.id) } : undefined })
    document.documentElement.dataset.rvShipmentFeedback = kind
    const timeout = window.setTimeout(() => setNotice('', 'info'), kind === 'info' ? 7000 : 5500)
    return () => window.clearTimeout(timeout)
  }, [notice, setNotice])
  const [confirm, confirmDialog] = useConfirmDialog()
  // Every package request goes through one mutation: the buttons wait while one is running, and the key is derived from
  // the package version and the request, so a double click or a resend reaches the marketplace once.
  const packageRequest = useMutation({
    mutationFn: ({ path, body, version }: { path: string; body: string; version: number }) => sendWithVersionedIdempotencyKey(versionedIdempotencyKey(`shipment${path.slice(path.lastIndexOf('/'))}`, id, version, body), key => hubApi(path, { method: 'POST', headers: { 'Idempotency-Key': key, 'If-Match': `"v${version}"` }, body })),
  })
  const busy = packageRequest.isPending
  // Pending state reaches the buttons on the next render; this guard also stops a second send within the same moment.
  const requestInFlight = useRef(false)
  async function sendPackageRequest(path: string, payload: unknown, success: string, failure: string, refresh: (readonly unknown[])[] = [queryKeys.shipment(id)]) {
    if (!query.data || requestInFlight.current) return
    requestInFlight.current = true
    try {
      await packageRequest.mutateAsync({ path, body: JSON.stringify(payload), version: query.data.package.version })
      noticeFailureRef.current = null
      setNotice(success, 'success')
      // The order and package lists (and the order details under ['orders']) show the package's state too.
      await Promise.all([...refresh, queryKeys.orders()].map(queryKey => client.invalidateQueries({ queryKey })))
    } catch (reason) { const failed = notificationError(reason, failure); noticeFailureRef.current = { title: sentenceTitle(failure), code: failed.code }; setNotice(failed.message, 'error') }
    finally { requestInFlight.current = false }
  }
  async function action(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (!query.data || busy) return
    const data = new FormData(event.currentTarget)
    const actionName = String(data.get('action') ?? '')
    const payloadJson = String(data.get('payloadJson') || '{}')
    try { JSON.parse(payloadJson) } catch { setNotice('İşlem ayrıntıları geçerli JSON değil. Örneklerdeki biçimi kullanın.', 'error'); return }
    const n11Cancels = query.data.platformCode === 'N11' && actionName === 'SPLIT_BY_QUANTITY' && payloadJson.includes('"cancelledItems"')
    if (query.data.platformCode === 'N11' && !(await confirm(n11Cancels
      ? { title: 'Ürünler İptal Edilsin mi?', message: 'Bu işlem N11’de ürünleri iptal eder ve geri alınamaz.', confirmLabel: 'Ürünleri İptal Et', destructive: true }
      : { title: 'N11’e Gönderilsin mi?', message: 'Bu işlem N11’e gönderilecek.', confirmLabel: 'Gönder' }))) return
    // Trendyol actions that cannot be taken back ask first (audit 2026-10-20 S7).
    const trendyolDestructive: Record<string, { title: string; message: string; confirmLabel: string }> = {
      CANCEL_ITEMS: { title: 'Ürünler İptal Edilsin mi?', message: 'Seçilen ürünler Trendyol’da iptal edilir; bu işlem geri alınamaz.', confirmLabel: 'Ürünleri İptal Et' },
      MANUAL_DELIVER: { title: 'Teslim Edildi Olarak İşaretlensin mi?', message: 'Paket Trendyol’da teslim edildi olarak işaretlenir; bu işlem geri alınamaz.', confirmLabel: 'Teslim Edildi İşaretle' },
      MANUAL_RETURN: { title: 'İade Edildi Olarak İşaretlensin mi?', message: 'Paket Trendyol’da iade edildi olarak işaretlenir; bu işlem geri alınamaz.', confirmLabel: 'İade Edildi İşaretle' }
    }
    const trendyolConfirm = query.data.platformCode === 'TRENDYOL' ? trendyolDestructive[actionName] : undefined
    if (trendyolConfirm && !(await confirm({ ...trendyolConfirm, destructive: true }))) return
    if (query.data.platformCode === 'PAZARAMA' && !(await confirm({ title: 'Pazarama’ya Gönderilsin mi?', message: pazaramaActionWarning(actionName), confirmLabel: 'Gönder', destructive: actionName === 'NOT_SUPPLIED' }))) return
    await sendPackageRequest(`/shipments/${id}/actions`, { action: actionName, payloadJson }, 'Paket işlemi sıraya alındı; sonucu pazaryerinden yeniden okunarak doğrulanacak.', 'İşlem başlatılamadı.')
  }
  async function hbAction(actionName: 'UNPACK' | 'CHANGE_CARGO_PROVIDER', payloadJson = '{}') {
    if (actionName === 'UNPACK' && !(await confirm({ title: 'Paket Açılsın mı?', message: 'Bu paket Hepsiburada’da açılacak; kalemler yeniden paketlenmeyi bekler.', confirmLabel: 'Paketi Aç', destructive: true }))) return
    await sendPackageRequest(`/shipments/${id}/actions`, { action: actionName, payloadJson }, `${actionName === 'UNPACK' ? 'Paket açma' : 'Kargo değişikliği'} sıraya alındı; Hepsiburada’nın yanıtı sipariş yeniden okunarak doğrulanacak.`, 'Paket işlemi başlatılamadı.', [queryKeys.shipment(id), queryKeys.shipmentCarriers(id)])
  }
  async function label(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (!query.data) return
    const data = new FormData(event.currentTarget)
    const hepsiburada = query.data.platformCode === 'HEPSIBURADA'
    const requestedFormat = hepsiburada ? String(data.get('format') ?? 'ZPL').toUpperCase() : undefined
    // Read in Turkish (shared/form-numbers.ts): "1.250" is 1250 desi, never 1.25; a refused value sends nothing.
    const boxes = hepsiburada ? { ok: true as const, value: 1 } : readFormCount(data.get('boxQuantity'), 'Koli Adedi', { min: 1, max: 50 })
    const height = hepsiburada ? { ok: true as const, value: 0 } : readFormMeasure(data.get('volumetricHeight'), 'Desi/Hacim', { min: 0, max: 10000 })
    if (!boxes.ok || !height.ok) { noticeFailureRef.current = { title: 'Etiket İsteği Gönderilmedi' }; setNotice(!boxes.ok ? boxes.message : !height.ok ? height.message : '', 'error'); return }
    await sendPackageRequest(`/shipments/${id}/common-label-jobs`, { boxQuantity: boxes.value, volumetricHeight: height.value, ...(requestedFormat ? { format: requestedFormat } : {}) }, hepsiburada ? `Hepsiburada ${requestedFormat} etiketi isteği sıraya alındı.` : 'Kargo etiketi isteği sıraya alındı.', 'Etiket isteği başlatılamadı.')
  }
  async function labelProbe(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (!query.data) return
    const data = new FormData(event.currentTarget)
    const boxes = readFormCount(data.get('boxQuantity'), 'Koli Adedi', { min: 1, max: 50 })
    const height = readFormMeasure(data.get('volumetricHeight'), 'Desi/Hacim', { above: 0, max: 10000 })
    if (!boxes.ok || !height.ok) { noticeFailureRef.current = { title: 'Etiket Denemesi Gönderilmedi' }; setNotice(!boxes.ok ? boxes.message : !height.ok ? height.message : '', 'error'); return }
    await sendPackageRequest(`/shipments/${id}/label-capability-probes`, { capabilityCode: data.get('capabilityCode'), boxQuantity: boxes.value, volumetricHeight: height.value }, 'Test ortamı etiket denemesi sıraya alındı; sonucu İşlem Takibi’nde görünür.', 'Test ortamı etiket denemesi başlatılamadı.')
  }
  if (query.isLoading) return <section className="content"><Busy /></section>; if (query.isError || !query.data) return <section className="content"><ErrorBox error={query.error} onRetry={() => void query.refetch()} /></section>; const item = query.data
  const hasLabelTarget = item.platformCode === 'HEPSIBURADA' ? Boolean(item.package.externalPackageId) : Boolean(item.package.cargoTrackingNumber)
  return <section className="content f3">{confirmDialog}<Link to="/orders?status=SHIPPED" className="back"><UiIcon name="arrowLeft" /> Siparişler</Link><div className="page-heading"><div><p className="eyebrow">{item.platformCode === 'HEPSIBURADA' ? 'Hepsiburada Gönderisi' : 'Gönderi Detayı'}</p><h1>{item.package.orderNumber}</h1>{formatPackageLabel(item.package.externalPackageId) && <p className="lede">Paket {formatPackageLabel(item.package.externalPackageId)}</p>}</div><Badge value={item.package.status} /></div>{notice && <MessageToast message={notice.message} kind={notice.kind} onClose={() => setNotice('', 'info')} />}<div className="split"><article className="panel"><h2>Paket</h2><dl className="details"><dt>Platform durumu</dt><dd>{statusLabel(item.package.rawStatus)}</dd><dt>Kargo firması</dt><dd>{item.package.cargoProviderName ?? '—'}</dd><dt>Takip numarası</dt><dd>{item.package.cargoTrackingNumber ?? '—'}</dd><dt>Güncelleme</dt><dd><DateText value={item.package.statusOccurredAt} /></dd></dl><h3>Belgeler</h3>{item.documents.length ? <ul className="plain-list">{item.documents.map(document => <li key={document.id}><strong>{document.documentKind}, {document.format}</strong><span>v{document.documentVersion}, {document.source}</span><a href={`/api/v1/shipments/${item.package.id}/documents/${document.id}/content`} download>Belgeyi İndir</a></li>)}</ul> : <p>Henüz belge yok.</p>}</article><article className="panel"><h2>{item.platformCode === 'HEPSIBURADA' ? 'Hepsiburada Paket İşlemleri' : item.platformCode === 'N11' ? 'N11 Paket Aksiyonu' : item.platformCode === 'PAZARAMA' ? 'Pazarama Paket Aksiyonu' : 'Trendyol Paket Aksiyonu'}{item.platformCode === 'HEPSIBURADA' && <TitleHint label="Hepsiburada Paket İşlemleri">Seçenekler, Hepsiburada’nın bu paket için izin verdiği kargo firmalarıdır.</TitleHint>}</h2>{item.platformCode === 'HEPSIBURADA' ? <>{item.allowedActions.includes('CHANGE_CARGO_PROVIDER') && <form className="inline-form" onSubmit={event => { event.preventDefault(); void hbAction('CHANGE_CARGO_PROVIDER', JSON.stringify({ CargoCompanyShortName: selectedCargoShortName })) }}><label htmlFor="shipment-cargo-provider">Bu Pakete İzin Verilen Kargo Firması<PanelSelect id="shipment-cargo-provider" ariaLabel="Bu pakete izin verilen kargo firması" value={selectedCargoShortName} onChange={setSelectedCargoShortName} disabled={carriers.isLoading || !carriers.data?.length} options={[{ value: '', label: 'Kargo Firması Seçin' }, ...(carriers.data ?? []).map(carrier => ({ value: carrier.shortName, label: `${carrier.name} (${carrier.shortName})` }))]} /></label><button type="submit" disabled={busy || !selectedCargoShortName || carriers.isLoading}>Kargo Firmasını Değiştir</button></form>}{carriers.isError && <ErrorBox error={carriers.error} onRetry={() => void carriers.refetch()} />}{carriers.isSuccess && !carriers.data.length && <p role="status">Hepsiburada bu paket için değiştirilebilir kargo firması döndürmedi.</p>}{item.allowedActions.includes('UNPACK') && <button type="button" className="secondary" disabled={busy} onClick={() => void hbAction('UNPACK')}>Paketi Aç</button>}{!item.allowedActions.length && <div className="unknown"><strong>Bu pakette yapılabilecek işlem yok</strong><p>Bağlantının yazma izni ya da paketin durumu bu işleme şu anda izin vermiyor.</p></div>}</> : item.allowedActions.length ? <form className="form-grid" onSubmit={action}><label htmlFor="shipment-action">İşlem<PanelSelect id="shipment-action" name="action" ariaLabel="İşlem" value={item.allowedActions.includes(actionChoice) ? actionChoice : item.allowedActions[0]} onChange={setActionChoice} options={item.allowedActions.map(value => ({ value, label: titleTr(statusLabel(value)) }))} /></label><label>İşlem Ayrıntıları (JSON)<textarea name="payloadJson" defaultValue="{}" required /></label>{item.platformCode === 'PAZARAMA' && <small className="n11-action-hint">Pazarama — İşleme alma ve tedarik edilemedi için {'{}'} yeterli (paketteki tüm kalemler). Paket böl / güncelle: {'{"packages":[{"orderLineIds":["kalem-guid"],"sellerAddressId":null,"cargoCompanyId":null}]}'}; İşçilik: {'{"items":[{"orderLineId":"kalem-guid","laborCost":100,"processCount":1}]}'}; İptal talebi kararı için {'{}'} (siparişin karar bekleyen talepleri). Anlaşmalı kargoda 12’den sonra süreç Pazarama’da kendiliğinden ilerler.</small>}{item.platformCode === 'N11' && <small className="n11-action-hint">N11 örnekleri — Miktarla böl / iptal: {'{"splitPackages":[{"packageDetails":[{"orderLineId":1,"quantities":1}]}],"cancelledItems":[{"cancelReasonId":61,"orderLineId":1,"quantity":1}]}'}; İşçilik: {'{"laborCostDetails":[{"orderLineId":1,"totalLaborCostExcludingVAT":100,"laborVatRate":20}]}'}; Toplama talebi (HLZ/CEVA/BL): {'{"collectionRequestDetails":[{"id":"paketKodu","orderLineId":1,"boxQuantity":1,"desi":10,"shipmentCompany":"HLZ"}]}'}. İptal yalnız bölmeyle birlikte yapılır; geri alınamaz.</small>}<button data-write type="submit" disabled={busy}>{busy ? 'Gönderiliyor…' : 'İşlemi Başlat'}</button></form> : <div className="unknown"><strong>Bu pakette yapılabilecek işlem yok</strong><p>Paketin durumu ya da canlı bağlantının yazma ayarı bu işleme şu anda izin vermiyor.</p></div>}<h2>Ortak Kargo Etiketi</h2>{hasLabelTarget ? <>{item.supportedLabelFormats.length > 0 && <form className="inline-form" onSubmit={label}>{item.platformCode === 'HEPSIBURADA' && <label htmlFor="shipment-label-format">Etiket Biçimi<PanelSelect id="shipment-label-format" name="format" ariaLabel="Etiket biçimi" value={item.supportedLabelFormats.includes(labelFormat) ? labelFormat : item.supportedLabelFormats.includes('ZPL') ? 'ZPL' : item.supportedLabelFormats[0]} onChange={setLabelFormat} options={item.supportedLabelFormats.map(format => ({ value: format, label: format === 'BASE64ZPL' ? 'Base64 ZPL' : format }))} /></label>}{item.platformCode !== 'HEPSIBURADA' && <><label>Koli Adedi<input name="boxQuantity" type="text" inputMode="numeric" autoComplete="off" defaultValue="1" required /></label><label>Desi / Hacim<input name="volumetricHeight" type="text" inputMode="decimal" autoComplete="off" defaultValue="1" required /></label></>}<button type="submit" disabled={busy}>{item.platformCode === 'HEPSIBURADA' ? 'Etiketi Al' : 'Etiket Oluştur'}</button></form>}{item.isStageConnection && item.platformCode === 'TRENDYOL' && <details className="operation-details"><summary>Stage Etiket Testi<TitleHint label="Stage Etiket Testi">Yalnız test bağlantısındaki uygun pakette etiket okuma veya oluşturma sonucunu doğrular.</TitleHint></summary><form className="inline-form" onSubmit={labelProbe}><label htmlFor="shipment-probe-capability">Test Türü<PanelSelect id="shipment-probe-capability" name="capabilityCode" ariaLabel="Test türü" value={probeCapability} onChange={setProbeCapability} options={[{ value: 'LABEL_READ', label: 'Etiketi Oku' }, { value: 'LABEL_WRITE', label: 'Etiket Oluşturmayı Dene' }]} /></label><label>Koli Adedi<input name="boxQuantity" type="text" inputMode="numeric" autoComplete="off" defaultValue="1" required /></label><label>Desi / Hacim<input name="volumetricHeight" type="text" inputMode="decimal" autoComplete="off" required /></label><button type="submit" disabled={busy}>Test Etiketi Dene</button>
    </form></details>}</> : <p>Etiket için paket kimliği gerekir.</p>}</article>{item.platformCode === 'PAZARAMA' && <PazaramaFinancePanel orderId={item.package.orderId} />}</div></section>
}
