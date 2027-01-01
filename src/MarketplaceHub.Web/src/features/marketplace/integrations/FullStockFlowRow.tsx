// Entegrasyonlar › bağlantı › Veri Eşitleme › Kontrol Akışları › "Stok ve Fiyat Kontrolü" (owner, 2 Dec 2026).
// One setting, two views: the row's switch and the schedule in the window the row opens (FullStockReconcilePanel)
// are the same stored schedule (PUT .../full-stock-reconcile/schedule). Closed, the row keeps a summary (state, schedule,
// last finished run); a click on the row opens the settings window the panel draws itself (owner, 2 Dec 2026: not inline under the row), the switch never does. The page decides when it starts
// open (a running, paused or incomplete run, a deep link).
import { ReactNode } from 'react'
import { DateText, MappingStateGlyph } from '../shared'
import type { FullStockFlowState } from './full-stock-flow'
import { fullStockFlowGlyph, fullStockTitleFor, lastCycleLine, phaseText, runPercent, scheduleText } from './full-stock-reconcile'
import './full-stock-flow-row.css'
import { messageOf } from '../../../shared/message-of'

/** The state badge of the closed row: Sürüyor %x and Eksik Bitti · N eksik carry their figure, the rest is the flow label. */
function stateLabel({ item, flow }: FullStockFlowState): string {
  const run = item.run
  if (flow.closed) return flow.label
  if (run?.status === 'RUNNING') return phaseText(run) || `Sürüyor %${runPercent(run)}`
  if (run?.status === 'INCOMPLETE' && !run.recoveryRunId) return `Eksik Bitti (${(run.missing ?? 0).toLocaleString('tr-TR')} eksik)`
  return flow.label
}

// beforeOn: the support view asks before the control starts sending in a firm's store (support-send-asks.ts).
type FullStockFlowRowProps = { state: FullStockFlowState; open: boolean; onToggle: () => void; onFeedback: (kind: 'success' | 'error', message: string) => void; beforeOn?: () => Promise<boolean>; children?: ReactNode }

export function FullStockFlowRow({ state, open, onToggle, onFeedback, beforeOn, children }: FullStockFlowRowProps) {
  const { item, flow } = state
  const toggle = async (enabled: boolean) => {
    if (enabled && beforeOn && !await beforeOn()) return
    await state.setEnabled(enabled)
      .then(() => onFeedback('success', `${fullStockTitleFor(item.schedule.frequency)} ${enabled ? 'açıldı' : 'kapatıldı'}.`))
      .catch((reason: unknown) => onFeedback('error', messageOf(reason, 'Zamanlama kaydedilemedi.')))
  }
  // The last round in a few words (time · read · different · sent, or why it stopped), once there is one.
  const lastRound = item.run ?? item.lastNightly ? lastCycleLine(item) : ''
  return <>
    <div className={`cs-frow cs-frow-expand${open ? ' is-open' : ''}`} role="row" data-flow="full-stock-reconcile">
      <button type="button"
        className="cs-fname"
        title="Zamanlama, çalışma ve ayrıntılar"
        onClick={
        onToggle
      }
        aria-haspopup="dialog"
        aria-expanded={
        open
      }>
        <span className="cs-fcol">
          <span className="cs-ftitle">{fullStockTitleFor(item.schedule.frequency)}</span>
          <span className="cs-fsub" title={lastRound || undefined}>{scheduleText(item.schedule, item.automaticWritesOpen)}{lastRound && `, Son Tur: ${lastRound}`}</span>
        </span>
      </button>
      <span className="cs-fmeta">
        <span className={`cs-fstate${flow.issue ? ' is-warn' : ''}`} title={flow.detail}><MappingStateGlyph {...fullStockFlowGlyph(flow)} />{stateLabel(state)}</span>
        <span className="cs-ftime"><DateText value={flow.lastSuccessAt} /></span>
      </span>
      <span className="cs-switch-field">
        <em className="cs-switch-state">{flow.enabled && item.automaticWritesOpen ? 'Açık' : 'Kapalı'}</em>
        <input type="checkbox"
          role="switch"
          className="cs-switch"
          checked={
          flow.enabled && item.automaticWritesOpen
        }
          disabled={
          state.saving || !item.automaticWritesOpen
        }
          onChange={
          event => void toggle(event.target.checked)
        }
          aria-label={
          `${fullStockTitleFor(item.schedule.frequency)} akışını ${flow.enabled ? 'kapat' : 'aç'}`
        } />
      </span>
    </div>
    {open && children}
  </>
}
