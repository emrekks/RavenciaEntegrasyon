import { useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { UiIcon } from '../shared/components'
import './running-work.css'
import { formatIstanbul } from '../shared/format-date'
import { backgroundRunDetailQuery, backgroundRunProgress, isInvoiceRun, runningRuns, type BackgroundRun, type RunningSend } from '../shared/background-runs'
import { platformDisplayName } from '../shared/platform-names'

const itemStates: Record<string, string> = { QUEUED: 'Sırada', RUNNING: 'Gönderiliyor', SUCCEEDED: 'Tamamlandı', FAILED: 'Hata', UNKNOWN: 'Doğrulanıyor' }
const invoiceItemStates: Record<string, string> = { QUEUED: 'Sürüyor', RUNNING: 'Sürüyor', SUCCEEDED: 'Tamamlandı', FAILED: 'Tamamlanamadı', UNKNOWN: 'Sonucu Bilinmiyor' }
// The step of a run of one invoice (InvoiceRunPolicy.StepCode); none once it ended and only its notice is still to come.
const invoiceSteps: Record<string, string> = { ISSUING: 'Kesiliyor', AWAITING_PROVIDER: 'E-Faturam Onayı Bekleniyor', DELIVERING: 'Pazaryerine İletiliyor' }

// A send's operation and state in the panel's words (RunningSendPolicy).
const sendOperations: Record<string, string> = {
  PUBLISH: 'Ürün Yayınlanıyor', UPDATE: 'Ürün Bilgileri Güncelleniyor', PICTURES: 'Görseller Gönderiliyor', PRICE_STOCK: 'Stok ve Fiyat Gönderiliyor',
  PRICE: 'Fiyat Gönderiliyor', STOCK: 'Stok Gönderiliyor', SALE_OPEN: 'Satışa Açılıyor', SALE_CLOSE: 'Satışa Kapatılıyor'
}
function sendState(state: string, platform: string) {
  switch (state) {
    case 'SENDING': return 'Gönderiliyor'
    case 'AWAITING_RESULT': return `${platform} Sonucu Bekleniyor`
    case 'AWAITING_APPROVAL': return `${platform} Onayı Bekleniyor`
    case 'RETRYING': return 'Yeniden Denenecek'
    default: return 'Sırada'
  }
}

// One store's send of one product (or of several): where it stands, when it started, and the product to open (İşlem Takibi
// for a send of several).
function SendCard({ send, onOpen }: { send: RunningSend; onOpen: (href: string) => void }) {
  const platform = platformDisplayName(send.platformCode)
  const subject = send.subject ?? (send.products > 1 ? `${send.products.toLocaleString('tr-TR')} Ürün` : 'Ürün')
  const href = send.productId ? `/products/${send.productId}` : '/jobs?durum=calisiyor'
  return <article className="rv-work-card">
    <div className="rv-work-top"><strong>{subject}</strong><span className="rv-work-state">{sendState(send.state, platform)}</span></div>
    <p className="rv-work-counts">{platform}, {sendOperations[send.operation] ?? 'Gönderiliyor'}</p>
    <div className="rv-work-foot">
      <time dateTime={send.startedAt}>Başlama: {formatIstanbul(send.startedAt, { hour: '2-digit', minute: '2-digit' })}</time>
      <span className="rv-work-actions">
        <button type="button" className="rv-work-go" onClick={() => onOpen(href)}><span>{send.productId ? 'Ürünü Aç' : 'İşlem Takibi'}</span><UiIcon name="arrowRight" size={14} /></button>
      </span>
    </div>
  </article>
}

// One invoice on its way (owner, 27 Dec 2026): its order, its marketplace and the step it stands at.
function InvoiceCard({ run, onOpen }: { run: BackgroundRun; onOpen: (href: string) => void }) {
  const order = run.label ?? ''
  return <article className="rv-work-card">
    <div className="rv-work-top"><strong>{run.title}</strong><span className="rv-work-state">{invoiceSteps[run.step ?? ''] ?? 'Tamamlanıyor'}</span></div>
    <p className="rv-work-counts">{[order && `#${order}`, ...run.platformCodes.map(code => platformDisplayName(code))].filter(Boolean).join(', ')}</p>
    <div className="rv-work-foot">
      <time dateTime={run.startedAt}>Başlama: {formatIstanbul(run.startedAt, { hour: '2-digit', minute: '2-digit' })}</time>
      <span className="rv-work-actions">
        <button type="button" className="rv-work-go" onClick={() => onOpen(`/invoices?tab=ALL&q=${encodeURIComponent(order)}`)}><span>Faturaya Git</span><UiIcon name="arrowRight" size={14} /></button>
      </span>
    </div>
  </article>
}

// The returns or invoices of one run, read when its card is opened (GET /notifications/background-runs/{id}): each with where it
// stands and, when it could not be done, why.
function RunItems({ runId, invoices }: { runId: string; invoices: boolean }) {
  const detail = useQuery({ ...backgroundRunDetailQuery(runId), refetchInterval: 15_000 })
  if (!Array.isArray(detail.data?.items)) return <p className="rv-work-counts">{invoices ? 'Faturalar' : 'İadeler'} {detail.isError ? 'okunamadı.' : 'yükleniyor…'}</p>
  return <ul className="rv-work-items">
    {detail.data.items.map(item => <li key={item.id} className={`is-${item.status.toLowerCase()}`}>
      <span className="rv-work-item-head"><b>{invoices ? `#${item.label}` : item.label}</b><span>{(invoices ? invoiceItemStates : itemStates)[item.status] ?? item.status}</span></span>
      {item.message && <small>{item.message}</small>}
    </li>)}
  </ul>
}

// The top bar's Çalışanlar popover (owner, 17 Dec 2026: "bildirimlerde Çalışanlar ... gerekirse oradan takip edilsin"; 18 Dec: an
// icon of its own right of the bell): the background runs going on now (a bulk return decision, invoices the owner confirmed) with how far each got; a card opens on
// its returns or invoices, and a run of one invoice shows its step instead. Below them the marketplace sends started from the panel that have not ended (owner, 19 Dec 2026). Only work going on
// now is listed (owner, 20 Dec 2026: "sonuçlar bildirim kutusunda olsun, buradan kalksın"): a run or a send leaves the list as it
// ends, an open card with it, and its result is the bell's notice (the run's end notice; for a send the notice of the screen
// that started it, else the server's).
export function RunningWorkList({ runs: listed, sends = [], loading, onOpen }: { runs: readonly BackgroundRun[]; sends?: readonly RunningSend[]; loading: boolean; onOpen: (href: string) => void }) {
  const [openId, setOpenId] = useState<string | null>(null)
  const runs = runningRuns(listed)
  if (!runs.length && !sends.length) return <div className="rv-work-empty">
    <UiIcon name="refresh" size={28} /><strong>{loading ? 'Yükleniyor' : 'Çalışan İşlem Yok'}</strong>
    <p>Arka planda başlattığınız işlemler burada izlenir; bittiğinde sonucu bildirim olarak gelir.</p>
  </div>
  return <ol className="rv-work-list" aria-label="Çalışan işlemler">
    {runs.map(run => {
      const invoices = isInvoiceRun(run)
      if (invoices && run.total === 1) return <li key={run.id}><InvoiceCard run={run} onOpen={onOpen} /></li>
      const progress = backgroundRunProgress(run)
      const open = openId === run.id
      const parts = [
        `${progress.done.toLocaleString('tr-TR')} / ${progress.total.toLocaleString('tr-TR')} ${invoices ? 'fatura' : 'iade'} sonuçlandı`,
        run.failed > 0 ? `${run.failed.toLocaleString('tr-TR')} ${invoices ? 'tamamlanamadı' : 'hata'}` : '',
        run.unknown > 0 ? `${run.unknown.toLocaleString('tr-TR')} ${invoices ? 'sonucu bilinmiyor' : 'doğrulanıyor'}` : ''
      ].filter(Boolean)
      return <li key={run.id}><article className="rv-work-card">
        <div className="rv-work-top"><strong>{run.title}</strong><span className="rv-work-state">Çalışıyor</span></div>
        <progress value={progress.done} max={Math.max(1, progress.total)} aria-label={`${run.title} ilerlemesi`} />
        <p className="rv-work-counts">{parts.join(', ')}</p>
        {invoices && <p className="rv-work-counts">{run.platformCodes.map(code => platformDisplayName(code)).join(', ')}</p>}
        {open && <RunItems runId={run.id} invoices={invoices} />}
        <div className="rv-work-foot">
          <time dateTime={run.startedAt}>Başlama: {formatIstanbul(run.startedAt, { hour: '2-digit', minute: '2-digit' })}</time>
          <span className="rv-work-actions">
            <button type="button" className="rv-work-more" aria-expanded={open} onClick={() => setOpenId(open ? null : run.id)}><span>{open ? 'Gizle' : invoices ? 'Ayrıntı' : 'İadeler'}</span><UiIcon name="chevronDown" size={14} /></button>
            <button type="button" className="rv-work-go" onClick={() => onOpen(invoices ? '/invoices?tab=ALL' : '/jobs?durum=calisiyor')}><span>{invoices ? 'Faturalar' : 'İşlem Takibi'}</span><UiIcon name="arrowRight" size={14} /></button>
          </span>
        </div>
      </article></li>
    })}
    {sends.map(send => <li key={send.key}><SendCard send={send} onOpen={onOpen} /></li>)}
  </ol>
}
