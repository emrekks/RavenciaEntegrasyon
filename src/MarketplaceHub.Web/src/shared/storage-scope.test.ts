import { afterEach, describe, expect, it } from 'vitest'
import { appendNotification, readNotificationHistory } from './notifications'
import { clearPersonalStorage, deviceStorageKeyPrefixes, ownsDeviceCopies, personalStorageKeyPrefixes, scopedStorageKey, setStorageScope, tenantStorageKey } from './storage-scope'

// Keys in neither list. Entries are only ever removed. The mapping libraries' open/closed choice is not listed yet; the
// query snapshot is removed at sign-out by clearQuerySnapshot (sign-out.ts) instead of by prefix.
const keysInNeitherList = [
  '../features/marketplace/mappings/mapping-pages/BrandMappingPage.tsx: rv-brand-library-open',
  '../features/marketplace/mappings/mapping-pages/CategoryAttributeWorkspace.tsx: rv-attribute-library-open',
  '../features/marketplace/mappings/mapping-pages/CategoryAttributeWorkspace.tsx: rv-option-library-open',
  './query-snapshot.ts: rv-query-snapshot'
]

describe('per-person browser storage', () => {
  afterEach(() => { setStorageScope(null, null); localStorage.clear() })

  it('keeps notification history apart per tenant and user', () => {
    setStorageScope('tenant-a', 'user-1')
    appendNotification('Fatura oluşturulamadı.', 'error')
    expect(readNotificationHistory()).toHaveLength(1)

    setStorageScope('tenant-a', 'user-2')
    expect(readNotificationHistory()).toHaveLength(0)
    setStorageScope('tenant-b', 'user-1')
    expect(readNotificationHistory()).toHaveLength(0)

    setStorageScope('tenant-a', 'user-1')
    expect(scopedStorageKey('rv-tab-counts:Soru durumu')).toBe('rv-tab-counts:Soru durumu@tenant-a:user-1')
  })

  // The independent trial (29 Dec 2026): a session that ran out was never signed out, and its person's keys stayed for good.
  it('the next person’s sign-in removes what the earlier one left, and keeps its own', () => {
    setStorageScope('tenant-a', 'user-1')
    localStorage.setItem('rv-tab-counts:Siparişler@tenant-a:user-1', '{}')
    sessionStorage.setItem('rv-answer-drafts@tenant-a:user-1', '{}')
    localStorage.setItem('rv.priceSuggestion.assumptions.v2@tenant-a:user-1', '{}')
    localStorage.setItem('rv-sort:orders@tenant-a:user-1', 'x')
    const left = () => [...Object.keys(localStorage), ...Object.keys(sessionStorage)].filter(key => key.includes('@'))
    setStorageScope(null, null)
    setStorageScope('tenant-a', 'user-1')
    expect(left()).toHaveLength(4)

    // A colleague in the same shop: the person's own keys go, the price window's figures stay for the next time.
    setStorageScope('tenant-a', 'user-2')
    expect(left().sort()).toEqual(['rv-sort:orders@tenant-a:user-1', 'rv.priceSuggestion.assumptions.v2@tenant-a:user-1'])
    setStorageScope('tenant-b', 'user-1')
    expect(left()).toEqual(['rv-sort:orders@tenant-a:user-1'])
    sessionStorage.clear()
  })

  it('gives another shop none of the copies without a name, also when it signs in first', () => {
    setStorageScope('tenant-b', 'user-1', false)
    expect(ownsDeviceCopies()).toBe(false)
    setStorageScope('tenant-a', 'user-1')
    expect(ownsDeviceCopies()).toBe(true)
  })

  it('gives the copies without a name to the first account signed in on the browser, for good', () => {
    expect(ownsDeviceCopies()).toBe(false)
    setStorageScope('tenant-a', 'user-1')
    clearPersonalStorage()
    setStorageScope('tenant-b', 'user-1')
    expect(ownsDeviceCopies()).toBe(false)
    expect(tenantStorageKey('x')).toBe('x@tenant-b')
    setStorageScope('tenant-a', 'user-2')
    expect(ownsDeviceCopies()).toBe(true)
    setStorageScope(null, null)
    expect(ownsDeviceCopies()).toBe(false)
  })

  it('sign-out removes every person’s history and remembered counts, old unscoped keys too', () => {
    localStorage.setItem('ravencia.notification-history', '[]')
    localStorage.setItem('ravencia.notification-history@tenant-a:user-1', '[]')
    localStorage.setItem('rv-tab-counts:Siparişler@tenant-a:user-1', '{}')
    localStorage.setItem('rv-question-sync-count', '4')
    localStorage.setItem('ravencia.sidebarPinned', 'true')

    clearPersonalStorage()

    expect(Object.keys(localStorage)).toEqual(['ravencia.sidebarPinned'])
  })

  it('sign-out removes the background notices and the last commission tariff too, keeps device choices (WEB-ALTYAPI-9)', () => {
    localStorage.setItem('ravencia.attention-notices@tenant-a:user-1', '{}')
    localStorage.setItem('price-stock-monitor-notified@tenant-a:user-1', '{}')
    localStorage.setItem('rv-commission-tariff-last', '{"connectionId":"c1","tariffId":"t1"}')
    localStorage.setItem('ravencia.rememberedEmail', 'kisi@example.com')
    clearPersonalStorage()
    expect(Object.keys(localStorage)).toEqual(['ravencia.rememberedEmail'])
  })

  it('sign-out removes the tab’s "Sonra Karar Ver" on workspace invitations from sessionStorage, keeps the build reload mark', () => {
    sessionStorage.setItem('rv-invitations-later@tenant-a:user-1', '1')
    sessionStorage.setItem('rv-reloaded-for-new-build', '1')
    clearPersonalStorage()
    expect(Object.keys(sessionStorage)).toEqual(['rv-reloaded-for-new-build'])
    sessionStorage.clear()
  })

  it('names every browser-storage key the app writes as personal (cleared at sign-out) or as this device’s', () => {
    // Every setItem / writeStoredItem call of the sources, and every key handed to a helper that writes it (the recent-key
    // lists, CollapsibleLibrary's storageKey), resolved from a literal, a constant of the same file, a template's fixed
    // start or scopedStorageKey(...) / tenantStorageKey(...) around one of those.
    const sources = import.meta.glob<string>(['../**/*.ts', '../**/*.tsx', '!../**/*.test.ts', '!../**/*.test.tsx'], { query: '?raw', import: 'default', eager: true })
    // Helpers that write a key their caller gives (the callers' keys are checked where they are named).
    const keyTakingHelpers = ['/local-storage.ts', '/recent-keys-storage.ts', '/CollapsibleLibrary.tsx']
    const resolve = (expression: string, text: string): string | null => {
      const trimmed = expression.trim()
      const literal = /^['"`]([^'"`$]*)/.exec(trimmed)
      if (literal) return literal[1]
      const scoped = /^(?:scoped|tenant)StorageKey\((.*)\)$/.exec(trimmed)
      if (scoped) return resolve(scoped[1], text)
      const call = /^(\w+)\(\)$/.exec(trimmed)
      if (call) {
        const body = new RegExp(`function ${call[1]}\\(\\)[^{]*\\{([^}]*)\\}`).exec(text) ?? new RegExp(`const ${call[1]} = \\(\\) => ([^\\n]*)`).exec(text)
        const returned = body && /(?:return\s+)?((?:scoped|tenant)StorageKey\([^)]*\)|['`][^'`]*['`])/.exec(body[1])
        return returned ? resolve(returned[1], text) : null
      }
      if (!/^\w+$/.test(trimmed)) return null
      const constant = new RegExp(`const ${trimmed}\\s*=\\s*([^\\n;]+)`).exec(text)
      return constant && !constant[1].trim().startsWith(trimmed) ? resolve(constant[1], text) : null
    }
    const known = [...personalStorageKeyPrefixes, ...deviceStorageKeyPrefixes]
    const unresolved: string[] = []
    const unnamed: string[] = []
    let writes = 0
    const written = /(?:\.setItem|writeStoredItem|writeSessionItem|rememberRecentKey|forgetRecentKey)\(\s*([^,]+),|\bstorageKey=\{?(\w+ \? '[^']*' : '[^']*'|"[^"]*"|'[^']*'|`[^`]*`|\w+(?:\(\))?)/g
    for (const [file, text] of Object.entries(sources)) {
      // A helper's own writes take the caller's key; only CollapsibleLibrary's default key is named in its file.
      const helper = keyTakingHelpers.some(name => file.endsWith(name))
      const matches = !helper ? [...text.matchAll(written)] : file.endsWith('/CollapsibleLibrary.tsx') ? [...text.matchAll(/\bstorageKey = ()(\w+),/g)] : []
      for (const match of matches) {
        const expression = match[1] || match[2]
        writes++
        // `flag ? 'a' : 'b'` writes either key.
        const branches = /\? ('[^']*') : ('[^']*')$/.exec(expression)
        for (const one of branches ? branches.slice(1) : [expression]) {
          const key = resolve(one, text)
          if (key === null) unresolved.push(`${file}: ${one}`)
          else if (!known.some(prefix => key.startsWith(prefix))) unnamed.push(`${file}: ${key}`)
        }
      }
    }
    expect(writes).toBeGreaterThan(10)
    expect(unresolved).toEqual([])
    expect(unnamed.filter(key => !keysInNeitherList.includes(key))).toEqual([])
  })
})
