// @vitest-environment jsdom
import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { useEditorState } from './use-editor-state'
import type { EditorProps } from './editor-types'

;(globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true
let container: HTMLDivElement
let root: Root
beforeEach(() => { container = document.createElement('div'); document.body.appendChild(container) })
afterEach(() => { act(() => root.unmount()); container.remove() })

// Owner, 17 Dec 2026: Barkodları Otomatik Oluştur is ticked from the start on a new product. A saved card, a copy and the
// publish popup keep the codes they have, so they start unticked. The codes themselves wait for a model code.
type State = ReturnType<typeof useEditorState>
let state: State
function Probe({ props }: { props: Partial<EditorProps> }) {
  state = useEditorState({ location: { pathname: '/products/new', search: '', hash: '', state: null, key: 'default' }, editProductId: undefined, publishOnly: false, routeState: null, duplicateProductId: undefined, ...props } as EditorProps)
  return null
}
async function mount(props: Partial<EditorProps> = {}) {
  root = createRoot(container)
  await act(async () => { root.render(<QueryClientProvider client={new QueryClient()}><MemoryRouter><Probe props={props} /></MemoryRouter></QueryClientProvider>) })
  return state
}

describe('Barkodları Otomatik Oluştur default', () => {
  it('is ticked on a new product, and unticking it sticks', async () => {
    await mount()
    expect(state.automaticBarcodeSelected).toBe(true)
    await act(async () => { state.setAutomaticBarcodeGeneration(false) })
    expect(state.automaticBarcodeSelected).toBe(false)
  })

  it('makes codes only once a model code is typed: until then the card behaves as without the tick', async () => {
    await mount()
    expect(state.automaticBarcodeGeneration).toBe(false)
    await act(async () => { state.updateField('modelCode', 'MZ070') })
    expect(state.automaticBarcodeGeneration).toBe(true)
  })

  it('is not ticked on a saved card, a copy or the publish popup', async () => {
    await mount({ editProductId: 'p1' })
    expect(state.automaticBarcodeSelected).toBe(false)
    act(() => root.unmount())
    await mount({ duplicateProductId: 'p2' })
    expect(state.automaticBarcodeSelected).toBe(false)
    act(() => root.unmount())
    await mount({ publishOnly: true })
    expect(state.automaticBarcodeSelected).toBe(false)
  })
})
