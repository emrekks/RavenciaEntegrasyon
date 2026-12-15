// The element types each class can sit on, read from the TSX with the TypeScript parser, for the cascade model
// (cascade.mjs): a rule for `small` and a rule for `.rv-badge` cannot meet when every way the panel can give an element
// the class rv-badge gives it to a <span>.
//
// A class reaches an element at run time only as text the code holds: a string or template literal, an object key (an
// object of flags, a map read with Object.keys), a class built from a fixed start or end (`tone-${kind}`, 'tone-' + kind,
// `${kind}-tone`), an API value turned into a class (PENDING_REVIEW -> pending-review), or index.html. Every such source
// is followed to where its text ends up (`consumer`):
//   - the className of an element the JSX names (div, span…; Link and NavLink render <a>): that tag;
//   - any other attribute of such an element (title, aria-label, href, key…) or the text inside it, or the argument of
//     a DOM query (`querySelector('.x')` is a selector, not a class value): never a class, ignored;
//   - a `const` of the file (not exported): followed to every use of its name;
//   - a prop of a component of the panel (className or any other): followed into every component of that name, to
//     every use of the prop there (a destructured name, props.x, or {...rest} spread onto an element);
//   - anything else (a call, a return, state, an object, a function on the way, a component the sources do not define):
//     unknown.
// A class has KNOWN element types only when every source of it ends in known tags; one unknown source leaves the class
// unknown, and an unknown class pairs with every element type, as before. Comments and variable names are not sources:
// no code turns them into class text. A class that no source mentions at all (liveClassTest) is dead: no element.
//
// What this assumes: a class is never put together from two run-time values (`${a}-${b}`) nor taken from a string by
// slicing; the code does not read a class from the DOM and give it to another element; a component's props reach its
// markup only through its first parameter. The cascade check's own DOM oracle (cascade-oracle.mjs) checks the result
// against every element of every style-snapshot screen.
import { createRequire } from 'node:module'
import { liveClassTest } from './dead-selectors.mjs'

const require = createRequire(import.meta.url)
const ts = require('typescript')

const queryMethods = new Set(['querySelector', 'querySelectorAll', 'closest', 'matches', 'webkitMatchesSelector'])
const anchorComponents = new Set(['Link', 'NavLink'])
const word = /-?[_a-zA-Z][\w-]*/g
const IGNORE = 'ignore'
const intrinsic = tag => /^[a-z][\w-]*$/.test(tag)
const isExported = statement => statement?.modifiers?.some(modifier => modifier.kind === ts.SyntaxKind.ExportKeyword)

// Joins two ends: null (unknown) wins, IGNORE adds nothing, tag lists are merged.
const join = (a, b) => {
  if (a === null || b === null) return null
  if (a === IGNORE) return b
  if (b === IGNORE) return a
  return [...new Set([...a, ...b])]
}

// The identifier names whose place is not a use of a value: a property name (`x.name`, `{ name: … }`, `{ name: x } =`),
// a JSX attribute name, an import or export specifier, a declaration's own name.
function isUse(child) {
  const parent = child.parent
  if ((ts.isPropertyAccessExpression(parent) || ts.isQualifiedName(parent)) && parent.name === child) return false
  if ((ts.isPropertyAssignment(parent) || ts.isBindingElement(parent)) && parent.propertyName === child) return false
  if ((ts.isPropertyAssignment(parent) || ts.isMethodDeclaration(parent) || ts.isPropertyDeclaration(parent) || ts.isPropertySignature(parent)) && parent.name === child) return false
  if (ts.isJsxAttribute(parent) || ts.isImportSpecifier(parent) || ts.isExportSpecifier(parent) || ts.isImportClause(parent) || ts.isNamespaceImport(parent)) return false
  if ((ts.isFunctionDeclaration(parent) || ts.isVariableDeclaration(parent) || ts.isParameter(parent) || ts.isBindingElement(parent)) && parent.name === child) return false
  return true
}

// Identifiers of `name` inside `scope` that use a value (a shadowing name only adds uses: the answer can only widen).
const identifierIndex = new WeakMap()
function usesOf(scope, name, binding) {
  let index = identifierIndex.get(scope)
  if (!index) {
    index = new Map()
    const gather = child => { if (ts.isIdentifier(child)) { const list = index.get(child.text); if (list) list.push(child); else index.set(child.text, [child]) } ts.forEachChild(child, gather) }
    gather(scope)
    identifierIndex.set(scope, index)
  }
  return (index.get(name) ?? []).filter(child => child !== binding && isUse(child))
}

const unwrap = node => {
  let value = node
  while (value && (ts.isParenthesizedExpression(value) || ts.isAsExpression(value) || ts.isNonNullExpression(value) || ts.isSatisfiesExpression?.(value))) value = value.expression
  return value
}
const comparisons = new Set([ts.SyntaxKind.EqualsEqualsEqualsToken, ts.SyntaxKind.ExclamationEqualsEqualsToken, ts.SyntaxKind.EqualsEqualsToken, ts.SyntaxKind.ExclamationEqualsToken, ts.SyntaxKind.LessThanToken, ts.SyntaxKind.GreaterThanToken, ts.SyntaxKind.LessThanEqualsToken, ts.SyntaxKind.GreaterThanEqualsToken, ts.SyntaxKind.InstanceOfKeyword, ts.SyntaxKind.InKeyword])
// Methods whose arguments never come back as text (a key, a search, a test, a CSS property) and string methods whose
// result is no text (a boolean, a number).
const consumingMethods = new Set([...queryMethods, 'includes', 'has', 'get', 'delete', 'indexOf', 'lastIndexOf', 'startsWith', 'endsWith', 'test', 'exec', 'localeCompare', 'match', 'matchAll', 'search', 'split', 'setProperty', 'removeProperty', 'getPropertyValue', 'getItem', 'removeItem', 'getAttribute', 'hasAttribute', 'removeAttribute', 'getElementById', 'addEventListener', 'removeEventListener', 'postMessage'])
const numericMethods = new Set(['includes', 'startsWith', 'endsWith', 'indexOf', 'lastIndexOf', 'localeCompare', 'search', 'test', 'charCodeAt', 'codePointAt'])
// Global functions whose argument does not come back as text.
const consumingFunctions = new Set(['btoa', 'atob', 'Number', 'parseInt', 'parseFloat', 'Boolean', 'isNaN', 'isFinite', 'Symbol', 'fetch', 'clearTimeout', 'clearInterval'])
// DOM properties whose value is no class.
const plainProperties = new Set(['textContent', 'innerText', 'title', 'id', 'href', 'src', 'alt', 'download', 'value', 'placeholder', 'type', 'name', 'htmlFor'])

// How a text travels: `keys` when the walk follows the key names of an object rather than a text; `path`, the keys of the
// objects the text (or object) sits in, outermost last ({ a: { b: 'x' } } gives ['b', 'a']).
// A site: one element expression of the JSX (or one createElement call) that can give its element classes, as
// "tag@file:position". Every class that can land on a site may sit together with every other one that can.
const siteOf = (tag, node) => `${tag}@${node.getSourceFile().fileName}:${node.getStart()}`
// An expression that surely gives a number: a numeric literal, arithmetic, Math.*, Date.now(), .length, Number(…).
const isNumber = expression => {
  if (!expression) return false
  const value = unwrap(expression)
  if (ts.isNumericLiteral(value)) return true
  if (ts.isPrefixUnaryExpression(value) && [ts.SyntaxKind.MinusToken, ts.SyntaxKind.PlusToken].includes(value.operator)) return true
  if (ts.isBinaryExpression(value) && [ts.SyntaxKind.MinusToken, ts.SyntaxKind.AsteriskToken, ts.SyntaxKind.SlashToken, ts.SyntaxKind.PercentToken, ts.SyntaxKind.AsteriskAsteriskToken].includes(value.operatorToken.kind)) return true
  if (ts.isPropertyAccessExpression(value) && value.name.text === 'length') return true
  if (ts.isCallExpression(value) && /^(Math\.\w+|Date\.now|Number|parseInt|parseFloat|performance\.now)$/.test(value.expression.getText())) return true
  return false
}
// What follows (or precedes) a fixed part when a number is put there: digits, a point, a sign, e, NaN or Infinity.
const numberStart = /^(-?(\d|\.\d|Infinity)|NaN)/
const numberEnd = /(\d|NaN|Infinity)$/

// file:line of a node, for why().
const placeOf = node => `${node.getSourceFile().fileName}:${node.getSourceFile().getLineAndCharacterOfPosition(node.getStart()).line + 1}`
const tagOfSite = site => site.slice(0, site.indexOf('@'))
// What a component's caller hands in lands on the component's element in that caller's instance only: the site gets the
// caller's element appended ("…#caller", innermost first). Classes of two callers are never on one element; the
// component's own classes (no suffix) are on every instance (see sitesMeet in cascade-selector.mjs).
const forCaller = (end, opening) => Array.isArray(end) ? end.map(site => `${site}#${opening.getSourceFile().fileName}:${opening.getStart()}`) : end

// The path step of an array's elements.
const ELEMENT = '[]'
// Array methods: whose callback gets the elements; whose result is the same kind of array, one element, or no value.
const arrayCallbacks = new Set(['map', 'flatMap', 'forEach', 'filter', 'find', 'findLast', 'findIndex', 'findLastIndex', 'some', 'every', 'reduce', 'reduceRight', 'sort', 'toSorted'])
const arrayKeeps = new Set(['filter', 'slice', 'concat', 'sort', 'toSorted', 'reverse', 'toReversed', 'splice', 'flat', 'with'])
const arrayGives = new Set(['find', 'findLast', 'at', 'pop', 'shift'])
const arrayAnswers = new Set(['map', 'flatMap', 'forEach', 'findIndex', 'findLastIndex', 'some', 'every', 'includes', 'indexOf', 'lastIndexOf', 'push', 'unshift', 'reduce', 'reduceRight', 'keys', 'entries'])
const flowKey = (keys, path) => `${keys ? 'k' : 't'}${path.join('\u0001')}`

function createResolver(sourceFiles) {
  // Named functions of the panel (components too): function declarations and consts whose value is a function (also
  // through forwardRef/memo); every use of a name across the files; the JSX elements of each component.
  const functions = new Map()
  const uses = new Map()
  const usages = new Map()
  const push = (map, key, value) => { const list = map.get(key); if (list) list.push(value); else map.set(key, [value]) }
  for (const file of sourceFiles) {
    const visit = node => {
      if (ts.isJsxOpeningElement(node) || ts.isJsxSelfClosingElement(node)) push(usages, node.tagName.getText(), node)
      if (ts.isIdentifier(node) && isUse(node)) push(uses, node.text, node)
      if (ts.isFunctionDeclaration(node) && node.name) push(functions, node.name.text, node)
      else if (ts.isVariableDeclaration(node) && ts.isIdentifier(node.name) && node.initializer) {
        let value = unwrap(node.initializer)
        if (value && ts.isCallExpression(value) && /(^|\.)(forwardRef|memo|useCallback)$/.test(value.expression.getText())) value = unwrap(value.arguments[0])
        if (value && (ts.isArrowFunction(value) || ts.isFunctionExpression(value))) push(functions, node.name.text, value)
        else if (value && ts.isIdentifier(value) && /^[A-Z]/.test(node.name.text)) push(functions, node.name.text, { alias: value.text })
      }
      ts.forEachChild(node, visit)
    }
    visit(file)
  }

  // A name a file imports from a package (not a relative path) is not one of the panel's functions.
  const packageImports = new WeakMap()
  const fromPackage = identifier => {
    const file = identifier.getSourceFile()
    let names = packageImports.get(file)
    if (!names) {
      names = new Set()
      for (const statement of file.statements) {
        if (!ts.isImportDeclaration(statement) || !ts.isStringLiteral(statement.moduleSpecifier) || statement.moduleSpecifier.text.startsWith('.')) continue
        const clause = statement.importClause
        if (clause?.name) names.add(clause.name.text)
        if (clause?.namedBindings && ts.isNamedImports(clause.namedBindings)) for (const element of clause.namedBindings.elements) names.add(element.name.text)
        if (clause?.namedBindings && ts.isNamespaceImport(clause.namedBindings)) names.add(clause.namedBindings.name.text)
      }
      packageImports.set(file, names)
    }
    return names.has(identifier.getText().split('.')[0])
  }

  const memo = new Map()
  const nodeIds = new WeakMap()
  let nextId = 0
  const idOf = node => { let id = nodeIds.get(node); if (id === undefined) nodeIds.set(node, id = nextId++); return id }
  // A flow that comes back to itself (a value stored in state and read back) adds nothing new on the way round: the
  // inner visit answers IGNORE, and every result computed inside the loop (incomplete until the loop's start finishes)
  // is not kept.
  const running = []
  const remembered = (key, compute) => {
    if (memo.has(key)) return memo.get(key)
    const at = running.findIndex(frame => frame.key === key)
    if (at >= 0) { for (let index = at + 1; index < running.length; index += 1) running[index].partial = true; return IGNORE }
    const frame = { key, partial: false }
    running.push(frame)
    const result = compute()
    running.pop()
    if (!frame.partial) memo.set(key, result)
    return result
  }
  const all = (items, each) => {
    let result = IGNORE
    for (const item of items) { result = join(result, each(item)); if (result === null) return null }
    return result
  }

  // What lands on an element through an attribute `name` (or the spread of an object, `name` its key): className a class,
  // any other attribute nothing; a component's prop is followed into the component.
  function attributeEnd(opening, name, depth, keys, path) {
    const tagName = opening.tagName
    const tag = tagName.getText()
    if (name === 'key' || name === 'ref') return IGNORE
    if (intrinsic(tag) || anchorComponents.has(tag)) {
      if (name !== 'className') return IGNORE
      if (keys || path.length) return null
      return [siteOf(intrinsic(tag) ? tag : 'a', opening)]
    }
    if (fromPackage(tagName)) return null
    return forCaller(propEnd(tag, name, depth + 1, keys, path), opening)
  }

  // Where the prop `prop` of every component called `name` ends up; prop null with `keys`: where the prop names end up.
  function propEnd(name, prop, depth, keys = false, path = []) {
    if (prop === 'key' || prop === 'ref') return IGNORE
    return remembered(`prop\u0000${name}\u0000${prop}\u0000${flowKey(keys, path)}`, () => {
      const definitions = functions.get(name)
      if (!definitions?.length || depth > 10) return null
      return all(definitions, definition => definition.alias ? propEnd(definition.alias, prop, depth + 1, keys, path) : parameterEnd(definition, name, prop, depth, keys, path))
    })
  }

  // Where argument `index` of every function called `name` ends up (a rest parameter: the array that holds it).
  function argumentEnd(name, index, depth, keys, path) {
    return remembered(`argument\u0000${name}\u0000${index}\u0000${flowKey(keys, path)}`, () => {
      const definitions = functions.get(name)
      if (!definitions?.length || depth > 10) return null
      return all(definitions, definition => {
        if (definition.alias) return null
        const parameters = definition.parameters
        const rest = parameters.at(-1)?.dotDotDotToken ? parameters.at(-1) : null
        const parameter = index < parameters.length - (rest ? 1 : 0) ? parameters[index] : rest
        if (!parameter) return IGNORE
        if (!ts.isIdentifier(parameter.name)) return null
        return all(usesOf(definition.body ?? definition, parameter.name.text, parameter.name), use => consumer(use, depth + 1, keys, path))
      })
    })
  }

  // React state: the value given to useState(…) or to its setter (or returned by an updater) is the state variable, the
  // first name of `const [value, setValue] = useState(…)` in the same file. Null when the call is no such thing.
  function stateVariable(call) {
    const callee = unwrap(call.expression)
    const isState = node => node && ts.isCallExpression(node) && /(^|\.)(useState)$/.test(node.expression.getText())
    const variableOf = declaration => {
      if (!declaration || !ts.isVariableDeclaration(declaration) || !ts.isArrayBindingPattern(declaration.name) || !isState(unwrap(declaration.initializer))) return null
      const first = declaration.name.elements[0]
      return first && ts.isBindingElement(first) && ts.isIdentifier(first.name) ? first.name : undefined
    }
    if (isState(call)) {
      let declaration = call.parent
      while (declaration && (ts.isAsExpression(declaration) || ts.isParenthesizedExpression(declaration))) declaration = declaration.parent
      return variableOf(declaration)
    }
    if (!ts.isIdentifier(callee)) return null
    let found = null
    const visit = node => {
      if (found !== null) return
      if (ts.isVariableDeclaration(node) && ts.isArrayBindingPattern(node.name)) {
        const second = node.name.elements[1]
        if (second && ts.isBindingElement(second) && ts.isIdentifier(second.name) && second.name.text === callee.text) { const variable = variableOf(node); if (variable !== null) found = variable }
      }
      ts.forEachChild(node, visit)
    }
    visit(call.getSourceFile())
    return found
  }
  const stateEnd = (variable, depth, keys, path) => variable ? all(usesOf(variable.getSourceFile(), variable.text, variable), use => consumer(use, depth + 1, keys, path)) : null

  // Where the value a function returns ends up: every call of its name, the result of the .map() (or useMemo) it is the
  // callback of, or the state a useState updater sets.
  function returnEnd(fn, depth, keys, path) {
    return remembered(`return\u0000${idOf(fn)}\u0000${flowKey(keys, path)}`, () => {
      if (depth > 10) return null
      const holder = fn.parent
      if (holder && ts.isCallExpression(holder) && holder.arguments[0] === fn) { const variable = stateVariable(holder); if (variable !== null) return stateEnd(variable, depth, keys, path) }
      if (holder && ts.isCallExpression(holder) && holder.arguments[0] === fn && ((ts.isPropertyAccessExpression(holder.expression) && ['map', 'flatMap'].includes(holder.expression.name.text)) || /(^|\.)useMemo$/.test(holder.expression.getText()))) return consumer(holder, depth + 1, keys, path)
      let name = ts.isFunctionDeclaration(fn) ? fn.name?.text : null
      if (!name) {
        let declaration = fn.parent
        while (declaration && (ts.isParenthesizedExpression(declaration) || ts.isAsExpression(declaration) || (ts.isCallExpression(declaration) && /(^|\.)(forwardRef|memo|useCallback)$/.test(declaration.expression.getText())))) declaration = declaration.parent
        if (declaration && ts.isVariableDeclaration(declaration) && ts.isIdentifier(declaration.name)) name = declaration.name.text
      }
      if (!name) return null
      return all(uses.get(name) ?? [], use => {
        const parent = use.parent
        if (ts.isCallExpression(parent) && parent.expression === use) return consumer(parent, depth + 1, keys, path)
        // A component used as an element renders what it returns: text inside an element, no class.
        if ((ts.isJsxOpeningElement(parent) || ts.isJsxSelfClosingElement(parent) || ts.isJsxClosingElement(parent)) && parent.tagName === use) return IGNORE
        return null
      })
    })
  }

  // The tags `createElement(type, …)` can make: string literals, `a ?? b`, `a || b`, `c ? a : b`, and a destructured prop
  // of the component (`as`), whose values are the string literals every use of the component passes (none = the default).
  function elementTypesOf(expression, component, bindings) {
    expression = unwrap(expression)
    if (ts.isStringLiteral(expression) || ts.isNoSubstitutionTemplateLiteral(expression)) return intrinsic(expression.text) ? [expression.text] : null
    const either = (left, right) => {
      const a = elementTypesOf(left, component, bindings)
      const b = elementTypesOf(right, component, bindings)
      return a && b ? [...new Set([...a, ...b])] : null
    }
    if (ts.isBinaryExpression(expression) && [ts.SyntaxKind.QuestionQuestionToken, ts.SyntaxKind.BarBarToken].includes(expression.operatorToken.kind)) return either(expression.left, expression.right)
    if (ts.isConditionalExpression(expression)) return either(expression.whenTrue, expression.whenFalse)
    if (ts.isIdentifier(expression) && bindings?.has(expression.text) && component) {
      const prop = bindings.get(expression.text)
      const tags = new Set()
      for (const element of usages.get(component) ?? []) {
        if (element.attributes.properties.some(item => ts.isJsxSpreadAttribute(item))) return null
        const attribute = element.attributes.properties.find(item => ts.isJsxAttribute(item) && item.name.getText() === prop)
        if (!attribute) continue
        const value = attribute.initializer
        if (value && ts.isStringLiteral(value) && intrinsic(value.text)) tags.add(value.text)
        else return null
      }
      return [...tags]
    }
    return null
  }

  // Where the value given to parameter `index` of a function literal ends up.
  function parameterUses(callback, index, depth, keys, path) {
    const parameter = callback.parameters[index]
    if (!parameter) return IGNORE
    if (!ts.isIdentifier(parameter.name)) {
      // A destructured element ({ tone }) reads keys of it.
      if (!ts.isObjectBindingPattern(parameter.name) || !path.length) return null
      const element = parameter.name.elements.find(item => !item.dotDotDotToken && (item.propertyName ?? item.name).getText() === path.at(-1))
      const rest = parameter.name.elements.find(item => item.dotDotDotToken)
      const binding = element ?? rest
      if (!binding) return IGNORE
      if (!ts.isIdentifier(binding.name)) return null
      return all(usesOf(callback.body ?? callback, binding.name.text, binding.name), use => consumer(use, depth + 1, keys, element ? path.slice(0, -1) : path))
    }
    return all(usesOf(callback.body ?? callback, parameter.name.text, parameter.name), use => consumer(use, depth + 1, keys, path))
  }

  // Where a prop ends up inside one component: its destructured name, props.prop, or the props object (or its rest) handed
  // on whole, which carries the prop under its own key.
  function parameterEnd(fn, component, prop, depth, keys, path) {
    const parameter = fn.parameters?.[0]
    if (!parameter) return IGNORE
    const scope = fn.body ?? fn
    const objectUses = binding => all(usesOf(scope, binding.text, binding), use => consumer(use, depth + 1, keys, prop === null ? path : [...path, prop], component, fn))
    if (ts.isIdentifier(parameter.name)) return objectUses(parameter.name)
    if (!ts.isObjectBindingPattern(parameter.name)) return null
    const rest = parameter.name.elements.find(element => element.dotDotDotToken)
    if (prop !== null) {
      const element = parameter.name.elements.find(item => !item.dotDotDotToken && (item.propertyName ?? item.name).getText() === prop)
      if (element) return ts.isIdentifier(element.name) ? all(usesOf(scope, element.name.text, element.name), use => consumer(use, depth + 1, keys, path)) : null
    }
    if (!rest) return IGNORE
    return ts.isIdentifier(rest.name) ? objectUses(rest.name) : null
  }

  // Where the text (or, with `keys`, the key names of the object) at `node` ends up: a list of tags, IGNORE or null (see
  // the top of the file). It walks up the expression; each step keeps the value (concatenation, a branch of a condition,
  // an array, an object under a key, a string method like replace) or ends the walk. `component` and `fn` name the
  // component whose props object the walk started from, for a createElement type that is one of its props.
  function consumer(node, depth = 0, keys = false, path = [], component = null, fn = null) {
    if (depth > 24) return null
    for (let current = node, parent = node.parent; parent; current = parent, parent = parent.parent) {
      // Types are erased; module paths are no class.
      if (ts.isTypeNode(parent) || ts.isImportDeclaration(parent) || ts.isExportDeclaration(parent) || ts.isExternalModuleReference(parent)) return IGNORE
      if (ts.isCallExpression(parent)) {
        const callee = unwrap(parent.expression)
        if (callee.kind === ts.SyntaxKind.ImportKeyword) return IGNORE
        if (current === parent.expression) { if (keys || path.length) return null; continue }
        const index = parent.arguments.indexOf(current)
        if (index < 0) return null
        // createElement(type, props): every key is an attribute of the element(s) the type can be.
        if (/(^|\.)createElement$/.test(callee.getText()) && index === 1) {
          if (keys) return IGNORE
          if (!path.length) return null
          if (path.at(-1) !== 'className') return IGNORE
          if (path.length > 1) return null
          const bindings = fn && ts.isObjectBindingPattern(fn.parameters?.[0]?.name) ? new Map(fn.parameters[0].name.elements.filter(element => !element.dotDotDotToken && ts.isIdentifier(element.name)).map(element => [element.name.text, (element.propertyName ?? element.name).getText()])) : null
          const tags = elementTypesOf(parent.arguments[0], component, bindings)
          return tags && tags.map(tag => siteOf(tag, parent))
        }
        if (ts.isPropertyAccessExpression(callee)) {
          const method = callee.name.text
          if (consumingMethods.has(method) || callee.expression.getText() === 'console') return IGNORE
          if (method === 'setAttribute') return ts.isStringLiteral(parent.arguments[0]) && parent.arguments[0].text !== 'class' ? IGNORE : null
          if (keys || path.length) return null
          // The replacement of replace() and the parts of concat() become part of the result.
          if (((method === 'replace' || method === 'replaceAll') && index === 1) || method === 'concat') continue
          return null
        }
        if (index === 0) { const variable = stateVariable(parent); if (variable !== null) return stateEnd(variable, depth, keys, path) }
        if (ts.isIdentifier(callee)) {
          if (consumingFunctions.has(callee.text)) return IGNORE
          if (callee.text === 'String') { if (keys || path.length) return IGNORE; continue }
          if (fromPackage(callee)) return null
          return argumentEnd(callee.text, index, depth + 1, keys, path)
        }
        return null
      }
      if (ts.isNewExpression(parent)) return /^(Error|TypeError|RangeError|Date|URL|URLSearchParams|RegExp|Intl\.\w+)$/.test(parent.expression.getText()) ? IGNORE : null
      if (ts.isPropertyAccessExpression(parent)) {
        const name = parent.name.text
        const call = parent.parent
        const called = ts.isCallExpression(call) && call.expression === parent
        // An array (the value sits in its elements, ELEMENT last on the path): its methods.
        if (path.at(-1) === ELEMENT) {
          const inner = path.slice(0, -1)
          if (name === 'length') return IGNORE
          if (!called) return null
          // Elements handed to a callback's first parameter.
          const callback = unwrap(call.arguments[0])
          const handed = !arrayCallbacks.has(name) || !callback ? IGNORE
            : ts.isArrowFunction(callback) || ts.isFunctionExpression(callback) ? parameterUses(callback, name.startsWith('reduce') ? 1 : 0, depth, keys, inner)
              : ts.isIdentifier(callback) && consumingFunctions.has(callback.text) ? IGNORE
                : ts.isIdentifier(callback) && !fromPackage(callback) ? argumentEnd(callback.text, name.startsWith('reduce') ? 1 : 0, depth + 1, keys, inner)
                  : null
          if (handed === null) return null
          if (arrayKeeps.has(name)) return join(handed, consumer(call, depth + 1, keys, path, component, fn))
          if (arrayGives.has(name)) return join(handed, consumer(call, depth + 1, keys, inner, component, fn))
          if (name === 'join') return join(handed, keys || inner.length ? IGNORE : consumer(call, depth + 1, false, [], component, fn))
          if (arrayAnswers.has(name)) return handed
          return null
        }
        if (path.length) {
          // Reading a key of the object: ours gives the value one level out, any other key not ours.
          if (called) return null
          if (name !== path.at(-1)) return IGNORE
          path = path.slice(0, -1)
          continue
        }
        if (keys) return called ? null : IGNORE
        // A method called on the text: a test or a search gives no text, a change of it (replace, trim, join…) does.
        if (name === 'length' || (called && numericMethods.has(name))) return IGNORE
        continue
      }
      if (ts.isElementAccessExpression(parent)) {
        if (parent.argumentExpression === current) return IGNORE
        // An element or a key read by a computed name: it may be ours.
        if (path.length) { path = path.slice(0, -1); continue }
        if (keys) return IGNORE
        continue
      }
      if (ts.isBinaryExpression(parent)) {
        const operator = parent.operatorToken.kind
        if (comparisons.has(operator)) return IGNORE
        if (operator === ts.SyntaxKind.AmpersandAmpersandToken && parent.left === current) return IGNORE
        if (operator === ts.SyntaxKind.CommaToken && parent.left === current) return IGNORE
        if (operator === ts.SyntaxKind.EqualsToken) {
          if (parent.left === current) return IGNORE
          const target = unwrap(parent.left)
          if (!keys && !path.length && ts.isPropertyAccessExpression(target) && (plainProperties.has(target.name.text) || /\.(style|dataset)$/.test(target.expression.getText()))) return IGNORE
          // x = value: the value reaches every use of x in the file.
          if (ts.isIdentifier(target)) return remembered(`assign\u0000${idOf(target.getSourceFile())}\u0000${target.text}\u0000${flowKey(keys, path)}`, () => all(usesOf(target.getSourceFile(), target.text, target), use => consumer(use, depth + 1, keys, path, component, fn)))
          return null
        }
        // An object turned into text is "[object Object]".
        if (operator === ts.SyntaxKind.PlusToken && (keys || path.length)) return IGNORE
        if ([ts.SyntaxKind.PlusToken, ts.SyntaxKind.BarBarToken, ts.SyntaxKind.QuestionQuestionToken, ts.SyntaxKind.AmpersandAmpersandToken, ts.SyntaxKind.CommaToken].includes(operator)) continue
        return null
      }
      if (ts.isPrefixUnaryExpression(parent) || ts.isTypeOfExpression(parent) || ts.isVoidExpression(parent) || ts.isDeleteExpression(parent)) return IGNORE
      if (ts.isConditionalExpression(parent)) { if (parent.condition === current) return IGNORE; continue }
      if (ts.isParenthesizedExpression(parent) || ts.isAsExpression(parent) || ts.isNonNullExpression(parent) || ts.isSatisfiesExpression?.(parent) || ts.isTypeAssertionExpression(parent) || ts.isAwaitExpression(parent)) continue
      if (ts.isTemplateSpan(parent)) { if (keys || path.length) return IGNORE; continue }
      if (ts.isTemplateExpression(parent)) continue
      if (ts.isTaggedTemplateExpression(parent)) return null
      // An element of an array literal; a spread of an array into one keeps its elements.
      if (ts.isArrayLiteralExpression(parent)) { path = [...path, ELEMENT]; continue }
      if (ts.isSpreadElement(parent)) { if (path.at(-1) !== ELEMENT || !ts.isArrayLiteralExpression(parent.parent)) return null; path = path.slice(0, -1); continue }
      if (ts.isForOfStatement(parent) && parent.expression === current) {
        if (path.at(-1) !== ELEMENT) return null
        const declaration = parent.initializer
        const variable = ts.isVariableDeclarationList(declaration) ? declaration.declarations[0]?.name : null
        if (!variable || !ts.isIdentifier(variable)) return null
        return all(usesOf(parent, variable.text, variable), use => consumer(use, depth + 1, keys, path.slice(0, -1), component, fn))
      }
      if (ts.isPropertyAssignment(parent) || ts.isShorthandPropertyAssignment(parent)) {
        // A key of an object: follow the object's keys. A value: it now sits under that key.
        if (ts.isPropertyAssignment(parent) && parent.name === current) return keys || path.length ? null : consumer(parent.parent, depth + 1, true, [], component, fn)
        const name = parent.name
        if (!ts.isObjectLiteralExpression(parent.parent) || ts.isComputedPropertyName(name) || ts.isPrivateIdentifier(name)) return null
        path = [...path, name.getText().replace(/^['"]|['"]$/g, '')]
        continue
      }
      if (ts.isSpreadAssignment(parent) || ts.isObjectLiteralExpression(parent)) continue
      if (ts.isVariableDeclaration(parent)) {
        if (parent.initializer !== current) return null
        const list = parent.parent
        // const [a, b] = array: each name is an element.
        if (ts.isArrayBindingPattern(parent.name)) {
          if (path.at(-1) !== ELEMENT) return null
          return all(parent.name.elements, element => {
            if (ts.isOmittedExpression(element)) return IGNORE
            if (!ts.isIdentifier(element.name)) return null
            return all(usesOf(parent.getSourceFile(), element.name.text, element.name), use => consumer(use, depth + 1, keys, element.dotDotDotToken ? path : path.slice(0, -1), component, fn))
          })
        }
        // const { a, b: c } = object: the value under key a is the constant a.
        if (ts.isObjectBindingPattern(parent.name)) {
          if (!path.length) return null
          const element = parent.name.elements.find(item => !item.dotDotDotToken && (item.propertyName ?? item.name).getText() === path.at(-1))
          const rest = parent.name.elements.find(item => item.dotDotDotToken)
          if (!element && !rest) return IGNORE
          const binding = element ?? rest
          if (!ts.isIdentifier(binding.name)) return null
          const inner = element ? path.slice(0, -1) : path
          return all(usesOf(parent.getSourceFile(), binding.name.text, binding.name), use => consumer(use, depth + 1, keys, inner, component, fn))
        }
        if (!ts.isIdentifier(parent.name)) return null
        // An exported constant: its uses in every file.
        const scope = isExported(list.parent) ? null : parent.getSourceFile()
        return remembered(`const\u0000${idOf(parent)}\u0000${flowKey(keys, path)}`, () => all(scope ? usesOf(scope, parent.name.text, parent.name) : uses.get(parent.name.text) ?? [], use => consumer(use, depth + 1, keys, path, component, fn)))
      }
      if (ts.isJsxAttribute(parent)) return attributeEnd(parent.parent.parent, parent.name.getText(), depth, keys, path)
      if (ts.isJsxExpression(parent)) {
        if (ts.isJsxAttribute(parent.parent)) continue
        const element = parent.parent
        if (ts.isJsxElement(element) || ts.isJsxFragment(element)) {
          const tag = ts.isJsxElement(element) ? element.openingElement.tagName.getText() : ''
          // Text inside an element (or a fragment, which puts it in its parent) is no class.
          if (!tag || intrinsic(tag) || anchorComponents.has(tag)) return IGNORE
          if (fromPackage(element.openingElement.tagName)) return null
          return forCaller(propEnd(tag, 'children', depth + 1, keys, path), element.openingElement)
        }
        return null
      }
      // {...object} on an element: each key is an attribute (or a prop of the component).
      if (ts.isJsxSpreadAttribute(parent)) {
        const opening = parent.parent.parent
        const tag = opening.tagName.getText()
        if (keys) {
          if (intrinsic(tag) || anchorComponents.has(tag)) return IGNORE
          if (fromPackage(opening.tagName)) return null
          return forCaller(propEnd(tag, null, depth + 1, true, []), opening)
        }
        if (!path.length) return null
        return attributeEnd(opening, path.at(-1), depth, false, path.slice(0, -1))
      }
      if (ts.isReturnStatement(parent)) {
        let owner = parent.parent
        while (owner && !ts.isFunctionLike(owner)) owner = owner.parent
        return owner ? returnEnd(owner, depth + 1, keys, path) : null
      }
      if (ts.isArrowFunction(parent) && parent.body === current) return returnEnd(parent, depth + 1, keys, path)
      if (ts.isFunctionLike(parent)) return null
      if (ts.isThrowStatement(parent) || ts.isCaseClause(parent) || ts.isSwitchStatement(parent) || ts.isIfStatement(parent) || ts.isWhileStatement(parent) || ts.isDoStatement(parent) || ts.isForStatement(parent) || ts.isExpressionStatement(parent)) return IGNORE
      if (ts.isStatement(parent) || ts.isSourceFile(parent) || ts.isEnumMember(parent) || ts.isClassElement(parent)) return null
    }
    return null
  }
  return { consumer, fromPackage, propsNames: tag => propEnd(tag, null, 1, true, []) }
}


// Every place in one file that can give an element a class: `mentions` ({ text, end }) and `starts`/`ends`, the fixed
// start or end of a class built at run time ({ text, end }): the word right before a ${…} or in a string joined with `+`
// (`tone-${kind}`, 'tone-' + kind, any string that ends with a hyphen) and the word right after one (`${kind}-tone`, any
// string that starts with a hyphen). `end` is what `consumer` says.
function scanFile(file, { consumer, fromPackage, propsNames }) {
  const mentions = []
  const starts = []
  const ends = []
  // numberBefore / numberAfter: the value next to the text is surely a number, so the class goes on (or came) with digits.
  const edges = (value, afterValue, beforeValue, end, where, numberBefore = false, numberAfter = false) => {
    if (end === IGNORE) return
    // A class is one whitespace-separated token: a start that follows a quote or any other character is no class start.
    const head = /^[\w-]*[a-zA-Z][\w-]*(?=\s|$)/.exec(value)?.[0]
    const tail = /(?:^|\s)(-?[_a-zA-Z][\w-]*)$/.exec(value)?.[1]
    if (afterValue && head) ends.push({ text: head, end, where, numeric: numberBefore })
    if (beforeValue && tail) starts.push({ text: tail, end, where, numeric: numberAfter })
  }
  const visit = node => {
    const kind = node.kind
    if (ts.isStringLiteral(node) || ts.isNoSubstitutionTemplateLiteral(node)) {
      const end = consumer(node)
      if (end !== IGNORE) for (const match of node.text.matchAll(word)) mentions.push({ text: match[0], end, where: placeOf(node) })
      // A string joined with + to something else: both its ends may be part of a longer class.
      const parent = node.parent
      const joined = ts.isBinaryExpression(parent) && [ts.SyntaxKind.PlusToken, ts.SyntaxKind.PlusEqualsToken].includes(parent.operatorToken.kind)
      edges(node.text, joined || /^-/.test(node.text), joined || /-$/.test(node.text), end, placeOf(node))
    } else if (kind === ts.SyntaxKind.TemplateHead || kind === ts.SyntaxKind.TemplateMiddle || kind === ts.SyntaxKind.TemplateTail) {
      const end = consumer(kind === ts.SyntaxKind.TemplateHead ? node.parent : node.parent.parent)
      if (end !== IGNORE) for (const match of node.text.matchAll(word)) mentions.push({ text: match[0], end, where: placeOf(node) })
      // The text next to a ${…} may be part of a longer class.
      // The ${…} before this text (a middle or tail) and the one after it (a head or middle).
      const span = kind === ts.SyntaxKind.TemplateHead ? null : node.parent
      const spans = kind === ts.SyntaxKind.TemplateHead ? node.parent.templateSpans : span.parent.templateSpans
      const before = span ? span.expression : null
      const after = kind === ts.SyntaxKind.TemplateHead ? spans[0]?.expression : kind === ts.SyntaxKind.TemplateMiddle ? spans[spans.indexOf(span) + 1]?.expression : null
      edges(node.text, kind !== ts.SyntaxKind.TemplateHead, kind !== ts.SyntaxKind.TemplateTail, end, placeOf(node), isNumber(before), isNumber(after))
    } else if (ts.isIdentifier(node) || ts.isPrivateIdentifier(node)) {
      // An object key is text at run time once the object's keys are read (Object.keys, for…in): followed with the object.
      // A class or enum member stays unknown; a component's prop name follows the props object. A variable is no text.
      const parent = node.parent
      const objectKey = (ts.isPropertyAssignment(parent) || ts.isMethodDeclaration(parent) || ts.isGetAccessor(parent) || ts.isSetAccessor(parent) || ts.isShorthandPropertyAssignment(parent)) && parent.name === node && ts.isObjectLiteralExpression(parent.parent)
      const member = (ts.isMethodDeclaration(parent) || ts.isGetAccessor(parent) || ts.isSetAccessor(parent) || ts.isPropertyDeclaration(parent) || ts.isEnumMember(parent)) && parent.name === node && !objectKey
      const componentProp = ts.isJsxAttribute(parent) && parent.name === node && !intrinsic(parent.parent.parent.tagName.getText())
      if (objectKey) mentions.push({ text: node.text, end: consumer(parent.parent, 0, true), where: `key at ${placeOf(node)}` })
      else if (member) mentions.push({ text: node.text, end: null, where: `member at ${placeOf(node)}` })
      else if (componentProp) {
        const tag = parent.parent.parent.tagName.getText()
        mentions.push({ text: node.text, end: anchorComponents.has(tag) || fromPackage(parent.parent.parent.tagName) ? null : propsNames(tag), where: `prop name at ${placeOf(node)}` })
      }
    }
    ts.forEachChild(node, visit)
  }
  visit(file)
  return { mentions, starts, ends }
}

/**
 * The element types each class can sit on: `get(name)` gives a Set of tags, an empty Set for a dead class, null when
 * unknown; `sites(name)` the element expressions that can carry it, the same way. Two classes can be on one element only
 * when they share a site (or one is unknown). `source` is the usual { read, list } (cascade.mjs), indexHtml the page's index.html.
 */
export function classElementTypes(source, indexHtml = '') {
  const names = source.list().filter(file => !/\.test\.tsx?$/.test(file))
  const isLive = liveClassTest(source, null, indexHtml)
  const words = new Set()
  const files = names.map(name => {
    const text = source.read(name)
    for (const match of text.match(/[A-Za-z_][\w-]*/g) ?? []) words.add(match)
    return ts.createSourceFile(name, text, ts.ScriptTarget.Latest, true, name.endsWith('.tsx') ? ts.ScriptKind.TSX : ts.ScriptKind.TS)
  })
  const resolver = createResolver(files)
  const sitesByClass = new Map()
  const unknown = new Set()
  const unknownWhere = new Map()
  const starts = []
  const ends = []
  for (const file of files) {
    const scanned = scanFile(file, resolver)
    for (const { text: name, end, where } of scanned.mentions) {
      if (end === IGNORE) continue
      if (end === null) { unknown.add(name); const list = unknownWhere.get(name) ?? []; if (list.length < 5) list.push(where); unknownWhere.set(name, list); continue }
      const set = sitesByClass.get(name) ?? new Set()
      for (const site of end) set.add(site)
      sitesByClass.set(name, set)
    }
    starts.push(...scanned.starts)
    ends.push(...scanned.ends)
  }
  for (const match of indexHtml.match(/[A-Za-z_][\w-]*/g) ?? []) { unknown.add(match); words.add(match) }
  // A class an API value can turn into (PENDING_REVIEW -> pending-review): unknown.
  for (const value of words) {
    const lower = value.toLowerCase()
    if (lower !== value) unknown.add(lower)
    // Turkish lower case (Hepsiburada -> hepsıburada) as toLocaleLowerCase('tr-TR') makes it.
    const turkish = value.toLocaleLowerCase('tr-TR')
    if (turkish !== value) { unknown.add(turkish); unknown.add(turkish.replaceAll('_', '-')) }
    const upperTurkish = value.toLocaleUpperCase('tr-TR')
    if (upperTurkish !== value) unknown.add(upperTurkish)
    const kebab = lower.replaceAll('_', '-')
    if (kebab !== value) unknown.add(kebab)
  }
  // The run-time builders that can make the class: a fixed start or end it has, unless a number stands next to it and
  // the rest of the class cannot be one.
  const builtBy = name => [
    ...starts.filter(({ text, numeric }) => name !== text && name.startsWith(text) && (!numeric || numberStart.test(name.slice(text.length)))),
    ...ends.filter(({ text, numeric }) => name !== text && name.endsWith(text) && (!numeric || numberEnd.test(name.slice(0, -text.length)))),
  ]
  const cache = new Map()
  const sites = name => {
    if (cache.has(name)) return cache.get(name)
    let result
    // An unknown source first: liveClassTest does not know a Turkish lower case (hepsıburada) either.
    if (unknown.has(name)) result = null
    else if (!isLive(name)) result = new Set()
    else {
      result = new Set(sitesByClass.get(name) ?? [])
      // A class built at run time from a fixed start or end: each such site may make this class on its element.
      const built = builtBy(name)
      for (const { end } of built) { if (end === null) { result = null; break } for (const site of end) result.add(site) }
    }
    cache.set(name, result)
    return result
  }
  const tagCache = new Map()
  return {
    /** The tags the class can sit on: a Set, empty for a dead class, null when unknown. */
    get(name) {
      if (!tagCache.has(name)) { const found = sites(name); tagCache.set(name, found && new Set([...found].map(tagOfSite))) }
      return tagCache.get(name)
    },
    /** The sites (element expressions) that can carry the class: a Set, empty for a dead class, null when unknown. */
    sites,
    /** Why a class is unknown, for a person reading the model: the sources that cannot be followed. */
    why(name) {
      if (sites(name) !== null) return []
      const reasons = []
      if (unknown.has(name)) reasons.push(...(unknownWhere.get(name) ?? ['an API value, index.html or a lower-case form of a word']))
      for (const { text, end, where } of builtBy(name)) if (end === null) reasons.push(`built from "${text}" at ${where}`)
      return reasons
    },
  }
}
