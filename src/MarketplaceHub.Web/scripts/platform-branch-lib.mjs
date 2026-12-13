// The measure and the comparison of the web platform-branch ratchet (check-platform-branches.mjs), free of file access so the
// barrier itself can be tested (src/shared/platform-branch-guard.test.mjs). The mirror of the C# PlatformBranchArchitectureTests:
// the number of places that decide by a marketplace code may only shrink; a branch belongs in the platform profile (a data field)
// or in the one module that names the platforms (src/shared/platform-names.ts).
//
// A platform code is a string literal exactly equal to TRENDYOL, HEPSIBURADA, N11, PAZARAMA, PTTAVM, SHOPIFY or TRENDYOL_EFATURAM.
// A branch is one of these places, one per literal unless said otherwise (found with the TypeScript AST, so comments and text do not count):
//   comparison   x === 'N11', 'N11' !== x (also == and !=)
//   case label   case 'N11': (one per label)
//   membership   x.includes('N11'), .indexOf('N11'), .has('N11')  (the literal is the argument)
//   code list    ['N11', 'PTTAVM'].includes(x), .some(...), .indexOf(x): one per array literal that holds a code and is the receiver of such a call;
//                new Set(['N11', 'PTTAVM']): one per Set built from an array literal holding a code
// Not counted: a code as a value (an object key or value, a function argument, a returned or assigned constant, a display-name table),
// tests (*.test.*, *.spec.*, src/test/), type files and the module that defines the codes.
import { createRequire } from 'node:module'

const ts = createRequire(import.meta.url)('typescript')

export const platformCodes = new Set(['TRENDYOL', 'HEPSIBURADA', 'N11', 'PAZARAMA', 'PTTAVM', 'SHOPIFY', 'TRENDYOL_EFATURAM'])

/** The one module that legitimately defines the codes and their names. */
export const excluded = new Set(['src/shared/platform-names.ts', 'src/shared/api-types.ts', 'src/api-types.ts'])

/** Whether a path (relative to the web root, forward slashes) is scanned. */
export function isScanned(path) {
  if (!/^src\/.*\.tsx?$/.test(path) || path.endsWith('.d.ts')) return false
  if (excluded.has(path) || path.startsWith('src/test/')) return false
  return !/\.(test|spec)\.[cm]?[jt]sx?$/.test(path)
}

const isCode = node => node && (ts.isStringLiteral(node) || ts.isNoSubstitutionTemplateLiteral(node)) && platformCodes.has(node.text)
const equality = new Set([ts.SyntaxKind.EqualsEqualsEqualsToken, ts.SyntaxKind.ExclamationEqualsEqualsToken, ts.SyntaxKind.EqualsEqualsToken, ts.SyntaxKind.ExclamationEqualsToken])
const argumentMethods = new Set(['includes', 'indexOf', 'has'])
const listMethods = new Set(['includes', 'indexOf', 'some', 'every', 'find', 'findIndex', 'filter'])
const holdsCode = array => array.elements.some(isCode)
const unwrap = node => { while (node && (ts.isParenthesizedExpression(node) || ts.isAsExpression(node) || ts.isNonNullExpression(node) || ts.isSatisfiesExpression?.(node))) node = node.expression; return node }

/** The platform branches of one file, as [{ line, form }]. */
export function scan(path, text) {
  const source = ts.createSourceFile(path, text, ts.ScriptTarget.Latest, true, path.endsWith('x') ? ts.ScriptKind.TSX : ts.ScriptKind.TS)
  const hits = []
  const add = (node, form) => hits.push({ line: source.getLineAndCharacterOfPosition(node.getStart(source)).line + 1, form })
  const visit = node => {
    if (ts.isBinaryExpression(node) && equality.has(node.operatorToken.kind)) {
      if (isCode(unwrap(node.left))) add(node.left, 'comparison')
      if (isCode(unwrap(node.right))) add(node.right, 'comparison')
    } else if (ts.isCaseClause(node) && isCode(unwrap(node.expression))) {
      add(node.expression, 'case')
    } else if (ts.isCallExpression(node)) {
      const callee = unwrap(node.expression)
      if (ts.isPropertyAccessExpression(callee)) {
        const method = callee.name.text
        if (argumentMethods.has(method) && node.arguments.some(argument => isCode(unwrap(argument)))) add(node, 'membership')
        const receiver = unwrap(callee.expression)
        if (listMethods.has(method) && ts.isArrayLiteralExpression(receiver) && holdsCode(receiver)) add(receiver, 'list')
      }
    } else if (ts.isNewExpression(node) && ts.isIdentifier(node.expression) && node.expression.text === 'Set') {
      const first = node.arguments?.[0] && unwrap(node.arguments[0])
      if (first && ts.isArrayLiteralExpression(first) && holdsCode(first)) add(first, 'list')
    }
    ts.forEachChild(node, visit)
  }
  visit(source)
  return hits
}

/** Per-file counts for a { path: text } map; files without a branch are left out. */
export function measureAll(sources) {
  const files = {}
  for (const [path, text] of Object.entries(sources)) {
    if (!isScanned(path)) continue
    const count = scan(path, text).length
    if (count > 0) files[path] = count
  }
  return files
}

/** failures: files whose count rose or that start with branches; lowered: files whose count fell or that no longer have any. */
export function compare(current, baseline) {
  const failures = []
  const lowered = []
  for (const [file, count] of Object.entries(current)) {
    const recorded = baseline[file]
    if (recorded === undefined) failures.push(`${file}: ${count} platform branch(es) in a file that had none (a branch on a marketplace code: move it into the platform profile or platform-names.ts)`)
    else if (count > recorded) failures.push(`${file}: ${count} platform branches, baseline ${recorded}`)
    else if (count < recorded) lowered.push(`${file}: ${count} < ${recorded}`)
  }
  for (const [file, recorded] of Object.entries(baseline)) if (current[file] === undefined) lowered.push(`${file}: 0 < ${recorded}`)
  return { failures, lowered }
}

/** The baseline file text: one file per line, keys sorted, so parallel branches that lower different files merge. */
export function format(files) {
  const entries = Object.keys(files).sort().map(file => `    ${JSON.stringify(file)}: ${files[file]}`)
  return `{\n  "files": {\n${entries.join(',\n')}\n  }\n}\n`
}
