import { useState, type ReactNode } from 'react'
import { useQuery } from '@tanstack/react-query'
import { backgroundRunDetailQuery } from './background-runs'
import { UiIcon } from './components'
import { PlatformSquareMark } from './platform-square-mark'
import { platformDisplayName } from './platform-names'
import { runGroups, runRows, settledSentence, type RunGroup, type RunRow } from './run-results'
import './run-results.css'

const shownFirst = 10

function Result({ row, open, single, onToggle, onOpen }: { row: RunRow; open: boolean; single: boolean; onToggle: () => void; onOpen: (href: string) => void }) {
  const head = <>
    {row.platformCode && <PlatformSquareMark code={row.platformCode} name={platformDisplayName(row.platformCode)} labelled />}
    <span className="rv-run-row-words"><b>#{row.number}</b><span className={`is-${row.group}`}>{row.result}</span></span>
    {row.amount && <span className="rv-run-row-amount">{row.amount}</span>}
  </>
  return <li className={open ? 'is-open' : undefined}>
    {single ? <div className="rv-run-row">{head}</div> : <button type="button" className="rv-run-row" aria-expanded={open} onClick={onToggle}>{head}<UiIcon name="chevronDown" size={14} /></button>}
    {open && <div className="rv-run-more">
      {row.facts.length > 0 && <ul className="rv-run-facts">{row.facts.map(fact => <li key={fact.label}><span>{fact.label}</span><span>{fact.value}</span></li>)}</ul>}
      <div className="rv-run-links">{row.links.map(link => <button key={link.label} type="button" onClick={() => onOpen(link.href)}>{link.label}</button>)}</div>
    </div>}
  </li>
}

/**
 * The records of a bulk run in its opened notice (owner, 30 Dec 2026: "başarısız olanını veya başarılı olanlarını incelemeye çalıştığımda yeterince
 * detay göremedim"): a tab per outcome, a row per record with its number, amount and result, and pressed, why, what to do and the way
 * to its page and its job. The first problem stands open, or the first one settled after the run. `fallback`: what the notice itself keeps, when the run is gone or cannot be read.
 */
export function RunResults({ runId, onOpen, fallback }: { runId: string; onOpen: (href: string) => void; fallback: ReactNode }) {
  const detail = useQuery({ ...backgroundRunDetailQuery(runId), staleTime: 0, retry: false,
    // Read again only while an invoice of it is still going.
    refetchInterval: query => Array.isArray(query.state.data?.items) && runRows(query.state.data).some(row => row.group === 'running') ? 15_000 : false })
  const [picked, setPicked] = useState<RunGroup | null>(null)
  const [openId, setOpenId] = useState<string | null | undefined>(undefined)
  const [all, setAll] = useState(false)
  if (!Array.isArray(detail.data?.items) || detail.data.items.length === 0) return detail.isPending ? <p className="rv-run-note" role="status">Kayıtlar yükleniyor…</p> : <>{fallback}</>

  const rows = runRows(detail.data)
  const counts = runGroups.map(entry => ({ ...entry, count: rows.filter(row => row.group === entry.group).length })).filter(entry => entry.count > 0)
  // A tab whose last record moved to another one while the notice stood open: the whole list again.
  const group = counts.some(entry => entry.group === picked) ? picked : null
  const listed = group ? rows.filter(row => row.group === group) : rows
  const shown = all ? listed : listed.slice(0, shownFirst)
  const single = rows.length === 1
  const firstToRead = rows.find(row => row.group === 'failed' || row.group === 'check' || row.settledLater)?.id ?? null
  const opened = single ? rows[0].id : openId === undefined ? firstToRead : openId
  const settled = settledSentence(rows)
  const pick = (next: RunGroup | null) => { setPicked(next); setAll(false) }

  return <div className="rv-run">
    {settled && <p className="rv-run-note is-settled">{settled}</p>}
    {counts.length > 1 && <div className="rv-run-tabs" role="group" aria-label="Sonuca göre süz">
      <button type="button" aria-pressed={group === null} onClick={() => pick(null)}>Tümü<b>{rows.length}</b></button>
      {counts.map(entry => <button key={entry.group} type="button" className={`is-${entry.group}`} aria-pressed={group === entry.group} onClick={() => pick(entry.group)}>{entry.label}<b>{entry.count}</b></button>)}
    </div>}
    <ul className="rv-run-rows">
      {shown.map(row => <Result key={row.id} row={row} single={single} open={opened === row.id} onToggle={() => setOpenId(opened === row.id ? null : row.id)} onOpen={onOpen} />)}
    </ul>
    {shown.length < listed.length && <button type="button" className="rv-run-all" onClick={() => setAll(true)}>Hepsini Göster ({listed.length})</button>}
  </div>
}
