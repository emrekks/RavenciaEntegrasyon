// Okunamayan Siparişler and Okunamayan İadeler: the same page over two lists, the records of a marketplace the panel could not take in. Each page
// reads its own list and says what it calls its records; an open row leaves the problem count with "Görüldü" (owner and administrators).
import type { ReactNode } from 'react'
import { Link } from 'react-router'
import { formatDateTime } from '../../../shared/format-date'
import { EmptyState, useBackTarget } from '../../../shared/components'
import { RrBadge, RrError, RrIcon, RrLoading, RrLogo } from '../../../shared/ui/rr-components'
import './unreadable-orders.css'

interface Entry {
  id: string; platformCode: string; storeName?: string | null; status: string; statusLabel: string; seenAt?: string | null
  reason: string; reasonCode: string; firstSeenAt: string; lastSeenAt: string; attemptCount: number
}
interface PageProps<Row extends Entry> {
  back: { to: string; label: string }; title: string; loading: string; empty: { title: string; text: string }
  notice: ReactNode; note?: ReactNode
  query: { data?: { items: Row[] }; isLoading: boolean; isError: boolean; error: unknown; refetch: () => unknown }
  includeResolved: boolean; onIncludeResolved: () => void
  seen: { isPending: boolean; mutate: (ids: string[]) => void }; canAct: boolean
  numberLabel: string; number: (row: Row) => ReactNode; tone: (status: string) => 'bad' | 'ok' | 'warn' | 'info'
  // The width of the last column, and a page's own button in it.
  lastColumn: string; action?: (row: Row) => ReactNode
}

export function UnreadablePage<Row extends Entry>({ back, title, loading, empty, notice, note, query, includeResolved, onIncludeResolved, seen, canAct, numberLabel, number, tone, lastColumn, action }: PageProps<Row>) {
  const shellBack = useBackTarget(back)
  const items = query.data?.items ?? []
  const unseen = items.filter(item => item.status !== 'RESOLVED' && !item.seenAt).map(item => item.id)
  const time = (label: string, at: string) => <small className="rr-unreadable-time"><span>{label}</span> <b className="rr-num">{formatDateTime(at)}</b></small>
  return <section className="content f3 rr rr-unreadable-orders">
    <div className="rr-ph"><div>{!shellBack && <Link to={back.to} className="rr-btn rr-link"><RrIcon name="left" /> {back.label}</Link>}<h1>{title}</h1></div><div className="rr-acts">
      <button type="button" className="rr-btn" aria-pressed={includeResolved} onClick={onIncludeResolved}><RrIcon name="filter" />{includeResolved ? 'Çözülenleri Gizle' : 'Çözülenleri Göster'}</button>
      {canAct && <button data-write type="button" className="rr-btn" disabled={!unseen.length || seen.isPending} onClick={() => seen.mutate(unseen)}><RrIcon name="check" />Tümünü Görüldü Say</button>}
    </div></div>
    {notice}
    {note && <p className="rr-unreadable-note">{note}</p>}
    <div className="rr-tblwrap">{query.isLoading ? <RrLoading text={loading} /> : query.isError ? <RrError error={query.error} onRetry={() => void query.refetch()} /> : !items.length
      ? <EmptyState title={empty.title} icon="check">{empty.text}</EmptyState>
      : <table className="rr-tbl rr-unreadable-tbl">
        <colgroup><col className="rr-uq-store" /><col /><col className="rr-uq-state" /><col className="rr-uq-time" /><col className="rr-uq-tries" /><col className={lastColumn} /></colgroup>
        <thead><tr><th scope="col">Mağaza</th><th scope="col">{numberLabel} ve Neden</th><th scope="col">Durum</th><th scope="col">Görülme</th><th scope="col">Deneme</th><th scope="col" aria-label="İşlemler" /></tr></thead>
        <tbody>{items.map(item => {
          const open = item.status !== 'RESOLVED'
          return <tr key={item.id}>
            <td data-l="Mağaza"><span className="rr-unreadable-store"><RrLogo code={item.platformCode} /><span>{item.storeName ?? item.platformCode}</span></span></td>
            <td data-l={numberLabel}><b className="rr-num">{number(item)}</b><small className="rr-unreadable-reason" title={item.reasonCode}>{item.reason}</small></td>
            <td data-l="Durum"><RrBadge label={item.statusLabel} tone={tone(item.status)} />{item.seenAt && open && <small className="rr-unreadable-seen">Görüldü</small>}</td>
            <td data-l="Görülme">
              {time('İlk:', item.firstSeenAt)}
              {time('Son:', item.lastSeenAt)}
            </td>
            <td data-l="Deneme" className="rr-num">{item.attemptCount}</td>
            <td data-l="İşlemler">{canAct && open && (action || !item.seenAt) && <span className="rr-unreadable-actions">
              {action?.(item)}
              {!item.seenAt && <button data-write type="button" className="rr-btn" disabled={seen.isPending} onClick={() => seen.mutate([item.id])}><RrIcon name="check" />Görüldü</button>}
            </span>}</td>
          </tr>
        })}</tbody>
      </table>}</div>
  </section>
}
