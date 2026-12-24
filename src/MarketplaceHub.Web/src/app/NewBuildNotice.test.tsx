import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { ToastStackProvider } from '../shared/components/ToastStack'
import { useUnsavedChangesGuard } from '../shared/draft-edits'
import { newBuildCheckEveryMs } from '../shared/new-build'
import { onOpenReleaseNotes } from '../shared/release-notes-seen'
import { NewBuildNotice } from './NewBuildNotice'

let running = 'OLD11111'
let notes: unknown = []
let notesFail = false
let known = ['2026-12-17-eski']
const note = (id: string, ...lines: string[]) => ({ id, date: id.slice(0, 10), lines })
let host: HTMLDivElement
let root: Root
const reload = vi.fn()

function Page({ dirty }: { dirty: boolean }) { useUnsavedChangesGuard(dirty); return <input aria-label="alan" /> }
const draw = (dirty = false, own: string | null = '/assets/index-OLD11111.js') => act(async () => { root.render(<ToastStackProvider><NewBuildNotice own={own} reload={reload} known={known} /><Page dirty={dirty} /></ToastStackProvider>) })
const pass = () => act(async () => { await vi.advanceTimersByTimeAsync(newBuildCheckEveryMs) })
const notice = () => host.querySelector<HTMLElement>('.app-toast-stack .rv-build-card')
const noteLines = () => [...(notice()?.querySelectorAll('li') ?? [])].map(item => item.textContent)
const button = (text: string) => [...document.body.querySelectorAll<HTMLButtonElement>('button')].find(item => item.textContent === text)
const click = (target: HTMLElement) => act(async () => { target.click() })

beforeEach(async () => {
  vi.useFakeTimers()
  running = 'OLD11111'
  notes = []
  notesFail = false
  known = ['2026-12-17-eski']
  reload.mockClear()
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    if (url === '/release-notes.json') {
      if (notesFail) throw new TypeError('Failed to fetch')
      return new Response(JSON.stringify(notes), { headers: { 'content-type': 'application/json' } })
    }
    return new Response(`<script type="module" src="/assets/index-${running}.js"></script>`, { headers: { 'content-type': 'text/html' } })
  }))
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
  it('stands once in the toast column (drawn as a pill at the bottom centre) after a release, stays, and takes neither focus nor the bell\'s history', async () => {
    await draw()
    const field = host.querySelector('input')!
    field.focus()
    await pass()
    expect(notice()).toBeNull()
    running = 'NEW22222'
    await pass()
    expect(notice()!.textContent).toBe('Yeni Sürüm HazırSonraYenile')
    expect(notice()!.getAttribute('role')).toBe('status')
    expect(document.activeElement).toBe(field)
    running = 'NEW33333'
    await pass()
    await pass()
    expect(host.querySelectorAll('.rv-build-card')).toHaveLength(1)
    expect(reload).not.toHaveBeenCalled()
    expect(JSON.stringify({ ...localStorage })).not.toContain('Yeni Sürüm')
  })

  it('Sonra hides it for that version; only a newer one brings it back', async () => {
    await draw()
    running = 'NEW22222'
    await pass()
    await click(button('Sonra')!)
    expect(notice()).toBeNull()
    await pass()
    expect(notice()).toBeNull()
    running = 'NEW33333'
    await pass()
    expect(notice()).not.toBeNull()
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

  it('lists under Bu sürümde only the notes this build did not know, newest first', async () => {
    notes = [note('2026-12-18-yeni', 'Yeni satır bir', 'Yeni satır iki'), note('2026-12-17-eski', 'Bilinen satır'), { id: 'bozuk' }]
    await draw()
    running = 'NEW22222'
    await pass()
    expect(fetch).toHaveBeenCalledWith('/release-notes.json', expect.objectContaining({ cache: 'no-store' }))
    expect(notice()!.querySelector('.rv-build-label')!.textContent).toBe('Bu sürümde')
    expect(noteLines()).toEqual(['Yeni satır bir', 'Yeni satır iki'])
    expect(notice()!.textContent).not.toContain('·')
    expect(button('+0 Değişiklik Daha')).toBeUndefined()
  })

  it('shows four lines and opens the rest in place with +N Değişiklik Daha', async () => {
    notes = [note('2026-12-19-c', 'Satır 1', 'Satır 2', 'Satır 3'), note('2026-12-18-b', 'Satır 4', 'Satır 5'), note('2026-12-18-a', 'Satır 6')]
    await draw()
    running = 'NEW22222'
    await pass()
    expect(noteLines()).toEqual(['Satır 1', 'Satır 2', 'Satır 3', 'Satır 4'])
    await click(button('+2 Değişiklik Daha')!)
    expect(noteLines()).toEqual(['Satır 1', 'Satır 2', 'Satır 3', 'Satır 4', 'Satır 5', 'Satır 6'])
    expect(button('+2 Değişiklik Daha')).toBeUndefined()
    expect(notice()!.getAttribute('role')).toBe('status')
  })

  it('on a phone shows two lines before +N Değişiklik Daha', async () => {
    const wide = window.matchMedia
    window.matchMedia = (query: string) => ({ ...wide(query), matches: query === '(max-width: 760px)' || wide(query).matches })
    try {
      notes = [note('2026-12-19-c', 'Satır 1', 'Satır 2', 'Satır 3'), note('2026-12-18-b', 'Satır 4')]
      await draw()
      running = 'NEW22222'
      await pass()
      expect(noteLines()).toEqual(['Satır 1', 'Satır 2'])
      await click(button('+2 Değişiklik Daha')!)
      expect(noteLines()).toEqual(['Satır 1', 'Satır 2', 'Satır 3', 'Satır 4'])
    } finally {
      window.matchMedia = wide
    }
  })

  it('without readable notes (a failed fetch, a broken list, an empty list) shows the card without the list, never an error', async () => {
    notesFail = true
    await draw()
    running = 'NEW22222'
    await pass()
    expect(notice()!.textContent).toBe('Yeni Sürüm HazırSonraYenile')
    expect(notice()!.querySelector('.rv-build-notes')).toBeNull()
    notesFail = false
    notes = { not: 'a list' }
    running = 'NEW33333'
    await pass()
    expect(notice()!.querySelector('.rv-build-notes')).toBeNull()
    notes = []
    running = 'NEW44444'
    await pass()
    expect(notice()!.querySelector('.rv-build-notes')).toBeNull()
  })

  it('a build that brings no new note shows the newest notes of the list under Son Değişiklikler', async () => {
    notes = [note('2026-12-17-eski', 'Bilinen satır')]
    await draw()
    running = 'NEW22222'
    await pass()
    expect(notice()!.querySelector('.rv-build-label')!.textContent).toBe('Son Değişiklikler')
    expect(noteLines()).toEqual(['Bilinen satır'])
  })

  it('Son Değişiklikler takes the notes of the newest date, at most four notes, and keeps the +N logic', async () => {
    notes = [
      note('2026-12-17-e', 'E satırı'),
      note('2026-12-18-d', 'D1', 'D2'),
      note('2026-12-18-c', 'C1', 'C2', 'C3'),
      note('2026-12-18-b', 'B1'),
      note('2026-12-18-a', 'A1'),
      note('2026-12-18-0', 'Z1'),
    ]
    known = (notes as { id: string }[]).map(item => item.id)
    await draw()
    running = 'NEW22222'
    await pass()
    expect(notice()!.querySelector('.rv-build-label')!.textContent).toBe('Son Değişiklikler')
    expect(noteLines()).toEqual(['D1', 'D2', 'C1', 'C2'])
    await click(button('+3 Değişiklik Daha')!)
    expect(noteLines()).toEqual(['D1', 'D2', 'C1', 'C2', 'C3', 'B1', 'A1'])
  })

  it('new notes win over the fallback: the label stays Bu sürümde and the known notes are not listed', async () => {
    notes = [note('2026-12-18-yeni', 'Yeni satır'), note('2026-12-17-eski', 'Bilinen satır')]
    await draw()
    running = 'NEW22222'
    await pass()
    expect(notice()!.querySelector('.rv-build-label')!.textContent).toBe('Bu sürümde')
    expect(noteLines()).toEqual(['Yeni satır'])
  })

  it('Sonra also hides the notes until a newer build, which brings its own', async () => {
    notes = [note('2026-12-18-yeni', 'İlk sürüm satırı')]
    await draw()
    running = 'NEW22222'
    await pass()
    await click(button('Sonra')!)
    expect(notice()).toBeNull()
    notes = [note('2026-12-19-daha', 'İkinci sürüm satırı'), note('2026-12-18-yeni', 'İlk sürüm satırı')]
    running = 'NEW33333'
    await pass()
    expect(noteLines()).toEqual(['İkinci sürüm satırı', 'İlk sürüm satırı'])
  })

  it('is off without a built entry file (the development server)', async () => {
    await draw(false, null)
    running = 'NEW22222'
    await pass()
    expect(fetch).not.toHaveBeenCalled()
    expect(notice()).toBeNull()
  })

  it('Tüm Sürüm Notları under the notes asks for the window with every release', async () => {
    const asked = vi.fn()
    const stop = onOpenReleaseNotes(asked)
    notes = [note('2026-12-18-yeni', 'Yeni satır')]
    await draw()
    running = 'NEW22222'
    await pass()
    await click(button('Tüm Sürüm Notları')!)
    stop()
    expect(asked).toHaveBeenCalledTimes(1)
    expect(reload).not.toHaveBeenCalled()
  })
})
