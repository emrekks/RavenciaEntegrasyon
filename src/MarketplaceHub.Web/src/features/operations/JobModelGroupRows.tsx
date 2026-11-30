// A model's colour cards of one send (job-model-group.ts): one row with the cards' summed-up state and the newest job's
// attempts and time. The whole row opens ONE window (JobModelGroupDialog) that lists the cards; nothing expands inline.
// Loaded on its own the first time a list holds a model row, so the operations chunk stays its size.
import { UiIcon } from '../../shared/components'
import { JobStateGlyph } from './job-state-glyph'
import { jobModelGroupLine, jobModelGroupState, type JobModelGroup } from './job-model-group'

type Props = {
  group: JobModelGroup
  onOpen: (key: string) => void
  title: string
  attempts: string
  time: { time: string; day: string }
  correlationId: string
}

export default function JobModelGroupRows({ group, onOpen, title, attempts, time, correlationId }: Props) {
  const state = jobModelGroupState(group.cards.map(card => card.job))
  const line = jobModelGroupLine(group)
  return <tr className="jobs-reference-row jobs-model-group-row" aria-haspopup="dialog" tabIndex={0} onClick={() => onOpen(group.key)} onKeyDown={event => { if (event.target === event.currentTarget && (event.key === 'Enter' || event.key === ' ')) { event.preventDefault(); onOpen(group.key) } }}>
    <td><div className="jobs-reference-type"><span className="jobs-reference-type-icon" aria-hidden="true"><UiIcon name="chevronRight" size={16} /></span><span className="jobs-reference-type-content"><strong>{title}</strong><small title={line}>{line}</small></span></div></td>
    <td><div className="jobs-model-group-state"><span className={`jobs-reference-status ${state.tone}`}><JobStateGlyph tone={state.tone} />{state.label}</span>{state.counts && <small title={state.counts}>{state.counts}</small>}</div></td>
    <td className="jobs-reference-attempt">{attempts}</td>
    <td><div className="jobs-reference-time"><strong>{time.time}</strong><small>{time.day} · {group.cards.length} iş</small></div></td>
    <td><span className="jobs-reference-correlation" title={correlationId}>{correlationId}</span></td>
  </tr>
}
