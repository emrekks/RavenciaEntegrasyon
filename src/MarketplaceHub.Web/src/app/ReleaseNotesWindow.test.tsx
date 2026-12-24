import { act } from 'react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { releaseNoteCategories } from '../../scripts/release-notes.mjs'
import { ToastStackProvider } from '../shared/components/ToastStack'
import { openReleaseNotes } from '../shared/release-notes-seen'
import { cleanup, render } from '../test/render'
import { listenForPreloadErrors } from '../shared/lazy-page'
import { loadReleaseNotesWindow, ReleaseNotesButton, ReleaseNotesHost } from './ReleaseNotesButton'
import { categoryOrder, type ReleaseHistoryNote } from './ReleaseNotesWindow'

// A deploy replaced this page's build: a failed download may reload the page.
vi.mock('../shared/new-build', async original => ({ ...await original<typeof import('../shared/new-build')>(), ownBuildEntry: '/assets/index-OLD.js', readServerEntry: () => Promise.resolve('/assets/index-NEW.js') }))

// node:fs without @types/node, as bottom-nav.test.tsx does.
const nodeFs = (globalThis as unknown as { process: { getBuiltinModule(name: string): unknown } }).process.getBuiltinModule('node:fs') as { readFileSync(path: URL, encoding: 'utf8'): string }
const read = (path: string) => nodeFs.readFileSync(new URL(path, import.meta.url), 'utf8')

const note = (id: string, category: string, kind: string, title: string, ...details: string[]): ReleaseHistoryNote => ({ id, date: id.slice(0, 10), category, kind, title, lines: [`${title} özeti`], details })
const history = [
  note('2026-12-24-b', 'Genel', 'Yeni', 'Sürüm Penceresi', 'Paragraf bir.', '- Madde bir', '- Madde iki', 'Paragraf iki.'),
  note('2026-12-24-a', 'Faturalar', 'Düzeltme', 'Yurt Dışı Fatura', 'Ülke doğru yazılır.'),
  note('2026-12-23-a', 'Siparişler', 'İyileştirme', 'Kargo Süzgeci', 'PTT tek seçenekte toplanır.'),
  note('2026-12-22-a', 'Faturalar', 'Yeni', 'Eski Faturayı Kullan', 'Fark gösterilir.'),
]
const known = ['2026-12-23-a', '2026-12-22-a']
let failing = false
let phone = false
const originalMatchMedia = window.matchMedia

beforeEach(() => {
  failing = false
  phone = false
  localStorage.clear()
  window.matchMedia = (query: string) => ({ ...originalMatchMedia(query), matches: query === '(max-width: 760px)' ? phone : query.includes('reduced-motion: reduce') })
  vi.stubGlobal('fetch', vi.fn(async () => failing ? new Response('', { status: 503 }) : new Response(JSON.stringify([...history, { id: 'bozuk' }]))))
})
afterEach(() => { cleanup(); window.matchMedia = originalMatchMedia; vi.unstubAllGlobals() })

const settle = () => act(async () => { await new Promise(resolve => setTimeout(resolve, 60)) })
const dialog = () => document.querySelector<HTMLElement>('[role="dialog"][aria-label="Sürüm Notları"]')
const trigger = () => document.querySelector<HTMLButtonElement>('button[aria-label="Sürüm Notları"]')!
const badge = () => trigger().querySelector('.rv-topbar-notification-count')?.textContent ?? null
const texts = (selector: string) => [...dialog()!.querySelectorAll(selector)].map(element => element.textContent)
const press = async (target: HTMLElement) => { await act(async () => { target.focus(); target.click() }); await settle() }
const button = (text: string) => [...dialog()!.querySelectorAll<HTMLButtonElement>('button')].find(element => element.textContent?.startsWith(text))!
const release = (day: string) => [...dialog()!.querySelectorAll<HTMLButtonElement>('.rn-releases button')].find(element => element.textContent?.includes(day))!
async function type(text: string) {
  const field = dialog()!.querySelector<HTMLInputElement>('input[type="search"]')!
  await act(async () => { Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(field, text); field.dispatchEvent(new Event('input', { bubbles: true })) })
}
const draw = (load?: () => Promise<unknown>) => render(<ToastStackProvider><ReleaseNotesButton known={known} /><ReleaseNotesHost load={load} known={known} /></ToastStackProvider>)
const open = async () => { draw(); await press(trigger()); await settle() }

describe('the Sürüm Notları window', () => {
  it('lists every release, newest first, with its date, its count and the dot of the ones not opened', async () => {
    await open()
    expect(fetch).toHaveBeenCalledWith('/release-notes-all.json', expect.objectContaining({ cache: 'no-store' }))
    expect(texts('.rn-release-day b')).toEqual(['24 Aralık 2026', '23 Aralık 2026', '22 Aralık 2026'])
    expect(texts('.rn-release-facts')[0]).toContain('2 değişiklik')
    expect(release('24 Aralık').getAttribute('aria-current')).toBe('true')
    expect(dialog()!.textContent).not.toContain('·')
  })

  it('shows the newest release by category in the fixed order, each note with its kind, title and details', async () => {
    await open()
    expect([...dialog()!.querySelectorAll('.rn-category')].map(section => section.getAttribute('aria-label'))).toEqual(['Faturalar', 'Genel'])
    const card = [...dialog()!.querySelectorAll('.rn-note')].find(element => element.textContent?.includes('Sürüm Penceresi'))!
    expect(card.querySelector('.rn-kind')!.textContent).toBe('Yeni')
    expect([...card.querySelectorAll('p')].map(element => element.textContent)).toEqual(['Paragraf bir.', 'Paragraf iki.'])
    expect([...card.querySelectorAll('ul')].map(list => [...list.children].map(item => item.textContent))).toEqual([['Madde bir', 'Madde iki']])
    expect(categoryOrder).toEqual(releaseNoteCategories)
  })

  it('a pressed release shows its notes', async () => {
    await open()
    await press(release('22 Aralık'))
    expect(texts('.rn-note h4')).toEqual(['Eski Faturayı Kullan'])
  })

  it('marks the release of the build this page runs', async () => {
    await open()
    expect(release('23 Aralık').textContent).toContain('Yüklü Sürüm')
    expect(texts('.rn-release-facts em')).toHaveLength(1)
  })

  it('searches titles and details of every release without Turkish letter differences, and opens the first match', async () => {
    await open()
    await type('ptt TOPLANIR')
    expect(texts('.rn-release-day b')).toEqual(['23 Aralık 2026'])
    expect(texts('.rn-note h4')).toEqual(['Kargo Süzgeci'])
    await type('ulke dogru')
    expect(texts('.rn-note h4')).toEqual(['Yurt Dışı Fatura'])
  })

  it('narrows to a category over every release, and says so when nothing matches', async () => {
    await open()
    await press(button('Faturalar'))
    expect(button('Faturalar').getAttribute('aria-pressed')).toBe('true')
    expect(texts('.rn-release-day b')).toEqual(['24 Aralık 2026', '22 Aralık 2026'])
    expect(texts('.rn-note h4')).toEqual(['Yurt Dışı Fatura'])
    await type('böyle bir şey yok')
    expect(dialog()!.textContent).toContain('Değişiklik Bulunamadı')
    await press(button('Temizle'))
    expect(texts('.rn-release-day b')).toHaveLength(3)
  })

  it('on a phone offers the releases and the categories as two menus', async () => {
    phone = true
    await open()
    expect(dialog()!.querySelector('.rn-releases')).toBeNull()
    await press(dialog()!.querySelector<HTMLButtonElement>('button[aria-label^="Sürüm:"]')!)
    const option = [...document.querySelectorAll<HTMLButtonElement>('[role="option"]')].find(element => element.textContent?.includes('22 Aralık'))!
    await press(option)
    expect(texts('.rn-note h4')).toEqual(['Eski Faturayı Kullan'])
    expect(dialog()!.querySelector('button[aria-label="Kategori: Tüm Kategoriler"]')).not.toBeNull()
  })

  it('says when the notes could not be read, and reads them again', async () => {
    failing = true
    await open()
    expect(dialog()!.textContent).toContain('Sürüm Notları Okunamadı')
    failing = false
    await press(button('Tekrar Dene'))
    expect(texts('.rn-release-day b')).toHaveLength(3)
  })
})

describe('the Sürüm Notları button', () => {
  it('counts the releases not opened yet; opening the window clears what it shows', async () => {
    draw()
    expect(badge()).toBe('1')
    await press(trigger())
    await settle()
    expect(badge()).toBeNull()
    cleanup()
    draw()
    expect(badge()).toBeNull()
  })

  it('keeps the releases that were not looked at, also when a search brings one up, until they are opened or all marked', async () => {
    localStorage.setItem('rv-release-notes-seen@anonymous', JSON.stringify({ '2026-12-21': 1 }))
    draw()
    expect(badge()).toBe('2')
    await press(trigger())
    await settle()
    expect(dialog()!.querySelectorAll('.rn-dot')).toHaveLength(2)
    await type('kargo')
    await type('')
    expect(dialog()!.querySelectorAll('.rn-dot')).toHaveLength(2)
    await press(release('23 Aralık'))
    expect(badge()).toBe('1')
    localStorage.setItem('rv-release-notes-seen@anonymous', JSON.stringify({ '2026-12-21': 1 }))
    await press(release('22 Aralık'))
    await press(button('Tümünü Görüldü Yap'))
    expect(badge()).toBeNull()
  })

  it('Esc and the cross close the window, and the focus goes back to the button', async () => {
    await open()
    expect(dialog()!.contains(document.activeElement)).toBe(true)
    await act(async () => { document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true })) })
    await settle()
    expect(dialog()).toBeNull()
    expect(document.activeElement).toBe(trigger())
    await press(trigger())
    await press(dialog()!.querySelector<HTMLButtonElement>('button[aria-label="Pencereyi Kapat"]')!)
    expect(dialog()).toBeNull()
  })

  it('opens from the new-build card too', async () => {
    draw()
    await act(async () => { openReleaseNotes() })
    await settle()
    expect(dialog()).not.toBeNull()
  })

  it('says so when the window\'s code is gone from the server (an older open tab), without a reload', async () => {
    draw(() => Promise.reject(new TypeError('Failed to fetch dynamically imported module')))
    await press(trigger())
    expect(dialog()).toBeNull()
    expect(document.body.textContent).toContain('Sürüm Notları Açılamadı')
  })

  it('its failed download never reloads the page, though the build announces it; another chunk\'s still does', async () => {
    // What Vite's preload does with a failed import(): the event first, then the rejection unless a listener prevented it.
    const failedDownload = async () => {
      await Promise.resolve()
      const event = Object.assign(new Event('vite:preloadError', { cancelable: true }), { payload: new TypeError('Importing a module script failed.') })
      window.dispatchEvent(event)
      if (!event.defaultPrevented) throw event.payload
      return undefined as never
    }
    const reloads = () => sessionStorage.getItem('rv-reloaded-for-new-build') !== null
    sessionStorage.clear()
    const stop = listenForPreloadErrors()
    try {
      draw(() => loadReleaseNotesWindow(failedDownload))
      await press(trigger())
      expect(document.body.textContent).toContain('Sürüm Notları Açılamadı')
      expect(reloads()).toBe(false)
      // Another chunk's failure reaches whoever asked for it, so it can be tried again, and the new build is loaded.
      await expect(failedDownload()).rejects.toThrow('Importing a module script failed.')
      await settle()
      expect(reloads()).toBe(true)
    } finally { stop(); sessionStorage.clear() }
  })

  it('stays out of the first load: nothing is read before a press, and only a dynamic import names the window', () => {
    draw()
    expect(fetch).not.toHaveBeenCalled()
    for (const file of ['./App.tsx', './ReleaseNotesButton.tsx', './NewBuildNotice.tsx']) expect(read(file), file).not.toMatch(/^import .*ReleaseNotesWindow'/m)
    expect(read('./ReleaseNotesButton.tsx')).toContain("import('./ReleaseNotesWindow')")
  })
})
