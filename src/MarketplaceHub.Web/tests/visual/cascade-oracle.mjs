// The DOM oracle of the cascade model: everything cascade.mjs calls apart because of what the TSX says about the markup
// (the element types a class sits on, classes no source gives, cascade-markup.mjs) is checked against the real page. It
// renders the built panel (dist/) on the mocked API for every style-snapshot scenario at every width (style-scenarios.mjs,
// the same machinery as style-snapshot.mjs) and fails when
//   - an element carries a class on a tag the model does not allow for it, or a class the model calls dead, or
//   - two selectors the model calls apart only by those facts (without them it would pair them) match one element.
// Selectors are matched loosely (pseudo-elements, user-action and form states, :not() and :has() dropped), so a state the
// scenario does not show still counts; the pairs proved by selector logic alone (attribute values, exclusive states,
// :not(), pseudo-elements, media ranges) need no page and are not listed.
//
//   node tests/visual/cascade-oracle.mjs [--dist dist] [--only settings,orders] [--widths 1440,1024,390] [--workers 4] [--out file.json]
import { readFileSync, writeFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { launchChromium } from './browser.mjs'
import { startStaticServer } from './server.mjs'
import { openScenario } from './capture-lib.mjs'
import { styleScenarios, styleWidths } from './style-scenarios.mjs'
import { collect, workingTree } from './cascade.mjs'
import { classElementTypes } from './cascade-markup.mjs'
import { alternativesApart, looseSelector, subject, tagsOf } from './cascade-selector.mjs'


const meets = (left, right, types) => {
  if (left.unparsed || right.unparsed) return true
  if (left.pseudo !== right.pseudo) return false
  return left.alternatives.some(mine => right.alternatives.some(theirs => {
    if (mine.classes.length && theirs.classes.length && !mine.classes.some(name => theirs.classes.includes(name))) return false
    return !alternativesApart({ ...mine, tags: tagsOf(mine, types) }, { ...theirs, tags: tagsOf(theirs, types) }, types)
  }))
}

/**
 * The selector pairs the model calls apart only by markup facts: both set a property of one family somewhere, they meet
 * by selector logic alone, and they are apart with the element types. Returns { pairs: [[a, b]], selectors }.
 */
export function markupPairs(source, indexHtml) {
  const types = classElementTypes(source, indexHtml)
  const { declarations } = collect(source, { indexHtml, types })
  const byFamily = new Map()
  const family = property => property.startsWith('--') ? property : property.replace(/^-(webkit|moz|ms)-/, '').split('-')[0]
  for (const declaration of declarations) {
    const key = family(declaration.property)
    const set = byFamily.get(key) ?? new Set()
    set.add(declaration.selector)
    byFamily.set(key, set)
  }
  const pairs = new Map()
  for (const selectors of byFamily.values()) {
    const list = [...selectors]
    const byClass = new Map()
    const unclassed = []
    for (const selector of list) {
      const found = subject(selector)
      if (found.unclassed) unclassed.push(selector)
      for (const name of found.classes) { const group = byClass.get(name) ?? []; group.push(selector); byClass.set(name, group) }
    }
    for (const selector of list) {
      const found = subject(selector)
      const candidates = found.unclassed ? list : [...unclassed, ...found.classes.flatMap(name => byClass.get(name))]
      for (const other of candidates) {
        if (other === selector) continue
        const key = selector < other ? `${selector}\u0000${other}` : `${other}\u0000${selector}`
        if (pairs.has(key)) continue
        const a = subject(selector)
        const b = subject(other)
        pairs.set(key, meets(a, b, null) && !meets(a, b, types))
      }
    }
  }
  const apart = [...pairs].filter(([, value]) => value).map(([key]) => key.split('\u0000'))
  return { pairs: apart, selectors: [...new Set(apart.flat())], types }
}

// In the page: every element's tag and classes, and for each selector the indexes of the elements it matches.
function readPage(selectors) {
  const elements = [...document.querySelectorAll('*')]
  const index = new Map(elements.map((element, at) => [element, at]))
  const matches = {}
  for (const [at, selector] of selectors.entries()) {
    let found
    try { found = document.querySelectorAll(selector) } catch { continue }
    if (found.length) matches[at] = [...found].map(element => index.get(element))
  }
  return { elements: elements.map(element => [element.localName, [...element.classList]]), matches }
}

if (import.meta.main ?? process.argv[1]?.endsWith('cascade-oracle.mjs')) {
  const args = Object.fromEntries(process.argv.slice(2).reduce((list, value, at, all) => { if (value.startsWith('--')) list.push([value.slice(2), all[at + 1] && !all[at + 1].startsWith('--') ? all[at + 1] : 'true']); return list }, []))
  const root = resolve(import.meta.dirname, '../..')
  const indexHtml = readFileSync(resolve(root, 'index.html'), 'utf8')
  const started = Date.now()
  const { pairs, selectors, types } = markupPairs(workingTree(root), indexHtml)
  const looseOf = new Map(selectors.map(selector => { try { return [selector, looseSelector(selector)] } catch { return [selector, null] } }))
  // The second look: the same with every :not() and :has() that names no state kept, so a pair the loose match
  // overlaps only because a :not() was dropped is not called a contradiction.
  const strictOf = new Map(selectors.map(selector => { try { return [selector, looseSelector(selector, true)] } catch { return [selector, null] } }))
  const looseList = [...new Set([...looseOf.values(), ...strictOf.values()].filter(Boolean))]
  const looseIndex = new Map(looseList.map((selector, at) => [selector, at]))
  // Each loose selector's partners: [partner, pair number].
  const partners = looseList.map(() => [])
  pairs.forEach(([a, b], at) => {
    const left = looseIndex.get(looseOf.get(a))
    const right = looseIndex.get(looseOf.get(b))
    if (left === undefined || right === undefined) return
    partners[left].push(right, at)
    partners[right].push(left, at)
  })
  console.log(`${pairs.length} selector pairs called apart by markup facts (${selectors.length} selectors), ${Math.round((Date.now() - started) / 1000)} s`)

  const only = args.only ? args.only.split(',') : null
  const widths = args.widths ? args.widths.split(',').map(Number) : styleWidths
  const scenarios = styleScenarios.filter(scenario => !only || only.some(name => scenario.name === name || scenario.name.startsWith(`${name}-`)))
  const browser = await launchChromium({ args: ['--disable-gpu'] })
  const server = await startStaticServer(resolve(root, args.dist ?? 'dist'))
  const unhandled = new Set()
  const factProblems = new Map()
  const pairProblems = new Map()
  const assumptionProblems = new Map()
  const exercised = new Uint8Array(pairs.length)
  const onOnePage = new Uint8Array(pairs.length)
  let pages = 0
  let elementsSeen = 0
  const failures = []
  const queue = scenarios.flatMap(scenario => widths.map(width => [scenario, width]))
  try {
    await Promise.all(Array.from({ length: Number(args.workers ?? 4) }, async () => {
      for (let job = queue.shift(); job; job = queue.shift()) {
        const [scenario, width] = job
        const name = `${scenario.name}@${width}`
        let read = null
        for (let attempt = 1; attempt <= 3 && !read; attempt += 1) {
          try {
            const { context, page } = await openScenario(browser, server, scenario, width, unhandled)
            try { read = await page.evaluate(readPage, looseList) } finally { await context.close() }
          } catch (error) { if (attempt === 3) failures.push(`${name}: ${error.message.split('\n')[0]}`) }
        }
        if (!read) continue
        pages += 1
        elementsSeen += read.elements.length
        // The facts: each class on an allowed tag, no dead class.
        for (const [tag, classes] of read.elements) for (const name of classes) {
          const allowed = types.get(name)
          if (allowed && !allowed.has(tag)) { const key = `${name} on <${tag}>${allowed.size ? ` (model: ${[...allowed].join(', ')})` : ' (model: dead)'}`; if (!factProblems.has(key)) factProblems.set(key, name) }
        }
        // The pairs: never one element.
        const matched = new Map(Object.entries(read.matches).map(([at, list]) => [Number(at), new Set(list)]))
        for (const [left] of matched) {
          const list = partners[left]
          for (let at = 0; at < list.length; at += 2) {
            const pair = list[at + 1]
            exercised[pair] = 1
            const other = matched.get(list[at])
            if (!other) continue
            onOnePage[pair] = 1
            const strictLeft = matched.get(looseIndex.get(strictOf.get(pairs[pair][0])))
            const strictRight = matched.get(looseIndex.get(strictOf.get(pairs[pair][1])))
            if (!strictLeft || !strictRight) continue
            for (const element of strictLeft) if (strictRight.has(element)) {
              const [tag, classes] = read.elements[element]
              // Two subjects that name different classes, both on this element: the model's old assumption (classes
              // that share none never meet), not a markup fact, is what this element breaks.
              const carried = alternative => alternative.classes.length && alternative.classes.every(item => classes.includes(item))
              const assumption = subject(pairs[pair][0]).alternatives.some(x => carried(x) && subject(pairs[pair][1]).alternatives.some(y => carried(y) && !x.classes.some(item => y.classes.includes(item))))
              ;(assumption ? assumptionProblems : pairProblems).set(`${pairs[pair][0]}  <>  ${pairs[pair][1]}`, `${name}: <${tag} class="${classes.join(' ')}">`)
              break
            }
          }
        }
        console.log(`${name}: ${read.elements.length} elements`)
      }
    }))
  } finally {
    await browser.close()
    await server.close()
  }
  const report = { pairs: pairs.length, pages, elements: elementsSeen, exercised: exercised.reduce((sum, value) => sum + value, 0), bothSidesOnOnePage: onOnePage.reduce((sum, value) => sum + value, 0), factProblems: [...factProblems.keys()], pairProblems: [...pairProblems].map(([pair, where]) => `${pair}  @ ${where}`), classAssumption: [...assumptionProblems].map(([pair, where]) => `${pair}  @ ${where}`), failures }
  if (args.out) writeFileSync(args.out, JSON.stringify(report, null, 2))
  console.log(`${pages} pages, ${elementsSeen} elements; ${pairs.length} pairs called apart by markup facts, ${report.exercised} with a side on some page, ${report.bothSidesOnOnePage} with both sides on one page; ${factProblems.size} element-type facts and ${pairProblems.size} pairs contradicted by the DOM`)
  for (const line of report.factProblems.slice(0, 40)) console.log(`  fact: ${line}`)
  for (const line of report.pairProblems.slice(0, 40)) console.log(`  pair: ${line}`)
  if (assumptionProblems.size) console.log(`${assumptionProblems.size} pairs meet on an element that carries classes of both sides (the model's class assumption, not checked here):`)
  for (const line of report.classAssumption.slice(0, 20)) console.log(`  classes: ${line}`)
  if (failures.length) console.log(`Failures:\n  ${failures.join('\n  ')}`)
  process.exitCode = factProblems.size || pairProblems.size || failures.length ? 1 : 0
}
