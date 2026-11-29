import { describe, expect, it } from 'vitest'

// node:fs without @types/node, as bottom-nav-motion.test.tsx does.
const nodeProcess = (globalThis as unknown as { process: { cwd(): string; getBuiltinModule(name: string): unknown } }).process
const fs = nodeProcess.getBuiltinModule('node:fs') as { readFileSync(path: string, encoding: 'utf8'): string }
const read = (name: string) => fs.readFileSync(`${nodeProcess.cwd()}/src/styles/${name}`, 'utf8')
const design = read('design-system.css')
const responsive = read('responsive.css')

// jsdom has no layout, so the rules are read from the style sheets: every count badge in the menu (sidebar pinned, the
// rail opened on hover, the tablet drawer and phone menu) is one fixed box wide enough for "999", so "65", "1" and "3"
// are the same size and line up in one column.
const rules = (css: string) => [...css.matchAll(/([^{}]+)\{([^{}]*)\}/g)].map(match => ({ selector: match[1].trim(), body: match[2] }))
const minWidth = (body: string) => /(?:^|[;\s])min-width:\s*([^;]+)/.exec(body)?.[1].trim()

describe('menu count badges share one fixed width', () => {
  it('the shared "html body" count list no longer holds .nav-count with its 22px !important minimum', () => {
    const shared = rules(design).filter(rule => rule.selector.includes('html body :is(') && rule.selector.includes('.rv-tab-count') && /min-width:\s*22px !important/.test(rule.body))
    expect(shared.length).toBeGreaterThan(0)
    for (const rule of shared) expect(rule.selector).not.toMatch(/\.nav-count\b/)
  })
  it('the pinned sidebar, the opened rail and the mobile menu give every badge the same 38px minimum', () => {
    const pinned = rules(design).find(rule => rule.selector.includes(':is(nav, .settings-nav) :is(a, a.active) .nav-count'))
    const rail = rules(design).find(rule => rule.selector.includes('sidebar-hover-expanded:not(.sidebar-pinned) > aside .nav-count.nav-count'))
    const mobile = rules(responsive).find(rule => rule.selector.includes('.rv-mobile-navigation .nav-count') && !rule.selector.includes('is-warn'))
    for (const rule of [pinned, rail, mobile]) expect(minWidth(rule!.body)).toBe('38px')
  })
  it('every icon sits in the same 22px slot: the return icon has no own 24px size', () => {
    expect(design).not.toMatch(/aside \.ui-icon-returns \{[^}]*width: 24px/)
    expect(design).toMatch(/\.nav-icon-slot \{[^}]*width: 22px/)
  })
})
