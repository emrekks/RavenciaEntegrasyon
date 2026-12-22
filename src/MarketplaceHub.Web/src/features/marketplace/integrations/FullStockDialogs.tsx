// Entegrasyonlar › Veri Eşitleme › "Stok ve Fiyat Kontrolü" window: its dialogs (Başlat's summary with the way to run,
// Devam Et's summary of what is left, Eksikleri Gönder's summary of what is missing). Each shows the server's numbers and
// sends nothing until its own confirm button. Loaded on demand by FullStockReconcilePanel when a dialog opens.
import { useId, useRef, useState } from 'react'
import { useMutation, useQuery } from '@tanstack/react-query'
import { ApiRequestError, hubApi, hubFile } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { queryKeys } from '../../../shared/api/query-keys'
import { newIdempotencyKey, sendWindowRequest } from '../../../shared/idempotency'
import { PanelSelect } from '../../../shared/PanelSelect'
import { RrError, RrIcon, RrLoading, RrModal } from '../../../shared/ui/rr-components'
import {
  fullStockRunTitle, fullStockStartLabel, modeHint, modeLabel, modeOptionsFor, paceText, pttDiffNote, priceFigures, priceSentence, resumeText, summaryFigures,
  type FullStockGate, type FullStockOverview, type FullStockPreview, type FullStockSummary
} from './full-stock-reconcile'
import { GateNote } from './FullStockNightly'

function saveBlob(blob: Blob, fileName: string) {
  const url = URL.createObjectURL(blob)
  const anchor = document.createElement('a')
  anchor.href = url; anchor.download = fileName
  document.body.append(anchor); anchor.click(); anchor.remove()
  window.setTimeout(() => URL.revokeObjectURL(url), 10_000)
}

function PriceBlock({ summary }: { summary: FullStockSummary }) {
  const sentence = priceSentence(summary)
  return <section className="fsr-prices"
    aria-label="Fiyat değişiklikleri">
    <h3>Fiyat</h3>
    {sentence && <p className="fsr-resume">{sentence}</p>}
    <p className="fsr-muted">Değişiklikler, pazaryerinin aynı kod için son onayladığı fiyata göre sayılır; onaylı fiyatı olmayan teklifin fiyatı ilk kez gönderilecek sayılır.</p>
    <dl className="fsr-summary">{priceFigures(summary).map(figure => <div key={figure.label} className={figure.tone === 'warn' ? 'fsr-warn' : undefined}><dt>{figure.label}</dt><dd>{figure.value}</dd></div>)}</dl>
  </section>
}

// Devam Et's window: what the remaining units send now, prices included, read from the server when the window opens.
// Its Devam Et stays shut until that summary is in (not while it loads or failed), as Başlat's does.
// A SHADOW or DIFF run paused before its plan (reading) or after its send (its proof) has nothing counted to send: Devam
// Et reads again, or goes back to the proof, and says so instead of a summary of 0 offers.
export function ResumeDialog({ run, busy, onClose, onResume }: { run: NonNullable<FullStockOverview['run']>; busy: boolean; onClose: () => void; onResume: () => void }) {
  const phase = run.nightly?.phase
  const unplanned = phase === 'READ' || phase === 'VERIFY_WAIT' || phase === 'VERIFY'
  const preview = useQuery({
    queryKey: [...queryKeys.fullStockReconcilePreview(run.id), 'resume'],
    queryFn: ({ signal }) => hubApi<FullStockPreview>(`/connections/full-stock-reconcile/runs/${run.id}/resume-preview`, { signal }),
    staleTime: 0, gcTime: 0, retry: false, enabled: !unplanned
  })
  const summary = preview.data?.connections[0]
  const foot = <>
    <button type="button" className="rr-btn" onClick={onClose}>Vazgeç</button>
    <button type="button" className="rr-btn rr-primary" disabled={busy || !unplanned && (!summary || preview.isError)} onClick={() => { onClose(); onResume() }}>Devam Et</button>
  </>
  if (
    unplanned
  ) return <RrModal crumb={
    fullStockRunTitle
  }
    title="Kontrolü Sürdür"
    size="md"
    modalClass="fsr-modal"
    onClose={
    onClose
  }
    foot={
    foot
  }>
    <p className="fsr-resume">{phase === 'READ' ? `Devam Et pazaryerini yeniden okur; ne gönderileceği okumadan sonra belirlenir (${modeLabel(run.mode)}).` : 'Gönderim bitti; Devam Et kanıt okumasına döner ve pazaryerine bir şey göndermez.'}</p>
  </RrModal>
  return <RrModal crumb={fullStockRunTitle} title="Kontrolü Sürdür" size="lg" modalClass="fsr-modal" onClose={onClose} foot={foot}><p className="fsr-resume">{resumeText(run)}</p>
    {preview.isLoading ? <RrLoading text="Kalan teklifler hesaplanıyor…" /> : preview.isError || !summary ? <RrError error={preview.error} onRetry={() => void preview.refetch()} />
      : <>
        <dl className="fsr-summary">{summaryFigures(summary).map(figure => <div key={figure.label} className={figure.tone === 'warn' ? 'fsr-warn' : undefined}><dt>{figure.label}</dt><dd>{figure.value}</dd></div>)}</dl>
        <PriceBlock summary={summary} />
        <p className="fsr-muted">{summary.priceNote}</p>
        <p className="fsr-resume"><b>{preview.data!.confirmText}</b></p>
      </>
      }
      </RrModal>
}

// Eksikleri Gönder (review of 2 Dec 2026): the server's summary of the missing offers first, as Başlat shows its own; of a
// scheduled run with prices, its held prices stay held unless the owner ticks them here.
export function MissingDialog({ runId, onClose, onSent }: { runId: string; onClose: () => void; onSent: () => void }) {
  const [sendHeld, setSendHeld] = useState(false)
  const [error, setError] = useState('')
  const preview = useQuery({
    queryKey: [...queryKeys.fullStockReconcilePreview(runId), 'missing'],
    queryFn: ({ signal }) => hubApi<ApiAnswer<'getConnectionsFullStockReconcileRunsByRunIdMissingPreview'>>(`/connections/full-stock-reconcile/runs/${runId}/missing-preview`, { signal }),
    staleTime: 0, gcTime: 0, retry: false
  })
  const send = useMutation({
    mutationFn: () => hubApi<ApiAnswer<'postConnectionsFullStockReconcileRunsByRunIdSendMissing'>>(`/connections/full-stock-reconcile/runs/${runId}/send-missing`, { method: 'POST', body: JSON.stringify({ sendHeldPrices: sendHeld }) }),
    onSuccess: onSent,
    onError: reason => setError(reason instanceof Error ? reason.message : 'Gönderilemedi.')
  })
  const data = preview.data
  const summary = data?.preview.connections[0]
  const foot = <>
    <span className="rr-note" role="status">{error}</span>
    <button type="button" className="rr-btn" onClick={onClose} disabled={send.isPending}>Vazgeç</button>
    <button type="button" className="rr-btn rr-primary" disabled={!summary || summary.toSend === 0 || send.isPending} onClick={() => send.mutate()}>{send.isPending ? 'Başlatılıyor…' : data?.preview.confirmText ?? 'Gönder'}</button>
  </>
  return <RrModal crumb={fullStockRunTitle} title="Eksikleri Gönder" size="lg" modalClass="fsr-modal" locked={send.isPending} onClose={onClose} foot={foot}>
    {preview.isLoading ? <RrLoading text="Eksik teklifler hesaplanıyor…" /> : preview.isError || !summary ? <RrError error={preview.error} onRetry={() => void preview.refetch()} /> : <>
      <div className="rr-callout rr-warn" role="note"><RrIcon name="alert" /><span><b>{data!.preview.warning}</b> {data!.priceMode === 'STOCK' ? 'Bu çalışma yalnız stok gönderir.' : summary.priceNote}</span></div>
      <dl className="fsr-summary">{summaryFigures(summary).map(figure => <div key={figure.label} className={figure.tone === 'warn' ? 'fsr-warn' : undefined}><dt>{figure.label}</dt><dd>{figure.value}</dd></div>)}</dl>
      {data!.priceMode !== 'STOCK' && <PriceBlock summary={summary} />}
      {
        (
          data!.previouslyRefused ?? 0
        ) > 0 && <section className="fsr-excluded"
          aria-label="Daha önce reddedilenler">
          <h3>{data!.previouslyRefused.toLocaleString('tr-TR')} teklif daha önce reddedildi, yeniden gönderilecek</h3>
          <ul>{(data!.refusals ?? []).map(item => <li key={item.reason}><b>{item.count.toLocaleString('tr-TR')}</b><span>{item.reason}</span></li>)}</ul>
        </section>
      }
      {
        data!.heldPrices > 0 && <label className="fsr-held">
          <input type="checkbox" checked={sendHeld} onChange={event => setSendHeld(event.target.checked)} />
          <span>{data!.heldPrices.toLocaleString('tr-TR')} teklifin zamanlanmış çalışmada bekletilen fiyatını da gönder; işaretlemezseniz yalnız stokları gider.</span>
        </label>
      }
    </>}
  </RrModal>
}


// Şimdi Çalıştır: the way defaults to the schedule's (Tam Gönderim is always offered), so the owner can measure a shadow or a
// difference run at once instead of waiting for the night. The summary below is the full plan: what a full send sends, and
// the most a difference run could send.
export function ConfirmDialog({ connectionId, defaultMode, gate, onClose, onStarted }: { connectionId: string; defaultMode: string; gate?: FullStockGate | null; onClose: () => void; onStarted: () => void }) {
  // This opening of the window; a press after a refusal is a new request (sendWindowRequest).
  const windowId = useRef(newIdempotencyKey())
  const [exporting, setExporting] = useState(false)
  const [error, setError] = useState('')
  const [mode, setMode] = useState(defaultMode)
  const modeId = useId()
  const preview = useQuery({
    queryKey: queryKeys.fullStockReconcilePreview(connectionId),
    queryFn: ({ signal }) => hubApi<FullStockPreview>('/connections/full-stock-reconcile/preview', { method: 'POST', read: true, body: JSON.stringify({ connectionIds: [connectionId] }), signal }),
    staleTime: 0, gcTime: 0, retry: false
  })
  const start = useMutation({
    mutationFn: () => {
      const body = JSON.stringify({ connectionIds: [connectionId], mode })
      return sendWindowRequest('full-stock-reconcile', windowId.current, body, key => hubApi<ApiAnswer<'postConnectionsFullStockReconcileRuns'>>('/connections/full-stock-reconcile/runs', { method: 'POST', headers: { 'Idempotency-Key': key }, body }))
    },
    onSuccess: onStarted,
    onError: reason => setError(reason instanceof Error ? reason.message : 'Başlatılamadı.')
  })
  async function exportList() {
    setExporting(true); setError('')
    try {
      const file = await hubFile(`/connections/full-stock-reconcile/preview.xlsx?connectionIds=${connectionId}`)
      saveBlob(file.blob, file.fileName ?? 'tam-stok-fiyat-uzlastirma.xlsx')
    } catch (reason) {
      setError(reason instanceof ApiRequestError || reason instanceof Error ? reason.message : 'Liste indirilemedi.')
    } finally { setExporting(false) }
  }
  const data = preview.data
  const summary = data?.connections[0]
  // What the way does, in the field's title (no paragraph in the window).
  const modeTitle = [
    modeHint(mode),
    summary?.platformCode === 'PTTAVM' ? pttDiffNote : '',
    mode === 'DIFF' ? 'Aşağıdaki sayılar tam gönderimin sayılarıdır; yalnız farkı gönderirken en çok bunlar gider. Gece kuralları geçerlidir: ilk kez gidecek fiyat ve fiyat koruması onayınızı bekler.' : ''
  ].filter(Boolean).join(' ')
  const canStart = Boolean(summary?.eligible && !summary.activeRunId && summary.toSend > 0)
  const confirmLabel = mode === 'FULL' ? data?.confirmText ?? 'Gönder' : mode === 'SHADOW' ? `Gölge Çalıştır: önce oku, ${data?.confirmText ?? 'gönder'}` : 'Oku ve Yalnız Farkı Gönder'
  const foot = <>
    <span className="rr-note" role="status">{error}</span>
    <button type="button" className="rr-btn" onClick={onClose} disabled={start.isPending}>Vazgeç</button>
    <button type="button" className="rr-btn" onClick={() => void exportList()} disabled={!canStart || exporting}><RrIcon name="download" />{exporting ? 'Hazırlanıyor…' : 'Excel’e Aktar'}</button>
    <button type="button" className="rr-btn rr-primary" disabled={!canStart || start.isPending} onClick={() => start.mutate()}>{start.isPending ? 'Başlatılıyor…' : confirmLabel}</button>
  </>
  return <RrModal crumb="Veri Eşitleme"
    title={
    fullStockStartLabel
  }
    desc={
    summary ? `${summary.displayName}: ${paceText(summary)}` : 'Gönderilecek stok ve fiyat hesaplanıyor…'
  }
    size="lg"
    modalClass="fsr-modal"
    locked={
    start.isPending
  }
    onClose={
    onClose
  }
    foot={
    foot
  }>
    {preview.isLoading ? <RrLoading text="Gönderilecek stok ve fiyat hesaplanıyor…" /> : preview.isError ? <RrError error={preview.error} onRetry={() => void preview.refetch()} /> : data && summary ? <>
      <div className="rr-callout rr-warn" role="note"><RrIcon name="alert" /><span><b>{data.warning}</b> {summary.priceNote}</span></div>
      <div className="sync-policy-modal-fields fsr-mode">
        <label htmlFor={modeId} title={modeTitle}><span>Yöntem</span><PanelSelect id={modeId} ariaLabel="Yöntem" value={mode} onChange={setMode} options={modeOptionsFor(summary.platformCode)} /></label>
      </div>
      {mode === 'DIFF' && gate && !gate.ready && <GateNote gate={gate} platformCode={summary.platformCode} />}
      {!summary.eligible ? <p className="fsr-note" role="note"><RrIcon name="info" />{summary.skipReason}</p> : summary.activeRunId ? <p className="fsr-note" role="note"><RrIcon name="info" />Bu bağlantıda süren bir kontrol var.</p> : <>
        <dl className="fsr-summary">{summaryFigures(summary).map(figure => <div key={figure.label} className={figure.tone === 'warn' ? 'fsr-warn' : undefined}><dt>{figure.label}</dt><dd>{figure.value}</dd></div>)}</dl>
        <PriceBlock summary={summary} />
        {
          summary.excluded.length > 0 && <section className="fsr-excluded"
            aria-label="Gönderilmeyecekler">
            <h3>Gönderilmeyecekler</h3>
            <ul>{summary.excluded.map(item => <li key={item.reason}><b>{item.count.toLocaleString('tr-TR')}</b><span>{item.reason}</span></li>)}</ul>
          </section>
        }
      </>}
    </> : null}
  </RrModal>
}
