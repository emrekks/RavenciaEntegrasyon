// The window a model row opens (JobModelGroupRows): the group's colour cards of one send as a compact table. A card's row
// opens that job's own detail (the list's drawer, over this window), so everything the old inline card rows offered stays.
import { useState } from 'react'
import { RrModal } from '../../shared/ui/rr-components'
import { copyText } from '../../shared/copy-text'
import { JobStateGlyph } from './job-state-glyph'
import { jobModelCardColour, jobModelGroupLine, jobModelGroupState, type JobModelGroup, type JobModelGroupCard } from './job-model-group'
import './job-model-group-dialog.css'

export type JobModelCardView = {
  id: string
  externalId: string | null
  tone: string
  label: string
  errorText: string | null
  attempts: string
  time: string
  day: string
  note: string
  correlationId: string
}

function CopyId({ value }: { value: string }) {
  const [copied, setCopied] = useState(false)
  return <button type="button" className="jgd-copy" title={`Correlation ID kopyala: ${value}`} onClick={event => { event.stopPropagation(); void copyText(value).then(done => { if (done) { setCopied(true); window.setTimeout(() => setCopied(false), 1200) } }) }}>{copied ? 'Kopyalandı' : value}</button>
}

type Props = {
  group: JobModelGroup
  title: string
  describe: (job: JobModelGroupCard['job']) => JobModelCardView
  onOpenJob: (id: string) => void
  onClose: () => void
}

export default function JobModelGroupDialog({ group, title, describe, onOpenJob, onClose }: Props) {
  const state = jobModelGroupState(group.cards.map(card => card.job))
  const line = jobModelGroupLine(group)
  return <RrModal label={`${title}: ${line}`} title={title} size="xl" modalClass="jgd-modal" onClose={onClose}
    head={<><h2 title={title}>{title}</h2><p className="jgd-line" title={line}>{line}</p><div className="jgd-state"><span className="jgd-status" data-tone={state.tone}><JobStateGlyph tone={state.tone} />{state.label}</span>{state.counts && <small>{state.counts}</small>}</div></>}
    foot={<button type="button" className="rr-btn" onClick={onClose}>Kapat</button>}>
    <div className="jgd-wrap"><table className="jgd-tbl"><thead><tr><th>Renk</th><th>Durum</th><th>Deneme</th><th>Zaman</th><th>Correlation ID</th></tr></thead><tbody>
      {group.cards.map(card => {
        const view = describe(card.job)
        const colour = jobModelCardColour(card)
        const variants = [card.variantCount != null ? `${card.variantCount} Varyant` : null, view.externalId].filter(Boolean).join(' · ')
        return <tr key={view.id} className="jgd-row" tabIndex={0} aria-label={`${colour}: İş Ayrıntısını Aç`} onClick={() => onOpenJob(view.id)} onKeyDown={event => { if (event.target === event.currentTarget && (event.key === 'Enter' || event.key === ' ')) { event.preventDefault(); onOpenJob(view.id) } }}>
          <td><span className="jgd-colour"><b>{colour}</b>{variants && <small>{variants}</small>}</span></td>
          <td><span className="jgd-state-cell"><span className="jgd-status" data-tone={view.tone}><JobStateGlyph tone={view.tone} />{view.label}</span>{view.errorText && <small className="jgd-error" title={view.errorText}>{view.errorText}</small>}</span></td>
          <td className="jgd-nowrap">{view.attempts}</td>
          <td><span className="jgd-colour"><b>{view.time}</b><small>{view.day} · {view.note}</small></span></td>
          <td><CopyId value={view.correlationId} /></td>
        </tr>
      })}
    </tbody></table></div>
  </RrModal>
}
