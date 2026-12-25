// Entegrasyonlar › Veri Eşitleme › "Stok ve Fiyat Kontrolü" window, the nightly way (plan of 2 Dec 2026, §6.1, A3):
// a SHADOW or DIFF run's read and proof figures, the last such run, and A3's gate with its warning before DIFF. Loaded on
// demand by FullStockReconcilePanel (only a connection that uses or considers the nightly way draws these). Figures, not
// paragraphs (owner, 5 Dec 2026): what a figure means is in its label or title.
import { useQuery } from '@tanstack/react-query'
import { hubApi } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { queryKeys } from '../../../shared/api/query-keys'
import { formatIstanbul } from '../../../shared/format-date'
import { RrIcon, RrModal } from '../../../shared/ui/rr-components'
import { fullStockRunTitle, gateStatus, hourlyFigures, nightlyFigures, type FullStockGate, type FullStockRun } from './full-stock-reconcile'

// A SHADOW or DIFF run's read and proof: the figures, why it fell back to the full send, the proof's outcomes by reason and
// the offers it left open.
export function NightlyFigures({ run, nightly }: { run: FullStockRun; nightly: NonNullable<FullStockRun['nightly']> }) {
  const open = nightly.problemCount ?? 0
  const notProven = nightly.notProven ?? 0
  // An hourly cycle (plan of 5 Dec 2026, S1): no proof read of its own, its figures and, when a breaker stopped it, why.
  if (nightly.cycle === 'HOURLY') return <>
    {nightly.breakerLabel && <p className="fsr-note" role="note"><RrIcon name="alert" />{nightly.breakerLabel}</p>}
    <dl className="fsr-summary" aria-label="Saatlik tur">{hourlyFigures(run, nightly).map(figure => <div key={figure.label} className={figure.tone === 'warn' ? 'fsr-warn' : undefined}><dt>{figure.label}</dt><dd>{figure.value}</dd></div>)}</dl>
  </>
  return <>
    {nightly.fallbackReason && <p className="fsr-note" role="note"><RrIcon name="alert" />{`Okuma kullanılamadı, tam gönderildi: ${nightly.fallbackReason}`}</p>}
    <dl className="fsr-summary" aria-label="Okuma ve kanıt">{nightlyFigures(run, nightly).map(figure => <div key={figure.label} className={figure.tone === 'warn' ? 'fsr-warn' : undefined}><dt>{figure.label}</dt><dd>{figure.value}</dd></div>)}</dl>
    {
      nightly.outcomes.length > 0 && <section className="fsr-excluded"
        aria-label="Kanıt sonuçları">
        <h3>Kanıt Sonuçları</h3>
        <ul>{nightly.outcomes.map(item => <li key={item.code}><b>{item.count.toLocaleString('tr-TR')}</b><span>{item.label}</span></li>)}</ul>
      </section>
    }
    {nightly.phase === 'DONE' && open + notProven + (nightly.missingConfirmed ?? 0) > 0 && <RunLines runId={run.id} />}
  </>
}

export function NightlyBlock({ run, nightly, title }: { run: FullStockRun; nightly: NonNullable<FullStockRun['nightly']>; title: string }) {
  const at = run.completedAt ?? run.createdAt
  return <section className="sync-policy-modal-telemetry fsr-run" aria-label={title}>
    <h3>{title}{' '}<span className="fsr-head-date">{formatIstanbul(at, { dateStyle: 'short', timeStyle: 'short' })}</span></h3>
    <div className="fsr-run-body"><NightlyFigures run={run} nightly={nightly} /></div>
  </section>
}

// A3's gate as one status line; its figures and reasons are in the title.
export function GateNote({ gate, platformCode }: { gate: FullStockGate; platformCode?: string | null }) {
  const status = gateStatus(gate, platformCode)
  return <p className={status.warn ? 'fsr-note' : 'fsr-muted'} role="note" title={status.title}>{status.warn && <RrIcon name="alert" />}{status.text}</p>
}

// A3: going to DIFF before the shadow nights meet the gate asks once more; the owner may still go on.
export function GateWarning({ gate, busy, onCancel, onConfirm }: { gate: FullStockGate; busy: boolean; onCancel: () => void; onConfirm: () => void }) {
  return <RrModal crumb={
    fullStockRunTitle
  }
    title="Geçiş Ölçütü Karşılanmadı"
    size="sm"
    onClose={
    onCancel
  }
    foot={
    <><button type="button" className="rr-btn" onClick={onCancel}>Vazgeç</button><button type="button" className="rr-btn rr-danger" disabled={busy} onClick={onConfirm}>Yine de Yalnız Farkı Gönder</button></>
  }>
    <GateNote gate={gate} />
    {gate.reasons.length > 0 && <ul className="fsr-reasons">{gate.reasons.map(reason => <li key={reason}>{reason}</li>)}</ul>}
  </RrModal>
}

// The offers the night left open: those that really did not close (the problem record "Gece Kontrolünde Kapanmayan Fark"
// points here; shown only when there are any), and apart, closed by default, those the proof could not judge
// and those the marketplace's list did not hold (the bell notice points here).
const shownLines = 50
function RunLines({ runId }: { runId: string }) {
  const lines = useQuery({
    queryKey: [...queryKeys.fullStockReconcilePreview(runId), 'open-lines'],
    queryFn: ({ signal }) => hubApi<ApiAnswer<'getConnectionsFullStockReconcileRunsByRunIdLines'>>(`/connections/full-stock-reconcile/runs/${runId}/lines?open=true`, { signal }),
    staleTime: 60_000
  })
  const open = (lines.data ?? []).filter(line => line.problem)
  const notProven = (lines.data ?? []).filter(line => line.outcomeKind === 'NOT_PROVEN' && line.readOutcome !== 'MISSING_CONFIRMED')
  const notListed = (lines.data ?? []).filter(line => line.readOutcome === 'MISSING_CONFIRMED')
  return <>
    {open.length > 0 && <section className="fsr-excluded" aria-label="Kapanmayan teklifler"><h3>{`Kapanmayan Teklifler (${open.length.toLocaleString('tr-TR')})`}</h3><LineList lines={open} /></section>}
    {notProven.length > 0 && <details className="fsr-excluded"><summary>{`Kanıtlanamayan Teklifler (${notProven.length.toLocaleString('tr-TR')})`}</summary><LineList lines={notProven} /></details>}
    {notListed.length > 0 && <details className="fsr-excluded"><summary>{`Pazaryerinde Bulunamayan Seçenekler (${notListed.length.toLocaleString('tr-TR')})`}</summary><LineList lines={notListed} /></details>}
  </>
}

function LineList({ lines }: { lines: ApiAnswer<'getConnectionsFullStockReconcileRunsByRunIdLines'> }) {
  const rest = lines.length - shownLines
  return <>
    <ul>{lines.slice(0, shownLines).map(line => <li key={line.variantId}><b>{line.sku ?? '—'}</b><span>{line.outcomeLabel ?? ''}{line.note ? `, ${line.note}` : ''}</span></li>)}</ul>
    {rest > 0 && <p className="fsr-muted">{`ve ${rest.toLocaleString('tr-TR')} teklif daha.`}</p>}
  </>
}
