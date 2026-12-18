import { act, useState } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { PanelSelect } from './PanelSelect'

// Owner, 17 Dec 2026: choosing "Arttır" in the stock window's İşlem list opened the list again. The list sits inside the field's <label>;
// the option leaves the page while the click is still travelling, and the label then forwards that click to its first control (the trigger).
let container: HTMLDivElement
let root: Root
beforeEach(() => { container = document.createElement('div'); document.body.append(container); root = createRoot(container) })
afterEach(async () => { await act(async () => root.unmount()); container.remove() })

function Field() {
  const [value, setValue] = useState('SET')
  return <label className="rr-fld"><small>Stok İşlemi</small><PanelSelect ariaLabel="Stok İşlemi" value={value} onChange={setValue} options={[{ value: 'SET', label: 'Bu Sayıya Eşitle' }, { value: 'ADD', label: 'Bu Kadar Ekle (+)' }]} /></label>
}

describe('PanelSelect inside a label', () => {
  it('stays closed after an option is picked (the label does not forward the click to the trigger)', async () => {
    await act(async () => root.render(<Field />))
    const trigger = () => container.querySelector<HTMLButtonElement>('.pm-trigger')!
    await act(async () => trigger().click())
    expect(container.querySelector('[role="listbox"]')).not.toBeNull()
    const option = Array.from(container.querySelectorAll<HTMLButtonElement>('[role="option"]')).find(item => item.textContent?.includes('Ekle'))!
    // The click is cancelled, so no label forwards it to the trigger (jsdom has no label forwarding of its own to show it).
    const click = new MouseEvent('click', { bubbles: true, cancelable: true })
    await act(async () => { option.dispatchEvent(click) })
    expect(click.defaultPrevented).toBe(true)
    expect(container.querySelector('[role="listbox"]')).toBeNull()
    expect(trigger().textContent).toContain('Bu Kadar Ekle')
  })
})
