import type { KeyboardEvent } from 'react'

export type BulkPublishTab = 'stores' | 'gaps'
const tabs: readonly BulkPublishTab[] = ['stores', 'gaps']

// The window's two tabs. The count is the number of steps left in "Eksikleri Gider", not of products; while the first check runs there
// is none yet.
export function BulkPublishTabs({ value, gapCount, onChange }: { value: BulkPublishTab; gapCount: number | null; onChange: (tab: BulkPublishTab) => void }) {
  const keyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    if (!['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(event.key)) return
    event.preventDefault()
    const next = event.key === 'Home' ? 'stores' : event.key === 'End' ? 'gaps' : tabs[(tabs.indexOf(value) + 1) % 2]
    onChange(next)
    event.currentTarget.querySelector<HTMLButtonElement>(`[data-tab="${next}"]`)?.focus()
  }
  const tab = (name: BulkPublishTab, label: string) => <button type="button" role="tab" id={`bulk-publish-tab-${name}`} data-tab={name} aria-selected={value === name}
    aria-controls="bulk-publish-panel" tabIndex={value === name ? 0 : -1} onClick={() => onChange(name)}>
    <span>{label}{name === 'gaps' && gapCount !== null && gapCount > 0 && <b>{gapCount.toLocaleString('tr-TR')}</b>}</span>
  </button>
  // The tabs inside take focus (roving tabindex); the list only listens for their arrow keys.
  // eslint-disable-next-line jsx-a11y/interactive-supports-focus
  return <div className="publish-window-tabs" role="tablist" aria-label="Yayın penceresi" onKeyDown={keyDown}>{tab('stores', 'Platformlar')}{tab('gaps', 'Eksikleri Gider')}</div>
}
