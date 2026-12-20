import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { bootLayoutKey, bootLookKey, bootReadsKey, bootSessionKey, dropBootLook, finishRecording, forgetSessionHint, hasSessionHint, lastPageLayout, noteRead, recordReadsFor, rememberBootLook, rememberPageLayout, takeEarlyResponse, touchSessionHint, watchPageLayout } from './boot'

// node:fs and node:crypto without @types/node, as bottom-nav.test.tsx does.
const builtin = (name: string) => (globalThis as unknown as { process: { getBuiltinModule(name: string): unknown } }).process.getBuiltinModule(name)
const fs = builtin('node:fs') as { readFileSync(path: URL, encoding: 'utf8'): string }
const crypto = builtin('node:crypto') as { createHash(name: string): { update(text: string, encoding: 'utf8'): { digest(encoding: 'base64'): string } } }
const read = (path: string) => fs.readFileSync(new URL(path, import.meta.url), 'utf8')
const indexHtml = read('../../index.html')
const bootScript = /<script>([\s\S]*?)<\/script>/.exec(indexHtml)?.[1] ?? ''

type Boot = { at: number; me?: Promise<Response>; reads: Record<string, Promise<Response>>; vars: string[] }
const boot = () => (window as unknown as { __rvBoot?: Boot }).__rvBoot
const runBootScript = () => { new Function(bootScript)() }

beforeEach(() => { localStorage.clear(); delete (window as { __rvBoot?: unknown }).__rvBoot; document.documentElement.removeAttribute('style') })
afterEach(() => { vi.restoreAllMocks(); vi.unstubAllGlobals(); finishRecording() })

describe('the boot script in index.html', () => {
  it('is allowed by the Content-Security-Policy of both Caddyfiles, by its sha256', () => {
    expect(bootScript.length).toBeGreaterThan(100)
    const hash = `'sha256-${crypto.createHash('sha256').update(bootScript, 'utf8').digest('base64')}'`
    for (const file of ['../../../../deploy/caddy/Caddyfile', '../../../../deploy/caddy/Caddyfile.production']) {
      const scriptSources = /script-src ([^;]*);/.exec(read(file))?.[1]
      expect(scriptSources, file).toBe(`'self' ${hash}`)
    }
    // The only inline script: another one would need its own hash.
    expect(indexHtml.match(/<script>/g)).toHaveLength(1)
  })

  it('puts the saved theme on the page and asks for nothing without a session', () => {
    const fetch = vi.fn()
    vi.stubGlobal('fetch', fetch)
    localStorage.setItem('ravencia.visualTheme', 'light')
    runBootScript()
    expect(document.documentElement.dataset.theme).toBe('light')
    expect(boot()).toBeUndefined()
    expect(fetch).not.toHaveBeenCalled()
  })

  it('asks for the sign-in check and the last reads of this address while a session may still live', () => {
    const fetch = vi.fn(() => Promise.resolve(new Response('{}')))
    vi.stubGlobal('fetch', fetch)
    touchSessionHint()
    localStorage.setItem(bootReadsKey, JSON.stringify({ [location.pathname + location.search]: ['/api/v1/orders?limit=50', 'https://elsewhere.example/x'], '/other': ['/api/v1/products'] }))
    rememberBootLook('dark', { '--rv-color-bg': '#000001', '--rv-font-scale': '1.08', 'color': 'red' })
    runBootScript()
    expect(fetch.mock.calls.map(call => (call as unknown[])[0])).toEqual(['/api/v1/auth/me', '/api/v1/orders?limit=50'])
    expect(document.documentElement.style.getPropertyValue('--rv-color-bg')).toBe('#000001')
    expect(document.documentElement.style.getPropertyValue('color')).toBe('')
    // A look saved under the other theme is not put on this one.
    localStorage.setItem('ravencia.visualTheme', 'light')
    document.documentElement.removeAttribute('style')
    runBootScript()
    expect(document.documentElement.style.getPropertyValue('--rv-color-bg')).toBe('')
  })

  it('takes a session hint older than the session can live as none', () => {
    const now = Date.now()
    localStorage.setItem(bootSessionKey, String(now - 31 * 60_000))
    localStorage.setItem('ravencia.rememberMe', '0')
    expect(hasSessionHint(now)).toBe(false)
    localStorage.removeItem('ravencia.rememberMe')
    expect(hasSessionHint(now)).toBe(true)
    localStorage.setItem(bootSessionKey, String(now - 6 * 24 * 60 * 60_000))
    expect(hasSessionHint(now)).toBe(true)
    localStorage.setItem(bootSessionKey, String(now - 8 * 24 * 60 * 60_000))
    expect(hasSessionHint(now)).toBe(false)
  })
})

describe('early answers', () => {
  it('are taken once, only when they succeeded, and the session forgotten drops them', async () => {
    vi.stubGlobal('fetch', vi.fn((url: string) => Promise.resolve(new Response('{}', { status: url.includes('fail') ? 401 : 200 }))))
    touchSessionHint()
    localStorage.setItem(bootReadsKey, JSON.stringify({ [location.pathname + location.search]: ['/api/v1/a', '/api/v1/fail', '/api/v1/b'] }))
    rememberBootLook('dark', { '--rv-color-bg': '#000001' })
    runBootScript()
    expect((await takeEarlyResponse('/api/v1/a'))?.status).toBe(200)
    expect(takeEarlyResponse('/api/v1/a')).toBeNull()
    expect(await takeEarlyResponse('/api/v1/fail')).toBeNull()
    expect((await takeEarlyResponse('/api/v1/auth/me'))?.status).toBe(200)
    forgetSessionHint()
    expect(takeEarlyResponse('/api/v1/b')).toBeNull()
    expect(localStorage.getItem(bootSessionKey)).toBeNull()
    // A workspace held behind Oturum Doldu keeps its colours; only the sign-in screen drops them.
    expect(document.documentElement.style.getPropertyValue('--rv-color-bg')).toBe('#000001')
    dropBootLook()
    expect(document.documentElement.style.getPropertyValue('--rv-color-bg')).toBe('')
  })

  it('give way to an abort of the request that waits for one', async () => {
    let answer: (response: Response) => void = () => undefined
    vi.stubGlobal('fetch', vi.fn(() => new Promise<Response>(resolve => { answer = resolve })))
    touchSessionHint()
    localStorage.setItem(bootReadsKey, JSON.stringify({ [location.pathname + location.search]: ['/api/v1/slow'] }))
    runBootScript()
    const controller = new AbortController()
    const waiting = takeEarlyResponse('/api/v1/slow', controller.signal)
    controller.abort()
    await expect(waiting).rejects.toBeTruthy()
    answer(new Response('{}'))
  })
})

describe('the reads an address makes as it opens', () => {
  it('are kept for its next load, without what the person typed, sign-in reads or pictures', () => {
    recordReadsFor('/orders')
    for (const url of ['/api/v1/orders?limit=50', '/api/v1/orders?limit=50', '/api/v1/auth/me', '/api/v1/auth/csrf', '/api/v1/auth/invitations', '/api/v1/orders?search=ay%C5%9Fe', '/api/v1/orders/product-image?barcode=1', '/api/v1/orders/summary']) noteRead(url)
    finishRecording()
    expect(JSON.parse(localStorage.getItem(bootReadsKey)!)).toEqual({ '/orders': ['/api/v1/orders?limit=50', '/api/v1/auth/invitations', '/api/v1/orders/summary'] })
    // An address that carries a search is not kept at all.
    recordReadsFor('/orders?search=ay%C5%9Fe')
    noteRead('/api/v1/orders/facets')
    finishRecording()
    expect(Object.keys(JSON.parse(localStorage.getItem(bootReadsKey)!))).toEqual(['/orders'])
  })

  it('stop being kept 2.5 s after the address opened', () => {
    const now = Date.now()
    recordReadsFor('/products', now)
    noteRead('/api/v1/products?limit=50', now + 100)
    noteRead('/api/v1/late', now + 2600)
    finishRecording()
    expect(JSON.parse(localStorage.getItem(bootReadsKey)!)).toEqual({ '/products': ['/api/v1/products?limit=50'] })
  })

  it('names every boot key under the rv-boot- prefix cleared at sign-out', () => {
    for (const key of [bootSessionKey, bootLookKey, bootReadsKey, bootLayoutKey]) expect(key.startsWith('rv-boot-')).toBe(true)
  })
})

describe('the layout an address showed last', () => {
  // A content area at the top of the page: 20 px padding, blocks of the given [top, height] boxes.
  function contentWith(boxes: Array<[number, number]>, extra: (content: HTMLElement) => void = () => undefined) {
    const content = document.createElement('section')
    content.style.paddingTop = '20px'
    vi.spyOn(content, 'getBoundingClientRect').mockReturnValue({ top: 0, bottom: 2000, left: 0, right: 1000, width: 1000, height: 2000, x: 0, y: 0, toJSON: () => ({}) } as DOMRect)
    for (const [top, height] of boxes) {
      const block = document.createElement('div')
      vi.spyOn(block, 'getBoundingClientRect').mockReturnValue({ top, bottom: top + height, left: 0, right: 1000, width: 1000, height, x: 0, y: top, toJSON: () => ({}) } as DOMRect)
      content.appendChild(block)
    }
    extra(content)
    document.body.appendChild(content)
    return content
  }
  afterEach(() => { document.body.innerHTML = '' })

  it('keeps each block as the space above it and its height, for this window width and menu state only', () => {
    const content = contentWith([[20, 52], [88, 191.96], [296, 160], [472, 9000]], element => {
      // A live region of one pixel and a floating layer take no room in the page and are not kept.
      const live = document.createElement('div')
      vi.spyOn(live, 'getBoundingClientRect').mockReturnValue({ top: 20, bottom: 21, left: 0, right: 1, width: 1, height: 1, x: 0, y: 20, toJSON: () => ({}) } as DOMRect)
      element.insertBefore(live, element.firstChild)
      const floating = document.createElement('div')
      floating.style.position = 'fixed'
      vi.spyOn(floating, 'getBoundingClientRect').mockReturnValue({ top: 0, bottom: 300, left: 0, right: 300, width: 300, height: 300, x: 0, y: 0, toJSON: () => ({}) } as DOMRect)
      element.appendChild(floating)
    })
    rememberPageLayout('/orders', content, true, 1440)
    // Sizes to a tenth of a pixel; a block taller than 4000 px (a long list) is drawn 4000 px tall.
    expect(lastPageLayout('/orders', true, 1440)).toEqual([[0, 52], [16, 192], [16, 160], [16, 4000]])
    expect(lastPageLayout('/orders', true, 1280)).toBeNull()
    expect(lastPageLayout('/orders', false, 1440)).toBeNull()
    expect(lastPageLayout('/products', true, 1440)).toBeNull()
  })

  it('is not kept while a block still plays its entry, nor for an address that carries a search', () => {
    rememberPageLayout('/orders', contentWith([[20, 52]], element => element.firstElementChild!.classList.add('rv-reveal')), true, 1440)
    rememberPageLayout('/orders?search=ay%C5%9Fe', contentWith([[20, 52]]), true, 1440)
    expect(localStorage.getItem(bootLayoutKey)).toBeNull()
  })

  it('is kept 0.4 s after the blocks last changed size, once none of them plays its entry, never as the page is left', () => {
    vi.useFakeTimers()
    try {
      const resized: Array<() => void> = []
      vi.stubGlobal('ResizeObserver', class { constructor(callback: () => void) { resized.push(callback) } observe() {} disconnect() {} })
      const main = document.createElement('main')
      const content = contentWith([[20, 52], [88, 192]])
      content.classList.add('content')
      content.firstElementChild!.classList.add('rv-reveal')
      main.appendChild(content)
      document.body.appendChild(main)
      const address = location.pathname + location.search
      const stop = watchPageLayout(main, () => true)
      vi.advanceTimersByTime(400)
      expect(lastPageLayout(address, true)).toBeNull()
      content.firstElementChild!.classList.remove('rv-reveal')
      vi.advanceTimersByTime(400)
      expect(lastPageLayout(address, true)).toEqual([[0, 52], [16, 192]])
      // Leaving the page measures nothing: the reload is not held up.
      localStorage.removeItem(bootLayoutKey)
      window.dispatchEvent(new Event('pagehide'))
      expect(localStorage.getItem(bootLayoutKey)).toBeNull()
      resized[0]()
      vi.advanceTimersByTime(399)
      expect(localStorage.getItem(bootLayoutKey)).toBeNull()
      vi.advanceTimersByTime(1)
      expect(lastPageLayout(address, true)).toEqual([[0, 52], [16, 192]])
      stop()
      localStorage.removeItem(bootLayoutKey)
      resized[0]()
      vi.advanceTimersByTime(1000)
      expect(localStorage.getItem(bootLayoutKey)).toBeNull()
    } finally { vi.useRealTimers() }
  })

  it('takes nothing from a stored value that is not a list of sizes', () => {
    localStorage.setItem(bootLayoutKey, JSON.stringify({ '/orders': { width: 1440, pinned: true, blocks: [['x', 1], [-4, 10], [0, 1e9]] } }))
    expect(lastPageLayout('/orders', true, 1440)).toBeNull()
    localStorage.setItem(bootLayoutKey, JSON.stringify({ '/orders': { width: 1440, pinned: true, blocks: [[0, 52], [16]] } }))
    expect(lastPageLayout('/orders', true, 1440)).toBeNull()
    for (const text of ['{', 'null', '[]']) {
      localStorage.setItem(bootLayoutKey, text)
      expect(lastPageLayout('/orders', true, 1440)).toBeNull()
    }
  })
})
