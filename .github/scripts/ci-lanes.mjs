// The test lanes of Validate (.github/workflows/ci.yml): the `backend-postgres` lanes and the `backend` parts, balanced by
// the measured time of each test class (.github/scripts/ci-lanes.json). The blocks between the "BEGIN ci-lanes" and
// "END ci-lanes" comments of ci.yml are generated here; never edit them by hand.
//   node .github/scripts/ci-lanes.mjs                    print the expected seconds per lane
//   node .github/scripts/ci-lanes.mjs --write            write the blocks into ci.yml
//   node .github/scripts/ci-lanes.mjs --check            exit 1 when ci.yml is not what the table gives
//   node .github/scripts/ci-lanes.mjs --verify           every test method of the test project runs in exactly one lane/part
//   node .github/scripts/ci-lanes.mjs --filter <postgres|backend> <lane>
//                                                        the dotnet test filter of one lane; a set with filterAtRun has only
//                                                        lane names in ci.yml and each job asks for its filter here
//   node .github/scripts/ci-lanes.mjs --lanes <postgres|backend>
//                                                        every lane of the set with its filter, as JSON
//   node .github/scripts/ci-lanes.mjs --measure <postgres|backend> <dir>...
//                                                        new seconds from the TRX files under <dir> (Validate keeps them as
//                                                        artifacts pg-lane-trx-<lane> and backend-trx-<part>); the largest
//                                                        value of the runs given counts
//   node .github/scripts/ci-lanes.mjs --seconds <postgres|backend> <dir>...
//                                                        one line with the seconds in the TRX files under <dir>; every lane
//                                                        prints it, so --measure also reads job logs (*.log) with that line
// Each set is a partition by construction: the explicit lanes name their units (FullyQualifiedName~.<Class>. or, for a class
// listed in splitClasses, ~.<Class>.<Method>) and one complement lane runs everything the others do not name (the same terms
// with !~), so nothing can be left out or run twice. A PostgreSQL class the table does not know yet gets an estimated time (its
// methods at the average of the measured ones) and is spread over the lanes like the others (withEstimates): the complement alone
// took every new class before and grew from 4 to 10 minutes in five days (26-31 Dec 2026). --verify proves it on the
// sources (tests/ops/test-ci-lanes.sh); PostgreSqlLaneSplitArchitectureTests proves the PostgreSQL lanes again per method
// with reflection in the backend job.
// "pairs" (postgres): lanes of one runner job that run side by side, each on its own PostgreSQL. The tests of a lane run one
// class at a time and keep about 1.5 of a runner's 4 cores busy, so a job runs two lanes in the time of one. ci.yml gets the
// second lane of a pair as pair/pair_filter of the first one's matrix entry; the partition rules do not change.
import fs from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..')
const tablePath = path.join(root, '.github/scripts/ci-lanes.json')
const ciPath = path.join(root, '.github/workflows/ci.yml')
const testsDir = path.join(root, 'tests/MarketplaceHub.Application.Tests')

export function readTable() {
  return JSON.parse(fs.readFileSync(tablePath, 'utf8'))
}

// A unit is a class ("Name") or, for a split class, one method ("Name.Method").
const term = unit => `FullyQualifiedName~.${unit}${unit.includes('.') ? '' : '.'}`
const notTerm = unit => `FullyQualifiedName!~.${unit}${unit.includes('.') ? '' : '.'}`
const secondsLine = 'ci-lanes seconds '
const byName = (a, b) => (a < b ? -1 : a > b ? 1 : 0)

// A method whose name begins with another listed method's name is selected by that one's term as well (~ is "contains"): both go
// together, as the shorter name with the time of both.
function byPrefix(seconds) {
  const names = Object.keys(seconds), out = { ...seconds }
  for (const name of names.filter(candidate => candidate.includes('.')).sort((a, b) => b.length - a.length)) {
    const shorter = names.filter(other => other !== name && other.includes('.') && name.startsWith(other)).sort((a, b) => b.length - a.length)[0]
    if (shorter) { out[shorter] += out[name]; delete out[name] }
  }
  return out
}

// strategy "lpt" (longest processing time first): heaviest unit first, each to the lane with the least expected time so far;
// the complement starts with its reserve (room for classes without a measured time). strategy "fill": the explicit lanes take
// the heaviest units, in turn, up to an equal share of the total; from the first unit that no longer fits the complement
// keeps the rest (a short explicit list where
// a few units hold most of the time). "apart" (lpt only) keeps the named pairs of classes in different lanes, a split one with all its methods. Ties go to the lower lane and the unit name, so the result depends on the table only.
export function balance(set) {
  const lanes = set.lanes.map(name => ({ name, load: name === set.complement ? (set.complementReserveSeconds ?? 0) + (set.unlistedSeconds ?? 0) : 0, units: [] }))
  const pinned = new Set((set.fixed ?? []).flatMap(lane => lane.classes ?? []))
  // Classes with an estimate only come last: the measured ones keep their lanes, so a new class never changes which old ones share a
  // database (a test that counts another class's rows would then fail in a commit that did not touch it).
  const estimated = new Set(set.estimated ?? [])
  const units = Object.entries(byPrefix(set.seconds)).filter(([name]) => !pinned.has(name))
    .sort((a, b) => estimated.has(a[0]) - estimated.has(b[0]) || b[1] - a[1] || byName(a[0], b[0]))
  const overhead = set.perUnitSeconds ?? 0
  if ((set.strategy ?? 'lpt') === 'fill') {
    const share = units.reduce((sum, [, seconds]) => sum + seconds + overhead, 0) / lanes.length
    const complement = lanes.find(lane => lane.name === set.complement)
    let full = false
    for (const [name, seconds] of units) {
      const lane = (!full && lanes.find(candidate => candidate !== complement && candidate.load + seconds + overhead <= share)) || complement
      if (lane === complement) full = true
      lane.load += seconds + overhead
      lane.units.push(name)
    }
  } else {
    // "apart": pairs of classes that must not share a lane (a class that slows down behind the rows another leaves). A class in
    // splitClasses counts wherever one of its methods is, and in the complement, which runs its methods without a listed time.
    const classOf = name => name.split('.')[0]
    const holds = (lane, other) => lane.units.some(unit => classOf(unit) === other) || (lane.name === set.complement && (set.splitClasses ?? []).includes(other))
    const apart = new Map()
    for (const [a, b] of set.apart ?? []) { apart.set(a, [...(apart.get(a) ?? []), b]); apart.set(b, [...(apart.get(b) ?? []), a]) }
    for (const [name, seconds] of units) {
      const allowed = lanes.filter(lane => !(apart.get(classOf(name)) ?? []).some(other => holds(lane, other)))
      if (!allowed.length) throw new Error(`no lane can take ${name}: every lane holds a unit it must stay apart from`)
      let lightest = allowed[0]
      for (const lane of allowed) if (lane.load < lightest.load) lightest = lane
      lightest.load += seconds + overhead
      lightest.units.push(name)
    }
  }
  // "moved": units taken to a named lane after the balance. Everything else keeps its lane, so a unit that slows down behind the rows
  // its neighbours leave gets other neighbours without a new split.
  for (const [name, target] of Object.entries(set.moved ?? {})) {
    const from = lanes.find(lane => lane.units.includes(name)), to = lanes.find(lane => lane.name === target)
    if (!to) throw new Error(`moved names ${target}, which is no balanced lane`)
    if (!from || from === to) continue
    from.units = from.units.filter(unit => unit !== name)
    from.load -= set.seconds[name] + overhead
    to.units.push(name)
    to.load += set.seconds[name] + overhead
  }
  for (const lane of lanes) lane.units.sort(byName)
  return lanes
}

// A set with estimateUnlisted: its classes without a measured time join the table with an estimate, so they are balanced from the
// first commit that holds them. Everything is read from the checkout, so every job of a run sees the same lanes.
export function withEstimates(set, tests = scanTests()) {
  if (!set.estimateUnlisted) return set
  const split = new Set(set.splitClasses ?? [])
  const pinned = new Set((set.fixed ?? []).flatMap(lane => lane.classes ?? []))
  const methods = new Map()
  for (const test of tests) {
    if ((set.kind === 'postgres') !== (test.category === 'PostgreSql') || test.lane || test.category === 'BackupChain') continue
    if (!split.has(test.className) && !pinned.has(test.className)) methods.set(test.className, (methods.get(test.className) ?? 0) + 1)
  }
  let seconds = 0, count = 0
  for (const [name, own] of methods) if (set.seconds[name] !== undefined) { seconds += set.seconds[name]; count += own }
  const perMethod = count ? seconds / count : 1
  const added = [...methods].filter(([name]) => set.seconds[name] === undefined).map(([name, own]) => [name, Math.round(own * perMethod * 10) / 10])
  return added.length ? { ...set, seconds: { ...set.seconds, ...Object.fromEntries(added) }, estimated: added.map(([name]) => name) } : set
}

const setOf = (kind, table = readTable()) => {
  const set = Object.values(table.sets).find(candidate => candidate.kind === kind)
  if (!set) throw new Error(`no set of kind ${kind}`)
  return set
}

// The lane/filter pairs of one set, fixed lanes first, in the order of the table.
export function laneFilters(set) {
  const lanes = balance(set)
  const named = [...(set.fixed ?? []).flatMap(lane => lane.classes ?? []), ...lanes.filter(lane => lane.name !== set.complement).flatMap(lane => lane.units)].sort(byName)
  const out = (set.fixed ?? []).map(lane => ({ name: lane.name, filter: lane.filter, seconds: null }))
  for (const lane of lanes) {
    if (lane.name !== set.complement && !lane.units.length) throw new Error(`lane ${lane.name} has nothing to run: fewer lanes or more measured units`)
    const filter = lane.name === set.complement
      ? [set.prefix, ...named.map(notTerm)].join('&')
      : `${set.prefix}&(${lane.units.map(term).join('|')})`
    out.push({ name: lane.name, filter, seconds: Math.round(lane.load) })
  }
  return out
}

// The matrix entries of a set: each lane, or the first lane of a pair with the second one beside it.
export function matrixEntries(set) {
  const lanes = laneFilters(set)
  const byLane = new Map(lanes.map(lane => [lane.name, lane]))
  const partner = new Map()
  const second = new Set()
  for (const [first, other] of set.pairs ?? []) {
    for (const name of [first, other]) {
      if (!byLane.has(name)) throw new Error(`pairs names ${name}, which is no lane`)
      if (partner.has(name) || second.has(name)) throw new Error(`pairs names ${name} twice`)
    }
    if (first === other) throw new Error(`pairs names ${first} twice`)
    partner.set(first, byLane.get(other))
    second.add(other)
  }
  return lanes.filter(lane => !second.has(lane.name)).map(lane => ({ ...lane, pair: partner.get(lane.name) ?? null }))
}

function block(key, set, indent) {
  const pad = ' '.repeat(indent)
  const lines = [`${pad}# BEGIN ci-lanes ${key}: generated by .github/scripts/ci-lanes.mjs from .github/scripts/ci-lanes.json, do not edit`, `${pad}include:`]
  for (const lane of matrixEntries(set)) {
    lines.push(`${pad}  - ${set.matrixKey}: ${lane.name}`)
    if (!set.filterAtRun) lines.push(`${pad}    filter: ${lane.filter}`)
    if (lane.pair) lines.push(`${pad}    pair: ${lane.pair.name}`)
    if (lane.pair && !set.filterAtRun) lines.push(`${pad}    pair_filter: ${lane.pair.filter}`)
  }
  lines.push(`${pad}# END ci-lanes ${key}`)
  return lines
}

export function generate(ciText, table = readTable()) {
  let text = ciText.replace(/\r\n/g, '\n')
  for (const [key, set] of Object.entries(table.sets)) {
    const begin = new RegExp(`^( *)# BEGIN ci-lanes ${key}:.*$`, 'm').exec(text)
    const end = new RegExp(`^ *# END ci-lanes ${key}$`, 'm').exec(text)
    if (!begin || !end || end.index < begin.index) throw new Error(`ci.yml has no "# BEGIN ci-lanes ${key}" ... "# END ci-lanes ${key}" block`)
    text = text.slice(0, begin.index) + block(key, set, begin[1].length).join('\n') + text.slice(end.index + end[0].length)
  }
  return text
}

// The filter language of dotnet test as ci.yml uses it (the same reading as PostgreSqlLaneSplitArchitectureTests.LaneFilter):
// Name = / != / ~ / !~ Value, & and |, parentheses; case is ignored; a missing trait equals nothing.
export function matches(filter, test) {
  let position = 0
  const or = () => { let value = and(); while (filter[position] === '|') { position++; value = and() || value } return value }
  const and = () => { let value = primary(); while (filter[position] === '&') { position++; value = primary() && value } return value }
  const primary = () => {
    if (filter[position] === '(') {
      position++
      const inner = or()
      if (filter[position] !== ')') throw new Error(`missing ) in ${filter}`)
      position++
      return inner
    }
    const match = /^([A-Za-z]+)(!=|!~|=|~)([^&|()]*)/.exec(filter.slice(position))
    if (!match) throw new Error(`cannot read a filter term at ${position}: ${filter.slice(position, position + 40)}`)
    position += match[0].length
    const [, name, op, raw] = match
    if (!['FullyQualifiedName', 'Category', 'PostgreSqlLane'].includes(name)) throw new Error(`unknown filter property ${name}`)
    const actual = { FullyQualifiedName: test.fullName, Category: test.category, PostgreSqlLane: test.lane }[name]
    const value = raw.toLowerCase(), have = actual == null ? null : actual.toLowerCase()
    if (op === '=') return have !== null && have === value
    if (op === '!=') return have === null || have !== value
    if (op === '~') return have !== null && have.includes(value)
    return have === null || !have.includes(value)
  }
  const result = or()
  if (position !== filter.length) throw new Error(`unexpected text at ${position} in filter`)
  return result
}

// The test methods of the test project, read from the sources: a test attribute ([Fact], [Theory], [PostgreSqlFact] ...)
// belongs to the class declared before it at a smaller indent (dotnet format keeps the indentation exact, so a nested class
// is Outer+Inner as in the test's full name), and names the method declared after it. Category and PostgreSqlLane are the
// traits the attributes and a class's [Trait("Category", ...)] set.
const testAttribute = /^(\s*)\[(PostgreSqlFact|PostgreSqlTheory|PostgreSqlScaleFact|KnownGapPostgreSqlFact|BackupChainFact|Fact|Theory)\b(\([^\]]*\))?\]?(.*)$/
const methodName = /(?:public|private|internal|protected)\s+(?:static\s+)?(?:async\s+)?[\w<>[\],.?]+(?:<[^()]*>)?\s+([\p{L}\p{N}_]+)\s*\(/u
export function scanTests(dir = testsDir) {
  const tests = new Map()
  const files = []
  const walk = folder => { for (const entry of fs.readdirSync(folder, { withFileTypes: true })) {
    if (entry.isDirectory()) { if (!['bin', 'obj'].includes(entry.name)) walk(path.join(folder, entry.name)) } else if (entry.name.endsWith('.cs')) files.push(path.join(folder, entry.name))
  } }
  walk(dir)
  for (const file of files.sort()) {
    const lines = fs.readFileSync(file, 'utf8').split(/\r?\n/)
    let namespace = ''
    const classes = []
    let classTrait = null
    for (let index = 0; index < lines.length; index++) {
      const line = lines[index]
      const ns = /^namespace ([\w.]+)/.exec(line)
      if (ns) { namespace = ns[1]; continue }
      const trait = /^(\s*)\[Trait\("Category", "(\w+)"\)\]/.exec(line)
      if (trait) { classTrait = { indent: trait[1].length, value: trait[2] }; continue }
      const declaration = /^(\s*)(?:(?:public|internal|private|protected|sealed|static|abstract|partial|file)\s+)*(?:class|record)\s+([\p{L}\p{N}_]+)/u.exec(line)
      if (declaration) {
        const indent = declaration[1].length
        while (classes.length && classes[classes.length - 1].indent >= indent) classes.pop()
        classes.push({ indent, name: declaration[2], category: classTrait && classTrait.indent === indent ? classTrait.value : null })
        classTrait = null
        continue
      }
      const attribute = testAttribute.exec(line)
      if (!attribute) continue
      const indent = attribute[1].length
      const owners = classes.filter(entry => entry.indent < indent)
      if (!owners.length) continue
      let method = null
      for (let ahead = index, rest = attribute[4]; ahead < Math.min(lines.length, index + 60); rest = lines[++ahead]) {
        const found = methodName.exec(rest ?? '')
        if (found) { method = found[1]; break }
      }
      const postgres = attribute[2].includes('PostgreSql')
      const lane = postgres && /Lane\s*=\s*PostgreSqlLane\.Load/.test(attribute[3] ?? '') ? 'Load' : null
      const category = postgres ? 'PostgreSql' : owners.map(entry => entry.category).filter(Boolean).pop() ?? null
      const className = owners.map(entry => entry.name).join('+')
      const fullName = `${namespace}.${className}.${method ?? '?'}`
      tests.set(`${fullName}|${category}|${lane}`, { className: owners[0].name, method, fullName, category, lane })
    }
  }
  return [...tests.values()]
}

// Every test of a set's kind runs in exactly one of its lanes; returns the problems.
export function verify(table = readTable(), tests = scanTests()) {
  const problems = []
  for (const [key, set] of Object.entries(table.sets)) {
    const lanes = laneFilters(withEstimates(set, tests))
    const own = tests.filter(test => (set.kind === 'postgres') === (test.category === 'PostgreSql') && test.category !== 'BackupChain')
    if (own.length < (set.minimumTests ?? 1)) problems.push(`${key}: only ${own.length} tests found in the sources (is the scan broken?)`)
    const unnamed = own.filter(test => !test.method).length
    if (unnamed) problems.push(`${key}: ${unnamed} test attribute(s) without a method the scan could read`)
    for (const test of own) {
      const hits = lanes.filter(lane => matches(lane.filter, test)).map(lane => lane.name)
      if (hits.length !== 1) problems.push(`${key}: ${test.fullName}${test.lane ? ` (lane ${test.lane})` : ''} runs in ${hits.length ? hits.join(' and ') : 'no lane'}`)
    }
    const known = new Set(own.flatMap(test => [test.className, `${test.className}.${test.method}`]))
    const stale = Object.keys(set.seconds).filter(name => !known.has(name))
    if (stale.length) console.log(`${key}: ${stale.length} unit(s) of the table have no test any more (harmless; --measure drops them): ${stale.slice(0, 5).join(', ')}`)
  }
  return problems
}

// The measured seconds per unit in the TRX files and job logs under `dirs` (see measure), and how many of them held any.
function readSeconds(set, dirs) {
  const split = new Set(set.splitClasses ?? [])
  const files = []
  const walk = folder => { for (const entry of fs.readdirSync(folder, { withFileTypes: true })) {
    if (entry.isDirectory()) walk(path.join(folder, entry.name)); else if (/\.(trx|log)$/.test(entry.name)) files.push(path.join(folder, entry.name))
  } }
  for (const dir of dirs) walk(dir)
  const skip = new Set((set.fixed ?? []).map(lane => `${lane.name}.trx`))
  const measured = new Map()
  let read = 0
  for (const file of files) {
    if (skip.has(path.basename(file))) continue
    if (file.endsWith('.log')) {
      for (const line of fs.readFileSync(file, 'utf8').split('\n')) {
        const at = line.indexOf(`${secondsLine}{`)
        if (at < 0) continue
        read++
        for (const [unit, seconds] of Object.entries(JSON.parse(line.slice(at + secondsLine.length)))) measured.set(unit, Math.max(measured.get(unit) ?? 0, seconds))
      }
      continue
    }
    read++
    const xml = fs.readFileSync(file, 'utf8')
    const unitOf = new Map()
    for (const match of xml.matchAll(/<UnitTest [^>]*id="([^"]+)"[\s\S]*?<TestMethod [^>]*className="([^"]+)"[^>]*name="([^"]+)"/g)) {
      const className = match[2].split('.').pop().split('+')[0]
      unitOf.set(match[1], split.has(className) ? `${className}.${match[3]}` : className)
    }
    const spans = new Map()
    for (const match of xml.matchAll(/<UnitTestResult [^>]*>/g)) {
      const tag = match[0]
      const unit = unitOf.get(/testId="([^"]+)"/.exec(tag)?.[1])
      if (!unit) continue
      const start = Date.parse(/startTime="([^"]+)"/.exec(tag)[1]), end = Date.parse(/endTime="([^"]+)"/.exec(tag)[1])
      const duration = /duration="(\d+):(\d+):([\d.]+)"/.exec(tag)
      const span = spans.get(unit) ?? { start: Infinity, end: 0, sum: 0 }
      span.start = Math.min(span.start, start); span.end = Math.max(span.end, end)
      if (duration) span.sum += +duration[1] * 3600 + +duration[2] * 60 + +duration[3]
      spans.set(unit, span)
    }
    for (const [unit, span] of spans) {
      const seconds = set.kind === 'postgres' ? (span.end - span.start) / 1000 : span.sum
      measured.set(unit, Math.max(measured.get(unit) ?? 0, seconds))
    }
  }
  return { measured, read }
}

// Seconds from TRX files. postgres (one class at a time): from a class's first test start to its last test end. backend
// (classes in parallel): the sum of the class's test durations. A class in splitClasses is measured per method. The largest
// value over the runs given counts; a unit with no result keeps its old value; units without a test are dropped. With
// splitMinimumSeconds the quicker methods of a split class are not listed: the complement runs them, and their sum goes to
// unlistedSeconds, which counts as its load. splitClassesOnly (backend): classes run side by side there, so only a class whose
// methods run one after another for minutes decides how long a part takes; the table lists nothing else. The TRX of
// a fixed lane (main-1.trx, load.trx) is left out: fixed lanes are not balanced.
export function measure(kind, dirs, table = readTable()) {
  const set = setOf(kind, table)
  const { measured, read } = readSeconds(set, dirs)
  if (!read) throw new Error('no .trx file and no log with measured seconds found')
  const split = new Set(set.splitClasses ?? [])
  // Only the set's own tests: a job log of the other set under the same folder adds nothing.
  const known = new Set(scanTests().filter(test => (kind === 'postgres') === (test.category === 'PostgreSql') && test.category !== 'BackupChain').flatMap(test => [test.className, `${test.className}.${test.method}`]))
  const next = {}
  for (const unit of [...new Set([...Object.keys(set.seconds), ...measured.keys()])].sort(byName)) {
    if (!known.has(unit) || (split.has(unit.split('.')[0]) !== unit.includes('.'))) continue
    const seconds = measured.get(unit) ?? set.seconds[unit]
    if (set.splitClassesOnly && !unit.includes('.')) continue
    if (seconds !== undefined) next[unit] = Math.max(0.1, Math.round(seconds * 10) / 10)
  }
  if (set.splitMinimumSeconds) {
    const quick = Object.keys(next).filter(unit => unit.includes('.') && next[unit] < set.splitMinimumSeconds)
    set.unlistedSeconds = Math.round(quick.reduce((sum, unit) => sum + next[unit], 0))
    for (const unit of quick) delete next[unit]
  }
  set.seconds = next
  return table
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const [mode, ...rest] = process.argv.slice(2)
  const ci = fs.readFileSync(ciPath, 'utf8')
  if (mode === '--write') {
    fs.writeFileSync(ciPath, generate(ci))
    console.log('ci.yml: lanes written')
  } else if (mode === '--check') {
    if (generate(ci) !== ci.replace(/\r\n/g, '\n')) {
      console.error('The ci-lanes blocks of ci.yml differ from .github/scripts/ci-lanes.json: run node .github/scripts/ci-lanes.mjs --write')
      process.exit(1)
    }
    console.log('ci.yml lanes match the table')
  } else if (mode === '--verify') {
    const problems = verify()
    for (const problem of problems.slice(0, 40)) console.error(problem)
    if (problems.length) process.exit(1)
    console.log('every test runs in exactly one lane of its set')
  } else if (mode === '--filter') {
    const [kind, name] = rest
    const lane = laneFilters(withEstimates(setOf(kind))).find(candidate => candidate.name === name)
    if (!lane) throw new Error(`no lane ${name} in the ${kind} set`)
    console.log(lane.filter)
  } else if (mode === '--lanes') {
    console.log(JSON.stringify(laneFilters(withEstimates(setOf(rest[0]))).map(({ name, filter }) => ({ name, filter }))))
  } else if (mode === '--measure') {
    const [kind, ...dirs] = rest
    const table = measure(kind, dirs)
    fs.writeFileSync(tablePath, `${JSON.stringify(table, null, 2)}\n`)
    console.log(`.github/scripts/ci-lanes.json: ${kind} seconds updated (--write only when the lanes themselves change)`)
  } else if (mode === '--seconds') {
    const [kind, ...dirs] = rest
    const { measured } = readSeconds(setOf(kind), dirs)
    console.log(secondsLine + JSON.stringify(Object.fromEntries([...measured].map(([unit, seconds]) => [unit, Math.round(seconds * 10) / 10]))))
  } else if (!mode) {
    for (const [key, set] of Object.entries(readTable().sets)) {
      console.log(`${key}:`)
      for (const lane of laneFilters(withEstimates(set))) console.log(`  ${lane.name.padEnd(8)} ${lane.seconds === null ? 'fixed' : `${lane.seconds} s`}`)
    }
  } else {
    console.error(`unknown mode ${mode}`)
    process.exit(2)
  }
}
