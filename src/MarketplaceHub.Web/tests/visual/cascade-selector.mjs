// Selector and media facts for the cascade model (cascade.mjs): what the element a selector styles (its subject) must
// be, and when two subjects or two media conditions can never hold at once. Every answer errs one way: "may meet". Only
// what is proved apart is called apart; a selector or a media query this file cannot read meets everything.
import { createRequire } from 'node:module'

const require = createRequire(import.meta.url)
const csstree = require('css-tree')

// Pseudo-elements a single colon still names (CSS2); every other single-colon name is a pseudo-class.
const legacyPseudoElements = new Set(['before', 'after', 'first-line', 'first-letter'])
// :is() and its aliases: the element matches one of the branches.
const anyOf = new Set(['is', 'where', 'matches', '-webkit-any', '-moz-any'])
// Pseudo-classes no element has together with the other one of the pair, whatever its markup.
const exclusiveStates = [['enabled', 'disabled'], ['read-only', 'read-write'], ['required', 'optional'], ['valid', 'invalid'], ['in-range', 'out-of-range'], ['link', 'visited'], ['placeholder-shown', 'autofill']].filter(([a, b]) => a !== 'placeholder-shown' || b !== 'autofill')

const emptyCompound = () => ({ type: null, classes: [], ids: [], attributes: [], states: [], negations: [] })

// One compound (no combinator) into its parts. `:is()` branches come back in `branches` (one list per :is()), each a
// list of subjects. Returns null for a compound this model does not read (nesting selector).
function readCompound(nodes) {
  const compound = emptyCompound()
  let pseudo = ''
  const branches = []
  for (const node of nodes) {
    switch (node.type) {
      case 'TypeSelector': if (node.name !== '*') compound.type = node.name.replace(/^.*\|/, '').toLowerCase(); break
      case 'ClassSelector': compound.classes.push(node.name); break
      case 'IdSelector': compound.ids.push(node.name); break
      case 'AttributeSelector':
        compound.attributes.push({ name: node.name.name.toLowerCase(), matcher: node.matcher ?? null, value: node.value ? (node.value.type === 'String' ? node.value.value : node.value.name) : null })
        break
      case 'PseudoElementSelector': pseudo = node.name.toLowerCase(); break
      case 'PseudoClassSelector': {
        const name = node.name.toLowerCase()
        const list = node.children?.first?.type === 'SelectorList' ? node.children.first : null
        if (legacyPseudoElements.has(name)) pseudo = name
        else if (anyOf.has(name) && list) branches.push(list.children.toArray().flatMap(branch => readSelector(branch).alternatives))
        else if (name === 'not' && list) {
          // Only a branch that is one compound can be checked against the other subject; others narrow nothing.
          const simple = list.children.toArray().filter(branch => !branch.children.some(child => child.type === 'Combinator')).map(branch => readCompound(branch.children.toArray()))
          const negation = simple.filter(item => item && !item.pseudo && !item.branches.length).map(item => item.compound)
          if (negation.length) compound.negations.push(negation)
        } else if (name === 'root') { if (compound.type && compound.type !== 'html') compound.impossible = true; compound.type = 'html' }
        // :has(), :nth-child(… of S), :host()… do not narrow the element by what this model reads.
        else if (!node.children) compound.states.push(name)
        break
      }
      case 'NestingSelector': return null
      default: break
    }
  }
  return { compound, pseudo, branches }
}

// Merges two compound constraints on one element; null when they cannot hold together on any element.
function merge(a, b) {
  if (a.type && b.type && a.type !== b.type) return null
  return { type: a.type ?? b.type, classes: [...a.classes, ...b.classes], ids: [...a.ids, ...b.ids], attributes: [...a.attributes, ...b.attributes], states: [...a.states, ...b.states], negations: [...a.negations, ...b.negations], within: [...(a.within ?? []), ...(b.within ?? [])] }
}

const classesOf = nodes => nodes.filter(node => node.type === 'ClassSelector').map(node => node.name)
// Classes an ancestor compound needs (outside parentheses), for cascade-report's markup check.
const ancestorClasses = compounds => compounds.flatMap(compound => classesOf(compound))

// A complex selector (a csstree Selector) into its subject: alternatives (one per combination of :is() branches), the
// pseudo-element, and `within`, the classes the compounds before the subject name.
function readSelector(selector) {
  const nodes = selector.children.toArray()
  const compounds = [[]]
  for (const node of nodes) {
    if (node.type === 'Combinator') compounds.push([])
    else compounds.at(-1).push(node)
  }
  const read = readCompound(compounds.at(-1))
  if (!read) return { alternatives: [{ ...emptyCompound(), within: [], unparsed: true }], pseudo: '', unparsed: true }
  const within = ancestorClasses(compounds.slice(0, -1))
  let alternatives = read.compound.impossible ? [] : [{ ...read.compound, within }]
  for (const group of read.branches) {
    alternatives = alternatives.flatMap(base => group.map(branch => merge(base, branch)).filter(Boolean))
  }
  return { alternatives, pseudo: read.pseudo, unparsed: alternatives.some(alternative => alternative.unparsed) }
}

const subjectCache = new Map()
/**
 * The subject of a selector: { alternatives, pseudo, classes, unclassed, unparsed }. Each alternative lists what the
 * element must have: type (null = any), classes, ids, attributes, states (pseudo-classes without arguments), negations
 * (each a list of compounds from one :not(), of which the element matches none), and `within`, the ancestor classes the
 * selector names. No alternative = the selector matches nothing. An unreadable selector is one alternative that
 * requires nothing and has `unparsed`, which meets every other selector, whatever its pseudo-element.
 */
export function subject(selector) {
  let found = subjectCache.get(selector)
  if (found) return found
  let read
  try {
    const ast = csstree.parse(selector, { context: 'selector', positions: false, onParseError: error => { throw error } })
    read = readSelector(ast)
  } catch {
    read = { alternatives: [{ ...emptyCompound(), within: [], unparsed: true }], pseudo: '', unparsed: true }
  }
  found = { ...read, classes: [...new Set(read.alternatives.flatMap(alternative => alternative.classes))], unclassed: read.unparsed || read.alternatives.some(alternative => !alternative.classes.length) }
  subjectCache.set(selector, found)
  return found
}

// The element types an alternative can be, from its type and its classes' known types (null = any).
export function tagsOf(alternative, types) {
  let tags = alternative.type ? new Set([alternative.type]) : null
  for (const name of alternative.classes) {
    const known = types?.get(name)
    if (!known) continue
    tags = tags ? new Set([...tags].filter(tag => known.has(tag))) : new Set(known)
  }
  return tags
}

// Two sites (cascade-markup.mjs) are one element when they are the same element expression in the same instance: equal,
// or one is the other seen from further out (a component's own class "S" is on every instance "S#caller").
const siteMeets = (a, b) => a === b || b.startsWith(`${a}#`) || a.startsWith(`${b}#`)
// The sites both lists allow, each as the more specific of the two.
function bothSites(left, right) {
  const found = new Set()
  for (const a of left) for (const b of right) if (siteMeets(a, b)) found.add(a.length >= b.length ? a : b)
  return found
}
/** True when some site of one list is a site of the other. */
export const sitesMeet = (left, right) => [...left].some(a => [...right].some(b => siteMeets(a, b)))

// The sites (element expressions of the TSX, cascade-markup.mjs) that can carry every class of an alternative: the
// intersection over its classes whose sites are known; null when none is known (or the types have no sites).
export function sitesOf(alternative, types) {
  if (!types?.sites) return null
  let sites = null
  for (const name of alternative.classes) {
    const known = types.sites(name)
    if (!known) continue
    sites = sites ? bothSites(sites, known) : new Set(known)
  }
  return sites
}

// Can an element have both attribute conditions? Values are compared case-insensitively (an attribute whose values are
// case-insensitive in HTML, like type, then still counts as possibly equal).
function attributesMeet(a, b) {
  if (a.name !== b.name || a.matcher === null || b.matcher === null) return true
  if (a.matcher !== '=' && b.matcher !== '=') return true
  const [exact, other] = a.matcher === '=' ? [a, b] : [b, a]
  const value = String(exact.value).toLowerCase()
  const wanted = String(other.value).toLowerCase()
  switch (other.matcher) {
    case '=': return value === wanted
    case '^=': return wanted !== '' && value.startsWith(wanted)
    case '$=': return wanted !== '' && value.endsWith(wanted)
    case '*=': return wanted !== '' && value.includes(wanted)
    case '~=': return value.split(/\s+/).includes(wanted)
    case '|=': return value === wanted || value.startsWith(`${wanted}-`)
    default: return true
  }
}

// Does every element that satisfies `alternative` also satisfy the compound `required`? (Only what is read for sure.)
function implies(alternative, required, types) {
  if (required.negations.length) return false
  if (required.type && alternative.type !== required.type) {
    const tags = tagsOf(alternative, types)
    if (!tags || tags.size === 0 || [...tags].some(tag => tag !== required.type)) return false
  }
  if (!required.classes.every(name => alternative.classes.includes(name))) return false
  if (!required.ids.every(id => alternative.ids.includes(id))) return false
  if (!required.states.every(state => alternative.states.includes(state))) return false
  return required.attributes.every(need => alternative.attributes.some(have => have.name === need.name && (need.matcher === null || (have.matcher === '=' && need.matcher === '=' && have.value === need.value))))
}

/**
 * Proves two alternatives can never be one element: element types apart (by the type selector or the classes' known
 * types), classes no element expression carries together, two ids, attribute values that rule each other out, exclusive states, or a :not() the other alternative
 * fulfils. False whenever any of that is not proved.
 */
export function alternativesApart(mine, theirs, types) {
  if (mine.unparsed || theirs.unparsed) return false
  const myTags = mine.tags !== undefined ? mine.tags : tagsOf(mine, types)
  const theirTags = theirs.tags !== undefined ? theirs.tags : tagsOf(theirs, types)
  if ((myTags && myTags.size === 0) || (theirTags && theirTags.size === 0)) return true
  if (myTags && theirTags && ![...myTags].some(tag => theirTags.has(tag))) return true
  // Classes no element expression can carry together: the element would need a site both lists allow.
  const mySites = mine.sites !== undefined ? mine.sites : sitesOf(mine, types)
  const theirSites = theirs.sites !== undefined ? theirs.sites : sitesOf(theirs, types)
  if ((mySites && mySites.size === 0) || (theirSites && theirSites.size === 0)) return true
  if (mySites && theirSites && !sitesMeet(mySites, theirSites)) return true
  if (mine.ids.length && theirs.ids.length && mine.ids.some(id => theirs.ids.some(other => other !== id))) return true
  if (mine.attributes.some(a => theirs.attributes.some(b => !attributesMeet(a, b)))) return true
  if (exclusiveStates.some(([a, b]) => (mine.states.includes(a) && theirs.states.includes(b)) || (mine.states.includes(b) && theirs.states.includes(a)))) return true
  // The element is in both: everything both alternatives require together.
  const both = merge(mine, theirs)
  if (!both) return true
  return [...mine.negations, ...theirs.negations].some(negation => negation.some(required => implies(both, required, types)))
}

// Media: each declaration's context string (`@media A / @media B / @container …`) as a list of clauses (OR of ANDs).
// A clause holds a width and a height interval in px and a value per discrete feature. Anything unread is no limit.
const discrete = new Set(['hover', 'any-hover', 'pointer', 'any-pointer', 'prefers-reduced-motion', 'prefers-color-scheme', 'orientation', 'display-mode', 'prefers-contrast', 'scripting', 'update'])
const everything = () => ({ width: [-Infinity, Infinity], height: [-Infinity, Infinity], features: {}, type: null })

function clauseOf(query) {
  const clause = everything()
  let text = query.trim().toLowerCase()
  if (/^not\b/.test(text)) return clause
  text = text.replace(/^only\s+/, '')
  const type = /^(screen|print|all)\b/.exec(text)?.[1]
  if (type && type !== 'all') clause.type = type
  for (const feature of text.matchAll(/\(([^()]*)\)/g)) {
    const body = feature[1].trim()
    const plain = /^(min-|max-)?(width|height)\s*:\s*(-?[\d.]+)px$/.exec(body)
    if (plain) {
      const [, bound, axis, value] = plain
      const range = clause[axis]
      if (bound === 'min-') range[0] = Math.max(range[0], Number(value))
      else if (bound === 'max-') range[1] = Math.min(range[1], Number(value))
      else { range[0] = Math.max(range[0], Number(value)); range[1] = Math.min(range[1], Number(value)) }
      continue
    }
    const named = /^([a-z-]+)\s*:\s*([a-z-]+)$/.exec(body)
    if (named && discrete.has(named[1])) {
      const known = clause.features[named[1]]
      clause.features[named[1]] = known && known !== named[2] ? '\u0000' : named[2]
    }
    // Range syntax (width < 600px), em units and every other feature: no limit (sound).
  }
  return clause
}

const mediaCache = new Map()
function clausesOf(media) {
  let found = mediaCache.get(media)
  if (found) return found
  found = [everything()]
  for (const part of media ? media.split(' / ') : []) {
    const match = /^@media (.*)$/.exec(part)
    if (!match) continue
    // Commas at the top level separate queries (OR).
    const queries = match[1].split(',').map(clauseOf)
    found = found.flatMap(clause => queries.map(query => ({
      width: [Math.max(clause.width[0], query.width[0]), Math.min(clause.width[1], query.width[1])],
      height: [Math.max(clause.height[0], query.height[0]), Math.min(clause.height[1], query.height[1])],
      features: Object.fromEntries([...new Set([...Object.keys(clause.features), ...Object.keys(query.features)])].map(key => [key, clause.features[key] && query.features[key] && clause.features[key] !== query.features[key] ? '\u0000' : clause.features[key] ?? query.features[key]])),
      type: clause.type && query.type && clause.type !== query.type ? '\u0000' : clause.type ?? query.type,
    })))
  }
  mediaCache.set(media, found)
  return found
}
const possible = clause => clause.width[0] <= clause.width[1] && clause.height[0] <= clause.height[1] && clause.type !== '\u0000' && !Object.values(clause.features).includes('\u0000')
const together = (a, b) => possible({
  width: [Math.max(a.width[0], b.width[0]), Math.min(a.width[1], b.width[1])],
  height: [Math.max(a.height[0], b.height[0]), Math.min(a.height[1], b.height[1])],
  features: Object.fromEntries([...new Set([...Object.keys(a.features), ...Object.keys(b.features)])].map(key => [key, a.features[key] && b.features[key] && a.features[key] !== b.features[key] ? '\u0000' : a.features[key] ?? b.features[key]])),
  type: a.type && b.type && a.type !== b.type ? '\u0000' : a.type ?? b.type,
})

/** True when no viewport and device satisfy both media contexts (as cascade.mjs writes them). */
export function mediaApart(a, b) {
  if (a === b) return false
  return !clausesOf(a).some(left => clausesOf(b).some(right => together(left, right)))
}

// For the DOM oracle (cascade-oracle.mjs).
// Pseudo-classes a scenario may not show (user actions, form and element states): dropped so the match is a superset.
const loose = new Set(['hover', 'focus', 'focus-visible', 'focus-within', 'active', 'visited', 'link', 'any-link', 'target', 'checked', 'indeterminate', 'placeholder-shown', 'autofill', '-webkit-autofill', 'invalid', 'valid', 'user-invalid', 'user-valid', 'open', 'closed', 'popover-open', 'modal', 'fullscreen', 'disabled', 'enabled', 'read-only', 'read-write', 'empty', 'required', 'optional', 'in-range', 'out-of-range', 'default', 'not', 'has', 'host', 'state', 'playing', 'paused'])

/** The selector with what a page at rest may not show dropped: it matches at least every element the original can. */
// With `strict` (the oracle's second look) only what the pointer and keyboard change is dropped (hover, focus, active,
// visited, target): states the page renders (disabled, checked…) stay, and so does a :not() or :has() that names none of
// the dropped ones.
const pointerStates = new Set(['hover', 'focus', 'focus-visible', 'focus-within', 'active', 'visited', 'target'])
export function looseSelector(selector, strict = false) {
  const ast = csstree.parse(selector, { context: 'selector', positions: false })
  csstree.walk(ast, {
    visit: 'Selector',
    enter(node) {
      const kept = []
      for (const child of node.children.toArray()) {
        const name = child.type === 'PseudoClassSelector' ? child.name.toLowerCase() : ''
        const dropped = strict ? pointerStates : loose
        const keepable = strict && (name === 'not' || name === 'has') && !csstree.find(child, inner => inner !== child && (inner.type === 'PseudoElementSelector' || (inner.type === 'PseudoClassSelector' && (dropped.has(inner.name.toLowerCase()) || /^-(webkit|moz)-/.test(inner.name)))))
        if (!keepable && (child.type === 'PseudoElementSelector' || (child.type === 'PseudoClassSelector' && ((dropped.has(name) || ((name === 'not' || name === 'has') && !strict)) || /^(before|after|first-line|first-letter)$/.test(name) || /^-(webkit|moz)-/.test(name) || (strict && (name === 'not' || name === 'has')))))) continue
        kept.push(child)
      }
      // A compound left empty (between combinators or at an end) matches any element.
      const filled = []
      kept.forEach((child, at) => {
        const previous = filled.at(-1)
        if (child.type === 'Combinator' && (!previous || previous.type === 'Combinator')) filled.push({ type: 'TypeSelector', name: '*' })
        filled.push(child)
        if (at === kept.length - 1 && child.type === 'Combinator') filled.push({ type: 'TypeSelector', name: '*' })
      })
      if (!filled.length) filled.push({ type: 'TypeSelector', name: '*' })
      node.children = new csstree.List().fromArray(filled)
    },
  })
  return csstree.generate(ast)
}
