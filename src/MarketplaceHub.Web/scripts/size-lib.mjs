// The measures and the comparison of the size ratchet (check-size.mjs), kept free of file access so the barrier itself can be
// tested (src/shared/size-guard.test.mjs). The mirror of the C# CodeSizeRatchetTests: existing debt may not grow and no new debt may
// start. The baseline is one entry per line and keyed by file (and function name), so two parallel branches that shrink
// different things touch different lines and merge without a conflict.
// Only code is measured (20 Dec 2026): a line counts when it holds a token, so comments and blank lines are free (an explaining
// comment once failed the check). The line-length limit holds for source files only: a test's fixtures and expectations are long
// by nature, and seven of ten check:size failures in a week were one long line in a test file. Test files keep the function and
// file limits. The long lines of a file have two numbers (26 Dec 2026): how many there are, and how many characters they hold beyond
// the limit together, so a long line cannot make way for a longer one, nor grow, while their number stays.
import { createRequire } from 'node:module'

const ts = createRequire(import.meta.url)('typescript')

/** The thresholds, chosen from the distribution of src on 9 Dec 2026 (5 files over 1000 lines, 31 functions over 250). */
export const limits = { lineLength: 250, functionLines: 300, fileLines: 800 }

/** Generated code that is not hand-written: out of the scan. */
export const generated = new Set(['src/api-types.ts', 'src/shared/api-types.ts'])
export const isGenerated = path => generated.has(path) || path.endsWith('/api-types.ts')

/** The lines of a text, as on Linux and Windows alike: a final newline ends the last line, \r\n and \n both split. */
export const lines = text => text.replace(/\r?\n$/, '').split(/\r?\n/)

/** A test file, test support (src/test/, __tests__/) or the visual tests' data (tests/visual/fixtures/): not held to the line-length limit. */
export const isTestFile = path => /\.(?:test|spec)\.[cm]?[jt]sx?$/.test(path) || /(?:^|\/)(?:test|__tests__)\//.test(path) || path.startsWith('tests/visual/fixtures/')

/**
 * For each line of a parsed file, whether it holds code: a character outside every comment that is not white space. Comments are
 * read from the trivia around every node (TypeScript's own comment ranges), so `//` inside a string, a template, a regular
 * expression or JSX text is never taken for one; `{/* … *\/}` in JSX counts as a comment with its braces.
 */
function codeLines(source, text, count) {
  const comment = new Uint8Array(text.length)
  const literals = []
  const ranges = []
  const trivia = position => {
    for (const range of ts.getLeadingCommentRanges(text, position) ?? []) ranges.push(range)
    for (const range of ts.getTrailingCommentRanges(text, position) ?? []) ranges.push(range)
  }
  const visit = node => {
    trivia(node.pos)
    trivia(node.end)
    if (ts.isJsxExpression(node) && !node.expression) ranges.push({ pos: node.getStart(source), end: node.end })
    if (ts.isStringLiteralLike(node) || ts.isTemplateLiteralToken(node) || ts.isRegularExpressionLiteral(node) || node.kind === ts.SyntaxKind.JsxText) {
      literals.push([node.kind === ts.SyntaxKind.JsxText ? node.pos : node.getStart(source), node.end])
    }
    ts.forEachChild(node, visit, nodes => { trivia(nodes.pos); trivia(nodes.end); for (const child of nodes) visit(child) })
  }
  visit(source)
  for (const range of ranges) {
    if (literals.some(([from, to]) => range.pos > from && range.pos < to)) continue
    comment.fill(1, range.pos, range.end)
  }
  const code = new Array(count).fill(false)
  let line = 0
  for (let index = 0; index < text.length; index += 1) {
    const character = text.charCodeAt(index)
    if (character === 10) { line += 1; continue }
    if (!comment[index] && character !== 32 && character !== 9 && character !== 13 && character !== 0xfeff) code[line] = true
  }
  return code
}

/**
 * The measures of one file, in code lines (comments and blank lines left out): its code lines, the number of code lines longer than
 * the limit and the characters they hold beyond it (both 0 in a test file) and the code lines of every function over the limit, keyed by name (the same name again in a file
 * is `name (2)`, `name (3)`, the longest first, so an edit above them does not swap their keys; a function without a name is
 * named after the nearest named function around it, `outer/<anonymous>`).
 */
export function measureFile(path, text) {
  const all = lines(text)
  const source = ts.createSourceFile(path, text, ts.ScriptTarget.Latest, true, /\.[cm]?js$/.test(path) ? ts.ScriptKind.JS : path.endsWith('x') ? ts.ScriptKind.TSX : ts.ScriptKind.TS)
  const code = codeLines(source, text, all.length)
  const codeBetween = (first, last) => { let count = 0; for (let line = first; line <= last; line += 1) if (code[line]) count += 1; return count }
  const long = isTestFile(path) ? [] : all.filter((line, index) => code[index] && line.length > limits.lineLength)
  const longLineChars = long.reduce((sum, line) => sum + line.length - limits.lineLength, 0)
  const sizes = new Map()
  const nameOf = node => {
    if (node.name && ts.isIdentifier(node.name)) return node.name.text
    if (node.name) return node.name.getText(source)
    if (ts.isConstructorDeclaration(node)) return 'constructor'
    const parent = node.parent
    if (parent && ts.isVariableDeclaration(parent) && ts.isIdentifier(parent.name)) return parent.name.text
    if (parent && ts.isPropertyAssignment(parent)) return parent.name.getText(source)
    if (parent && ts.isExportAssignment(parent)) return 'default'
    return null
  }
  const visit = (node, outer) => {
    let current = outer
    if (ts.isFunctionLike(node) && node.body) {
      const name = nameOf(node) ?? `${outer || 'file'}/<anonymous>`
      current = name
      const start = source.getLineAndCharacterOfPosition(node.getStart(source)).line
      const end = source.getLineAndCharacterOfPosition(node.end).line
      const size = codeBetween(start, end)
      if (size > limits.functionLines) sizes.set(name, [...sizes.get(name) ?? [], size])
    }
    ts.forEachChild(node, child => visit(child, current))
  }
  visit(source, '')
  const functions = {}
  for (const [name, found] of sizes) found.sort((a, b) => b - a).forEach((size, index) => { functions[index ? `${name} (${index + 1})` : name] = size })
  return { fileLines: codeBetween(0, all.length - 1), longLines: long.length, longLineChars, functions }
}

/** The debt of the whole tree, `{ files: {path: lines}, longLines: {path: n}, longLineChars: {path: n}, functions: {'path#name': lines} }`, keys sorted. */
export function measureAll(sources) {
  const result = { files: {}, longLines: {}, longLineChars: {}, functions: {} }
  for (const [path, text] of Object.entries(sources).sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0))) {
    if (isGenerated(path)) continue
    const measured = measureFile(path, text)
    if (measured.fileLines > limits.fileLines) result.files[path] = measured.fileLines
    if (measured.longLines > 0) result.longLines[path] = measured.longLines
    if (measured.longLineChars > 0) result.longLineChars[path] = measured.longLineChars
    for (const [name, size] of Object.entries(measured.functions).sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0))) result.functions[`${path}#${name}`] = size
  }
  return result
}

const kinds = {
  files: ['file', `lines (limit ${limits.fileLines})`],
  longLines: ['file', `lines longer than ${limits.lineLength} characters`],
  longLineChars: ['file', `characters beyond ${limits.lineLength} in its long lines`],
  functions: ['function', `lines (limit ${limits.functionLines})`],
}

/** Current against baseline: anything above its baseline, or over the limit and unknown, fails; anything lower is reported. */
export function compare(current, baseline) {
  const failures = []
  const lowered = []
  for (const [kind, [noun, unit]] of Object.entries(kinds)) {
    const now = current[kind] ?? {}
    const was = baseline[kind] ?? {}
    for (const [key, value] of Object.entries(now)) {
      // One more long line is one failure: its characters are not listed beside it.
      if (kind === 'longLineChars' && (current.longLines?.[key] ?? 0) > (baseline.longLines?.[key] ?? 0)) continue
      if (was[key] === undefined) failures.push(`${key}: new ${noun} over the limit (${value} ${unit}); split it instead of adding it to the baseline.`)
      else if (value > was[key]) failures.push(`${key}: grew from ${was[key]} to ${value} ${unit}.`)
      else if (value < was[key]) lowered.push(`${key}: ${was[key]} -> ${value}`)
    }
    for (const [key, value] of Object.entries(was)) if (now[key] === undefined) lowered.push(`${key}: ${value} -> under the limit`)
  }
  return { failures, lowered }
}

/** The entries a new baseline would raise or add (a person who really starts a new measure passes --allow-raise). */
export function raises(current, baseline) {
  return compare(current, baseline).failures
}

/** The baseline as text: one entry per line, keys sorted, so parallel branches merge. */
export function format(measured) {
  return `${JSON.stringify(measured, null, 2)}\n`
}
