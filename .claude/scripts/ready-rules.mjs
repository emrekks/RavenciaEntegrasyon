// The selection rules of ready.sh (.claude/scripts/ready.mjs runs them): which checks and tests of Validate the files a branch
// changed are most likely to break. Everything here only reads files; nothing runs. Where the repository already has a rule or a
// table it is read, not copied: the halves come from .github/scripts/validate-scope.sh (ready.mjs asks it), the tests and their
// seconds from .github/scripts/ci-lanes.{mjs,json}, the screens from tests/visual/{routes,route-shard,layout-scenarios}.mjs.
// tests/ops/test-ready.sh covers the rules (ready-rules.test.mjs).
import fs from 'node:fs'
import path from 'node:path'
import { scanTests } from '../../.github/scripts/ci-lanes.mjs'

export const WEB = 'src/MarketplaceHub.Web/'
export const TESTS = 'tests/MarketplaceHub.Application.Tests/'
const MIGRATIONS = 'src/MarketplaceHub.Infrastructure/Persistence/Migrations/'
const words = text => new Set(text.match(/[\p{L}_][\p{L}\p{N}_]*/gu) ?? [])
const intersects = (a, b) => { const [small, large] = a.size < b.size ? [a, b] : [b, a]; for (const item of small) if (large.has(item)) return true; return false }
const byName = (a, b) => (a < b ? -1 : a > b ? 1 : 0)

/** A tree on disk: `files` are the repository paths (git ls-files), `read` returns a file's text ('' when it is gone). */
export function openRepo(root, files) {
  const cache = new Map()
  const read = file => {
    if (!cache.has(file)) { let text = ''; try { text = fs.readFileSync(path.join(root, file), 'utf8') } catch { /* deleted */ } cache.set(file, text.replace(/\r\n/g, '\n')) }
    return cache.get(file)
  }
  return { root, files, has: file => files.includes(file), read }
}

// --- the diff -------------------------------------------------------------------------------------------------------------------

/** `git diff -U0` text -> file => { added: [[line, text]], removed: [text] }. */
export function parseDiff(text) {
  const out = new Map()
  let entry = null, line = 0, inHunk = false
  for (const row of text.split('\n')) {
    if (row.startsWith('diff --git ')) { entry = null; inHunk = false; continue }
    if (!inHunk && (row.startsWith('--- ') || row.startsWith('+++ '))) {
      const file = row.slice(4).replace(/^"|"$/g, '').replace(/^[ab]\//, '').replace(/\t$/, '')
      if (file !== '/dev/null') { entry = out.get(file) ?? { added: [], removed: [] }; out.set(file, entry) }
      continue
    }
    const hunk = /^@@ -\d+(?:,\d+)? \+(\d+)/.exec(row)
    if (hunk) { line = +hunk[1]; inHunk = true; continue }
    if (!entry || !inHunk) continue
    if (row.startsWith('+')) entry.added.push([line++, row.slice(1).replace(/\r$/, '')])
    else if (row.startsWith('-')) entry.removed.push([line, row.slice(1).replace(/\r$/, '')])
  }
  return out
}

const typeLine = /^(\s*)(?:\[[^\]]*\]\s*)?(?:(?:public|internal|private|protected|sealed|static|abstract|partial|file|readonly|ref|new)\s+)*(?:class|record struct|record|struct|interface|enum)\s+([\p{L}_][\p{L}\p{N}_]*)/u
const memberLine = /^\s*(?:(?:public|internal|private|protected|static|sealed|override|virtual|abstract|async|readonly|required|const|new|partial|extern)\s+)+[^=;(){}]*?([\p{L}_][\p{L}\p{N}_]*)\s*(?:<[^()]*>)?\s*(?:\(|\{|=|;)/u
const ignoredLine = /^\s*(?:\/\/.*)?$/

/** What a C# change touches: the types and members around its lines (comments and blank lines alone touch nothing). */
export function touchedCSharp(text, change) {
  const lines = text.split('\n')
  const types = new Set(), members = new Set(), entities = new Set()
  const visit = (at, row) => {
    if (ignoredLine.test(row)) return
    const own = typeLine.exec(row)
    if (own) types.add(own[2])
    const ownMember = memberLine.exec(row)
    if (ownMember) members.add(ownMember[1])
    // Positional record parameters: "string Name," adds a member without a modifier.
    for (const [, name] of row.matchAll(/\b[A-Z][\w<>[\]?.]*\??\s+([A-Z]\w*)\s*(?=[,)=])/g)) members.add(name)
    let indent = Math.max(1, row.length - row.trimStart().length), memberFound = Boolean(ownMember), entityFound = false
    for (let index = Math.min(at, lines.length) - 1; index >= 0; index--) {
      const above = lines[index]
      if (!entityFound) { const entity = /\bEntity<(\w+)>/.exec(above); if (entity) { entities.add(entity[1]); entityFound = true } }
      const type = typeLine.exec(above)
      if (type && (type[1].length < indent || type[1].length === 0)) { types.add(type[2]); if (type[1].length === 0) break; indent = type[1].length; continue }
      if (!memberFound && !type) {
        const member = memberLine.exec(above)
        if (member && above.length - above.trimStart().length <= Math.max(4, indent)) { members.add(member[1]); memberFound = true }
      }
    }
    const inline = /\bEntity<(\w+)>/.exec(row)
    if (inline) entities.add(inline[1])
  }
  for (const [at, row] of [...change.added, ...change.removed]) visit(at, row)
  return { types, members, entities, any: [...change.added, ...change.removed].some(([, row]) => !ignoredLine.test(row)) }
}

// --- C# ------------------------------------------------------------------------------------------------------------------------

// Files that name (nearly) every service: a use there says nothing about who is affected.
const hub = file => /(?:DependencyInjection|AppDbContext|Program|ServiceRegistration)[^/]*\.cs$|ModelConfiguration\.cs$|\/Migrations\//.test(file)

export function indexCSharp(repo) {
  const source = repo.files.filter(file => /^src\/MarketplaceHub\.(?!Web\/).*\.cs$/.test(file) && !file.startsWith(MIGRATIONS))
  const tests = repo.files.filter(file => file.startsWith(TESTS) && file.endsWith('.cs'))
  const migrations = repo.files.filter(file => file.startsWith(MIGRATIONS) && file.endsWith('.cs') && !file.endsWith('.Designer.cs'))
  const describe = file => {
    const text = repo.read(file), types = new Set()
    for (const row of text.split('\n')) { const type = typeLine.exec(row); if (type) types.add(type[2]) }
    return { file, text, types, tokens: words(text) }
  }
  // entity => "schema.table", from the model configuration.
  const tables = new Map()
  for (const file of source.filter(name => /(?:ModelConfiguration|AppDbContext)[^/]*\.cs$/.test(name)))
    for (const [, entity, table, schema] of repo.read(file).matchAll(/Entity<(\w+)>\([\s\S]{0,400}?ToTable\(\s*"(\w+)"\s*,\s*"(\w+)"/g)) if (!tables.has(entity)) tables.set(entity, `${schema}.${table}`)
  // The top-level test classes (all partial files together) and their kind.
  const kinds = new Map()
  for (const test of scanTests(path.join(repo.root, TESTS))) {
    const kind = kinds.get(test.className) ?? { postgres: false, unit: false, methods: new Set() }
    if (test.category === 'PostgreSql') { kind.postgres = true; kind.load ||= test.lane === 'Load' } else if (test.category !== 'BackupChain') kind.unit = true
    kind.methods.add(test.method)
    kinds.set(test.className, kind)
  }
  const testFiles = tests.map(describe)
  const classes = new Map()
  for (const entry of testFiles) for (const type of entry.types) {
    const kind = kinds.get(type)
    if (!kind || !new RegExp(`^(?:[\\w ]+ )?(?:class|record) ${type}\\b`, 'm').test(entry.text)) continue
    const known = classes.get(type) ?? { name: type, ...kind, files: [], tokens: new Set(), text: '' }
    known.files.push(entry.file)
    for (const token of entry.tokens) known.tokens.add(token)
    known.text += entry.text
    classes.set(type, known)
  }
  return { source: source.map(describe), testFiles, classes, tables, migrations: migrations.map(describe), goldens: indexGoldens(repo, classes, new Set(tables.values())) }
}

/** The recorded answers under Fixtures/ and the root of the test project: file => { classes that compare with it, tables its text names }. */
export function indexGoldens(repo, classes, knownTables) {
  const fixtures = `${TESTS}Fixtures/`
  const out = new Map()
  const names = []
  for (const file of repo.files) {
    if (!file.startsWith(TESTS) || file.endsWith('.cs') || !(file.startsWith(fixtures) || /\.(?:golden\.\w+|snapshot\.txt)$/.test(file))) continue
    const tables = new Set()
    for (const [, schema, table] of repo.read(file).matchAll(/\b([a-z_]+)\\*(?:"|u0022)?\.\\*(?:"|u0022)?([a-z_0-9]+)/g)) if (knownTables.has(`${schema}.${table}`)) tables.add(`${schema}.${table}`)
    out.set(file, { classes: new Set(), tables })
    names.push([file, file.replace(fixtures, '').replace(TESTS, '').replace(/\.golden\.(?:delta|json)$/, '.golden')])
  }
  const folders = new Set(names.map(([, name]) => name.split('/')[0]).filter(name => !name.includes('.')))
  for (const entry of classes.values()) {
    for (const [, literal] of entry.text.matchAll(/\$?"([^"\n]{3,160})"/g)) {
      let pattern
      // A folder's name alone counts only where the class builds a path under Fixtures ("Trendyol" is a store's name everywhere else).
      if (folders.has(literal)) { if (!/"Fixtures"/.test(entry.text)) continue; pattern = new RegExp(`^${literal}/`) }
      else if (/\.golden\.|\.snapshot\.|\.story|^[A-Z]\w+\/[\w{}./-]+$/.test(literal)) {
        const escaped = literal.replace(/^Fixtures\//, '').replace(/\.golden\.(?:json|delta)$/, '.golden').replace(/[.*+?^$()|[\]\\]/g, '\\$&').replace(/\{[^{}]*\}/g, '[^/]*')
        try { pattern = new RegExp(`^${escaped}`) } catch { continue }
      } else continue
      for (const [file, name] of names) if (pattern.test(name)) out.get(file).classes.add(entry.name)
    }
  }
  return out
}

/** The entities whose stored shape a change alters and their tables, plus the tables a changed migration names. */
export function changedTables(repo, index, touched, changed) {
  const tables = new Map()
  const add = (table, why) => { if (!tables.has(table)) tables.set(table, why) }
  for (const [file, touch] of touched) {
    if (/ModelConfiguration\.cs$/.test(file)) for (const entity of touch.entities) if (index.tables.has(entity)) add(index.tables.get(entity), `${path.basename(file)} ${entity}`)
    if (file.startsWith('src/MarketplaceHub.Domain/')) for (const type of touch.types) if (index.tables.has(type) && touch.members.size) add(index.tables.get(type), `${path.basename(file)} ${type}`)
  }
  for (const { file, status } of changed) {
    if (!file.startsWith(MIGRATIONS) || !file.endsWith('.cs') || /(?:Designer|Snapshot)\.cs$/.test(file) || status === 'D') continue
    const text = repo.read(file)
    const up = text.slice(Math.max(0, text.indexOf('void Up(')), text.indexOf('void Down(') > 0 ? text.indexOf('void Down(') : undefined)
    const known = new Set(index.tables.values())
    for (const [, name] of up.matchAll(/(?:table|name):\s*"(\w+)"/g)) for (const [, schema] of up.matchAll(/schema:\s*"(\w+)"/g)) if (known.has(`${schema}.${name}`) || /DropTable/.test(up)) add(`${schema}.${name}`, path.basename(file))
    for (const [, schema, name] of up.matchAll(/\b([a-z_]+)"?\."?([a-z_0-9]+)\b/g)) if (known.has(`${schema}.${name}`)) add(`${schema}.${name}`, path.basename(file))
  }
  return tables
}

/** Types reached from the changed ones by "is named in a file that declares": level 0 the changed types, level 1 their users ... */
export function reach(index, types, depth = 4) {
  const levels = [new Set(types)]
  const seen = new Set(types)
  const files = index.source.filter(entry => !hub(entry.file))
  const used = new Set()
  for (let level = 1; level <= depth; level++) {
    const next = new Set()
    for (const entry of files) {
      if (used.has(entry.file) || !intersects(levels[level - 1], entry.tokens)) continue
      used.add(entry.file)
      for (const type of entry.types) if (!seen.has(type)) { seen.add(type); next.add(type) }
    }
    if (!next.size) break
    levels.push(next)
  }
  return levels
}

const BROAD = 15        // a type more PostgreSQL classes than this name says little on its own: the changed member must be named too
const SLOW_UNIT = 8     // a unit test class at least this long (seconds, ci-lanes.json) runs only when the change is near it
const DEFAULT_PG = 3    // a class without a measured time

/** The seconds of a set of ci-lanes.json per class. */
export function classSeconds(set) {
  const out = new Map()
  for (const [unit, seconds] of Object.entries(set?.seconds ?? {})) { const name = unit.split('.')[0]; out.set(name, (out.get(name) ?? 0) + seconds) }
  for (const lane of set?.fixed ?? []) for (const name of lane.classes ?? []) out.set(name, 70)
  return out
}

/**
 * The PostgreSQL classes, most telling first: { name, rank, seconds, why, methods? }. Rank 1: the change edits the class or its golden; 2: it
 * uses a changed test helper, or its golden, or the migration it runs, names a table whose shape changed; 3: its SQL names one, or it names the changed type (and, for a type many classes name, the changed
 * member); 4: every other golden and characterization class, nearest first, when behaviour changed. `far` are the classes that name a
 * changed type only broadly: not selected, reported.
 */
export function selectPostgres(repo, index, touched, changed, table) {
  const seconds = classSeconds(table?.sets?.postgres)
  const units = Object.entries(table?.sets?.postgres?.seconds ?? {})
  const picks = new Map(), far = []
  const postgres = [...index.classes.values()].filter(entry => entry.postgres && !entry.load)
  const pick = (entry, rank, why, order = 0) => {
    const known = picks.get(entry.name)
    if (!known || rank < known.rank) picks.set(entry.name, { name: entry.name, rank, order, seconds: seconds.get(entry.name) ?? DEFAULT_PG, why })
  }
  const files = new Set(changed.map(({ file }) => file))
  const goldenClasses = new Map()
  for (const [file, golden] of index.goldens) for (const name of golden.classes) goldenClasses.set(name, [...(goldenClasses.get(name) ?? []), file])

  // A shared helper is a type of its own: one nested in a test class (Seed, Client ...) belongs to that class.
  const helperTypes = new Set()
  for (const [file, touch] of touched) if (file.startsWith(TESTS) && touch.any) {
    const own = new Set([...repo.read(file).matchAll(/^(?:\w+ )*(?:class|record|struct|interface|enum) (\w+)/gm)].map(match => match[1]))
    for (const type of touch.types) if (own.has(type) && !index.classes.has(type)) helperTypes.add(type)
  }
  for (const entry of postgres) {
    const own = entry.files.filter(file => files.has(file) && (touched.get(file)?.any ?? true))
    if (own.length) pick(entry, 1, `its file changed: ${path.basename(own[0])}`)
    const golden = (goldenClasses.get(entry.name) ?? []).find(file => files.has(file))
    if (golden) pick(entry, 1, `its golden changed: ${golden.replace(`${TESTS}Fixtures/`, '')}`)
    if (helperTypes.size && intersects(helperTypes, entry.tokens)) pick(entry, 2, `uses the changed test helper ${[...helperTypes].find(type => entry.tokens.has(type))}`)
  }

  const tables = changedTables(repo, index, touched, changed)
  if (tables.size) {
    const migrations = new Map(index.migrations.flatMap(entry => [...entry.types].map(type => [type, entry])))
    for (const entry of postgres) {
      for (const file of goldenClasses.get(entry.name) ?? []) {
        const hit = [...tables.keys()].find(name => index.goldens.get(file).tables.has(name))
        if (hit) { pick(entry, 2, `its golden reads ${hit} (${tables.get(hit)})`); break }
      }
      // A test that runs an old migration by name breaks when a table that migration's SQL touches goes.
      for (const token of entry.tokens) {
        const migration = migrations.get(token)
        const hit = migration && [...tables.keys()].find(name => migration.text.replaceAll('"', '').includes(name))
        if (hit) { pick(entry, 2, `runs migration ${token}, which touches ${hit}`); break }
      }
      const sql = [...tables.keys()].find(name => new RegExp(`\\b${name.replace('.', '"?\\."?')}\\b`).test(entry.text))
      if (sql) pick(entry, 3, `its SQL names ${sql} (${tables.get(sql)})`)
    }
  }

  const types = new Set(), members = new Set()
  for (const [file, touch] of touched) if (file.startsWith('src/') && touch.any) { for (const type of touch.types) types.add(type); for (const member of touch.members) members.add(member) }
  if (types.size) {
    const named = new Map([...types].map(type => [type, postgres.filter(entry => entry.tokens.has(type))]))
    for (const [type, users] of [...named].sort((a, b) => a[1].length - b[1].length || byName(a[0], b[0]))) for (const entry of users) {
      const member = [...members].find(name => name !== type && entry.tokens.has(name))
      if (users.length <= BROAD) pick(entry, 3, `names ${type}`, users.length)
      else if (member && !index.tables.has(type)) pick(entry, 3, `names ${type} and ${member}`, users.length)
      else if (!picks.has(entry.name)) far.push(entry.name)
    }
    const levels = reach(index, types)
    for (const entry of postgres) {
      if (!goldenClasses.has(entry.name) && !/Golden|Characterization/.test(entry.name)) continue
      const level = levels.findIndex(level => intersects(level, entry.tokens))
      pick(entry, 4, level < 0 ? 'golden class, no short path from the change' : level === 0 ? 'golden class that names the changed type' : `golden class ${level} step(s) from the change`, level < 0 ? 9 : level)
    }
  }

  // A long class whose own change is a few test methods runs those methods only.
  for (const item of picks.values()) {
    const entry = index.classes.get(item.name)
    if (item.rank !== 1 || item.seconds < 40 || !item.why.startsWith('its file')) continue
    const touchedMembers = entry.files.flatMap(file => files.has(file) ? [...(touched.get(file)?.members ?? [])] : [])
    const methods = [...new Set(touchedMembers)].filter(name => entry.methods.has(name))
    if (!methods.length || methods.length > 12) continue
    const measured = new Map(units.filter(([unit]) => unit.startsWith(`${item.name}.`)).map(([unit, value]) => [unit.split('.')[1], value]))
    item.methods = methods.sort(byName)
    item.seconds = methods.reduce((sum, name) => sum + (measured.get(name) ?? item.seconds / Math.max(1, entry.methods.size)), 1)
    item.why += ` (only ${methods.length} of its ${entry.methods.size} tests)`
  }
  // Among golden classes as near as each other, the one that compares the most answers per second first.
  const breadth = item => (item.rank === 4 || item.rank === 2 ? -((goldenClasses.get(item.name)?.length ?? 0) / (item.seconds + 1)) : item.seconds)
  const list = [...picks.values()].sort((a, b) => a.rank - b.rank || a.order - b.order || breadth(a) - breadth(b) || byName(a.name, b.name))
  return { list, tables, far: [...new Set(far)].filter(name => !picks.has(name)).sort(byName), farSeconds: [...new Set(far)].filter(name => !picks.has(name)).reduce((sum, name) => sum + (seconds.get(name) ?? DEFAULT_PG), 0), total: [...seconds.values()].reduce((a, b) => a + b, 0) }
}

/** The unit tests: all of them, less the slow classes the change is nowhere near. */
export function selectUnit(index, touched, changed, table) {
  const seconds = classSeconds(table?.sets?.backend)
  const files = new Set(changed.map(({ file }) => file))
  const types = new Set()
  for (const [, touch] of touched) if (touch.any) for (const type of touch.types) types.add(type)
  // Near: the class names a changed type, or a type whose file uses one, that few test classes name.
  const users = type => [...index.classes.values()].filter(entry => entry.tokens.has(type)).length
  const near = reach(index, types, 1).map(level => new Set([...level].filter(type => users(type) <= BROAD)))
  const left = []
  for (const [name, value] of seconds) {
    const entry = index.classes.get(name)
    if (value < SLOW_UNIT || !entry || entry.files.some(file => files.has(file)) || near.some(level => intersects(level, entry.tokens))) continue
    left.push({ name, seconds: value })
  }
  left.sort((a, b) => b.seconds - a.seconds)
  // The classes a change breaks most often: near ones, and those that hold the sources, the registrations or a file to a rule.
  const slow = new Set(left.map(item => item.name)), first = []
  for (const entry of index.classes.values()) {
    if (!entry.unit || slow.has(entry.name)) continue
    if (entry.files.some(file => files.has(file)) || near.some(level => intersects(level, entry.tokens)) || /\b(?:TestRepository|ArchitectureSource|GoldenStore)\b|snapshot|ReadAll(?:Text|Lines)/.test(entry.text)) first.push({ name: entry.name, seconds: seconds.get(entry.name) ?? 0.3 })
  }
  return { left, first, seconds: [...seconds.values()].reduce((a, b) => a + b, 0) - left.reduce((sum, item) => sum + item.seconds, 0) }
}

// --- the web -------------------------------------------------------------------------------------------------------------------

/** Module graph of src/MarketplaceHub.Web/{src,scripts,tests}: file => { imports, lazy } (static and dynamic edges, .css included). */
export function indexWeb(repo) {
  const files = new Set(repo.files.filter(file => file.startsWith(WEB) && /\.(?:[cm]?[jt]sx?|css|json)$/.test(file)))
  const graph = new Map()
  const resolve = (from, specifier) => {
    const clean = specifier.replace(/\?.*$/, '')
    const base = clean.startsWith('/src/') ? path.posix.join(WEB, clean) : clean.startsWith('.') ? path.posix.join(path.posix.dirname(from), clean) : null
    if (!base) return null
    for (const candidate of [base, `${base}.ts`, `${base}.tsx`, `${base}.mjs`, `${base}.js`, `${base}/index.ts`, `${base}/index.tsx`]) if (files.has(candidate)) return candidate
    return null
  }
  for (const file of files) {
    if (file.endsWith('.json')) { graph.set(file, { imports: new Set(), lazy: new Set() }); continue }
    const text = repo.read(file), imports = new Set(), lazy = new Set()
    const add = (set, specifier) => { const target = resolve(file, specifier); if (target) set.add(target) }
    if (file.endsWith('.css')) for (const [, specifier] of text.matchAll(/@import\s+(?:url\()?['"]([^'"]+)['"]/g)) add(imports, specifier)
    else {
      // A type-only import leaves nothing at run time: the typecheck covers it.
      const code = text.replace(/^(?:import|export) type\b[^'"]*?from\s*['"][^'"\n]+['"]/gm, '')
      for (const [, specifier] of code.matchAll(/(?:\bfrom\s*|\bimport\s+)['"]([^'"\n]+)['"]/g)) add(imports, specifier)
      for (const [, specifier] of text.matchAll(/\b(?:import|vi\.mock|importActual(?:<[^(]*>)?)\s*\(\s*['"]([^'"\n]+)['"]/g)) add(lazy, specifier)
    }
    graph.set(file, { imports, lazy })
  }
  return graph
}

/** Everything a module loads: static edges, and with `lazy` the dynamic ones too; `stop` files are not entered. */
export function closure(graph, start, { lazy = true, stop = new Set() } = {}) {
  const seen = new Set(), waiting = [start].flat()
  while (waiting.length) {
    const file = waiting.pop()
    if (seen.has(file) || stop.has(file)) continue
    seen.add(file)
    const node = graph.get(file)
    if (node) waiting.push(...node.imports, ...(lazy ? node.lazy : []))
  }
  return seen
}

const testName = /\.(?:test|spec)\.[cm]?[jt]sx?$/
const readsFiles = /\breadFileSync\b|\breaddirSync\b|import\.meta\.glob|\?raw\b|\bexecFileSync\b|\bspawnSync\b/

/** The vitest files: those that load a changed module, the changed ones, and those that read sources or CSS as text. */
export function selectVitest(repo, graph, changed) {
  const web = new Set(changed.map(({ file }) => file).filter(file => file.startsWith(WEB)))
  const others = changed.map(({ file }) => file).filter(file => !file.startsWith(WEB))
  const picks = new Map()
  const tests = [...graph.keys()].filter(file => testName.test(file))
  // A test that reads files as text depends on what it reads, which no import shows: it runs with every web change, and with a
  // change outside the web when it names the file.
  const reader = file => readsFiles.test(repo.read(file)) || [...graph.get(file).imports].some(next => !testName.test(next) && readsFiles.test(repo.read(next)))
  for (const file of tests) {
    const loaded = closure(graph, file)
    const hit = [...web].find(name => loaded.has(name))
    if (hit) picks.set(file, hit === file ? 'changed' : `loads ${hit.slice(WEB.length)}`)
    else if (web.size && reader(file)) picks.set(file, 'reads source files as text')
    else { const named = others.find(name => repo.read(file).includes(path.basename(name))); if (named) picks.set(file, `names ${path.basename(named)}`) }
  }
  return { picks, total: tests.length }
}

/** route name => the page module behind it, from src/app/route-components.ts (addresses and lazy page modules). */
export function routeModules(repo, graph, routes) {
  const file = `${WEB}src/app/route-components.ts`, text = repo.read(file)
  const modules = new Map()
  for (const [, name, specifier] of text.matchAll(/export const (\w+) = page\(\(\) => import\('([^']+)'\)/g)) {
    const base = path.posix.join(path.posix.dirname(file), specifier)
    modules.set(name, [base, `${base}.tsx`, `${base}.ts`, `${base}/index.ts`, `${base}/index.tsx`].find(candidate => graph.has(candidate)) ?? null)
  }
  const addresses = [...text.matchAll(/\[\/((?:\\.|[^/\\]|\[[^\]]*\])+)\/, (\w+)\]/g)].map(([, source, name]) => [new RegExp(source), name])
  return new Map(routes.map(([name, address]) => {
    const page = addresses.find(([pattern]) => pattern.test(address.split('?')[0]))?.[1]
    return [name, { module: modules.get(page) ?? null, component: page ?? null, address }]
  }))
}

/**
 * The screens a web change can touch: route => { why, own } with `own` the number of changed files its page loads itself. A file the shell
 * loads (main.tsx, statically), a shared style sheet or the visual tests' own fixtures touch every screen (`all`).
 */
export function selectRoutes(repo, graph, changed, routes) {
  const files = changed.map(({ file }) => file).filter(file => file.startsWith(WEB) && !testName.test(file) && !/\.md$/.test(file))
  const app = files.filter(file => file.startsWith(`${WEB}src/`) || file === `${WEB}index.html`)
  const visual = files.filter(file => file.startsWith(`${WEB}tests/visual/`))
  const pages = routeModules(repo, graph, routes)
  const shell = closure(graph, `${WEB}src/main.tsx`, { lazy: false })
  const pageFiles = new Set([...pages.values()].map(page => page.module).filter(Boolean))
  const shellAll = closure(graph, `${WEB}src/main.tsx`, { stop: pageFiles })
  const loads = new Map([...pageFiles].map(module => [module, closure(graph, module)]))
  const everywhere = [...app.filter(file => shell.has(file) || shellAll.has(file) || !graph.has(file) || file.startsWith(`${WEB}src/styles/`)), ...visual]
  const picks = new Map()
  for (const [name, page] of pages) {
    const own = page.module ? app.filter(file => loads.get(page.module).has(file)) : []
    const direct = own.filter(file => !shellAll.has(file))
    if (direct.length) picks.set(name, { why: direct[0].slice(WEB.length), own: direct.length, page: page.component })
    else if (everywhere.length) picks.set(name, { why: `${everywhere[0].slice(WEB.length)} (every screen)`, own: 0, page: page.component })
  }
  return { picks, all: everywhere.length > 0, app, visual, css: files.some(file => file.endsWith('.css')) }
}

// --- the shell scripts and workflows --------------------------------------------------------------------------------------------

/**
 * The tests/ops scripts that cover a changed file: they name it, walk the folder it is in, or name a script that names it. `indirect` are
 * the last kind, and those that only name a file many of them name (assert.sh).
 */
const COMMON = 20
export function selectOps(repo, changed) {
  const tests = repo.files.filter(file => /^tests\/ops\/test-[^/]+\.sh$/.test(file))
  const scripts = repo.files.filter(file => /^(?:deploy|\.claude|\.github|tests\/ops)\/.*\.(?:sh|mjs)$/.test(file) && !tests.includes(file))
  const names = (text, file) => {
    const base = path.posix.basename(file)
    const at = text.search(new RegExp(`(?:^|[^\\w.-])${base.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}(?![\\w-])`))
    return at >= 0 && (!/^(?:README\.md|index\.ts|package\.json)$/.test(base) || text.includes(file))
  }
  // The folders a test walks: a search or a glob over a repository path in it (src/ or docs/ whole says nothing).
  const walks = (text, file) => {
    for (const [, folder] of text.matchAll(/(?:grep -r[^\n]*?|find |git [^\n]*?ls-files[^\n]*?|git [^\n]*?grep[^\n]*?|for \w+ in )["']?(?:\$\{?\w+\}?\/)?((?:src|tests|deploy|docs|\.github|\.claude)\/?[\w./-]*)/g)) if (/^(?:\.claude|\.github|\w+)\/[\w.-]/.test(folder) && file.startsWith(folder.replace(/\/$/, '') + '/')) return folder
    return null
  }
  const picks = new Map(), indirect = new Set()
  const common = new Set(changed.map(({ file }) => file).filter(file => !tests.includes(file) && tests.filter(test => names(repo.read(test), file)).length > COMMON))
  for (const test of tests) {
    const text = repo.read(test)
    const called = scripts.filter(script => names(text, script))
    for (const { file } of changed) {
      if (file === test) { picks.set(test, 'changed'); break }
      if (names(text, file)) { picks.set(test, `names ${path.posix.basename(file)}`); if (!common.has(file)) { indirect.delete(test); break } indirect.add(test) }
      const folder = walks(text, file)
      if (folder) { picks.set(test, `walks ${folder}`); indirect.delete(test); break }
      const script = !scripts.includes(file) ? null : called.find(name => names(repo.read(name), file))
      if (script && !picks.has(test)) { picks.set(test, `runs ${path.posix.basename(script)}, which names ${path.posix.basename(file)}`); indirect.add(test) }
    }
  }
  // These read the whole tree, or the sources of both test projects.
  const always = (name, why, when) => { const file = `tests/ops/${name}`; if (tests.includes(file) && when) { if (!picks.has(file)) picks.set(file, why); indirect.delete(file) } }
  always('test-public-details.sh', 'reads every tracked file', changed.length > 0)
  always('test-ci-validate-scope.sh', 'reads which tests read the other half', changed.some(({ file }) => /\.cs$|\.test\.[mt]?[jt]sx?$/.test(file) || file.startsWith(`${WEB}src/`)))
  always('test-ci-lanes.sh', 'every test runs in exactly one lane', changed.some(({ file }) => file.startsWith(TESTS)))
  return { picks, indirect, total: tests.length }
}

/**
 * Why the guide and document tests are near: a document or an agent file changed (it can cite a path that is not there), a file that a
 * document cites is gone, or a cited file lost a name the document gives beside it. `diff` as parseDiff reads it.
 */
export function selectDocs(repo, changed, diff = new Map()) {
  const documents = repo.files.filter(file => /^docs\/.*\.md$|^CLAUDE\.md$|^\.claude\/skills\/.*\.md$/.test(file))
  const own = changed.find(({ file }) => /^docs\/|^[^/]+\.md$|^\.claude\//.test(file) && !file.includes('/baseline-raises/'))
  if (own) return `${own.file} changed`
  for (const { file, status } of changed) {
    const base = path.posix.basename(file), removed = (diff.get(file)?.removed ?? []).map(([, row]) => row).join('\n')
    if (status !== 'D' && !removed) continue
    for (const document of documents) {
      const lines = repo.read(document).split('\n').filter(row => row.includes(base))
      if (status === 'D' && lines.length) return `${document} cites ${base}, which is gone`
      const lost = lines.flatMap(row => row.match(/[\p{L}_][\p{L}\p{N}_.-]{3,}/gu) ?? []).find(name => name !== base && removed.includes(name) && !repo.read(file).includes(name))
      if (lost) return `${document} names ${lost} of ${base}, which is gone`
    }
  }
  return null
}

// --- time ---------------------------------------------------------------------------------------------------------------------

/** Wall seconds of `tasks` ({ id, seconds, cores, needs, heavy }) on `cores` cores, in the given order; `oneHeavy`: one heavy task at a time. */
export function simulate(tasks, cores, oneHeavy = false) {
  const finish = new Map(), waiting = [...tasks], running = []
  const known = new Set(tasks.map(task => task.id))
  let now = 0, free = cores
  while (waiting.length || running.length) {
    for (let index = 0; index < waiting.length; index++) {
      const task = waiting[index]
      const need = Math.min(task.cores, cores)
      if ((task.needs ?? []).some(id => known.has(id) && !(finish.get(id) <= now)) || need > free + 0.01 || (oneHeavy && task.heavy && running.some(other => other.task.heavy))) continue
      free -= need
      running.push({ task, need, end: now + task.seconds })
      waiting.splice(index--, 1)
    }
    if (!running.length) throw new Error(`nothing can start: ${waiting.map(task => task.id).join(', ')}`)
    running.sort((a, b) => a.end - b.end)
    const done = running.shift()
    now = done.end
    free += done.need
    finish.set(done.task.id, now)
  }
  return now
}
