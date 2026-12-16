import { readdirSync, readFileSync } from 'node:fs'
import { join, relative } from 'node:path'
import ts from 'typescript'
import { describe, expect, it } from 'vitest'

// Every search or filter text field of the panel is the shared SearchInput: it carries the attributes that give iOS the blue search
// key and keep "AutoFill Contact" away, and makes that key work. A raw <input> that looks like a search field fails here.
const component = 'shared/components/SearchInput.tsx'
const otherTypes = /^(checkbox|radio|file|number|date|datetime-local|time|month|week|password|hidden|color|range|email|url|tel|button|submit)$/
const says = /(?<![\p{L}])(ara|arama|aranan|araması|search|query)(?![\p{L}])/iu

// A wrapper that takes its texts as props (the operations SearchField) is known by the box it draws: className="rr-fld rr-search".
function inSearchBox(node) {
  for (let parent = node; parent && !ts.isFunctionLike(parent); parent = parent.parent) {
    const opening = ts.isJsxElement(parent) ? parent.openingElement : ts.isJsxSelfClosingElement(parent) ? parent : undefined
    const className = opening?.attributes.properties.find(item => ts.isJsxAttribute(item) && item.name.getText() === 'className')
    if (/(?:^|[\s"'`-])search(?:$|[\s"'`-])/.test(className?.initializer?.getText() ?? '')) return true
  }
  return false
}

export function rawSearchInputs(name, code) {
  const source = ts.createSourceFile(name, code, ts.ScriptTarget.Latest, true, ts.ScriptKind.TSX)
  const found = []
  const visit = node => {
    if ((ts.isJsxSelfClosingElement(node) || ts.isJsxOpeningElement(node)) && node.tagName.getText() === 'input') {
      const attributes = new Map(node.attributes.properties.filter(ts.isJsxAttribute).map(item => [item.name.getText(), item.initializer?.getText() ?? '']))
      const type = (attributes.get('type') ?? '').replace(/['"{}\s]/g, '')
      const hint = (attributes.get('enterKeyHint') ?? '').includes('search')
      // The state behind the field names it too: value={librarySearch}, value={searchText}, value={draft.search}.
      const words = `${attributes.get('aria-label') ?? ''} ${attributes.get('placeholder') ?? ''} ${(attributes.get('value') ?? '').replace(/([a-z])([A-Z])/g, '$1 $2')}`
      if (!otherTypes.test(type) && (type === 'search' || hint || says.test(words) || inSearchBox(node))) found.push(`${name}:${source.getLineAndCharacterOfPosition(node.getStart()).line + 1}`)
    }
    ts.forEachChild(node, visit)
  }
  visit(source)
  return found
}

const root = join(process.cwd(), 'src')
const sources = directory => readdirSync(directory, { withFileTypes: true }).flatMap(entry => {
  const full = join(directory, entry.name)
  if (entry.isDirectory()) return sources(full)
  return entry.name.endsWith('.tsx') && !entry.name.includes('.test.') ? [full] : []
})

describe('search field guard', () => {
  it.each([
    ['<input type="search" />'],
    ['<input enterKeyHint="search" />'],
    ['<input placeholder="Barkod veya model kodu ara" />'],
    ['<input aria-label={`${label} ara`} />'],
    ['<input value={librarySearch} />'],
    ['<input value={draft.search} />'],
    ['<input type="text" value={query} />'],
    ['<label className="rr-fld rr-search"><span><input aria-label={ariaLabel} value={value} /></span></label>']
  ])('catches %s', code => expect(rawSearchInputs('a.tsx', code)).toEqual(['a.tsx:1']))

  it.each([
    ['<SearchInput value={search} />'],
    ['<input type="checkbox" aria-label="Ara" />'],
    ['<input placeholder="Kargo takip numarası" value={trackingNumber} />'],
    ['<input aria-label="Karar notu" />']
  ])('lets %s pass', code => expect(rawSearchInputs('a.tsx', code)).toEqual([]))

  it('finds no search field outside the shared SearchInput', () => {
    const raw = sources(root).flatMap(file => {
      const name = relative(root, file).replace(/\\/g, '/')
      return name === component ? [] : rawSearchInputs(name, readFileSync(file, 'utf8'))
    })
    expect(raw, 'use SearchInput (shared/components) for a search field').toEqual([])
  })
})
