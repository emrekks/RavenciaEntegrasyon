import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { VariantBulkEditWindow } from './VariantBulkEditWindow'
import type { VariantDraft, VariantMediaGroup } from './editor-types'

;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

let root: Root | undefined
let host: HTMLDivElement | undefined

afterEach(() => {
  if (root) act(() => root?.unmount())
  host?.remove()
  document.body.innerHTML = ''
  root = undefined
  host = undefined
})

const row = (key: string, colour: string) => ({ key, optionSignature: `Renk:${colour}`, options: { Renk: colour }, attributeValueIds: {} }) as unknown as VariantDraft
const rows = [row('a', 'Bej'), row('b', 'Bej'), row('c', 'Gri')]
const groups: VariantMediaGroup[] = [{ id: 'renk', name: 'Renk', values: [{ id: 'bej', value: 'Bej' }, { id: 'gri', value: 'Gri' }] }]

function open(onApply: (mode: string, value: string, selections: Record<string, string[]>) => string | null, onClose = vi.fn()) {
  host = document.createElement('div')
  document.body.append(host)
  root = createRoot(host)
  act(() => root?.render(<VariantBulkEditWindow field="costPrice" variantRows={rows} filterGroups={groups} onApply={onApply} onClose={onClose} />))
}
const target = () => document.querySelector('.variant-bulk-edit-target strong')?.textContent
const button = (text: string) => [...document.querySelectorAll('button')].find(item => item.textContent?.trim() === text) as HTMLButtonElement
function type(value: string) {
  const input = document.querySelector('#variant-bulk-edit-value') as HTMLInputElement
  act(() => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')?.set?.call(input, value)
    input.dispatchEvent(new Event('input', { bubbles: true }))
  })
}

describe('VariantBulkEditWindow', () => {
  it('keeps the filter pick, the mode and the value to itself and hands them over on Uygula', () => {
    const onApply = vi.fn<(mode: string, value: string, selections: Record<string, string[]>) => string | null>(() => null)
    open(onApply)
    expect(target()).toBe('3 / 3 satır')

    act(() => (document.querySelector('.variant-filter-select-trigger') as HTMLButtonElement).click())
    act(() => button('Bej').click())
    expect(target()).toBe('2 / 3 satır')
    expect(onApply).not.toHaveBeenCalled()

    act(() => button('Arttır').click())
    type('12,5')
    act(() => button('Uygula').click())
    expect(onApply).toHaveBeenCalledWith('increase', '12,5', { renk: ['bej'] })
  })

  it('shows the message the editor answers and clears it on the next keystroke', () => {
    open(() => 'Uygulanacak değeri girin.')
    act(() => button('Uygula').click())
    expect(document.querySelector('#variant-bulk-edit-error')?.textContent).toBe('Uygulanacak değeri girin.')
    type('5')
    expect(document.querySelector('#variant-bulk-edit-error')).toBeNull()
  })
})
