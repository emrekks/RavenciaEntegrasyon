import { describe, expect, it } from 'vitest'

// WEB-ALTYAPI-11: a query hands TanStack Query's signal to its request ({ signal }) => hubApi(path, { signal }), so a
// query that left the screen or was replaced is aborted instead of running on. Every queryFn that does not take the
// signal where it is written is listed below by its file and value (not a line number), a named function too. Entries are
// only ever removed (a fixed one may stay listed until then: the test fails on one that is not listed). The publication check
// (publication-readiness, use-mapping-readiness, bulk-publish-readiness) reads its sources through cached queries that
// several cards share, so one card's abort must not cancel them (W5, scan 2026-11-15); the rest are not fixed yet.
const queriesWithoutSignal = [
  '../../features/catalog/product-editor/publication-readiness.ts: load',
  '../../features/catalog/product-editor/use-mapping-readiness.ts: () => loadPublicationAttributeIssues(client, card.connection, card.name, categoryId, selectedAttributes, categoryName)',
  '../../features/catalog/product-editor/use-platform-update-choice.ts: readChoice',
  '../../features/catalog/product-editor/use-platform-update-choice.ts: readChoice',
  '../../features/catalog/products/bulk-publish-readiness.ts: () => loadPublicationAttributeIssues(client, connection, cardName, categoryId, selectedAttributes, categoryName)',
  '../../features/marketplace/MappingConflictsPanel.tsx: loadConflicts',
  '../../features/marketplace/MappingConflictsPanel.tsx: loadConflicts',
  '../../features/marketplace/MappingConflictsPanel.tsx: loadConflicts',
  '../../features/operations/PriceStockSendLog.tsx: context => hubPoll<PriceStockSendLogPage>(`/price-stock-send-log${sendLogQueryString(filters, context.pageParam, pageSize, oldestFirst)}`)'
]

// The queryFn's value as written: up to the first comma, closing bracket or line end outside its own brackets.
function queryFnValue(rest: string) {
  let depth = 0
  let end = 0
  for (; end < rest.length; end++) {
    const character = rest[end]
    if ('([{'.includes(character)) depth++
    else if (')]}'.includes(character)) { if (!depth--) break }
    else if (!depth && (character === ',' || character === '\r' || character === '\n')) break
  }
  return rest.slice(0, end).trim()
}

// ({ signal }) => …, (context: { signal: AbortSignal }) => …, or context => … that uses context.signal or hands the
// context on to another queryFn on the same line.
function takesSignal(value: string) {
  if (/^(?:async\s*)?\(\s*(?:\w+\s*:\s*)?\{[^}]*\bsignal\b/.test(value)) return true
  const context = /^(?:async\s+)?\(?\s*(\w+)\s*\)?\s*=>(.*)/.exec(value)
  return !!context && new RegExp(`\\b${context[1]}\\.signal\\b|\\.queryFn\\(${context[1]}\\)`).test(context[2])
}

const sources = import.meta.glob<string>(['../../**/*.ts', '../../**/*.tsx', '!../../**/*.test.ts', '!../../**/*.test.tsx'], { query: '?raw', import: 'default', eager: true })

describe('query signals', () => {
  it('reads the app sources', () => {
    expect(Object.keys(sources).length).toBeGreaterThan(50)
  })

  it('has no query without the abort signal beyond the listed ones', () => {
    // `queryFn: …` and the shorthand `{ …, queryFn }`.
    const found = Object.entries(sources).flatMap(([file, text]) =>
      [...text.matchAll(/(?<![.\w])queryFn\s*:\s*|[{,]\s*queryFn\s*(?=[,}])/g)]
        .filter(match => !takesSignal(text.slice(match.index + match[0].length)))
        .map(match => `${file}: ${queryFnValue(text.slice(match.index + match[0].length)) || 'queryFn'}`))
    const allowed = [...queriesWithoutSignal]
    expect(found.filter(query => { const at = allowed.indexOf(query); if (at >= 0) allowed.splice(at, 1); return at < 0 })).toEqual([])
  })
})
