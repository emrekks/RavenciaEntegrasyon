import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { bootReadPaths, bootReadsVersion, isBootRead } from './boot-reads'
import { bootLayoutKey, bootLookKey, bootReadsKey, bootSessionKey, dropBootLook, dropReadsOfOthers, finishRecording, forgetSessionHint, hasSessionHint, landingPath, lastPageLayout, noteRead, recordReadsFor, rememberBootLook, rememberPageLayout, takeEarlyResponse, touchSessionHint, watchPageLayout } from './boot'
import { setStorageScope } from './storage-scope'

// node:fs and node:crypto without @types/node, as bottom-nav.test.tsx does.
const builtin = (name: string) => (globalThis as unknown as { process: { getBuiltinModule(name: string): unknown } }).process.getBuiltinModule(name)
const fs = builtin('node:fs') as { readFileSync(path: URL, encoding: 'utf8'): string }
const crypto = builtin('node:crypto') as { createHash(name: string): { update(text: string, encoding: 'utf8'): { digest(encoding: 'base64'): string } } }
const read = (path: string) => fs.readFileSync(new URL(path, import.meta.url), 'utf8')
const indexHtml = read('../../index.html')
const bootScript = /<script>([\s\S]*?)<\/script>/.exec(indexHtml)?.[1] ?? ''

type Boot = { at: number; me?: Promise<Response>; reads: Record<string, Promise<Response | null>>; vars: string[] }
const boot = () => (window as unknown as { __rvBoot?: Boot }).__rvBoot
const runBootScript = () => { new Function(bootScript)() }
const here = () => location.pathname + location.search
// The reads kept for this address, as boot.ts writes them (under the list's version) unless another version is given.
const keepReads = (reads: Record<string, string[]>, version = bootReadsVersion()) => localStorage.setItem(bootReadsKey, JSON.stringify({ v: version, reads }))
const settle = () => new Promise(resolve => setTimeout(resolve, 0))
// index.html's meta tag with the list's version, before the script (the script reads it from the page).
const metaVersion = /<meta name="rv-boot-reads" content="([^"]*)"/.exec(indexHtml)?.[1]

beforeEach(() => {
  localStorage.clear()
  delete (window as { __rvBoot?: unknown }).__rvBoot
  document.documentElement.removeAttribute('style')
  document.head.querySelector('meta[name=rv-boot-reads]')?.remove()
  const meta = document.createElement('meta')
  meta.name = 'rv-boot-reads'
  meta.content = metaVersion ?? ''
  document.head.append(meta)
})
afterEach(() => { vi.restoreAllMocks(); vi.unstubAllGlobals(); finishRecording(); setStorageScope(null, null); window.history.replaceState(null, '', '/') })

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

  it('carries the version of the list of boot reads in its meta tag, ahead of the script', () => {
    expect(metaVersion, 'index.html <meta name="rv-boot-reads" content> must be ' + bootReadsVersion()).toBe(bootReadsVersion())
    expect(indexHtml.indexOf('name="rv-boot-reads"')).toBeLessThan(indexHtml.indexOf('<script>'))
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

  it('asks for the sign-in check at once and the last reads of this address once it answered 200', async () => {
    let signIn: (response: Response) => void = () => undefined
    const fetch = vi.fn((url: string) => url === '/api/v1/auth/me' ? new Promise<Response>(resolve => { signIn = resolve }) : Promise.resolve(new Response('{}')))
    vi.stubGlobal('fetch', fetch)
    touchSessionHint()
    keepReads({ [here()]: ['/api/v1/orders?limit=50', 'https://elsewhere.example/x'], '/other': ['/api/v1/products'] })
    rememberBootLook('dark', { '--rv-color-bg': '#000001', '--rv-font-scale': '1.08', 'color': 'red' })
    runBootScript()
    expect(fetch.mock.calls.map(call => call[0])).toEqual(['/api/v1/auth/me'])
    expect(document.documentElement.style.getPropertyValue('--rv-color-bg')).toBe('#000001')
    expect(document.documentElement.style.getPropertyValue('color')).toBe('')
    signIn(new Response('{}'))
    await settle()
    expect(fetch.mock.calls.map(call => call[0])).toEqual(['/api/v1/auth/me', '/api/v1/orders?limit=50'])
    // A look saved under the other theme is not put on this one.
    localStorage.setItem('ravencia.visualTheme', 'light')
    document.documentElement.removeAttribute('style')
    runBootScript()
    expect(document.documentElement.style.getPropertyValue('--rv-color-bg')).toBe('')
  })

  it('sends no read when the session already ended (the check answered 401 or failed): one refused request, no burst', async () => {
    const signIns = [() => Promise.resolve(new Response('{}', { status: 401 })), () => Promise.reject(new TypeError('Failed to fetch'))]
    for (const signIn of signIns) {
      delete (window as { __rvBoot?: unknown }).__rvBoot
      const fetch = vi.fn((url: string) => url === '/api/v1/auth/me' ? signIn() : Promise.resolve(new Response('{}')))
      vi.stubGlobal('fetch', fetch)
      touchSessionHint()
      keepReads({ [here()]: ['/api/v1/orders?limit=50', '/api/v1/orders/summary', '/api/v1/connections?limit=200'] })
      runBootScript()
      await settle()
      expect(fetch.mock.calls.map(call => call[0])).toEqual(['/api/v1/auth/me'])
      expect(await takeEarlyResponse('/api/v1/orders?limit=50')).toBeNull()
      // The panel takes the check's 401 as its own answer (one refusal per load, as without the boot script); a failed
      // check is asked again.
      const check = await takeEarlyResponse('/api/v1/auth/me')
      expect(check?.status ?? null).toBe(signIn === signIns[0] ? 401 : null)
    }
  })

  it('sends nothing kept under another list of boot reads', async () => {
    const fetch = vi.fn(() => Promise.resolve(new Response('{}')))
    vi.stubGlobal('fetch', fetch)
    touchSessionHint()
    keepReads({ [here()]: ['/api/v1/orders?limit=50'] }, 'older')
    runBootScript()
    await settle()
    expect(fetch.mock.calls.map(call => (call as unknown[])[0])).toEqual(['/api/v1/auth/me'])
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

describe('the list of boot reads', () => {
  it('holds fixed API paths only, without the sign-in check, the reads that write or call a marketplace, or an id', () => {
    expect(bootReadPaths.length).toBeGreaterThan(10)
    for (const path of bootReadPaths) expect(path).toMatch(/^\/api\/v1\/[a-z0-9/-]+$/)
    for (const path of ['/api/v1/auth/me', '/api/v1/auth/csrf', '/api/v1/dashboard/bootstrap', '/api/v1/jobs/attention', '/api/v1/orders/product-image', '/api/v1/connections/c-ty/instant-notifications'])
      expect(isBootRead(path + '?x=1'), path).toBe(false)
    expect(isBootRead('/api/v1/orders?limit=50&sort=DATE_DESC')).toBe(true)
  })
})

describe('early answers', () => {
  it('are taken once, only when they succeeded, and the session forgotten drops them', async () => {
    vi.stubGlobal('fetch', vi.fn((url: string) => Promise.resolve(new Response('{}', { status: url.includes('facets') ? 500 : 200 }))))
    touchSessionHint()
    keepReads({ [here()]: ['/api/v1/orders', '/api/v1/orders/facets', '/api/v1/orders/summary'] })
    rememberBootLook('dark', { '--rv-color-bg': '#000001' })
    runBootScript()
    expect((await takeEarlyResponse('/api/v1/orders'))?.status).toBe(200)
    expect(takeEarlyResponse('/api/v1/orders')).toBeNull()
    expect(await takeEarlyResponse('/api/v1/orders/facets')).toBeNull()
    expect((await takeEarlyResponse('/api/v1/auth/me'))?.status).toBe(200)
    forgetSessionHint()
    expect(takeEarlyResponse('/api/v1/orders/summary')).toBeNull()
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
    keepReads({ [here()]: ['/api/v1/orders'] })
    runBootScript()
    const controller = new AbortController()
    const waiting = takeEarlyResponse('/api/v1/orders', controller.signal)
    controller.abort()
    await expect(waiting).rejects.toBeTruthy()
    answer(new Response('{}'))
  })
})

describe('the reads an address makes as it opens', () => {
  const kept = () => JSON.parse(localStorage.getItem(bootReadsKey)!) as { v: string; reads: Record<string, string[]> }

  it('are kept for its next load when listed in boot-reads.ts, without what the person typed', () => {
    recordReadsFor('/orders')
    for (const url of ['/api/v1/orders?limit=50', '/api/v1/orders?limit=50', '/api/v1/auth/me', '/api/v1/auth/csrf', '/api/v1/auth/invitations', '/api/v1/orders?search=ay%C5%9Fe',
      '/api/v1/orders/product-image?barcode=1', '/api/v1/jobs/attention', '/api/v1/dashboard/bootstrap', '/api/v1/connections/c-ty/instant-notifications', '/api/v1/orders/summary']) noteRead(url)
    finishRecording()
    expect(kept()).toEqual({ v: bootReadsVersion(), owner: 'anonymous', reads: { '/orders': ['/api/v1/orders?limit=50', '/api/v1/auth/invitations', '/api/v1/orders/summary'] } })
    // An address that carries a search is not kept at all.
    recordReadsFor('/orders?search=ay%C5%9Fe')
    noteRead('/api/v1/orders/facets')
    finishRecording()
    expect(Object.keys(kept().reads)).toEqual(['/orders'])
  })

  it('drop what was kept under another list of boot reads', () => {
    keepReads({ '/products': ['/api/v1/products?limit=20'] }, 'older')
    recordReadsFor('/orders')
    noteRead('/api/v1/orders?limit=50')
    finishRecording()
    expect(kept()).toEqual({ v: bootReadsVersion(), owner: 'anonymous', reads: { '/orders': ['/api/v1/orders?limit=50'] } })
  })

  it('stop being kept 2.5 s after the address opened', () => {
    const now = Date.now()
    recordReadsFor('/products', now)
    noteRead('/api/v1/products?limit=50', now + 100)
    noteRead('/api/v1/products/summary', now + 2600)
    finishRecording()
    expect(kept().reads).toEqual({ '/products': ['/api/v1/products?limit=50'] })
  })

  it('names every boot key under the rv-boot- prefix cleared at sign-out', () => {
    for (const key of [bootSessionKey, bootLookKey, bootReadsKey, bootLayoutKey]) expect(key.startsWith('rv-boot-')).toBe(true)
  })
})

// The iPhone app always starts at "/", which gives way to the landing page.
describe('a start at "/"', () => {
  const start = async (path: string) => {
    window.history.replaceState(null, '', path)
    delete (window as { __rvBoot?: unknown }).__rvBoot
    const fetch = vi.fn((url: string) => { void url; return Promise.resolve(new Response('{}')) })
    vi.stubGlobal('fetch', fetch)
    touchSessionHint()
    runBootScript()
    await settle()
    return fetch.mock.calls.map(call => call[0]).filter(url => url !== '/api/v1/auth/me')
  }
  const open = (path: string, ...urls: string[]) => { recordReadsFor(path); urls.forEach(url => noteRead(url)); finishRecording() }

  it('asks ahead for what the landing page read, and other addresses for their own reads', async () => {
    open(landingPath, '/api/v1/dashboard/performance?dateFrom=a', '/api/v1/products/summary')
    open('/orders', '/api/v1/orders?limit=50')
    expect(await start('/')).toEqual(['/api/v1/dashboard/performance?dateFrom=a', '/api/v1/products/summary'])
    expect(await start(landingPath)).toEqual(['/api/v1/dashboard/performance?dateFrom=a', '/api/v1/products/summary'])
    expect(await start('/orders')).toEqual(['/api/v1/orders?limit=50'])
  })

  it('keeps the shell reads sent before the address became the landing page', async () => {
    recordReadsFor('/')
    noteRead('/api/v1/auth/invitations')
    recordReadsFor(landingPath)
    noteRead('/api/v1/products/summary')
    finishRecording()
    for (const path of ['/', landingPath]) expect(await start(path)).toEqual(['/api/v1/auth/invitations', '/api/v1/products/summary'])
  })

  it('never asks for what another person or workspace recorded', async () => {
    setStorageScope('t1', 'ayse')
    open(landingPath, '/api/v1/products/summary')
    dropReadsOfOthers()
    expect(await start('/')).toEqual(['/api/v1/products/summary'])
    for (const [tenant, user] of [['t1', 'mehmet'], ['t2', 'ayse']]) {
      setStorageScope('t1', 'ayse')
      open(landingPath, '/api/v1/products/summary')
      setStorageScope(tenant, user)
      dropReadsOfOthers()
      expect(await start('/')).toEqual([])
    }
    // Nor does a recording of the new person carry the old one's other addresses along.
    setStorageScope('t1', 'ayse')
    open('/orders', '/api/v1/orders?limit=50')
    setStorageScope('t1', 'mehmet')
    open('/products', '/api/v1/products?limit=20')
    expect(await start('/orders')).toEqual([])
  })

  it('drops a recording still running for another person, and records the new one from the start', async () => {
    setStorageScope('t1', 'ayse')
    recordReadsFor(landingPath)
    noteRead('/api/v1/products/summary')
    // The shell's order (App.tsx) when another person's workspace opens on the same page within the 2.5 s.
    setStorageScope('t1', 'mehmet')
    dropReadsOfOthers()
    recordReadsFor(landingPath)
    noteRead('/api/v1/auth/invitations')
    finishRecording()
    expect(await start(landingPath)).toEqual(['/api/v1/auth/invitations'])
    // Leaving for another page ends no old recording over the new person's list either.
    setStorageScope('t1', 'ayse')
    dropReadsOfOthers()
    recordReadsFor('/orders')
    noteRead('/api/v1/orders?limit=50')
    setStorageScope('t1', 'mehmet')
    dropReadsOfOthers()
    recordReadsFor(landingPath)
    expect(localStorage.getItem(bootReadsKey)).toBeNull()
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
