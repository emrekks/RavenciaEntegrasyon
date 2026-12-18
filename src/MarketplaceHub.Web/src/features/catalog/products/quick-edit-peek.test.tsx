import { act, useState } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { QuickPriceInput, QuickStockInput } from './quick-edit-price-parts'

// Owner, 17 Dec 2026: a pressed value box is empty and shows its value faded (the placeholder); typing starts a fresh value; leaving it untouched keeps the value.
let container: HTMLDivElement
let root: Root
const changes: string[] = []
beforeEach(() => { changes.length = 0; container = document.createElement('div'); document.body.append(container); root = createRoot(container) })
afterEach(async () => { await act(async () => root.unmount()); container.remove() })

function Box({ price }: { price: boolean }) {
  const [value, setValue] = useState(price ? '1249.9' : '12')
  const onValue = (next: string) => { changes.push(next); setValue(next) }
  return price ? <QuickPriceInput aria-label="kutu" value={value} onValue={onValue} /> : <QuickStockInput aria-label="kutu" value={value} onValue={onValue} />
}
const box = () => container.querySelector<HTMLInputElement>('input')!
const type = (text: string) => act(async () => { Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(box(), text); box().dispatchEvent(new Event('input', { bubbles: true })) })

describe.each([['stock', false], ['price', true]])('the %s box', (_name, price) => {
  it('is empty with its value as the placeholder while pressed, and untouched it keeps the value and records nothing', async () => {
    await act(async () => root.render(<Box price={price} />))
    const shown = box().value
    expect(shown).not.toBe('')
    await act(async () => { box().focus() })
    expect(box().value).toBe('')
    expect(box().placeholder).toBe(shown)
    await act(async () => { box().blur() })
    expect(box().value).toBe(shown)
    expect(changes).toEqual([])
  })

  it('typing starts a fresh value that stays after leaving', async () => {
    await act(async () => root.render(<Box price={price} />))
    await act(async () => { box().focus() })
    await type('7')
    expect(box().value).toBe('7')
    expect(changes).toEqual(['7'])
    await act(async () => { box().blur() })
    expect(changes).toEqual(['7'])
    expect(box().value).toBe(price ? '7,00' : '7')
  })
})
