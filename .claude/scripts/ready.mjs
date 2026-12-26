// The planner and runner behind ready.sh: reads the change, asks ready-rules.mjs what it can break, fits that into the time budget and
// runs it. Usage and options: .claude/scripts/ready.sh.
import { execFileSync, spawn } from 'node:child_process'
import fs from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import { pathToFileURL, fileURLToPath } from 'node:url'
import * as rules from './ready-rules.mjs'

const { WEB, TESTS } = rules
const windows = process.platform === 'win32'
const plural = (count, word) => `${count} ${word}${count === 1 ? '' : /(?:s|ss)$/.test(word) ? 'es' : 's'}`
const minutes = seconds => (seconds < 90 ? `${Math.round(seconds)} s` : `${Math.floor(seconds / 60)} min ${Math.round(seconds % 60)} s`)
const sum = list => list.reduce((total, item) => total + item.seconds, 0)

// --- the change ------------------------------------------------------------------------------------------------------------------

const git = (root, ...args) => execFileSync('git', ['-C', root, '-c', 'core.quotePath=false', ...args], { encoding: 'utf8', maxBuffer: 1 << 29, stdio: ['ignore', 'pipe', 'pipe'] })

/** The files changed against `base`, uncommitted and untracked ones too, and the repository as it is on disk. */
export function readChange(root, base) {
  const changed = git(root, 'diff', '--no-renames', '--name-status', base).split('\n').filter(Boolean).map(line => { const [status, file] = line.split('\t'); return { status: status[0], file } })
  const untracked = git(root, 'ls-files', '--others', '--exclude-standard').split('\n').filter(Boolean)
  changed.push(...untracked.map(file => ({ status: 'A', file })))
  const files = [...new Set([...git(root, 'ls-files').split('\n').filter(Boolean), ...untracked])].filter(file => fs.existsSync(path.join(root, file)))
  const diff = rules.parseDiff(git(root, 'diff', '--no-renames', '--no-color', '--no-ext-diff', '-U0', base, '--', ':!*.golden.*', ':!*.json', ':!*.lock'))
  const repo = rules.openRepo(root, files)
  for (const file of untracked) if (file.endsWith('.cs')) diff.set(file, { added: repo.read(file).split('\n').map((text, index) => [index + 1, text]), removed: [] })
  return { changed, diff, repo }
}

/** Validate's own decision for these paths (.github/scripts/validate-scope.sh): which halves it runs. */
function validateScope(root, files) {
  const out = execFileSync('bash', ['-c', 'source .github/scripts/validate-scope.sh && validate_scope'], { cwd: root, input: files.join('\n') + '\n', encoding: 'utf8' })
  return { backend: /^backend=true$/m.test(out), frontend: /^frontend=true$/m.test(out), reason: /^scope=(.*)$/m.exec(out)?.[1] ?? '' }
}

// --- the plan --------------------------------------------------------------------------------------------------------------------

// Seconds measured in Validate on a 4-core runner (24-26 Dec 2026); a machine with more cores takes the parallel ones faster.
const COST = { build: 120, rebuild: 60, unitStart: 25, laneStart: 15, vitestAll: 126, opsTest: 12, smokeRoute: 1.3, smokeStart: 5, layoutScreen: 3.5, layoutStart: 12, contract: 8.5, contractStart: 10 }
const ROOM = 90
// How a route's measured seconds (route-shard.mjs) split over the three checks.
const ROUTE_SHARE = { design: 0.27, layers: 0.36, sheets: 0.37 }

/**
 * What to run for a change: { tasks, skipped, deferred, left, estimate, budget ... }. `env`: { cloud, cores, browser, chromium, postgres, budget, all,
 * webReady, shellcheck, built }.
 */
export async function makePlan(root, { changed, diff, repo }, base, env) {
  const files = changed.map(({ file }) => file)
  const present = files.filter(file => repo.has(file))
  const scope = files.length ? validateScope(root, files) : { backend: false, frontend: false, reason: 'nothing changed' }
  const table = JSON.parse(repo.read('.github/scripts/ci-lanes.json') || '{"sets":{}}')
  const speed = Math.max(0.4, Math.min(1.6, 4 / env.cores))
  const tasks = [], skipped = [], left = [], queue = []
  const task = (id, title, why, seconds, cores, cmds, more = {}) => tasks.push({ id, title, why, seconds: Math.max(1, Math.round(seconds)), cores, cmds, needs: [], heavy: false, cwd: root, env: {}, ...more })
  const skip = (title, why) => skipped.push({ title, why })
  // What is chosen by rank and has to fit the budget: the wider half of the unit tests, PostgreSQL classes, screens of the browser checks,
  // scripts reached only through another one. Rank 0 runs whatever the time.
  const add = (kind, name, rank, seconds, why, more = {}) => queue.push({ kind, name, rank, seconds, why, ...more })
  const some = pattern => files.some(file => pattern.test(file))
  if (!files.length) return { tasks, skipped, deferred: [], left, scope, files, estimate: 0, budget: env.budget, selection: {} }

  // The gates over the branch's commits, and the scripts.
  const head = 'HEAD'
  task('gate-shadow', 'shadow code growth gate', 'every branch', 3, 0.5, [['bash', '.claude/scripts/shadow-code-growth-gate.sh', '', head]], { env: { SHADOW_GATE_OFF_MAIN: '1' } })
  task('gate-purity', 'move purity gate', 'every branch', 3, 0.5, [['bash', '.claude/scripts/move-purity-gate.sh', base, head]], { env: { PURITY_SKIP_MAIN: '1' } })
  task('gate-baseline', 'baseline raise gate', 'every branch', 3, 0.5, [['bash', '.claude/scripts/baseline-raise-gate.sh', base, head]], { env: { BASELINE_GATE_OFF_MAIN: '1' } })
  const shells = present.filter(file => file.endsWith('.sh'))
  if (shells.length) {
    task('shell-syntax', `bash -n on ${plural(shells.length, 'script')}`, 'changed scripts', 1, 0.5, shells.map(file => ['bash', '-n', file]))
    if (env.shellcheck) task('shellcheck', `shellcheck on ${plural(shells.length, 'script')}`, 'changed scripts', 2 + shells.length, 1, [['shellcheck', '-x', ...shells]])
    else skip('shellcheck', 'shellcheck is not installed')
  }
  if (some(/^\.github\/(?:workflows|actions)\//)) task('workflow-guard', 'workflow pinning and injection rules', 'a workflow changed', 2, 0.5, [['bash', 'tests/ops/workflow-guard.sh']])
  if (some(/\/Persistence\/Migrations\//)) task('migration-guard', 'migration rules and model copies', 'a migration changed', 4, 0.5, [['bash', 'tests/ops/migration-guard.sh'], ['node', '.claude/scripts/trim-migration-models.mjs', '--check']])
  const ops = rules.selectOps(repo, changed)
  for (const [file, why] of ops.picks) if (!ops.indirect.has(file)) tasks.push(opsTask(root, file, why))

  // C#: when code changed the unit classes near it (the others by rank), else only the classes that name a changed file.
  const touched = new Map([...diff].filter(([file]) => file.endsWith('.cs')).map(([file, change]) => [file, rules.touchedCSharp(repo.read(file), change)]))
  const code = scope.backend && files.some(file => /^(?:src|tests)\//.test(file) && !file.startsWith(WEB) && !file.startsWith('tests/ops/') || /^skills\/|\.props$|\.sln$|^global\.json$/.test(file))
  const index = rules.indexCSharp(repo)
  const docs = rules.selectDocs(repo, changed, diff)
  const namedClasses = code ? [] : [...index.classes.values()].filter(entry => entry.unit).flatMap(entry => {
    const file = files.find(name => !testLike(name) && entry.text.includes(path.posix.basename(name)) && (entry.text.includes(name) || path.posix.basename(name).length > 8))
    return file ? [{ name: entry.name, why: `names ${path.posix.basename(file)}` }] : []
  })
  // The classes of Validate's doc-tests job, from its filter.
  const guideClasses = [...(/--filter "((?:FullyQualifiedName~\.\w+\.\|?)+)"/.exec(repo.read('.github/workflows/ci.yml'))?.[1] ?? '').matchAll(/~\.(\w+)\./g)].map(match => match[1])
  const postgres = rules.selectPostgres(repo, index, touched, changed, table)
  const selection = { postgresTotal: postgres.total, far: postgres.far.length, farSeconds: postgres.farSeconds }
  const project = `${TESTS}MarketplaceHub.Application.Tests.csproj`
  const testCommand = filter => ['dotnet', 'test', project, '--no-build', '--nologo', '--filter', filter]
  const quiet = { FeatureFlags__ExternalWrites: 'false', DOTNET_CLI_TELEMETRY_OPTOUT: '1', DOTNET_CLI_UI_LANGUAGE: 'en' }
  if (code || docs || namedClasses.length) {
    const before = tasks.length
    const cs = present.filter(file => file.endsWith('.cs') && !file.includes('/Migrations/'))
    if (cs.length) task('format', `.NET whitespace format on ${plural(cs.length, 'file')}`, 'changed C# files', 3 + cs.length / 20, 1, chunk(cs, 200).map(part => ['dotnet', 'format', 'whitespace', '.', '--folder', '--verify-no-changes', '--include', ...part]))
    const restore = some(/\.csproj$|packages\.lock\.json$|\.props$|global\.json$/)
    task('build', 'dotnet build (analyzers are errors)', code ? 'C# changed' : 'the tests below need it', (env.built ? COST.rebuild : COST.build) * speed, Math.min(3, env.cores), [['dotnet', 'build', 'MarketplaceHub.sln', '--nologo', '-v', 'q', ...(restore ? [] : ['--no-restore'])]], { heavy: true, env: quiet })
    if (code) {
      if (some(/^src\/MarketplaceHub\.Domain\/|ModelConfiguration\.cs$|AppDbContext\.cs$|\/Migrations\//)) task('ef', 'EF model has no pending migration', 'the model or a migration changed', 8, 1, [['dotnet', 'tool', 'run', 'dotnet-ef', 'migrations', 'has-pending-model-changes', '--project', 'src/MarketplaceHub.Infrastructure/MarketplaceHub.Infrastructure.csproj', '--startup-project', 'src/MarketplaceHub.Api/MarketplaceHub.Api.csproj', '--no-build']], { needs: ['build'] })
      const unit = rules.selectUnit(index, touched, changed, table)
      const kinds = ['Category!=PostgreSql', 'Category!=BackupChain']
      // The guide and document tests go with a changed document whatever else changed.
      for (const name of docs ? guideClasses : []) if (index.classes.has(name) && !unit.first.some(item => item.name === name)) unit.first.push({ name, seconds: 1 })
      const near = sum(unit.first)
      task('unit', `unit tests: ${plural(unit.first.length, 'class')} near the change or reading sources`, 'C# changed', COST.unitStart + near / 2.6 * speed, Math.min(3, env.cores), [testCommand(`${kinds.join('&')}&(${unit.first.map(item => `FullyQualifiedName~.${item.name}.`).join('|')})`)], { needs: ['build'], heavy: true, env: quiet, counts: true })
      add('unit', 'every other unit test', 2.4, (unit.seconds - near) / 2.6 * speed, 'C# changed', { title: `unit tests${unit.left.length ? ` without ${plural(unit.left.length, 'slow class')}` : ''}`, filter: [...kinds, ...unit.left.map(item => `FullyQualifiedName!~.${item.name}.`)].join('&') })
      if (unit.left.length) left.push(`slow unit classes far from the change: ${unit.left.map(item => item.name).join(', ')}`)
    } else {
      const terms = [...new Set([...(docs ? guideClasses : []), ...namedClasses.map(item => item.name)])].map(name => `FullyQualifiedName~.${name}.`)
      task('unit', `unit tests: ${docs ? 'the guide and the documents' : ''}${docs && namedClasses.length ? ' and ' : ''}${namedClasses.length ? plural(namedClasses.length, 'class') : ''}`, docs ?? namedClasses[0].why, COST.unitStart, 1.5,
        [testCommand(`Category!=PostgreSql&(${terms.join('|')})`)], { needs: ['build'], heavy: true, env: quiet, counts: true })
      left.push('every other backend test (no C# changed)')
      // Classes that only name a changed web file wait their turn; the document tests always run.
      if (!docs && files.some(file => file.startsWith(WEB))) {
        const parts = tasks.splice(before)
        add('guide', parts[parts.length - 1].title, 1.3, sum(parts), namedClasses[0].why, { parts })
      }
    }
  }

  // The web.
  const web = files.some(file => file.startsWith(WEB) && !/\/tests\/visual\/README\.md$/.test(file))
  const graph = rules.indexWeb(repo)
  const vitest = rules.selectVitest(repo, graph, changed)
  const inWeb = { cwd: path.join(root, WEB) }
  const short = file => file.slice(WEB.length)
  const contract = some(/\/ApiContract\/openapi\.v1\.json$/)
  if (web || contract || vitest.picks.size) {
    if (!env.webReady) skip('every web check', 'no node_modules in src/MarketplaceHub.Web (cloud: bash .claude/scripts/cloud-session-start.sh, local: bash .claude/scripts/link-web-deps.sh)')
    else {
      if (web || contract) task('web-fast', 'check:fast (size, CSS, platform branches, release note, API types ...)', web ? 'web files changed' : 'the API contract changed', 4, 2, [['node', 'scripts/check-fast.mjs']], inWeb)
      if (web) {
        task('web-types', 'typecheck', 'web files changed', 5, 2, [['node', 'node_modules/typescript-7/bin/tsc', '-b', '--pretty', 'false']], inWeb)
        const lint = present.filter(file => file.startsWith(WEB) && /\.(?:[cm]?js|tsx?)$/.test(file) && !/\/generated\//.test(file)).map(short)
        if (lint.length) task('web-lint', `eslint on ${plural(lint.length, 'file')}`, 'changed web files', Math.min(23, 6 + lint.length / 4), 1, chunk(lint, 150).map(part => ['node', 'node_modules/eslint/bin/eslint.js', '--max-warnings=0', '--no-warn-ignored', ...part]), inWeb)
        task('web-build', 'web build', 'web files changed', 12 * speed + 3, 2, [['node', 'node_modules/vite/bin/vite.js', 'build', '--logLevel', 'warn'], ['node', 'scripts/precompress-assets.mjs']], inWeb)
        task('web-bundle', 'bundle budget, no test code in the bundle', 'web files changed', 2, 1, [['node', 'scripts/check-bundle-budget.mjs'], ['node', 'scripts/check-no-test-code.mjs']], { ...inWeb, needs: ['web-build'] })
        if (some(/\.css$/)) {
          task('web-states', 'layered state rules', 'a style sheet changed', 12, 1, [['node', 'tests/visual/layer-states.mjs']], inWeb)
          task('web-cascade', 'cascade check', 'a style sheet changed', 18, 1, [['node', 'tests/visual/cascade-check.mjs', '--base', base]], { ...inWeb, needs: ['web-build'] })
        }
      }
      const list = [...vitest.picks.keys()].map(short), everything = list.length > 300
      // The other checks run beside it: a test over vitest's 5 seconds says the machine is busy, not that the change is wrong.
      if (list.length) task('web-tests', `vitest: ${everything ? 'every test file' : plural(list.length, 'test file')}${everything ? '' : ` of ${vitest.total}`}`, web ? 'load a changed module, or read sources as text' : 'read a changed file', 6 + COST.vitestAll * speed * (everything ? 1 : list.length / vitest.total), Math.min(3, env.cores), [['node', 'node_modules/vitest/vitest.mjs', 'run', '--testTimeout=30000', ...(everything ? [] : list)]], { ...inWeb, heavy: true })
      if (!everything && list.length < vitest.total) left.push(`${vitest.total - list.length} vitest files that load no changed module`)
    }
  }

  if (postgres.list.length && env.postgres) for (const item of postgres.list) add('postgres', item.name, item.rank === 1 ? 0 : item.rank === 2 ? 1 : item.rank === 4 ? (item.order <= 1 ? 1.4 : 2.3) : 3.5, item.seconds, item.why, { methods: item.methods, must: item.rank === 1 })
  else if (postgres.list.length) skip(plural(postgres.list.length, 'PostgreSQL class'), env.postgresWhy)
  for (const file of ops.indirect) add('ops', file, 2.5, COST.opsTest / env.cores, ops.picks.get(file))
  let screens = []
  if (web) {
    const visual = file => import(pathToFileURL(path.join(root, WEB, 'tests/visual', file)).href)
    const list = (await visual('routes.mjs')).routes
    const { routeSeconds } = await visual('route-shard.mjs')
    const routes = rules.selectRoutes(repo, graph, changed, list)
    // Screens whose page loads the change itself first, then the quickest.
    screens = [...routes.picks].map(([name, pick]) => ({ name, ...pick, seconds: routeSeconds(name), address: list.find(([route]) => route === name)[1] })).sort((a, b) => b.own - a.own || a.seconds - b.seconds)
    if (screens.length && env.webReady) {
      if (!env.browser) skip(`browser checks of ${plural(screens.length, 'screen')}`, 'outside a cloud session only with --browser')
      else if (!env.chromium) skip(`browser checks of ${plural(screens.length, 'screen')}`, 'no Playwright Chromium (npx playwright install chromium)')
      else {
        const on = address => screens.find(screen => screen.address.split('?')[0] === address.split('?')[0])
        // Of a change to every screen, one quick screen per page stands for the rest in the design sweep.
        const samples = new Set([...new Map([...screens].reverse().map(screen => [screen.page, screen])).values()].sort((a, b) => a.seconds - b.seconds).slice(0, 4).map(screen => screen.name))
        const exact = address => screens.find(screen => screen.address === address)
        const { layoutScenarios } = await visual('layout-scenarios.mjs').catch(() => ({ layoutScenarios: [] }))
        for (const screen of screens) add('smoke', screen.name, screen.own ? 1.5 : 4, COST.smokeRoute * speed, screen.why)
        for (const scenario of layoutScenarios) { const screen = exact(scenario.path) ?? (/[?]/.test(scenario.path) && list.some(([, address]) => address === scenario.path) ? null : on(scenario.path)); if (screen) add('layout', scenario.name, screen.own ? 1.6 : 4.1, COST.layoutScreen * speed, screen.why) }
        for (const [id, addresses] of cssContracts(repo)) { const screen = addresses.map(on).find(Boolean); if (screen && (routes.css || screen.own)) add('contracts', id, screen.own ? 2.2 : 4.2, COST.contract * speed, screen.why) }
        for (const [check, rank] of [['design', 2.6], ['layers', 2.8], ['sheets', 2.9]]) for (const screen of screens) add(check, screen.name, screen.own ? rank : samples.has(screen.name) && check === 'design' ? 1.7 : rank + 3, screen.seconds * ROUTE_SHARE[check], screen.why)
      }
    }
    if (!screens.length) left.push('the browser checks (no screen loads the change)')
  }
  queue.sort((a, b) => a.rank - b.rank)
  const chosen = queue.filter(item => item.must || env.all), deferred = []
  const wall = extra => rules.simulate([...tasks, ...groupTasks(extra, env)], env.cores, !env.cloud)
  // A change whose own checks already fill the budget still gets ROOM for the most telling of the others: they fail only on the release train.
  const limit = Math.max(env.budget, wall(chosen) + ROOM)
  for (const item of env.all ? [] : queue.filter(item => !item.must)) if (wall([...chosen, item]) <= limit) chosen.push(item); else deferred.push(item)
  // The wider unit run replaces the narrow one.
  const wide = chosen.find(item => item.kind === 'unit'), unitTask = tasks.find(item => item.id === 'unit')
  if (wide) Object.assign(unitTask, { title: wide.title, seconds: Math.round(unitTask.seconds + wide.seconds), cmds: [testCommand(wide.filter)] })
  tasks.push(...groupTasks(chosen, env, { root, testCommand, quiet }))
  const picked = kind => chosen.filter(item => item.kind === kind)
  left.unshift(`${ops.total - tasks.filter(item => item.id.startsWith('ops:')).length} of ${ops.total} tests/ops scripts`)
  selection.postgres = picked('postgres').map(item => item.methods ? item.methods.map(name => `${item.name}.${name}`) : item.name).flat()
  selection.postgresSeconds = sum(picked('postgres'))
  selection.deferredSeconds = sum(deferred.filter(item => item.kind === 'postgres'))
  selection.screens = screens.map(screen => screen.name)
  selection.vitest = [...vitest.picks.keys()]
  if (postgres.list.length || code) left.push(`${plural([...index.classes.values()].filter(entry => entry.postgres).length - new Set(picked('postgres').map(item => item.name)).size, 'PostgreSQL class')} (about ${Math.round((postgres.total - selection.postgresSeconds) / 60)} min of tests${postgres.far.length ? `; ${postgres.far.length} of them name a changed type only broadly` : ''})`)
  left.push('image builds and scans, compose checks, backup chain, PostgreSQL boot, package audits, full dotnet format')
  const estimate = tasks.length ? rules.simulate(tasks, env.cores, !env.cloud) : 0
  return { tasks, skipped, deferred, left, scope, files, estimate, budget: env.budget, selection }
}

const opsTask = (root, file, why) => ({ id: `ops:${path.posix.basename(file)}`, title: file, why, seconds: COST.opsTest, cores: 1, cmds: [['bash', file]], needs: [], heavy: false, cwd: root, env: {} })

const testLike = file => /\.test\.[cm]?[jt]sx?$|^tests\/MarketplaceHub/.test(file)
const chunk = (list, size) => Array.from({ length: Math.ceil(list.length / size) }, (_, index) => list.slice(index * size, (index + 1) * size))

/** css contract id => the addresses its states open, read from the contract modules. */
export function cssContracts(repo) {
  const out = new Map()
  for (const file of ['css-contracts.mjs', 'css-contracts-more.mjs']) {
    const text = repo.read(`${WEB}tests/visual/${file}`)
    const states = new Map([...text.matchAll(/^(?:export )?const (\w+) = (?:(?!\nconst |\nexport )[\s\S]){0,300}?path: '([^']+)'/gm)].map(([, name, address]) => [name, address]))
    const parts = text.split(/^\s+id: '/m).slice(1)
    for (const part of parts) {
      const addresses = [...part.matchAll(/path: '([^']+)'/g)].map(match => match[1])
      for (const [name, address] of states) if (new RegExp(`\\b${name}\\b`).test(part)) addresses.push(address)
      out.set(part.slice(0, part.indexOf("'")), addresses)
    }
  }
  return out
}

/** The queue's chosen items as tasks: PostgreSQL classes spread over lanes (a server each), one run per browser check. */
function groupTasks(items, env, context = null) {
  const speed = Math.max(0.4, Math.min(1.6, 4 / env.cores))
  const out = []
  const of = kind => items.filter(item => item.kind === kind)
  const why = list => [...new Set(list.map(item => item.why))].slice(0, 1).join('') + (new Set(list.map(item => item.why)).size > 1 ? ' ...' : '')
  // Only counted while the budget is filled: the run itself is the unit task, widened.
  if (!context) for (const item of of('unit')) out.push({ id: 'unit-wide', seconds: item.seconds, cores: Math.min(3, env.cores), needs: ['build'], heavy: true })
  for (const item of of('guide')) out.push(...item.parts)
  for (const item of of('ops')) out.push(opsTask(context?.root, item.name, item.why))
  const classes = of('postgres')
  if (classes.length) {
    const count = Math.max(1, Math.min(env.lanes, Math.ceil(sum(classes) / 30)))
    const lanes = Array.from({ length: count }, () => ({ seconds: 0, items: [] }))
    for (const item of [...classes].sort((a, b) => b.seconds - a.seconds)) { const lane = lanes.reduce((low, next) => (next.seconds < low.seconds ? next : low)); lane.seconds += item.seconds + 0.4; lane.items.push(item) }
    lanes.forEach((lane, number) => {
      const terms = lane.items.flatMap(item => (item.methods ?? ['']).map(method => `FullyQualifiedName~.${item.name}.${method}`))
      const filter = `Category=PostgreSql&PostgreSqlLane!=Load&(${terms.join('|')})`
      out.push({ id: `pg-${number + 1}`, title: `PostgreSQL${count > 1 ? ` lane ${number + 1}` : ''}: ${plural(lane.items.length, 'class')}`, why: why(lane.items), names: lane.items, seconds: Math.round(COST.laneStart + lane.seconds), cores: 1.3, needs: ['build'], heavy: true, lane: env.cloud, counts: true,
        cwd: context?.root, env: context?.quiet ?? {}, cmds: context ? [env.cloud ? context.testCommand(filter) : ['bash', '.claude/scripts/test-pg.sh', '--filter', filter, '--', '--no-build']] : [] })
    })
  }
  const browser = (kind, id, title, start, script, extra) => {
    const list = of(kind)
    if (!list.length) return
    const names = list.map(item => item.name)
    out.push({ id, title: `${title}: ${names.length > 6 ? plural(names.length, 'screen') : names.join(', ')}`, why: why(list), names: list, seconds: Math.round(start * speed + sum(list)), cores: env.cores, needs: ['web-build'], heavy: true, env: {}, cwd: context && path.join(context.root, WEB),
      cmds: context ? [['node', `tests/visual/${script}`, ...extra, '--only', names.join(',')]] : [] })
  }
  browser('smoke', 'ui-smoke', 'layout smoke', COST.smokeStart, 'smoke.mjs', [])
  browser('layout', 'ui-layout', 'layout rules', COST.layoutStart, 'layout.mjs', ['--no-build', '--baseline'])
  browser('contracts', 'ui-contracts', 'CSS contracts', COST.contractStart, 'css-contracts.mjs', [])
  browser('design', 'ui-design', 'design sweep', 5, 'design-sweep.mjs', ['--no-build'])
  browser('layers', 'ui-layers', 'phone layers', 3, 'phone-layers.mjs', [])
  browser('sheets', 'ui-sheets', 'phone sheets', 3, 'phone-sheets.mjs', [])
  return out
}

// --- printing --------------------------------------------------------------------------------------------------------------------

const kinds = { unit: 'unit tests', guide: 'backend', postgres: 'PostgreSQL', ops: 'tests/ops', smoke: 'layout smoke', layout: 'layout rules', contracts: 'CSS contracts', design: 'design sweep', layers: 'phone layers', sheets: 'phone sheets' }
function deferredLines(plan) {
  return Object.entries(kinds).flatMap(([kind, title]) => {
    const list = plan.deferred.filter(item => item.kind === kind)
    if (!list.length) return []
    return [`${title}: ${list.slice(0, 12).map(item => item.name).join(', ')}${list.length > 12 ? ` and ${list.length - 12} more` : ''} (${plural(list.length, { postgres: 'class', unit: 'part', guide: 'part', ops: 'script' }[kind] ?? 'screen')}, about ${minutes(sum(list))})`]
  })
}

function printPlan(plan, env) {
  console.log(`ready: ${plural(plan.files.length, 'changed file')}; Validate: ${plan.scope.reason}`)
  console.log(`planned for ${env.cloud ? 'a cloud session' : 'this computer (one heavy command at a time)'}, ${plural(env.cores, 'core')}, budget ${minutes(plan.budget)}, expected ${minutes(plan.estimate)}`)
  for (const task of plan.tasks) {
    console.log(`  run      ${task.title} (~${task.seconds} s) - ${task.why}`)
    if (task.id.startsWith('pg-')) for (const item of task.names) console.log(`             ${item.name} (${Math.round(item.seconds * 10) / 10} s) - ${item.why}`)
  }
  for (const item of plan.skipped) console.log(`  skipped  ${item.title} - ${item.why}`)
  for (const line of deferredLines(plan)) console.log(`  over the budget (--all runs it)  ${line}`)
}

function printEnd(plan) {
  const over = deferredLines(plan)
  if (over.length) console.log(`ready: chosen but over the ${minutes(plan.budget)} budget, not run (--all runs them): ${over.join('; ')}`)
  if (plan.estimate > plan.budget * 1.15) console.log(`ready: this change is larger than the budget: about ${minutes(plan.estimate)} expected for what has to run.`)
}

// --- running ---------------------------------------------------------------------------------------------------------------------

const children = new Set(), containers = new Set()
function stopChild(child) {
  try { if (windows) execFileSync('taskkill', ['/PID', String(child.pid), '/T', '/F'], { stdio: 'ignore' }); else process.kill(-child.pid, 'SIGKILL') } catch { /* gone */ }
}
function cleanUp() {
  for (const child of children) stopChild(child)
  if (containers.size) { try { execFileSync('docker', ['rm', '-f', '-v', ...containers], { stdio: 'ignore' }) } catch { /* removed */ } containers.clear() }
}

// Git Bash, not the bash.exe of WSL that Windows finds first.
const program = name => (name === 'node' ? process.execPath : name === 'bash' && windows && process.env.SHELL ? 'bash' : name)
function runCommand(command, { cwd, env, limit, onText }) {
  return new Promise(resolve => {
    const child = spawn(program(command[0]), command.slice(1), { cwd, env: { ...process.env, ...env }, stdio: ['ignore', 'pipe', 'pipe'], detached: !windows })
    children.add(child)
    const timer = setTimeout(() => { onText(`\nready: stopped after ${minutes(limit)}\n`); stopChild(child) }, limit * 1000)
    child.stdout.setEncoding('utf8').on('data', onText)
    child.stderr.setEncoding('utf8').on('data', onText)
    const end = code => { clearTimeout(timer); children.delete(child); resolve(code) }
    child.on('error', error => { onText(`${error.message}\n`); end(127) })
    child.on('close', code => end(code ?? 1))
  })
}

/** A PostgreSQL server of its own for a lane: a second container like the session's (same image, settings and login). */
export async function laneServer(number, connection = process.env.MARKETPLACEHUB_TEST_CONNECTION, docker = (...args) => execFileSync('docker', args, { encoding: 'utf8', stdio: 'pipe' })) {
  const config = JSON.parse(docker('inspect', '-f', '{{json .Config}}', 'ravencia-test-pg'))
  const name = `ravencia-ready-pg-${process.pid}-${number}`
  const login = config.Env.filter(item => item.startsWith('POSTGRES_')).flatMap(item => ['-e', item])
  containers.add(name)
  docker('run', '-d', '--name', name, '-p', '127.0.0.1::5432', ...login, config.Image, ...(config.Cmd ?? []))
  const port = /:(\d+)\s*$/m.exec(docker('port', name, '5432/tcp'))[1]
  for (let attempt = 0; attempt < 60; attempt++) {
    try { docker('exec', name, 'pg_isready', '-h', '127.0.0.1'); return connection.replace(/Port=\d+/i, `Port=${port}`) } catch { await new Promise(resolve => setTimeout(resolve, 1000)) }
  }
  throw new Error(`the PostgreSQL server of lane ${number} did not answer`)
}

/** The part of a failed check's output worth showing: the lines that name a failure, then the end. */
export function failureTail(text, lines = 25) {
  const rows = text.replace(/\u001b\[[0-9;]*m/g, '').replace(/\r/g, '').split('\n').filter(row => row.trim())
  const end = rows.slice(-lines)
  const named = [...new Set(rows.slice(0, -lines).filter(row => /\[FAIL\]|^\s*(?:FAIL|YENİ|Failed)\b|\berror (?:CS|CA|IDE|TS|WHITESPACE)/.test(row)).map(row => row.trim()))]
  return [...named.slice(0, 20), ...(named.length > 20 ? [`... ${named.length - 20} more`] : []), ...(named.length ? ['...'] : []), ...end].join('\n')
}

async function runTask(task, folder) {
  const started = Date.now(), log = path.join(folder, `${task.id.replace(/[^\w.-]/g, '-')}.log`)
  let text = '', code = 0
  const env = { ...task.env }
  const onText = part => { text += part; fs.appendFileSync(log, part) }
  try {
    if (task.lane) env.MARKETPLACEHUB_TEST_CONNECTION = task.connection ?? await laneServer(task.id.slice(3))
    for (const command of task.cmds) { code = await runCommand(command, { cwd: task.cwd, env, limit: Math.max(600, task.seconds * 6), onText }); if (code) break }
  } catch (error) { onText(`${error.message}\n`); code = 1 }
  let detail = ''
  // A script test of the server's tools on a machine without them (Git Bash has no flock) says nothing about the change.
  const missing = code && task.id.startsWith('ops:') && process.platform !== 'linux' ? /: (flock|setsid|systemd-\w+|sudo): command not found/.exec(text)?.[1] : null
  if (missing) return { task, ok: false, skipped: true, why: `needs ${missing}, which this computer does not have` }
  if (task.counts) {
    const count = [...text.matchAll(/(?:Passed|Failed)!\s+- Failed:\s*(\d+), Passed:\s*(\d+), Skipped:\s*(\d+)/g)].pop()
    if (count) detail = `, ${count[2]} passed${+count[1] ? `, ${count[1]} failed` : ''}${+count[3] ? `, ${count[3]} skipped` : ''}`
    // A filter that matches nothing, or tests that all skip, prove nothing.
    if (!code && !(count && +count[2])) { code = 1; onText('ready: no test of this filter ran\n') }
  }
  return { task, ok: code === 0, seconds: (Date.now() - started) / 1000, detail, text, log }
}

export async function run(plan, env) {
  const folder = fs.mkdtempSync(path.join(os.tmpdir(), 'ravencia-ready-'))
  const started = Date.now(), results = [], failed = new Set(), done = new Set(), waiting = [...plan.tasks], running = new Set()
  for (const item of plan.skipped) console.log(`skipped  ${item.title} (${item.why})`)
  let free = env.cores
  const known = new Set(plan.tasks.map(task => task.id))
  await new Promise(resolve => {
    const next = () => {
      for (let index = 0; index < waiting.length; index++) {
        const task = waiting[index], needs = task.needs.filter(id => known.has(id))
        const broken = needs.find(id => failed.has(id))
        if (broken) { waiting.splice(index--, 1); failed.add(task.id); results.push({ task, skipped: true }); console.log(`skipped  ${task.title} (${broken} failed)`); continue }
        const need = Math.min(task.cores, env.cores)
        if (needs.some(id => !done.has(id)) || need > free + 0.01 || (!env.cloud && task.heavy && [...running].some(other => other.heavy))) continue
        waiting.splice(index--, 1)
        free -= need
        running.add(task)
        void runTask(task, folder).then(result => {
          free += need
          running.delete(task)
          results.push(result)
          if (result.skipped) { console.log(`skipped  ${task.title} (${result.why})`); return next() }
          if (result.ok) done.add(task.id); else failed.add(task.id)
          console.log(`${result.ok ? 'ok      ' : 'FAILED  '} ${task.title}${result.detail} (${Math.round(result.seconds)} s)`)
          next()
        })
      }
      if (!running.size && !waiting.length) resolve()
    }
    next()
  })
  cleanUp()
  const bad = results.filter(result => !result.ok && !result.skipped)
  for (const result of bad) console.log(`\n--- ${result.task.title}\n    ${result.task.cmds.map(command => command.join(' ')).join(' && ').slice(0, 400)}\n${failureTail(result.text)}\n    whole output: ${result.log}`)
  if (!bad.length) fs.rmSync(folder, { recursive: true, force: true })
  console.log('')
  printEnd(plan)
  const notRun = results.filter(result => result.skipped).length + plan.skipped.length
  console.log(`ready: ${bad.length ? `${bad.length} FAILED (${bad.map(result => result.task.title).join('; ')})` : 'no failure'}, ${results.filter(result => result.ok).length} ok${notRun ? `, ${notRun} not run` : ''} in ${minutes((Date.now() - started) / 1000)}. `
    + `This was a selection, not the whole suite. Only the release's Validate runs: ${plan.left.join('; ')}.`)
  return bad.length ? 1 : 0
}

// --- command line ----------------------------------------------------------------------------------------------------------------

const works = (name, ...args) => { try { execFileSync(name, args, { stdio: 'ignore' }); return true } catch { return false } }

/** What this machine can run. */
export function readEnvironment(root, options) {
  const cloud = options.as ? options.as === 'cloud' : process.env.CLAUDE_CODE_REMOTE === 'true'
  const cores = options.cores ?? os.availableParallelism()
  const browsers = process.env.PLAYWRIGHT_BROWSERS_PATH || (windows ? path.join(process.env.LOCALAPPDATA ?? '', 'ms-playwright') : path.join(os.homedir(), '.cache/ms-playwright'))
  const pretend = Boolean(options.as)
  const server = pretend || !cloud || Boolean(process.env.MARKETPLACEHUB_TEST_CONNECTION)
  const twin = pretend || (cloud && server && works('docker', 'inspect', 'ravencia-test-pg'))
  return {
    cloud, cores, all: options.all, budget: options.budget * 60, browser: cloud || options.browser,
    chromium: pretend || (fs.existsSync(browsers) && fs.readdirSync(browsers).some(name => name.startsWith('chromium'))),
    postgres: server, postgresWhy: 'no PostgreSQL: MARKETPLACEHUB_TEST_CONNECTION is not set (bash .claude/scripts/cloud-session-start.sh, then source ~/.cache/ravencia-cloud/session-env.sh)',
    lanes: twin && cloud ? Math.max(1, Math.min(6, Math.floor(cores * 0.75))) : 1, ownServers: twin,
    webReady: pretend || fs.existsSync(path.join(root, WEB, 'node_modules')), shellcheck: pretend || works('shellcheck', '--version'),
    built: fs.existsSync(path.join(root, TESTS, 'bin/Debug')),
  }
}

export function readOptions(argv) {
  const options = { plan: false, json: false, all: false, browser: false, budget: 5, base: null, as: null, cores: null, root: null }
  for (let index = 0; index < argv.length; index++) {
    const name = argv[index].replace(/^--/, '')
    if (['plan', 'json', 'all', 'browser'].includes(name)) options[name] = true
    else if (['base', 'as', 'root'].includes(name) && argv[index + 1]) options[name] = argv[++index]
    else if (['budget', 'cores'].includes(name) && Number(argv[index + 1]) > 0) options[name] = Number(argv[++index])
    else throw new Error(`unknown or incomplete option ${argv[index]} (see the head of .claude/scripts/ready.sh)`)
  }
  if (options.as && !['cloud', 'local'].includes(options.as)) throw new Error('--as is cloud or local')
  return options
}

async function main() {
  let options
  try { options = readOptions(process.argv.slice(2)) } catch (error) { console.error(`ready: ${error.message}`); process.exit(2) }
  const root = options.root ? path.resolve(options.root) : path.resolve(import.meta.dirname, '../..')
  if (!options.base && !options.plan) { try { execFileSync('git', ['-C', root, 'fetch', '-q', 'origin', 'main'], { stdio: 'ignore', timeout: 60_000 }) } catch { console.log('ready: origin/main could not be fetched, the local copy is the base') } }
  const base = git(root, 'merge-base', 'HEAD', options.base ?? 'origin/main').trim()
  const change = readChange(root, base)
  const env = readEnvironment(root, options)
  const plan = await makePlan(root, change, base, env)
  if (options.json) { console.log(JSON.stringify(plan)); return 0 }
  if (options.plan) {
    printPlan(plan, env)
    printEnd(plan)
    console.log(`ready: nothing was run (--plan). Only the release's Validate runs: ${plan.left.join('; ')}.`)
    return 0
  }
  if (!plan.files.length) { console.log('ready: nothing changed against origin/main'); return 0 }
  if (!env.ownServers) for (const task of plan.tasks) if (task.lane) task.connection = process.env.MARKETPLACEHUB_TEST_CONNECTION
  if (git(root, 'status', '--porcelain').trim()) console.log('ready: uncommitted changes: the tests see them, the gates over commits (shadow code, move purity, baseline raise, release note) do not. Commit, then run it again before the ship.')
  console.log(`ready: ${plural(plan.files.length, 'changed file')}, ${plural(plan.tasks.length, 'check')}, about ${minutes(plan.estimate)} expected on ${plural(env.cores, 'core')} (--plan says why each was chosen)`)
  if (plan.estimate > plan.budget * 1.15) console.log(`ready: larger than the ${minutes(plan.budget)} budget`)
  return run(plan, env)
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  for (const signal of ['SIGINT', 'SIGTERM', 'SIGHUP']) process.on(signal, () => { cleanUp(); process.exit(130) })
  process.on('exit', cleanUp)
  process.exitCode = await main()
}
