import { describe, expect, it } from 'vitest'
import { elementTypes } from './cascade.mjs'
import { analyse } from './cascade-report.mjs'

// An in-memory source: src/app.css imports the listed sheets (all in @layer features), the TSX files are the markup.
const source = ({ sheets, tsx = {}, order = Object.keys(sheets), unlayered = [] }) => {
  const files = { 'src/app.css': order.map(name => unlayered.includes(name) ? `@import './${name}';` : `@import './${name}' layer(features);`).join('\n'), ...Object.fromEntries(Object.entries(sheets).map(([name, css]) => [`src/${name}`, css])), ...Object.fromEntries(Object.entries(tsx).map(([name, text]) => [`src/${name}`, text])) }
  return { read: file => files[file] ?? '', list: () => Object.keys(files).filter(file => /\.tsx?$/.test(file)) }
}
const markup = { 'View.tsx': 'export const View = () => <div className="title">x</div>' }

describe('cascade report', () => {
  it('still catches a real winner change: two sheets that set one property on one class swap their load order', () => {
    const sheets = { 'a.css': '.title { color: red; }', 'b.css': '.title { color: blue; }' }
    const before = source({ sheets, tsx: markup, order: ['a.css', 'b.css'] })
    const after = source({ sheets, tsx: markup, order: ['b.css', 'a.css'] })
    const { problems } = analyse(before, after)
    expect(problems.length).toBeGreaterThan(0)
    expect(problems[0]).toMatchObject({ before: 'other', after: 'own' })
    // …and an identical state has none.
    expect(analyse(before, before).problems).toEqual([])
  })

  it('catches a layer change that flips the winner: an unlayered rule beat a layered one, now both are layered and the later wins', () => {
    const sheets = { 'a.css': '.title { color: red; }', 'b.css': '.title { color: blue; }' }
    const { problems } = analyse(source({ sheets, tsx: markup, unlayered: ['a.css'] }), source({ sheets, tsx: markup }))
    expect(problems.length).toBeGreaterThan(0)
    expect(problems[0]).toMatchObject({ before: 'own', after: 'other' })
  })

  it('does not fail a rule added on a class no source mentioned before (markup and rule arrive together)', () => {
    const sheets = { 'a.css': '.title { color: red; }' }
    const before = source({ sheets, tsx: markup })
    const after = source({ sheets: { 'a.css': '.title { color: red; }\n.fresh-note { color: blue; display: block; }' }, tsx: { 'View.tsx': 'export const View = () => <div><div className="title">x</div><small className="fresh-note">y</small></div>' } })
    const report = analyse(before, after)
    expect(report.problems).toEqual([])
    expect(report.added.onNewHook).toHaveLength(2)
    expect(report.added.restyles).toEqual([])
  })

  it('lists, and does not hide, a new rule that beats an existing one on a class that already exists', () => {
    const tsx = { 'View.tsx': 'export const View = () => <div className="page"><div className="title">x</div></div>' }
    const before = source({ sheets: { 'a.css': '.title { color: red; }' }, tsx })
    const after = source({ sheets: { 'a.css': '.title { color: red; }\n.page .title { color: blue; }' }, tsx })
    const report = analyse(before, after)
    expect(report.added.restyles).toHaveLength(1)
    expect(report.added.restyles[0].beaten.value).toBe('red')
  })

  it('does not pair a rule with an :is() alternative that names only an element inside a class that never shares markup with it', () => {
    const tsx = { 'Settings.tsx': 'export const S = () => <div className="page"><div className="settings-tabs"><button>x</button></div></div>', 'Pop.tsx': 'export const P = () => <ul className="pop-list"><button>y</button></ul>' }
    const other = ':is(.pop-list button, .pop-list a) { font-weight: 700 !important; }'
    const before = source({ sheets: { 'a.css': '.page .settings-tabs > button { font-weight: 500 !important; }', 'b.css': other }, tsx })
    const after = source({ sheets: { 'a.css': '.page .settings-tabs > button { font-weight: 500; }', 'b.css': other }, tsx })
    expect(analyse(before, after).problems).toEqual([])
    // …but an alternative whose class does share markup with the rule still pairs.
    const shared = { ...tsx, 'Pop.tsx': 'export const P = () => <div className="page settings-tabs"><ul className="pop-list"><button>y</button></ul></div>' }
    expect(analyse(source({ sheets: { 'a.css': '.page .settings-tabs > button { font-weight: 500 !important; }', 'b.css': other }, tsx: shared }), source({ sheets: { 'a.css': '.page .settings-tabs > button { font-weight: 500; }', 'b.css': other }, tsx: shared })).problems.length).toBeGreaterThan(0)
  })

  it('treats a rule moved to a renamed selector with the same declarations as harmless', () => {
    const before = source({ sheets: { 'a.css': '.line > small { color: red; font-size: 11px; }' }, tsx: { 'View.tsx': 'export const View = () => <div className="line"><small>x</small></div>' } })
    const after = source({ sheets: { 'a.css': '.line-note { color: red; font-size: 11px; }' }, tsx: { 'View.tsx': 'export const View = () => <div className="line"><div className="line-note">x</div></div>' } })
    const report = analyse(before, after)
    expect(report.removed.moved).toHaveLength(2)
    expect(report.removed.changed).toEqual([])
    expect(report.problems).toEqual([])
  })

  it('lists a removal although an unrelated element, or only another media, is given the same value', () => {
    const tsx = { ...markup, 'Other.tsx': 'export const Other = () => <p className="other">x</p>' }
    const before = source({ sheets: { 'a.css': '.title { margin: 4px; }' }, tsx })
    for (const css of ['.other { margin: 4px; }', '@media print { .title { margin: 4px; } }']) {
      const { removed } = analyse(before, source({ sheets: { 'a.css': css }, tsx }))
      expect(removed.moved).toEqual([])
      expect(removed.changed.map(declaration => declaration.selector)).toEqual(['.title'])
    }
  })

  it('lists a removal that sets a value nowhere else', () => {
    const before = source({ sheets: { 'a.css': '.title { color: red; margin: 4px; }' }, tsx: markup })
    const after = source({ sheets: { 'a.css': '.title { color: red; }' }, tsx: markup })
    const report = analyse(before, after)
    expect(report.removed.changed.map(declaration => declaration.property)).toEqual(['margin'])
  })

  it('does not pair a div with a rule for a span that is only unclassed: the strip and the row are different elements', () => {
    // The MFA reminder case: the strip's className is a template literal, and rv-mfa-reminder-text must not count as a
    // mention of rv-mfa-reminder, so the strip is known to be a div and cannot meet `.row > span`.
    const tsx = { 'Strip.tsx': 'export const Strip = ({ required }) => <div className={`reminder${required ? \' is-required\' : \'\'}`}><span className="reminder-text">x</span></div>', 'Row.tsx': 'export const Row = () => <div className="row"><span>x</span></div>' }
    const sheets = { 'a.css': '.row > span { flex: 0 0 auto; }', 'b.css': '.reminder { flex: none; }' }
    const unlayered = source({ sheets, tsx, unlayered: ['b.css'] })
    const layered = source({ sheets, tsx })
    // Before the fix the unlayered -> layered move of .reminder was reported against every unclassed `x > span { flex }`.
    expect(analyse(unlayered, layered).problems).toEqual([])
    expect(elementTypes(layered).get('reminder')).toEqual(new Set(['div']))
  })

  it('drops a pair whose rule needs an ancestor class that never shares a source file with the other rule\'s classes, and keeps the pair when they do', () => {
    const sheets = { 'a.css': '.options > div { flex: 1 1 auto; }', 'b.css': '.reminder { flex: none; }' }
    const apart = { 'Strip.tsx': 'export const Strip = () => <div className="reminder">x</div>', 'Options.tsx': 'export const Options = () => <section className="options"><div>x</div></section>' }
    const together = { 'Both.tsx': 'export const Both = () => <section className="options"><div className="reminder">x</div></section>' }
    // The unlayered .reminder used to beat the layered .options > div; layered, the more specific rule wins.
    for (const [tsx, expected] of [[apart, 0], [together, 1]]) {
      const { problems } = analyse(source({ sheets, tsx, unlayered: ['b.css'] }), source({ sheets, tsx }))
      expect(problems.length > 0 ? 1 : 0).toBe(expected)
    }
  })
})
