import { describe, expect, it } from 'vitest'

// The owner's rule (17 Dec 2026): screen text never joins parts with " · "; a comma, a line of its own, a badge or a
// label and its value instead. Every source file of the panel is read (tests, declarations and generated code aside)
// and no line of code may hold the middle dot, nor a style sheet put it on screen with `content`. Comments may still
// quote old wording. The only lines allowed are the ones below that READ text holding the dot (a server or marketplace
// text, an older saved value) to take it apart: what they show joins the parts without it.
// node:fs without @types/node, the way validate-editor.test.ts reads files; the URL is built from a variable so the
// bundler does not turn it into an asset address.
const fs = (globalThis as unknown as { process: { getBuiltinModule(name: string): unknown } }).process.getBuiltinModule('node:fs') as {
  readFileSync(path: URL, encoding: 'utf8'): string
  readdirSync(path: URL, options: { recursive: true }): string[]
}
const here = import.meta.url
const srcRoot = new URL('../', here)

const reading: Array<{ file: string; line: string; why: string }> = [
  { file: 'features/catalog/product-sync-progress.ts', line: String.raw`\s*·\s*/, '')`, why: 'drops the server progress text\'s leading count' },
  { file: 'features/catalog/product-sync-progress.ts', line: `.replaceAll(' · ', ', ')`, why: 'turns the server progress text\'s separators into commas' },
  { file: 'features/catalog/variant-option-matching.ts', line: 'split(', why: 'splits a stored variant signature into its options' },
  { file: 'features/invoicing/invoice-workspace-model.ts', line: '.replace(', why: 'trims a separator left at the end of a buyer name' },
  { file: 'features/marketplace/order-line-variant-options.ts', line: 'split(', why: 'splits a marketplace variant text into its options' },
  { file: 'features/marketplace/shared.tsx', line: 'split(', why: 'splits a marketplace variant text into its options' },
  { file: 'features/marketplace/orders/shipping-label-data.ts', line: '.test(head)', why: 'trims a separator left at the end of a street line' },
  { file: 'features/marketplace/orders/orders-page/OrderShippingModals.tsx', line: 'settings.senderAddress.split(', why: 'an older saved sender address joined its lines with the dot; the label prints one a line' },
  { file: 'features/shipping/shipping-label-address.ts', line: 'data.fullAddress.split(', why: 'takes the street part of a marketplace address' },
  { file: 'features/shipping/shipping-label-address.ts', line: 'fallbackText.split(', why: 'splits an address text into the label\'s lines' },
  { file: 'shared/notification-describe.ts', line: 'const match = /^([^:·]', why: 'a notice title never runs past a dot' },
  { file: 'shared/notification-describe.ts', line: `const summaryText = sentence.split(' · ')`, why: 'the first part of a server notice is its summary' },
  { file: 'shared/notification-describe.ts', line: `const extra = sentence.split(' · ')`, why: 'the rest of a server notice, shown joined by commas' }
]

// The code of a file without its comments (block comments keep their line breaks, so line numbers stay): line comments
// that start a line or follow a space (a "//" inside a URL string has no space before it).
function codeOf(source: string) {
  return source.replace(/\/\*[\s\S]*?\*\//g, comment => comment.replace(/[^\n]/g, '')).replace(/(^|\s)\/\/.*$/gm, '$1')
}

const files = fs.readdirSync(srcRoot, { recursive: true }).map(path => path.replaceAll('\\', '/'))
const sources = files.filter(path => /\.tsx?$/.test(path) && !/\.(test|spec)\.tsx?$|\.d\.ts$|(^|\/)generated\//.test(path))
const sheets = files.filter(path => path.endsWith('.css'))

function dottedLines(file: string) {
  return codeOf(fs.readFileSync(new URL(file, srcRoot), 'utf8')).split('\n').map((line, index) => ({ number: index + 1, line })).filter(({ line }) => line.includes('·'))
}

describe('no middle dot between parts of screen text', () => {
  it('reads code, not comments', () => {
    expect(codeOf('const a = 1 // "17 paket · 20 adet"\n/* x · y */ const b = `${a}, 2`')).not.toContain('·')
    expect(codeOf("const text = `${a} · ${b}`")).toContain(' · ')
    expect(codeOf('/* a\n · b */\nconst c = 1').split('\n')).toHaveLength(3)
  })

  it('finds the panel source', () => {
    expect(sources.length).toBeGreaterThan(300)
    expect(sources).toContain('shared/notification-describe.ts')
  })

  it('no source line holds the dot but the reading ones', () => {
    const found = sources.flatMap(file => dottedLines(file)
      .filter(({ line }) => !reading.some(entry => entry.file === file && line.includes(entry.line)))
      .map(({ number, line }) => `${file}:${number}: ${line.trim().slice(0, 140)}`))
    expect(found).toEqual([])
  })

  it('every reading exception still reads something', () => {
    const stale = reading.filter(entry => !dottedLines(entry.file).some(({ line }) => line.includes(entry.line)))
    expect(stale.map(entry => `${entry.file}: ${entry.line}`)).toEqual([])
  })

  it('no style sheet draws the dot', () => {
    const drawn = sheets.flatMap(file => codeOf(fs.readFileSync(new URL(file, srcRoot), 'utf8')).split('\n')
      .filter(line => /content:\s*["'][^"']*(·|\\00b7|\\b7)/i.test(line)).map(line => `${file}: ${line.trim().slice(0, 140)}`))
    expect(drawn).toEqual([])
  })
})
