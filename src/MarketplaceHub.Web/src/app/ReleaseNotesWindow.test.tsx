import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { act } from 'react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { releaseNoteCategories } from '../../scripts/release-notes.mjs'
import { queryKeys } from '../shared/api/query-keys'
import { ToastStackProvider } from '../shared/components/ToastStack'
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
const built = { owner: ['2026-12-23', '2026-12-22'], everyone: ['2026-12-23'] }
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
const row = (title: string) => [...dialog()!.querySelectorAll<HTMLButtonElement>('.rn-note h4 > button')].find(element => element.textContent?.includes(title))!
/** Opens the named filter; its rows are what the menu offers. */
const menu = async (name: string) => {
  await press(dialog()!.querySelector<HTMLButtonElement>(`button[aria-label^="${name}:"]`)!)
  return [...document.querySelectorAll<HTMLButtonElement>('[role="option"]')]
}
const choose = async (name: string, text: string) => press((await menu(name)).find(element => element.textContent?.includes(text))!)
async function type(text: string) {
  const field = dialog()!.querySelector<HTMLInputElement>('input[type="search"]')!
  await act(async () => { Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(field, text); field.dispatchEvent(new Event('input', { bubbles: true })) })
}
const draw = (load?: () => Promise<unknown>, me: object = { hostWorkspace: true }, days = built) => {
  const client = new QueryClient()
  client.setQueryData(queryKeys.me(), me)
  return render(<QueryClientProvider client={client}><ToastStackProvider><ReleaseNotesButton built={days} /><ReleaseNotesHost load={load} built={days} /></ToastStackProvider></QueryClientProvider>)
}
const open = async () => { draw(); await press(trigger()); await settle() }

describe('the Sürüm Notları window', () => {
  it('lists every release, newest first, with its date, its count and the dot of the ones not opened', async () => {
    await open()
    expect(fetch).toHaveBeenCalledWith('/owner/release-notes.json', expect.objectContaining({ cache: 'no-store', credentials: 'same-origin' }))
    expect(texts('.rn-release-day b')).toEqual(['24 Aralık 2026', '23 Aralık 2026', '22 Aralık 2026'])
    expect(texts('.rn-release-facts')[0]).toContain('2 değişiklik')
    expect(release('24 Aralık').getAttribute('aria-current')).toBe('true')
    expect(dialog()!.textContent).not.toContain('·')
  })

  it('shows the newest release by category in the fixed order, each note a closed row with its kind, title and short line', async () => {
    await open()
    expect([...dialog()!.querySelectorAll('.rn-category')].map(section => section.getAttribute('aria-label'))).toEqual(['Faturalar', 'Genel'])
    expect(texts('.rn-day')).toEqual(['24 Aralık 20262 değişiklik'])
    expect(row('Sürüm Penceresi').querySelector('.rn-kind')!.textContent).toBe('Yeni')
    expect(row('Sürüm Penceresi').querySelector('em')!.textContent).toBe('Sürüm Penceresi özeti')
    expect(row('Sürüm Penceresi').getAttribute('aria-expanded')).toBe('false')
    expect(texts('.rn-note-text')).toEqual([])
    expect(categoryOrder).toEqual(releaseNoteCategories)
  })

  it('shows the time beside a note that has one and nothing beside one that has none', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify([{ ...history[0], time: '00:56', at: '2026-12-25T00:56+03:00' }, history[1]]))))
    await open()
    const time = row('Sürüm Penceresi').querySelector('time')!
    // The note is of the 24th and went live on the 25th: the row says the clock alone, the whole moment is on the element.
    expect(time.textContent).toBe('00:56')
    expect(time.getAttribute('datetime')).toBe('2026-12-25T00:56+03:00')
    expect(time.getAttribute('title')).toBe('25 Aralık 00:56')
    expect(row('Yurt Dışı Fatura').querySelector('time')).toBeNull()
  })

  it('a pressed row opens its details in place and closes again; several stay open at once', async () => {
    await open()
    await press(row('Sürüm Penceresi'))
    await press(row('Yurt Dışı Fatura'))
    expect(texts('.rn-note-text')).toHaveLength(2)
    const card = row('Sürüm Penceresi').closest('.rn-note')!
    expect(row('Sürüm Penceresi').getAttribute('aria-expanded')).toBe('true')
    expect(document.getElementById(row('Sürüm Penceresi').getAttribute('aria-controls')!)).toBe(card.querySelector('.rn-note-text'))
    expect([...card.querySelectorAll('p')].map(element => element.textContent)).toEqual(['Paragraf bir.', 'Paragraf iki.'])
    expect([...card.querySelectorAll('ul')].map(list => [...list.children].map(item => item.textContent))).toEqual([['Madde bir', 'Madde iki']])
    await press(row('Sürüm Penceresi'))
    expect(row('Sürüm Penceresi').getAttribute('aria-expanded')).toBe('false')
    expect(texts('.rn-note-text')).toEqual(['Ülke doğru yazılır.'])
  })

  it('a pressed release shows its notes', async () => {
    await open()
    await press(release('22 Aralık'))
    expect(texts('.rn-title')).toEqual(['Eski Faturayı Kullan'])
  })

  it('does not repeat the title of a note titled with its own first line', async () => {
    const plain = { ...history[0]!, title: 'Tek satır.', lines: ['Tek satır.'] }
    const longer = { ...history[1]!, title: 'İlk satır.', lines: ['İlk satır.', 'İkinci satır.'] }
    vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify([plain, longer]))))
    await open()
    expect(row('Tek satır.').querySelector('em')).toBeNull()
    expect(row('İlk satır.').querySelector('em')!.textContent).toBe('İkinci satır.')
  })

  it('a title cut in its row stands whole in the opened part, seen but not read out twice; one that fits is not repeated', async () => {
    const width = vi.spyOn(HTMLElement.prototype, 'scrollWidth', 'get').mockImplementation(function (this: HTMLElement) { return this.textContent === 'Yurt Dışı Fatura' ? 300 : 0 })
    try {
      await open()
      await press(row('Yurt Dışı Fatura'))
      await press(row('Sürüm Penceresi'))
      expect(texts('.rn-full-title')).toEqual(['Yurt Dışı Fatura'])
      expect(dialog()!.querySelector('.rn-full-title')!.getAttribute('aria-hidden')).toBe('true')
      expect(row('Yurt Dışı Fatura').querySelector('.rn-title')!.textContent).toBe('Yurt Dışı Fatura')
    } finally { width.mockRestore() }
  })

  it('a search opens the rows that match only in their details, and clearing it brings back the rows as they were', async () => {
    const expanded = () => texts('.rn-note h4 > button[aria-expanded="true"] .rn-title')
    await open()
    await press(row('Yurt Dışı Fatura'))
    await type('madde iki')
    expect(expanded()).toEqual(['Sürüm Penceresi'])
    await press(row('Sürüm Penceresi'))
    expect(expanded()).toEqual([])
    await type('madde')
    expect(expanded()).toEqual(['Sürüm Penceresi'])
    await type('sürüm penceresi')
    expect(texts('.rn-title')).toEqual(['Sürüm Penceresi'])
    expect(expanded()).toEqual([])
    await type('')
    expect(expanded()).toEqual(['Yurt Dışı Fatura'])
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
    expect(texts('.rn-title')).toEqual(['Kargo Süzgeci'])
    await type('ulke dogru')
    expect(texts('.rn-title')).toEqual(['Yurt Dışı Fatura'])
  })

  it('narrows to a category over every release, and says so when nothing matches', async () => {
    await open()
    expect((await menu('Kategori')).map(option => option.textContent)).toEqual(['Tüm Kategoriler (4)', 'Siparişler (1)', 'Faturalar (2)', 'Genel (1)'])
    await press([...document.querySelectorAll<HTMLButtonElement>('[role="option"]')][2]!)
    expect(dialog()!.querySelector('button[aria-label="Kategori: Faturalar (2)"]')).not.toBeNull()
    expect(dialog()!.querySelector('[aria-pressed]')).toBeNull()
    expect(texts('.rn-release-day b')).toEqual(['24 Aralık 2026', '22 Aralık 2026'])
    expect(texts('.rn-title')).toEqual(['Yurt Dışı Fatura'])
    await type('böyle bir şey yok')
    expect(dialog()!.textContent).toContain('Değişiklik Bulunamadı')
    await press(button('Temizle'))
    expect(texts('.rn-release-day b')).toHaveLength(3)
  })

  it('narrows to a kind over every release, and the two filters count what the other leaves', async () => {
    await open()
    expect((await menu('Tür')).map(option => option.textContent)).toEqual(['Tüm Türler (4)', 'Yeni (2)', 'İyileştirme (1)', 'Düzeltme (1)'])
    await press([...document.querySelectorAll<HTMLButtonElement>('[role="option"]')][1]!)
    expect(texts('.rn-release-day b')).toEqual(['24 Aralık 2026', '22 Aralık 2026'])
    expect(texts('.rn-title')).toEqual(['Sürüm Penceresi'])
    expect((await menu('Kategori')).map(option => option.textContent)).toEqual(['Tüm Kategoriler (2)', 'Faturalar (1)', 'Genel (1)'])
  })

  it('on a phone offers the releases as a menu beside the search', async () => {
    phone = true
    await open()
    expect(dialog()!.querySelector('.rn-releases')).toBeNull()
    await choose('Sürüm', '22 Aralık')
    expect(texts('.rn-title')).toEqual(['Eski Faturayı Kullan'])
    expect(dialog()!.querySelector('button[aria-label="Kategori: Tüm Kategoriler (4)"]')).not.toBeNull()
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

describe('another workspace than the installation\'s own', () => {
  const firm = (workspaceOpenedAt: string) => ({ hostWorkspace: false, workspaceOpenedAt })
  const everyone = { owner: ['2026-12-24', '2026-12-23', '2026-12-22'], everyone: ['2026-12-24', '2026-12-23', '2026-12-22'] }

  it('reads the notes for everyone, without its session, and only those from after the day it was opened', async () => {
    // 22 Dec 21:30 UTC is already the 23rd in Istanbul: that day's release was there when the workspace opened.
    draw(undefined, firm('2026-12-22T21:30:00Z'), everyone)
    expect(badge()).toBe('1')
    await press(trigger())
    await settle()
    expect(fetch).toHaveBeenCalledExactlyOnceWith('/release-notes.json', expect.objectContaining({ credentials: 'omit' }))
    expect(texts('.rn-release-day b')).toEqual(['24 Aralık 2026'])
    expect(dialog()!.textContent).not.toContain('Kargo Süzgeci')
  })

  it('counts by the notes for everyone alone: one written for the owner is no news to it', () => {
    localStorage.setItem('rv-release-notes-seen@anonymous', JSON.stringify({ '2026-12-20': 1 }))
    draw(undefined, firm('2026-12-20T08:00:00Z'))
    expect(badge()).toBe('1')
    cleanup()
    draw()
    expect(badge()).toBe('2')
  })

  it('a workspace opened today has nothing new, and the window says so', async () => {
    draw(undefined, firm('2026-12-24T08:00:00Z'), everyone)
    expect(badge()).toBeNull()
    await press(trigger())
    await settle()
    expect(dialog()!.querySelectorAll('.rn-note')).toHaveLength(0)
    expect(dialog()!.textContent).not.toContain('Sürüm Notları Okunamadı')
  })

  it('one whose opening day is not known has nothing new', () => {
    draw(undefined, { hostWorkspace: false }, everyone)
    expect(badge()).toBeNull()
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
