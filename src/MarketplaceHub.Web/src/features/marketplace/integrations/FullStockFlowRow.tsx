// Entegrasyonlar › bağlantı › Veri Eşitleme › Uzlaştırma Akışları › "Tam Stok ve Fiyat Uzlaştırma" (owner, 2 Dec 2026).
// One setting, two views: the row's switch and the schedule in the window the row opens (FullStockReconcilePanel)
// are the same stored schedule (PUT .../full-stock-reconcile/schedule). Closed, the row keeps a summary (state, schedule,
// last finished run); a click on the row opens the panel in the standard window (owner, 2 Dec 2026: not inline under the row), the switch never does. The page decides when it starts
// open (a running, paused or incomplete run, a deep link).
import { ReactNode } from 'react'
import { DateText, MappingStateGlyph } from '../shared'
import type { FullStockFlowState } from './full-stock-flow'
import { RrModal } from '../../../shared/ui/rr-components'
import { fullStockHint, fullStockTitle, runPercent, scheduleText } from './full-stock-reconcile'
import './full-stock-flow-row.css'

/** The state badge of the closed row: Sürüyor %x and Eksik Bitti · N eksik carry their figure, the rest is the flow label. */
function stateLabel({ item, flow }: FullStockFlowState): string {
  const run = item.run
  if (flow.closed) return flow.label
  if (run?.status === 'RUNNING') return `Sürüyor %${runPercent(run)}`
  if (run?.status === 'INCOMPLETE' && !run.recoveryRunId) return `Eksik Bitti · ${(run.missing ?? 0).toLocaleString('tr-TR')} eksik`
  return flow.label
}

export function FullStockFlowRow({ state, open, onToggle, panelId, onFeedback, children }: { state: FullStockFlowState; open: boolean; onToggle: () => void; panelId: string; onFeedback: (kind: 'success' | 'error', message: string) => void; children?: ReactNode }) {
  const { item, flow } = state
  const toggle = (enabled: boolean) => void state.setEnabled(enabled)
    .then(() => onFeedback('success', `${fullStockTitle} ${enabled ? 'açıldı' : 'kapatıldı'}.`))
    .catch((reason: unknown) => onFeedback('error', reason instanceof Error ? reason.message : 'Zamanlama kaydedilemedi.'))
  return <>
    <div className={`cs-frow cs-frow-expand${open ? ' is-open' : ''}`} role="row" data-flow="full-stock-reconcile">
      <button type="button" className="cs-fname" title="Zamanlama, çalışma ve ayrıntılar" onClick={onToggle} aria-haspopup="dialog" aria-expanded={open}><span className="cs-fcol"><span className="cs-ftitle">{fullStockTitle}</span><span className="cs-fsub">{scheduleText(item.schedule, item.automaticWritesOpen)}</span></span></button>
      <span className="cs-fmeta"><span className={`cs-fstate${flow.issue ? ' is-warn' : ''}`} title={flow.detail}><MappingStateGlyph state={flow.glyph} />{stateLabel(state)}</span><span className="cs-ftime"><DateText value={flow.lastSuccessAt} /></span></span>
      <span className="cs-switch-field"><em className="cs-switch-state">{flow.enabled && item.automaticWritesOpen ? 'Açık' : 'Kapalı'}</em><input type="checkbox" role="switch" className="cs-switch" checked={flow.enabled && item.automaticWritesOpen} disabled={state.saving || !item.automaticWritesOpen} onChange={event => toggle(event.target.checked)} aria-label={`${fullStockTitle} akışını ${flow.enabled ? 'kapat' : 'aç'}`} /></span>
    </div>
    {open && <RrModal crumb={item.displayName} title={fullStockTitle} hint={fullStockHint(item.platformCode)} size="lg" modalClass="fsr-flow-modal" onClose={onToggle}><div className="cs-fpanel" id={panelId}>{children}</div></RrModal>}
  </>
}
