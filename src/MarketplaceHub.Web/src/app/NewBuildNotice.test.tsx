import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { ToastStackProvider } from '../shared/components/ToastStack'
import { useUnsavedChangesGuard } from '../shared/draft-edits'
import { newBuildCheckEveryMs } from '../shared/new-build'
import { NewBuildNotice } from './NewBuildNotice'

let running = 'OLD11111'
let host: HTMLDivElement
let root: Root
const reload = vi.fn()

function Page({ dirty }: { dirty: boolean }) { useUnsavedChangesGuard(dirty); return <input aria-label="alan" /> }
const draw = (dirty = false, own: string | null = '/assets/index-OLD11111.js') => act(async () => { root.render(<ToastStackProvider><NewBuildNotice own={own} reload={reload} /><Page dirty={dirty} /></ToastStackProvider>) })
const pass = () => act(async () => { await vi.advanceTimersByTimeAsync(newBuildCheckEveryMs) })
const notice = () => host.querySelector<HTMLElement>('.app-toast-stack .rv-build-card')
const button = (text: string) => [...document.body.querySelectorAll<HTMLButtonElement>('button')].find(item => item.textContent === text)
const click = (target: HTMLElement) => act(async () => { target.click() })

beforeEach(async () => {
  vi.useFakeTimers()
  running = 'OLD11111'
  reload.mockClear()
  vi.stubGlobal('fetch', vi.fn(async () => new Response(`<script type="module" src="/assets/index-${running}.js"></script>`, { headers: { 'content-type': 'text/html' } })))
  host = document.createElement('div')
  document.body.append(host)
  root = createRoot(host)
})
afterEach(async () => {
  await act(async () => root.unmount())
  host.remove()
  vi.unstubAllGlobals()
  vi.useRealTimers()
})

describe('the new version notice', () => {
  it('stands once in the toast column (drawn as a thin line at the bottom centre) after a release, stays, and takes neither focus nor the bell\'s history', async () => {
    await draw()
    const field = host.querySelector('input')!
    field.focus()
    await pass()
    expect(notice()).toBeNull()
    running = 'NEW22222'
    await pass()
    expect(notice()!.textContent).toBe('Yeni Sürüm HazırYenile')
    expect([...notice()!.querySelectorAll('button')].map(item => item.textContent)).toEqual(['Yenile'])
    expect(notice()!.querySelector('ul')).toBeNull()
    expect(notice()!.getAttribute('role')).toBe('status')
    expect(document.activeElement).toBe(field)
    running = 'NEW33333'
    await pass()
    await pass()
    expect(host.querySelectorAll('.rv-build-card')).toHaveLength(1)
    // Only the shell is read: what a build brings is in the Sürüm Notları window.
    expect(vi.mocked(fetch).mock.calls.every(([url]) => url === '/')).toBe(true)
    expect(reload).not.toHaveBeenCalled()
    expect(JSON.stringify({ ...localStorage })).not.toContain('Yeni Sürüm')
  })

  it('goes away when the server runs this page\'s build again', async () => {
    await draw()
    running = 'NEW22222'
    await pass()
    expect(notice()).not.toBeNull()
    running = 'OLD11111'
    await pass()
    expect(notice()).toBeNull()
  })

  it('Yenile reloads at once when nothing is unsaved', async () => {
    await draw()
    running = 'NEW22222'
    await pass()
    await click(button('Yenile')!)
    expect(reload).toHaveBeenCalledTimes(1)
    expect(document.querySelector('[role="dialog"], [role="alertdialog"]')).toBeNull()
  })

  it('with unsaved work Yenile asks once in the panel\'s own window; going on is not asked again by the browser', async () => {
    await draw(true)
    running = 'NEW22222'
    await pass()
    await click(button('Yenile')!)
    expect(reload).not.toHaveBeenCalled()
    expect(document.body.textContent).toContain('Sayfayı yenilerseniz bu değişiklikler kaybolur')
    await click(button('Sayfada Kal')!)
    expect(button('Sayfada Kal')).toBeUndefined()
    const unload = () => { const event = new Event('beforeunload', { cancelable: true }); window.dispatchEvent(event); return event.defaultPrevented }
    // Staying leaves the browser's own question in force for a closed tab.
    expect(unload()).toBe(true)
    await click(button('Yenile')!)
    let asked: boolean | null = null
    reload.mockImplementationOnce(() => { asked = unload() })
    await click(button('Değişiklikleri Bırak')!)
    expect(reload).toHaveBeenCalledTimes(1)
    expect(asked).toBe(false)
  })

  it('keeps the room it measured while a window hides it', async () => {
    let height = 48
    let resized = () => {}
    vi.stubGlobal('ResizeObserver', class { constructor(callback: () => void) { resized = callback } observe() {} disconnect() {} })
    const size = vi.spyOn(HTMLElement.prototype, 'getBoundingClientRect').mockImplementation(() => new DOMRect(0, 0, 254, height))
    try {
      await draw()
      running = 'NEW22222'
      await pass()
      const room = () => document.documentElement.style.getPropertyValue('--rv-new-build-space')
      expect(room()).toBe('48px')
      height = 0
      resized()
      expect(room()).toBe('48px')
    } finally { size.mockRestore() }
  })

  it('is off without a built entry file (the development server)', async () => {
    await draw(false, null)
    running = 'NEW22222'
    await pass()
    expect(fetch).not.toHaveBeenCalled()
    expect(notice()).toBeNull()
  })

})
