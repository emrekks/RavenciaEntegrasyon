import { useEffect, useId, useState } from 'react'
import { rowHasMore, rowToggleLabel, toastReportStatusLabels, toastReportStatusTones, type ToastReport, type ToastReportRow } from '../toast-report'
import './toast-report.css'

function ReportRow({ row, onToggle }: { row: ToastReportRow; onToggle: (open: boolean) => void }) {
  const [open, setOpen] = useState(false)
  const detailId = useId()
  const more = rowHasMore(row)
  return <li className="rv-toast-row">
    <div className="rv-toast-row-line">
      <span className="rv-toast-row-text">{row.text}</span>
      {more && <button
        type="button"
        className="app-toast-more rv-toast-row-more"
        aria-expanded={open}
        aria-controls={detailId}
        onClick={() => { setOpen(!open); onToggle(!open) }}>{rowToggleLabel(row, open)}</button>}
    </div>
    {row.hint && <span className="rv-toast-row-hint">{row.hint}</span>}
    {more && <div id={detailId} className="rv-toast-row-detail" hidden={!open}>
      {row.items?.length ? <p>{row.items.join(', ')}</p> : null}
      {row.detail && <p>{row.detail}</p>}
    </div>}
  </li>
}

/**
 * A multi-marketplace result as one block per marketplace: its name, a status badge and short rows; a row's variant names
 * and long sentence open behind its toggle. `onExpandedChange` tells the toast whether any row is open, so it stays
 * on screen while someone reads it.
 */
export function ToastReportView({ report, onExpandedChange }: { report: ToastReport; onExpandedChange?: (expanded: boolean) => void }) {
  const [openRows, setOpenRows] = useState(0)
  useEffect(() => { onExpandedChange?.(openRows > 0) }, [openRows, onExpandedChange])
  return <div className="rv-toast-report">
    {report.notes.map((note, index) => <p key={index} className="rv-toast-report-note">{note}</p>)}
    {report.blocks.map(block => <section key={block.name} className="rv-toast-block" aria-label={block.name}>
      <div className="rv-toast-block-head">
        <span className="rv-toast-block-name">{block.name}</span>
        {block.status && <span className={`rv-badge rv-badge-${toastReportStatusTones[block.status]}`}><i aria-hidden="true" />{toastReportStatusLabels[block.status]}</span>}
      </div>
      <ul className="rv-toast-rows">
        {block.rows.map((row, index) => <ReportRow key={index} row={row} onToggle={open => setOpenRows(count => count + (open ? 1 : -1))} />)}
      </ul>
    </section>)}
  </div>
}
