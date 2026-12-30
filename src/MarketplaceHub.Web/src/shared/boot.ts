import { readStoredItem, removeStoredItem, writeStoredItem } from './local-storage'
import { bootReadsVersion, isBootRead } from './boot-reads'
import { currentStorageScope } from './storage-scope'
import { inSupportView } from './support-view'

// The first load (F5, a new tab): index.html runs a small script before the first paint (its text is hashed in the
// Content-Security-Policy of both Caddyfiles; boot-script.test.ts keeps the three in step). It
//   - puts the saved light or dark theme on <html> and, while this browser holds a session, the colours and font that
//     session's panel showed last (bootLookKey), so the first paint already has them;
//   - for that session, asks for /auth/me at once and, only once it answered 200, for the reads this address made the last
//     time it opened (bootReadsKey), while the scripts still load, instead of after them and after the panel's own sign-in
//     check (20 Dec 2026: Siparişler's own reads started ~240 ms after the shell on a fast machine, ~1.2 s after the page
//     was asked for on a slow one). A session the server already ended costs one refused request, never a burst of them.
//     Only paths of shared/boot-reads.ts (plain database reads, checked by BootReadAllowlistTests) are ever kept, under that
//     list's version: reads kept under another list are not sent (index.html's meta tag rv-boot-reads carries it).
// The answers wait in window.__rvBoot; the panel's own request for the same address takes one (takeEarlyResponse) within
// 15 s, once. A browser that holds no session (no hint, or one older than a session lives) asks for nothing, so a
// signed-out visit sends no request that would only be refused.
export const bootSessionKey = 'rv-boot-session'
export const bootLookKey = 'rv-boot-look'
export const bootReadsKey = 'rv-boot-reads'

// A session ends after 30 idle minutes, or 7 idle days with "Beni Hatırla" (the sign-in screen's choice, kept on this
// device; SessionLifetime.Idle and RememberedIdle on the server). The hint is the last time the person used the panel, so a
// load after that has nothing to ask for ahead: its reads would only be refused.
const idleSessionMs = 30 * 60_000
const rememberedSessionMs = 7 * 24 * 60 * 60_000
const earlyAnswerMs = 15_000

// A read is null when the sign-in check did not answer 200 (it was not sent) or the read itself failed.
// owner: whose reads were asked for, named to the server too (X-Screen-Account), so a session swapped meanwhile answers none of them.
type BootState = { at: number; owner?: string | null; me?: Promise<Response>; reads: Record<string, Promise<Response | null> | undefined>; vars?: string[] }
const bootState = () => (typeof window === 'undefined' ? undefined : (window as { __rvBoot?: BootState }).__rvBoot)

/** True while this browser holds a session that may still be valid: the boot script asked for its answers. */
export function hasSessionHint(now = Date.now()) {
  const at = Number(readStoredItem(bootSessionKey)) || 0
  const lifetime = readStoredItem('ravencia.rememberMe') === '0' ? idleSessionMs : rememberedSessionMs
  return at > 0 && now - at <= lifetime
}

let touchedAt = 0
/** The session answered as signed in: the next load may ask for its answers at once. Written at most once a minute. */
export function touchSessionHint(now = Date.now()) {
  if (now - touchedAt < 60_000 && readStoredItem(bootSessionKey)) return
  touchedAt = now
  writeStoredItem(bootSessionKey, String(now))
}

/** The session is gone (signed out, refused): the next load asks for nothing before the sign-in check answers. */
export function forgetSessionHint() {
  touchedAt = 0
  removeStoredItem(bootSessionKey)
  const state = bootState()
  if (!state) return
  state.me = undefined
  state.reads = {}
}

/** The sign-in screen opens instead of the workspace: it does not keep the colours the boot script put on for that session. */
export function dropBootLook() {
  const state = bootState()
  state?.vars?.forEach(name => document.documentElement.style.removeProperty(name))
  if (state) state.vars = []
}

/** The theme, colours and font the panel shows now (CSS variables on <html>), for the next load's first paint. */
export function rememberBootLook(theme: string, variables: Record<string, string>) {
  // A firm's panel looked at (support view) is not this person's own look.
  if (inSupportView()) return
  const text = JSON.stringify({ theme, vars: variables })
  if (readStoredItem(bootLookKey) !== text) writeStoredItem(bootLookKey, text)
}

/**
 * The boot script's answer for this GET, once and within 15 s of the load; null when there is none (or it failed, was
 * refused or came back with an error: the request is then sent as usual). The sign-in check's 401 is taken as it is: the
 * session is gone, and asking again would only add a second refusal. An abort of the caller stops the wait.
 */
export function takeEarlyResponse(url: string, signal?: AbortSignal | null): Promise<Response | null> | null {
  const state = bootState()
  if (!state) return null
  const isMe = url === '/api/v1/auth/me'
  // The browser changed hands between the reads and the sign-in check (another tab entered or left a firm's panel): they are not this screen's.
  if (!isMe && state.owner && state.owner !== currentStorageScope()) return null
  const early = isMe ? state.me : state.reads[url]
  if (!early) return null
  if (isMe) state.me = undefined
  else delete state.reads[url]
  if (Date.now() - state.at > earlyAnswerMs) return null
  const answer = (early as Promise<Response | null>).then(response => response && (response.ok || (isMe && response.status === 401)) ? response : null, () => null)
  if (!signal) return answer
  return new Promise((resolve, reject) => {
    const abort = () => reject(signal.reason ?? new DOMException('The operation was aborted.', 'AbortError'))
    if (signal.aborted) { abort(); return }
    signal.addEventListener('abort', abort, { once: true })
    void answer.then(response => { signal.removeEventListener('abort', abort); resolve(response) })
  })
}

// Reads that carry what the person typed or one record they picked are not kept for the next load either.
const personalQuery = /[?&](?:search|q|query|barcode|orderNumber|packageNumber)=[^&]/i
const keptRead = (url: string) => isBootRead(url) && !personalQuery.test(url)
const recordWindowMs = 2500

/**
 * The page "/" and every unknown address give way to (App.tsx's last route). The iPhone app always starts at "/": what the
 * landing page read as it opened is kept for a start at "/" too, since the boot script looks up the exact address.
 */
export const landingPath = '/dashboard'
const startPath = '/'
const openedAddress = (address: string) => address === startPath || address.startsWith('/?') ? landingPath : address
const maxReadsPerAddress = 24
const maxAddresses = 12

/** A map kept as JSON in localStorage; empty when it is missing or not an object (a store edited or cut short). */
function readStoredMap<T>(key: string): Record<string, T> {
  try {
    const map: unknown = JSON.parse(readStoredItem(key) ?? '{}')
    return map && typeof map === 'object' && !Array.isArray(map) ? map as Record<string, T> : {}
  } catch { return {} }
}

let recording: { address: string; owner: string | null; until: number; urls: string[] } | null = null
let recordTimer: ReturnType<typeof setTimeout> | null = null

/**
 * An address opened: the GETs of the next 2.5 s are what its next load asks for at once. A start at "/" records for the landing
 * page and goes on when the address becomes that page, so the shell's reads sent before the change are kept as well.
 */
export function recordReadsFor(opened: string, now = Date.now()) {
  const address = openedAddress(opened)
  if (recording?.address === address && now <= recording.until) return
  finishRecording()
  // Nothing is asked ahead for a firm's panel looked at (support view): the next load may be his own.
  if (personalQuery.test(address) || inSupportView()) return
  recording = { address, owner: currentStorageScope(), until: now + recordWindowMs, urls: [] }
  recordTimer = setTimeout(finishRecording, recordWindowMs)
}

/** Every GET the panel sends (client.ts): kept while an address records. */
export function noteRead(url: string, now = Date.now()) {
  if (!recording || now > recording.until || !keptRead(url)) return
  if (recording.urls.length < maxReadsPerAddress && !recording.urls.includes(url)) recording.urls.push(url)
}

export function finishRecording() {
  if (recordTimer !== null) { clearTimeout(recordTimer); recordTimer = null }
  const done = recording
  recording = null
  if (!done || !done.urls.length) return
  // The reads kept under another list of boot reads are dropped, not carried over.
  const stored = readStoredMap<unknown>(bootReadsKey)
  // The owner is the person it was recorded for: the reads are theirs even when another one is signed in as it ends.
  const owner = done.owner
  const reads = stored.v === bootReadsVersion() && stored.owner === owner && stored.reads && typeof stored.reads === 'object' && !Array.isArray(stored.reads) ? stored.reads as Record<string, string[]> : {}
  for (const address of done.address === landingPath ? [startPath, landingPath] : [done.address]) {
    delete reads[address]
    reads[address] = done.urls
  }
  const addresses = Object.keys(reads)
  for (const old of addresses.slice(0, Math.max(0, addresses.length - maxAddresses))) delete reads[old]
  writeStoredItem(bootReadsKey, JSON.stringify({ v: bootReadsVersion(), owner, reads }))
}

/**
 * The workspace opened for this person and tenant: reads another one's panel kept, or is still recording, are dropped, so no
 * later load asks for them.
 * (Signing out clears them already; a session that ran out followed by another person's sign-in did not.)
 */
export function dropReadsOfOthers() {
  if (recording && recording.owner !== currentStorageScope()) {
    recording = null
    if (recordTimer !== null) { clearTimeout(recordTimer); recordTimer = null }
  }
  const stored = readStoredMap<unknown>(bootReadsKey)
  if (stored.reads && stored.owner !== currentStorageScope()) removeStoredItem(bootReadsKey)
}

// The skeleton a load draws while the sign-in check or the page's code is on the way (app/PageSkeleton.tsx) takes the size
// of the page this address showed last in this window: each block of the content area (its children) as the space above it
// and its height, for this window width and menu state, kept a moment after the blocks last changed size (watchPageLayout).
// The blocks then stand where the page's own blocks come in (20 Dec 2026, "kayma olmasın"); without a kept layout the
// skeleton draws its fixed desktop heights (page-skeleton.css). Nothing is measured as the page is left: work in pagehide
// holds the reload up (measured 20 Dec: ~180 ms on a 4x slowed CPU, the new page's own scripts waited for it).
export const bootLayoutKey = 'rv-boot-layout'
export type KeptBlock = [space: number, height: number]
type KeptLayout = { width: number; pinned: boolean; blocks: KeptBlock[] }
const maxKeptBlocks = 12
const maxBlockHeight = 4000
/** The menu column's state the shell opens with (App.tsx Shell): the content area is narrower beside a pinned menu. */
export const sidebarPinnedSetting = () => readStoredItem('ravencia.sidebarPinned') !== 'false'
const tenth = (value: number) => Math.round(value * 10) / 10

/** The blocks of a content area as the skeleton draws them; none while one of them still plays its entry (usePageEntryReveal's moving box). */
export function measurePageBlocks(content: Element): KeptBlock[] {
  if (content.querySelector('.rv-reveal')) return []
  const style = getComputedStyle(content)
  let edge = content.getBoundingClientRect().top + (parseFloat(style.borderTopWidth) || 0) + (parseFloat(style.paddingTop) || 0)
  const blocks: KeptBlock[] = []
  for (const child of Array.from(content.children)) {
    const box = child.getBoundingClientRect()
    const position = getComputedStyle(child).position
    if (box.height < 2 || position === 'absolute' || position === 'fixed') continue
    blocks.push([tenth(Math.max(0, box.top - edge)), tenth(Math.min(box.height, maxBlockHeight))])
    edge = box.bottom
    if (blocks.length === maxKeptBlocks) break
  }
  return blocks
}

/** The blocks of the page on screen are what the next load of `address` draws first, in a window this wide. */
export function rememberPageLayout(address: string, content: Element | null | undefined, pinned: boolean, width = window.innerWidth) {
  if (!content || personalQuery.test(address)) return
  const blocks = measurePageBlocks(content)
  if (!blocks.length) return
  const layouts = readStoredMap<KeptLayout>(bootLayoutKey)
  const layout: KeptLayout = { width, pinned, blocks }
  if (JSON.stringify(layouts[address]) === JSON.stringify(layout)) return
  delete layouts[address]
  layouts[address] = layout
  const addresses = Object.keys(layouts)
  for (const old of addresses.slice(0, Math.max(0, addresses.length - maxAddresses))) delete layouts[old]
  writeStoredItem(bootLayoutKey, JSON.stringify(layouts))
}

/** The blocks `address` showed last in a window of this width and menu state, or null. */
export function lastPageLayout(address: string, pinned: boolean, width = window.innerWidth): KeptBlock[] | null {
  const kept = readStoredMap<KeptLayout>(bootLayoutKey)[address]
  if (!kept || kept.width !== width || kept.pinned !== pinned || !Array.isArray(kept.blocks) || !kept.blocks.length || kept.blocks.length > maxKeptBlocks) return null
  // One block that is not a pair of sizes and the rest would stand in the wrong places: none is drawn.
  const sizes = (block: unknown) => Array.isArray(block) && block.length === 2 && block.every(value => typeof value === 'number' && Number.isFinite(value) && value >= 0 && value <= maxBlockHeight)
  return kept.blocks.every(sizes) ? kept.blocks : null
}

const keepDelayMs = 400

/**
 * Keeps the blocks of the page shown in `main` (its `.content` area) for its address's next load: 0.4 s after the area or one
 * of its blocks last changed size or the page changed, and again until no block plays its entry. Returns the stop.
 */
export function watchPageLayout(main: HTMLElement, pinned: () => boolean): () => void {
  if (typeof ResizeObserver === 'undefined' || typeof MutationObserver === 'undefined') return () => undefined
  let timer: ReturnType<typeof setTimeout> | undefined
  let content: Element | null = null
  let stopped = false
  const schedule = () => {
    if (stopped) return
    if (timer !== undefined) clearTimeout(timer)
    timer = setTimeout(save, keepDelayMs)
  }
  function save() {
    timer = undefined
    if (!content?.isConnected) return
    // A block still playing its entry is moving: measured once it stands still.
    if (content.querySelector('.rv-reveal')) { schedule(); return }
    rememberPageLayout(window.location.pathname + window.location.search, content, pinned())
  }
  const sizes = new ResizeObserver(schedule)
  const blocks = new MutationObserver(() => follow())
  function follow() {
    sizes.disconnect()
    blocks.disconnect()
    blocks.observe(main, { childList: true })
    content = main.querySelector(':scope > .content:not([data-route-skeleton])')
    if (!content) return
    blocks.observe(content, { childList: true })
    sizes.observe(content)
    for (const child of Array.from(content.children)) sizes.observe(child)
    schedule()
  }
  follow()
  return () => {
    stopped = true
    sizes.disconnect()
    blocks.disconnect()
    if (timer !== undefined) clearTimeout(timer)
  }
}
