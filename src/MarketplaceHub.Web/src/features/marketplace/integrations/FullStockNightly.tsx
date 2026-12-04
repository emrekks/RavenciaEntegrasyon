// Entegrasyonlar › Veri Eşitleme › "Stok ve Fiyat Kontrolü (Gecelik)" window, the nightly way (plan of 2 Dec 2026, §6.1, A3):
// a SHADOW or DIFF run's read and proof figures, the last such run, and A3's gate with its warning before DIFF. Loaded on
// demand by FullStockReconcilePanel (only a connection that uses or considers the nightly way draws these).
import { useQuery } from '@tanstack/react-query'
import { hubApi } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { queryKeys } from '../../../shared/api/query-keys'
import { RrIcon, RrModal } from '../../../shared/ui/rr-components'
import { fullStockTitle, gateText, nightlyFigures, type FullStockGate, type FullStockRun } from './full-stock-reconcile'

// A SHADOW or DIFF run's read and proof (plan of 2 Dec 2026, §6.1): the figures, why it fell back to the full send, and the
// proof's outcomes by reason.
export function NightlyFigures({ run, nightly }: { run: FullStockRun; nightly: NonNullable<FullStockRun['nightly']> }) {
  return <>
    {nightly.fallbackReason && <p className="fsr-note" role="note"><RrIcon name="alert" />{`Okuma kullanılamadı, tam gönderildi: ${nightly.fallbackReason}`}</p>}
    <dl className="fsr-summary" aria-label="Okuma ve kanıt">{nightlyFigures(run, nightly).map(figure => <div key={figure.label} className={figure.tone === 'warn' ? 'fsr-warn' : undefined}><dt>{figure.label}</dt><dd>{figure.value}</dd></div>)}</dl>
    {run.mode === 'SHADOW' && nightly.missedByDiff != null && <p className={nightly.missedByDiff > 0 ? 'fsr-note' : 'fsr-muted'} role="note">{nightly.missedByDiff > 0 ? <RrIcon name="alert" /> : null}{`Yalnız farkı gönder modunun göndermeyeceği ${(nightly.outsideDiff ?? 0).toLocaleString('tr-TR')} satırdan tam gönderimin değiştirdiği: ${nightly.missedByDiff.toLocaleString('tr-TR')} (0 olmalı).`}</p>}
    {nightly.outcomes.length > 0 && <section className="fsr-excluded" aria-label="Kanıt sonuçları"><h3>Kanıt Sonuçları</h3><ul>{nightly.outcomes.map(item => <li key={item.code}><b>{item.count.toLocaleString('tr-TR')}</b><span>{item.label}</span></li>)}</ul></section>}
    {nightly.phase === 'DONE' && (nightly.openDiff ?? 0) + (nightly.notProven ?? 0) > 0 && <OpenLines runId={run.id} />}
  </>
}

export function NightlyBlock({ run, nightly, title }: { run: FullStockRun; nightly: NonNullable<FullStockRun['nightly']>; title: string }) {
  const at = run.completedAt ?? run.createdAt
  return <section className="sync-policy-modal-telemetry fsr-run" aria-label={title}>
    <h3>{`${title} · ${new Date(at).toLocaleString('tr-TR', { dateStyle: 'short', timeStyle: 'short' })}`}</h3>
    <div className="fsr-run-body"><NightlyFigures run={run} nightly={nightly} /></div>
  </section>
}

export function GateNote({ gate }: { gate: FullStockGate }) {
  return <div className={gate.ready ? 'fsr-muted' : 'rr-callout rr-warn'} role="note">{!gate.ready && <RrIcon name="alert" />}<span><b>{gate.ready ? 'Geçiş ölçütü karşılandı.' : 'Geçiş ölçütü karşılanmadı.'}</b> {gateText(gate)}{gate.reasons.length > 0 ? ` · ${gate.reasons.join(' ')}` : ''}</span></div>
}

// A3: going to DIFF before the shadow nights meet the gate asks once more; the owner may still go on.
export function GateWarning({ gate, busy, onCancel, onConfirm }: { gate: FullStockGate; busy: boolean; onCancel: () => void; onConfirm: () => void }) {
  return <RrModal crumb={fullStockTitle} title="Geçiş Ölçütü Karşılanmadı" size="sm" onClose={onCancel} foot={<><button type="button" className="rr-btn" onClick={onCancel}>Vazgeç</button><button type="button" className="rr-btn rr-danger" disabled={busy} onClick={onConfirm}>Yine de Yalnız Farkı Gönder</button></>}><GateNote gate={gate} /><p className="fsr-muted">Yalnız farkı göndermek, okumanın aynı dediği teklifleri göndermez. Ölçüt karşılanmadan geçerseniz pazaryerinde açık fark kalabilir.</p></RrModal>
}

// The offers the night left not closed or not proven (the problem record "Gece Kontrolünde Kapanmayan Fark" points here).
const shownLines = 50
function OpenLines({ runId }: { runId: string }) {
  const lines = useQuery({
    queryKey: [...queryKeys.fullStockReconcilePreview(runId), 'open-lines'],
    queryFn: ({ signal }) => hubApi<ApiAnswer<'getConnectionsFullStockReconcileRunsByRunIdLines'>>(`/connections/full-stock-reconcile/runs/${runId}/lines?open=true`, { signal }),
    staleTime: 60_000
  })
  if (!lines.data?.length) return null
  const rest = lines.data.length - shownLines
  return <section className="fsr-excluded" aria-label="Kapanmayan teklifler"><h3>Kapanmayan Teklifler</h3><ul>{lines.data.slice(0, shownLines).map(line => <li key={line.variantId}><b>{line.sku ?? '—'}</b><span>{line.outcomeLabel ?? ''}{line.note ? ` · ${line.note}` : ''}</span></li>)}</ul>{rest > 0 && <p className="fsr-muted">{`ve ${rest.toLocaleString('tr-TR')} teklif daha.`}</p>}</section>
}
