// Compares the cascade of two stylesheet states (cascade.mjs) and sorts every difference into what needs a person's look
// and what cannot change a rendering. Used by cascade-check.mjs (git revisions / the working tree) and by its self-test
// (cascade-report.test.mjs, in-memory sources).
//
//   problems   two declarations that can match one element and whose winner changed (an order, a layer, a specificity or
//              a new rule that now beats an old one). These are the only thing that fails the check.
//   added      declarations that did not exist: `onNewHook` when the selector needs a class that no source mentioned
//              before (markup and rule arrive together), `restyles` when the declaration beats an existing one with
//              another value on an element both may match (listed with the beaten declaration), `plain` otherwise.
//   moves      the layer moves of the change by file, layer before and layer after (cascade-allow.mjs): what a rule of
//              cascade-allow.json is matched against.
//   removed    declarations that are gone: harmless when they always lost on their own selector (`dominated`), cannot
//              match (`dead`) or came back unchanged on a selector of the same markup (`moved`); `changed` is the rest, listed.
import { collect, compareCascades, competes, splitTopLevel, wins } from './cascade.mjs'
import { layerMoves } from './cascade-allow.mjs'
import { isDeadSelector, liveClassTest, requiredClasses } from './dead-selectors.mjs'

// Which source files mention each class (as a whole word), or build it at runtime (`prefix-${value}` or 'prefix-' + value
// in the file: every class that starts with the prefix counts as mentioned there). A class no file names is unknown.
function classFiles(source) {
  const words = new Map()
  const prefixes = new Map()
  const add = (map, key, file) => { const set = map.get(key); if (set) set.add(file); else map.set(key, new Set([file])) }
  for (const file of source.list().filter(name => !/\.test\.tsx?$/.test(name))) {
    const text = source.read(file)
    for (const word of new Set(text.match(/[A-Za-z_][\w-]*/g) ?? [])) add(words, word, file)
    for (const match of text.matchAll(/([A-Za-z_][\w-]*-)\$\{/g)) add(prefixes, match[1], file)
    for (const match of text.matchAll(/(['"])([A-Za-z_][\w-]*-)\1\s*\+/g)) add(prefixes, match[2], file)
  }
  return {
    get(name) {
      const named = words.get(name)
      if (named) return named
      const built = new Set()
      for (const [prefix, set] of prefixes) if (name.startsWith(prefix)) for (const file of set) built.add(file)
      return built.size ? built : undefined
    },
  }
}

// Two declarations can only meet on one element when the markup that carries the one can sit inside the markup of the
// other. A rule that needs an ancestor class (`.options-header > div`) cannot reach an element whose classes never share
// a source file with that ancestor class (`.rv-mfa-reminder` is rendered by the app shell, not inside any options header).
// Only a pair whose every class is found in the source and shares no file is called separate; anything unknown stays a pair.
function separate(files, own, other) {
  const meets = (name, next) => [...files.get(name)].some(file => files.get(next).has(file))
  // The element has every class of its compound: one known class that never meets the ancestor class is enough, the
  // others may be built at runtime. A compound without classes falls back to all the classes of the other selector.
  const away = name => files.get(name)?.size > 0 && other.subject.alternatives.every(alternative => {
    // A branch of an :is() that names only an element (`.rr-pages button`) is held by the classes of its own ancestors.
    const classes = alternative.classes.length ? alternative.classes : alternative.within?.length ? alternative.within : requiredClasses(other.selector)
    if (!classes.length) return false
    const known = classes.filter(next => files.get(next)?.size)
    if (alternative.classes.length) return known.some(next => !meets(name, next))
    return known.length === classes.length && !classes.some(next => meets(name, next))
  })
  // Any ancestor compound that cannot be there rules the selector out: a class of it that is away, or an :is() whose every
  // branch has a class that is away.
  const compounds = splitTopLevel(own.selector, [' ', '>', '+', '~']).slice(0, -1)
  return compounds.some(compound => {
    if (requiredClasses(compound).some(away)) return true
    return [...compound.matchAll(/:(?:is|where|matches)\(((?:[^()]|\((?:[^()]|\([^()]*\))*\))*)\)/g)].some(group => splitTopLevel(group[1], [',']).every(branch => requiredClasses(branch).some(away)))
  })
}
// The classes a selector's element is known by: those of its last compound that has any (`.line > small` is held by `line`).
const holders = selector => splitTopLevel(selector, [' ', '>', '+', '~']).map(compound => [...compound.matchAll(/\.([A-Za-z_][\w-]*)/g)].map(match => match[1])).findLast(classes => classes.length) ?? []
const separated = (files, a, b) => separate(files, a, b) || separate(files, b, a)

export function analyse(beforeSource, afterSource, { indexHtml = '' } = {}) {
  const before = collect(beforeSource, { indexHtml })
  const after = collect(afterSource, { indexHtml })
  const { changed, problems: allProblems, added, removed } = compareCascades(before, after)
  const isLive = liveClassTest(afterSource, null, indexHtml)
  const wasLive = liveClassTest(beforeSource, null, indexHtml)

  // A removed declaration is harmless when it always lost on its own selector, or when its selector can never match.
  const dead = removed.filter(declaration => !declaration.dominated && isDeadSelector(declaration.selector, isLive))
  const live = removed.filter(declaration => !declaration.dominated && !isDeadSelector(declaration.selector, isLive))
  // …or when the same property and value is set again by an added declaration (a class renamed, a rule moved to a new
  // selector): same media, and a class both selectors name or a source file that names a class of each. The same value added
  // to an unrelated element does not bring the removed one back.
  const files = classFiles(afterSource)
  const filesBefore = classFiles(beforeSource)
  const related = (gone, next) => holders(gone.selector).some(name => holders(next.selector).some(other => name === other || [...(filesBefore.get(name) ?? [])].some(file => files.get(other)?.has(file))))
  const reappears = declaration => added.some(next => next.property === declaration.property && next.value === declaration.value && next.important === declaration.important && next.media === declaration.media && related(declaration, next))
  const moved = live.filter(reappears)
  const changedRemovals = live.filter(declaration => !reappears(declaration))

  const classify = declaration => {
    if (isDeadSelector(declaration.selector, isLive)) return { kind: 'dead' }
    if (requiredClasses(declaration.selector).some(name => !wasLive(name))) return { kind: 'onNewHook' }
    const beaten = before.declarations.find(other => other.value !== declaration.value && requiredClasses(other.selector).length > 0 && competes(other, declaration) && !isDeadSelector(other.selector, wasLive) && !separated(files, declaration, other) && wins(declaration, other) !== -1)
    return beaten ? { kind: 'restyles', beaten } : { kind: 'plain' }
  }
  const addedBy = { dead: [], onNewHook: [], restyles: [], plain: [] }
  for (const declaration of added) { const { kind, beaten } = classify(declaration); addedBy[kind].push({ declaration, beaten }) }

  // Two declarations of which one can never match, or whose markup never meets, do not really compete.
  const problems = allProblems.filter(problem => !isDeadSelector(problem.declaration.selector, isLive) && !isDeadSelector(problem.other.selector, isLive) && !separated(files, problem.declaration, problem.other))
  return {
    declarationsBefore: before.declarations.length,
    declarationsAfter: after.declarations.length,
    changed,
    problems,
    moves: layerMoves(before, after),
    added: addedBy,
    removed: { dominated: removed.length - live.length - dead.length, dead, moved, changed: changedRemovals },
  }
}
