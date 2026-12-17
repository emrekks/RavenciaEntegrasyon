import { useId, type ReactNode } from 'react'
import { PlatformSquareMark } from '../../../../shared/platform-square-mark'
import { count } from './gap-texts'

// A store as the tab names it: its platform, or the store's own name where two stores share one.
export type GapStore = { id: string; platformCode: string; name: string }

export function StoreName({ store }: { store: GapStore | undefined }) {
  return store ? <span className="pg-store"><PlatformSquareMark code={store.platformCode} name={store.name} size="sm" />{store.name}</span> : <span className="pg-store">Panel</span>
}

export function GapSection({ title, total, hint, children }: { title: string; total: number; hint?: string; children: ReactNode }) {
  const id = useId()
  return <section className="pg-section" aria-labelledby={id}>
    <header><h3 id={id}>{title}{total > 0 && <span className="pg-count">{count(total)}</span>}</h3>{hint && <p>{hint}</p>}</header>
    {children}
  </section>
}

// What a save refused, or why a kept mapping asks again: one line under its row.
export function GapNote({ store, tone, children }: { store?: string; tone: 'error' | 'info'; children: ReactNode }) {
  return <p className={`pg-note is-${tone}`} role={tone === 'error' ? 'alert' : undefined}>{store && <b>{store}: </b>}{children}</p>
}
