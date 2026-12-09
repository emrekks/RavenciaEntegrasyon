// The measures and the comparison of the size ratchet (check-size.mjs), kept free of file access so the barrier itself can be
// tested (scripts/size-lib.test.mjs). The mirror of the C# CodeSizeRatchetTests: existing debt may not grow and no new debt may
// start. The baseline is one entry per line and keyed by file (and function name), so two parallel branches that shrink
// different things touch different lines and merge without a conflict.
import { createRequire } from 'node:module'

const ts = createRequire(import.meta.url)('typescript')

/** The thresholds, chosen from the distribution of src on 9 Dec 2026 (5 files over 1000 lines, 31 functions over 250). */
export const limits = { lineLength: 250, functionLines: 300, fileLines: 800 }

/** Generated code that is not hand-written: out of the scan. */
export const generated = new Set(['src/api-types.ts', 'src/shared/api-types.ts'])
export const isGenerated = path => generated.has(path) || path.endsWith('/api-types.ts')

/** The lines of a text, as on Linux and Windows alike: a final newline ends the last line, \r\n and \n both split. */
export const lines = text => text.replace(/\r?\n$/, '').split(/\r?\n/)

/**
 * The measures of one file: its line count, the number of lines longer than the limit and the length of every function body over
 * the limit, keyed by name (the same name twice in a file keeps the longer; a function without a name is named after the
 * nearest named function around it, `outer/<anonymous>`).
 */
export function measureFile(path, text) {
  const all = lines(text)
  const longLines = all.filter(line => line.length > limits.lineLength).length
  const functions = {}
  const source = ts.createSourceFile(path, text, ts.ScriptTarget.Latest, true, path.endsWith('x') ? ts.ScriptKind.TSX : ts.ScriptKind.TS)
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
      const size = end - start + 1
      if (size > limits.functionLines) functions[name] = Math.max(functions[name] ?? 0, size)
    }
    ts.forEachChild(node, child => visit(child, current))
  }
  visit(source, '')
  return { fileLines: all.length, longLines, functions }
}

/** The debt of the whole tree, `{ files: {path: lines}, longLines: {path: n}, functions: {'path#name': lines} }`, keys sorted. */
export function measureAll(sources) {
  const result = { files: {}, longLines: {}, functions: {} }
  for (const [path, text] of Object.entries(sources).sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0))) {
    if (isGenerated(path)) continue
    const measured = measureFile(path, text)
    if (measured.fileLines > limits.fileLines) result.files[path] = measured.fileLines
    if (measured.longLines > 0) result.longLines[path] = measured.longLines
    for (const [name, size] of Object.entries(measured.functions).sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0))) result.functions[`${path}#${name}`] = size
  }
  return result
}

const kinds = {
  files: ['file', `lines (limit ${limits.fileLines})`],
  longLines: ['file', `lines longer than ${limits.lineLength} characters`],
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
