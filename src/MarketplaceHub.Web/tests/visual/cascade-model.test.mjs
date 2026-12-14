import { describe, expect, it } from 'vitest'
import { mayMatchSameElement } from './cascade.mjs'
import { classElementTypes } from './cascade-markup.mjs'
import { looseSelector, mediaApart, subject, tagsOf } from './cascade-selector.mjs'
import { analyse } from './cascade-report.mjs'

// Element types for the selector tests: a class name -> its tags (a missing class is unknown).
const typesOf = map => ({ get: name => (name in map ? new Set(map[name]) : null) })
const meet = (a, b, types = typesOf({})) => {
  const left = subject(a)
  const right = subject(b)
  const withTags = found => ({ ...found, alternatives: found.alternatives.map(alternative => ({ ...alternative, tags: tagsOf(alternative, types) })) })
  return mayMatchSameElement(withTags(left), withTags(right), types)
}

describe('cascade model: selectors', () => {
  it('reads :is() branch by branch and keeps every branch that can be the element', () => {
    expect(meet(':is(.a, .b)', '.b.c')).toBe(true)
    expect(meet('.x :is(.a, .b) > span', 'span')).toBe(true)
    expect(meet('.a:is(.b, .c)', '.c')).toBe(true)
    // A branch whose element type contradicts the compound is no element: button:is(a, .x) is only button.x.
    expect(subject('button:is(a, .x)').alternatives.map(alternative => [alternative.type, alternative.classes])).toEqual([['button', ['x']]])
    expect(meet('button:is(a, .x)', 'a')).toBe(false)
    expect(meet(':where(.a, h2)', 'h2')).toBe(true)
  })

  it('pairs a tag subject with a class subject unless the class is known to sit on other elements only', () => {
    expect(meet('.page small', '.badge')).toBe(true)
    expect(meet('.page small', '.badge', typesOf({ badge: ['small', 'span'] }))).toBe(true)
    expect(meet('.page small', '.badge', typesOf({ badge: ['span'] }))).toBe(false)
    // Every class of the compound narrows: an element with .badge and .wide is in both sets.
    expect(meet('small', '.badge.wide', typesOf({ badge: ['small', 'span'], wide: ['div', 'span'] }))).toBe(false)
    // A dead class (no source gives it) is no element; a branch that needs it drops out of an :is().
    expect(meet('span', ':is(.dead, .live)', typesOf({ dead: [], live: ['div'] }))).toBe(false)
    expect(meet('span', ':is(.dead, .live)', typesOf({ dead: [], live: ['div', 'span'] }))).toBe(true)
  })

  it('proves :not() apart only when the other side certainly has what it excludes', () => {
    expect(meet('.a:not(.b)', '.a.b')).toBe(false)
    expect(meet('.a:not(.b)', '.a.c')).toBe(true)
    expect(meet('.a:not(.b, .c)', '.a.c')).toBe(false)
    // A complex :not() argument proves nothing.
    expect(meet('.a:not(.b .c)', '.a.c')).toBe(true)
    // :not(.b.c) excludes only elements with both classes.
    expect(meet('.a:not(.b.c)', '.a.b')).toBe(true)
    expect(meet('.a:not([hidden])', '.a[hidden]')).toBe(false)
    expect(meet('.a:not(:hover)', '.a:hover')).toBe(false)
  })

  it('reads attribute values and states that cannot hold together', () => {
    expect(meet('.a[data-tone="ok"]', '.a[data-tone="bad"]')).toBe(false)
    expect(meet('.a[data-tone="ok"]', '.a[data-tone^="o"]')).toBe(true)
    expect(meet('.a[data-tone="ok"]', '.a[data-tone$="x"]')).toBe(false)
    // Values compare without case: [type="BUTTON"] may be [type="button"].
    expect(meet('.a[type="BUTTON"]', '.a[type="button"]')).toBe(true)
    expect(meet('.a[aria-selected="true"]', '.a[aria-selected]')).toBe(true)
    expect(meet('.a:disabled', '.a:enabled')).toBe(false)
    expect(meet('.a:hover', '.a:focus')).toBe(true)
    expect(meet('#one', '#two')).toBe(false)
  })

  it('keeps pseudo-elements apart and reads single-colon vendor pseudo-classes as states', () => {
    expect(meet('.a::before', '.a')).toBe(false)
    expect(meet('.a:before', '.a::before')).toBe(true)
    expect(meet('.a::-webkit-scrollbar', '.a')).toBe(false)
    // :-webkit-autofill is a state of the input itself (the old model took it for a pseudo-element).
    expect(meet('input:-webkit-autofill', 'input')).toBe(true)
  })

  it('reads :root as the html element and meets everything it cannot parse', () => {
    expect(meet(':root', 'body')).toBe(false)
    expect(meet(':root:root', 'html')).toBe(true)
    expect(meet('.x[', 'span')).toBe(true)
    expect(meet('.x::before', '..y')).toBe(true)
    // A nesting selector as the subject is not read either.
    expect(meet('.x &', 'span')).toBe(true)
  })
})

describe('cascade model: media', () => {
  it('proves width ranges and discrete features apart, and nothing it does not read', () => {
    expect(mediaApart('@media (max-width: 700px)', '@media (min-width: 701px)')).toBe(true)
    expect(mediaApart('@media (max-width: 700px)', '@media (min-width: 700px)')).toBe(false)
    expect(mediaApart('@media (min-width: 761px) and (max-width: 1024px)', '@media (max-width: 760px)')).toBe(true)
    expect(mediaApart('@media (hover: hover)', '@media (hover: none)')).toBe(true)
    expect(mediaApart('@media print', '@media screen and (max-width: 700px)')).toBe(true)
    expect(mediaApart('@media print', '@media (max-width: 700px)')).toBe(false)
    // A comma list is any of its queries; one that overlaps is enough.
    expect(mediaApart('@media (max-width: 400px), (min-width: 1200px)', '@media (min-width: 1100px)')).toBe(false)
    // Nested contexts add up: the phone sheet's media and a rule's own.
    expect(mediaApart('@media (max-width: 760px) / @media (min-width: 600px)', '@media (max-width: 599px)')).toBe(true)
    // em units, range syntax, not, @container and @supports are not read: they meet everything.
    expect(mediaApart('@media (max-width: 40em)', '@media (min-width: 1000px)')).toBe(false)
    expect(mediaApart('@media (width < 600px)', '@media (min-width: 1000px)')).toBe(false)
    expect(mediaApart('@media not print', '@media print')).toBe(false)
    expect(mediaApart('@container (max-width: 300px)', '@container (min-width: 900px)')).toBe(false)
    expect(mediaApart('', '@media (max-width: 700px)')).toBe(false)
  })
})

// An in-memory source with the given TSX files.
const source = files => ({ read: file => files[file] ?? '', list: () => Object.keys(files) })
const tags = (files, name) => { const found = classElementTypes(source(files)).get(name); return found === null ? null : [...found].sort() }

describe('cascade model: element types from the TSX', () => {
  it('follows a class to the className of the element it lands on', () => {
    expect(tags({ 'src/A.tsx': 'export const A = () => <span className="badge">x</span>' }, 'badge')).toEqual(['span'])
    expect(tags({ 'src/A.tsx': 'const cls = "badge"\nexport const A = ({ on }) => <div className={on ? cls : "x"}><b className={cls} /></div>' }, 'badge')).toEqual(['b', 'div'])
    expect(tags({ 'src/A.tsx': "export const A = ({ tone }) => <i className={['dot', tone && `dot-${tone}`].filter(Boolean).join(' ')} />" }, 'dot')).toEqual(['i'])
    // A function that returns the class: followed to its calls.
    expect(tags({ 'src/A.tsx': "const cls = (on: boolean) => on ? 'badge is-on' : 'badge'\nexport const A = () => <em className={cls(true)} />" }, 'is-on')).toEqual(['em'])
  })

  it('follows a component prop to where the component puts it', () => {
    const button = 'export function Button({ className, ...props }) { return <button {...props} className={["btn", className].join(" ")} /> }\n'
    expect(tags({ 'src/B.tsx': button, 'src/A.tsx': 'export const A = () => <Button className="save" />' }, 'save')).toEqual(['button'])
    // Through the rest of the props, spread onto an element.
    expect(tags({ 'src/B.tsx': 'export function Box(props) { return <section {...props} /> }', 'src/A.tsx': 'export const A = () => <Box className="pane" />' }, 'pane')).toEqual(['section'])
    // createElement with an `as` prop: every value the uses pass, and the default.
    const surface = "export function Surface({ as, ...props }) { return createElement(as ?? 'section', { role: 'dialog', ...props }) }\n"
    expect(tags({ 'src/S.tsx': surface, 'src/A.tsx': 'export const A = () => <><Surface as="div" className="win" /><Surface className="win" /></>' }, 'win')).toEqual(['div', 'section'])
    // A component of a package, or one the sources do not define: unknown.
    expect(tags({ 'src/A.tsx': "import { Thing } from 'lib'\nexport const A = () => <Thing className=\"far\" />" }, 'far')).toBeNull()
    // Another prop that the component turns into a class.
    expect(tags({ 'src/B.tsx': 'export function Pill({ tone }) { return <span className={tone} /> }', 'src/A.tsx': 'export const A = () => <Pill tone="warn" />' }, 'warn')).toEqual(['span'])
  })

  it('treats a class built from a fixed start or end as possible on every element that builds one', () => {
    const files = { 'src/A.tsx': 'export const A = ({ kind }) => <><div className="tone-ok" /><span className={`tone-${kind}`} /></>' }
    expect(tags(files, 'tone-ok')).toEqual(['div', 'span'])
    // Through React state: what the setter gets is the state variable.
    expect(tags({ ...files, 'src/B.tsx': "import { useState } from 'react'\nexport const B = ({ kind }) => { const [c, setC] = useState(''); setC(`tone-${kind}`); return <p className={c} /> }" }, 'tone-ok')).toEqual(['div', 'p', 'span'])
    // Built where it may go anywhere (a call of a package function, an unknown function): unknown.
    expect(tags({ ...files, 'src/B.tsx': "import { store } from 'lib'\nexport const B = ({ kind }) => { store(`tone-${kind}`); return null }" }, 'tone-ok')).toBeNull()
    expect(tags({ ...files, 'src/B.ts': "export const key = (kind: string) => 'tone-' + kind\nexport const keep = (kind: string) => remember(key(kind))" }, 'tone-ok')).toBeNull()
    // A builder whose result nobody uses gives no class.
    expect(tags({ ...files, 'src/B.ts': "export const key = (kind: string) => 'tone-' + kind" }, 'tone-ok')).toEqual(['div', 'span'])
  })

  it('does not count text that never becomes a class, and keeps every other source unknown', () => {
    const base = 'export const A = () => <span className="note" />\n'
    // Types, comparisons, other attributes, text in an element, a DOM query, a module path: no source.
    expect(tags({ 'src/A.tsx': `${base}type T = 'note'\nexport const is = (x: string) => x === 'note'\nexport const B = () => <div title="note" data-x="note">note {'note'}</div>\nexport const q = () => document.querySelector('.note')` }, 'note')).toEqual(['span'])
    // A style object's keys are CSS properties; an object of flags read with Object.keys gives classes.
    expect(tags({ 'src/A.tsx': `${base}export const B = () => <div style={{ note: 1 }} />` }, 'note')).toEqual(['span'])
    expect(tags({ 'src/A.tsx': `${base}const flags = { note: true }\nexport const B = () => <div className={Object.keys(flags).join(' ')} />` }, 'note')).toBeNull()
    // A string held in an object whose value reaches a className: followed by its key.
    expect(tags({ 'src/A.tsx': `${base}const tones = { ok: 'note' }\nexport const B = () => <div className={tones.ok} />` }, 'note')).toEqual(['div', 'span'])
    // …and a read of another key is not it.
    expect(tags({ 'src/A.tsx': `${base}const tones = { ok: 'note', label: 'x' }\nexport const B = () => <div className={tones.label} />` }, 'note')).toEqual(['span'])
    // A string handed to an unknown function, or returned to an unknown place: unknown.
    expect(tags({ 'src/A.tsx': `${base}export const B = () => { remember('note'); return null }` }, 'note')).toBeNull()
  })

  it('calls a class dead when only selectors and comments name it', () => {
    expect(tags({ 'src/A.tsx': "// .ghost was the old name\nexport const q = () => document.querySelector('.ghost')" }, 'ghost')).toEqual([])
    expect(tags({ 'src/A.tsx': "export const A = () => <div className=\"ghost\" />" }, 'ghost')).toEqual(['div'])
  })
})

describe('cascade model: the DOM oracle', () => {
  it('loosens a selector to a superset: no state, pseudo-element, :not() or :has()', () => {
    expect(looseSelector('.a:hover > .b::before')).toBe('.a>.b')
    expect(looseSelector('.a:not(.b):focus-visible')).toBe('.a')
    expect(looseSelector(':hover')).toBe('*')
    expect(looseSelector(':is(.a:hover, .b) :checked')).toBe(':is(.a,.b) *')
    // The second look keeps a :not() that names no state.
    expect(looseSelector('.a:not(button):hover', true)).toBe('.a:not(button)')
    expect(looseSelector('.a:not(:hover)', true)).toBe('.a')
  })
})

// The report end to end: a rule layered next to a tag rule.
const sheetsSource = ({ sheets, tsx, unlayered = [] }) => {
  const files = { 'src/app.css': Object.keys(sheets).map(name => unlayered.includes(name) ? `@import './${name}';` : `@import './${name}' layer(features);`).join('\n'), ...Object.fromEntries(Object.entries(sheets).map(([name, css]) => [`src/${name}`, css])), ...Object.fromEntries(Object.entries(tsx).map(([name, text]) => [`src/${name}`, text])) }
  return { read: file => files[file] ?? '', list: () => Object.keys(files).filter(file => /\.tsx?$/.test(file)) }
}

describe('cascade model: the report', () => {
  const sheets = { 'a.css': '.badge { font-size: 12px; }', 'b.css': 'small { font-size: 10px; }' }
  it('no longer pairs a tag rule with a class that only sits on another element', () => {
    const tsx = { 'View.tsx': 'export const View = () => <p><span className="badge">x</span><small>y</small></p>' }
    expect(analyse(sheetsSource({ sheets, tsx, unlayered: ['b.css'] }), sheetsSource({ sheets, tsx })).problems).toEqual([])
  })
  it('still pairs them when the class can sit on that element', () => {
    const tsx = { 'View.tsx': 'export const View = () => <p><small className="badge">x</small></p>' }
    expect(analyse(sheetsSource({ sheets, tsx, unlayered: ['b.css'] }), sheetsSource({ sheets, tsx })).problems.length).toBeGreaterThan(0)
  })
  it('still pairs them when the class is built where the model cannot follow it', () => {
    const tsx = { 'View.tsx': "import { useState } from 'react'\nexport const View = () => { const [c, setC] = useState('badge'); return <p><span className=\"badge\">x</span><small className={c}>y</small></p> }" }
    expect(analyse(sheetsSource({ sheets, tsx, unlayered: ['b.css'] }), sheetsSource({ sheets, tsx })).problems.length).toBeGreaterThan(0)
  })
})
