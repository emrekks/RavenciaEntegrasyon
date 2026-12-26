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

// Seconds measured in Validate and in a cloud session (24-26 Dec 2026, 4 cores); more cores take the parallel ones faster.
const COST = { build: 128, rebuild: 60, unitStart: 25, laneStart: 15, vitestAll: 165, opsTest: 12, layoutScreen: 3.5 }
// How a route's measured seconds (route-shard.mjs) split over the three checks.
const ROUTE_SHARE = { design: 0.27, layers: 0.36, sheets: 0.37 }
// The order in which checks get the time: the red runs of Validate each kind stopped, per second (45 runs, 24-26 Dec 2026). The static checks
// stopped most and cost seconds; the browser checks cost the most for each.
const RANK = { static: 0, types: 1, ops: 2, bundle: 3, vitest: 4, unit: 5, postgres: 5, screens: 6, far: 7 }

// The seconds cloud-ship.sh spends before every push (--ship). Every ship pays them, only a ship that Validate would stop gets them back: 23 of 148
// ships went red there, a red round costs about 526 s without a queue, and over 45 red runs and 100 green ships 10 s gives back the most
// (27 % of the red runs stopped, +11 s a ship); 30 s already costs more than it saves, 300 s costs 3.5 minutes a ship.
const SHIP_BUDGET = 10

/** The path and symbol references of docs/ that hold nothing, by the patterns of DocReferenceTests itself: the same check without a build. */
export function brokenReferences(repo) {
  const source = repo.read(`${TESTS}DocReferenceTests.cs`)
  const pattern = name => { const text = new RegExp(`GeneratedRegex\\((@?)"((?:[^"\\\\]|\\\\.|"")*)"\\)\\]\\s*private static partial Regex ${name}\\(`).exec(source); return text && new RegExp(text[1] ? text[2].replaceAll('""', '"') : JSON.parse(`"${text[2]}"`), 'g') }
  const rooted = pattern('RootedPathRegex'), symbols = pattern('SymbolReferenceRegex')
  if (!rooted || !symbols) return []
  const resolve = file => (repo.has(file) ? [file] : repo.files.filter(name => name.endsWith(`/${file}`)))
  return repo.files.filter(file => /^docs\/(?:kilavuz\/)?[^/]+\.md$/.test(file)).flatMap(document => {
    let fence = false
    return repo.read(document).split('\n').flatMap((line, index) => {
      if (line.trimStart().startsWith('```')) { fence = !fence; return [] }
      if (fence) return []
      return [...line.matchAll(rooted), ...line.matchAll(symbols)].flatMap(({ groups: { file, symbol, text } }) => {
        if (/[<>*{}…$]|\.\.\./.test(file)) return []
        const found = resolve(file), at = `${document}:${index + 1}`
        if (!found.length) return [`${at} missing file ${file}`]
        const wanted = text ? [text] : symbol?.match(/[A-Za-z_][A-Za-z0-9_]*/g) ?? []
        return found.some(name => wanted.every(word => repo.read(name).includes(word))) ? [] : [`${at} ${file} does not contain ${text ?? symbol}`]
      })
    })
  })
}

/** Every check the change could break, each with a rank and its seconds: { items, support, skipped, left ... }. `deep` false leaves out what needs a build. */
export async function gather(root, { changed, diff, repo }, base, env, deep = true) {
  const files = changed.map(({ file }) => file)
  const present = files.filter(file => repo.has(file))
  const scope = files.length ? validateScope(root, files) : { backend: false, frontend: false, reason: 'nothing changed' }
  const speed = Math.max(0.4, Math.min(1.6, 4 / env.cores))
  const items = [], support = new Map(), skipped = [], left = [], selection = {}
  const make = (id, title, why, seconds, cores, cmds, more = {}) => ({ id, title, why, seconds: Math.max(1, Math.round(seconds)), cores, cmds, needs: [], heavy: false, cwd: root, env: {}, ...more })
  const add = (kind, name, rank, seconds, why, more = {}) => items.push({ kind, name, rank, seconds, why, ...more })
  const task = (rank, ...rest) => { const made = { ...make(...rest), fixed: rank === RANK.static }; add('task', made.title, rank, made.seconds, made.why, { task: made }) }
  const skip = (title, why) => skipped.push({ title, why })
  const some = pattern => files.some(file => pattern.test(file))
  const plan = { items, support, skipped, left, selection, scope, files, root, opsTotal: 0 }
  if (!files.length) return plan

  // The gates over the branch's commits, and the scripts.
  const gate = (name, title, cmd, env) => task(RANK.static, `gate-${name}`, title, 'every branch', 3, 0.5, [cmd], { commits: true, env })
  gate('shadow', 'shadow code growth gate', ['bash', '.claude/scripts/shadow-code-growth-gate.sh', '', 'HEAD'], { SHADOW_GATE_OFF_MAIN: '1' })
  gate('purity', 'move purity gate', ['bash', '.claude/scripts/move-purity-gate.sh', base, 'HEAD'], { PURITY_SKIP_MAIN: '1' })
  gate('baseline', 'baseline raise gate', ['bash', '.claude/scripts/baseline-raise-gate.sh', base, 'HEAD'], { BASELINE_GATE_OFF_MAIN: '1' })
  const shells = present.filter(file => file.endsWith('.sh'))
  if (shells.length) {
    task(RANK.static, 'shell-syntax', `bash -n on ${plural(shells.length, 'script')}`, 'changed scripts', 1, 0.5, shells.map(file => ['bash', '-n', file]))
    if (env.shellcheck) task(RANK.types, 'shellcheck', `shellcheck on ${plural(shells.length, 'script')}`, 'changed scripts', 2 + shells.length, 1, [['shellcheck', '-x', ...shells]])
    else skip('shellcheck', 'shellcheck is not installed')
  }
  if (some(/^\.github\/(?:workflows|actions)\//)) task(RANK.static, 'workflow-guard', 'workflow pinning and injection rules', 'a workflow changed', 2, 0.5, [['bash', 'tests/ops/workflow-guard.sh']])
  if (some(/\/Persistence\/Migrations\//)) task(RANK.static, 'migration-guard', 'migration rules and model copies', 'a migration changed', 4, 0.5, [['bash', 'tests/ops/migration-guard.sh'], ['node', '.claude/scripts/trim-migration-models.mjs', '--check']])
  const docs = rules.selectDocs(repo, changed, diff)
  if (docs) task(RANK.static, 'docs', 'paths and symbols the documents cite', docs, 1, 0.5, [['node', fileURLToPath(import.meta.url), '--references', '--root', root]])
  const ops = rules.selectOps(repo, changed)
  for (const [file, why] of ops.picks) add('ops', file, RANK.ops, COST.opsTest, why)
  plan.opsTotal = ops.total

  // C#: when code changed the unit classes near it (the others by rank), else only the classes that name a changed file.
  const code = scope.backend && files.some(file => /^(?:src|tests)\//.test(file) && !file.startsWith(WEB) && !file.startsWith('tests/ops/') || /^skills\/|\.props$|\.sln$|^global\.json$/.test(file))
  const cs = present.filter(file => file.endsWith('.cs') && !file.includes('/Migrations/'))
  if (cs.length) task(RANK.static, 'format', `.NET whitespace format on ${plural(cs.length, 'file')}`, 'changed C# files', 3 + cs.length / 20, 1, chunk(cs, 200).map(part => ['dotnet', 'format', 'whitespace', '.', '--folder', '--verify-no-changes', '--include', ...part]))
  if (deep) gatherBackend({ plan, repo, changed, diff, env, code, docs, speed, add, task, make, skip })
  else if (code || docs) left.push('every backend test (this budget has no time for a build)')

  // The web.
  const web = files.some(file => file.startsWith(WEB) && !/\/tests\/visual\/README\.md$/.test(file)), contract = some(/\/ApiContract\/openapi\.v1\.json$/)
  const graph = rules.indexWeb(repo)
  const vitest = rules.selectVitest(repo, graph, changed)
  selection.vitest = [...vitest.picks.keys()]
  const inWeb = { cwd: path.join(root, WEB) }
  const short = file => file.slice(WEB.length)
  if (!web && !contract && !vitest.picks.size) return plan
  if (!env.webReady) { skip('every web check', 'no node_modules in src/MarketplaceHub.Web (cloud: bash .claude/scripts/cloud-session-start.sh, local: bash .claude/scripts/link-web-deps.sh)'); return plan }
  if (web || contract) task(RANK.static, 'web-fast', 'check:fast (size, CSS, platform branches, release note, API types ...)', web ? 'web files changed' : 'the API contract changed', 5, 2, [['node', 'scripts/check-fast.mjs']], { ...inWeb, commits: true })
  if (web) {
    task(RANK.types, 'web-types', 'typecheck', 'web files changed', 5, 2, [['node', 'node_modules/typescript-7/bin/tsc', '-b', '--pretty', 'false']], inWeb)
    const lint = present.filter(file => file.startsWith(WEB) && /\.(?:[cm]?js|tsx?)$/.test(file) && !/\/generated\//.test(file)).map(short)
    if (lint.length) task(RANK.types, 'web-lint', `eslint on ${plural(lint.length, 'file')}`, 'changed web files', Math.min(39, 6 + lint.length / 4), 1, chunk(lint, 150).map(part => ['node', 'node_modules/eslint/bin/eslint.js', '--max-warnings=0', '--no-warn-ignored', ...part]), inWeb)
    support.set('web-build', make('web-build', 'web build', 'web files changed', 12 * speed + 3, 2, [['node', 'node_modules/vite/bin/vite.js', 'build', '--logLevel', 'warn'], ['node', 'scripts/precompress-assets.mjs']], inWeb))
    task(RANK.bundle, 'web-bundle', 'bundle budget, no test code in the bundle', 'web files changed', 2, 1, [['node', 'scripts/check-bundle-budget.mjs'], ['node', 'scripts/check-no-test-code.mjs']], { ...inWeb, needs: ['web-build'] })
  }
  // The other checks run beside it: a test over vitest's 5 seconds says the machine is busy, not that the change is wrong.
  const list = [...vitest.picks.keys()].map(short)
  if (list.length) task(RANK.vitest, 'web-tests', `vitest: ${plural(list.length, 'test file')} of ${vitest.total}`, 'load a changed module', 6 + COST.vitestAll * speed * list.length / vitest.total, Math.min(3, env.cores), [['node', 'node_modules/vitest/vitest.mjs', 'run', '--testTimeout=30000', ...list]], { ...inWeb, heavy: true })
  if (vitest.picks.size < vitest.total) left.push(`${vitest.total - vitest.picks.size} vitest files that load no changed module`)
  if (web && env.browser) await gatherScreens({ plan, repo, graph, changed, env, speed, add, skip })
  else if (web) left.push('the browser checks (--browser runs those of the changed screens)')
  return plan
}

function gatherBackend({ plan, repo, changed, diff, env, code, docs, speed, add, task, make, skip }) {
  const { files, left, selection, support } = plan
  const table = JSON.parse(repo.read('.github/scripts/ci-lanes.json') || '{"sets":{}}')
  const touched = new Map([...diff].filter(([file]) => file.endsWith('.cs')).map(([file, change]) => [file, rules.touchedCSharp(repo.read(file), change)]))
  const index = rules.indexCSharp(repo)
  const named = code ? [] : [...index.classes.values()].filter(entry => entry.unit).flatMap(entry => {
    const file = files.find(name => !testLike(name) && entry.text.includes(path.posix.basename(name)) && (entry.text.includes(name) || path.posix.basename(name).length > 8))
    return file ? [{ name: entry.name, why: `names ${path.posix.basename(file)}` }] : []
  })
  const postgres = rules.selectPostgres(repo, index, touched, changed, table)
  Object.assign(selection, { postgresTotal: postgres.total, classes: [...index.classes.values()].filter(entry => entry.postgres).length })
  if (!code && !docs && !named.length && !postgres.list.length) return
  // The classes of Validate's doc-tests job, from its filter.
  const guide = [...(/--filter "((?:FullyQualifiedName~\.\w+\.\|?)+)"/.exec(repo.read('.github/workflows/ci.yml'))?.[1] ?? '').matchAll(/~\.(\w+)\./g)].map(match => match[1])
  const restore = files.some(file => /\.csproj$|packages\.lock\.json$|\.props$|global\.json$/.test(file))
  support.set('build', make('build', 'dotnet build (analyzers are errors)', code ? 'C# changed' : 'the tests below need it', (env.built ? COST.rebuild : COST.build) * speed, Math.min(3, env.cores), [['dotnet', 'build', 'MarketplaceHub.sln', '--nologo', '-v', 'q', ...(restore ? [] : ['--no-restore'])]], { heavy: true, env: quiet }))
  const unit = (rank, id, title, why, seconds, filter) => task(rank, id, title, why, seconds, Math.min(3, env.cores), [testCommand(filter)], { needs: ['build'], heavy: true, env: quiet, counts: true })
  const only = list => list.map(name => `FullyQualifiedName~.${name}.`).join('|')
  if (code) {
    if (files.some(file => /^src\/MarketplaceHub\.Domain\/|ModelConfiguration\.cs$|AppDbContext\.cs$|\/Migrations\//.test(file))) task(RANK.unit, 'ef', 'EF model has no pending migration', 'the model or a migration changed', 8, 1, [['dotnet', 'tool', 'run', 'dotnet-ef', 'migrations', 'has-pending-model-changes', '--project', 'src/MarketplaceHub.Infrastructure/MarketplaceHub.Infrastructure.csproj', '--startup-project', 'src/MarketplaceHub.Api/MarketplaceHub.Api.csproj', '--no-build']], { needs: ['build'] })
    const near = rules.selectUnit(index, touched, changed, table), names = [...new Set([...near.map(item => item.name), ...(docs ? guide : [])])]
    unit(RANK.unit, 'unit', `unit tests: ${plural(names.length, 'class')} near the change or reading sources`, 'C# changed', COST.unitStart + sum(near) / 2.6 * speed, `Category!=PostgreSql&Category!=BackupChain&(${only(names)})`)
    left.push('the unit tests far from the change')
  } else if (docs || named.length) {
    const names = [...new Set([...(docs ? guide : []), ...named.map(item => item.name)])]
    unit(RANK.unit, 'unit', `unit tests: ${docs ? 'the guide and the documents' : ''}${docs && named.length ? ' and ' : ''}${named.length ? plural(named.length, 'class') : ''}`, docs ?? named[0].why, COST.unitStart, `Category!=PostgreSql&(${only(names)})`)
    left.push('every other backend test (no C# changed)')
  }
  if (postgres.list.length && !env.postgres) skip(plural(postgres.list.length, 'PostgreSQL class'), env.postgresWhy)
  else for (const item of postgres.list) add('postgres', item.name, RANK.postgres + item.rank / 10, item.seconds, item.why)
}

/** The screens whose page loads the change: layout rules and the three design checks. */
async function gatherScreens({ plan, repo, graph, changed, env, speed, add, skip }) {
  const visual = file => import(pathToFileURL(path.join(plan.root, WEB, 'tests/visual', file)).href)
  const list = (await visual('routes.mjs')).routes, { routeSeconds } = await visual('route-shard.mjs')
  const screens = [...rules.selectRoutes(repo, graph, changed, list)].map(([name, pick]) => ({ name, ...pick, seconds: routeSeconds(name), address: list.find(([route]) => route === name)[1] })).sort((a, b) => b.own - a.own || a.seconds - b.seconds)
  plan.selection.screens = screens.map(screen => screen.name)
  if (!screens.length) return plan.left.push('the browser checks (no screen loads the change)')
  if (!env.chromium) return skip(`browser checks of ${plural(screens.length, 'screen')}`, 'no Playwright Chromium (npx playwright install chromium)')
  const { layoutScenarios } = await visual('layout-scenarios.mjs').catch(() => ({ layoutScenarios: [] }))
  for (const scenario of layoutScenarios) {
    const screen = screens.find(item => item.address === scenario.path) ?? (/[?]/.test(scenario.path) && list.some(([, address]) => address === scenario.path) ? null : screens.find(item => item.address.split('?')[0] === scenario.path.split('?')[0]))
    if (screen) add('layout', scenario.name, screen.own ? RANK.screens : RANK.far, COST.layoutScreen * speed, screen.why)
  }
  for (const [check, share] of Object.entries(ROUTE_SHARE)) for (const screen of screens) add(check, screen.name, (screen.own ? RANK.screens : RANK.far) + 0.1, screen.seconds * share, screen.why)
}

/** The checks that fit the budget, the ones worth most per second first: { tasks, deferred, estimate ... }. */
export function fit(found, env) {
  const { items, support, ...rest } = found
  const queue = [...items].sort((a, b) => a.rank - b.rank)
  const tasksOf = list => {
    const tasks = groupTasks(list, env, found.root)
    return [...new Set(tasks.flatMap(item => item.needs))].flatMap(id => support.get(id) ?? []).concat(tasks)
  }
  const wall = list => rules.simulate(tasksOf(list), env.cores, !env.cloud)
  const chosen = env.all ? queue : [], deferred = []
  for (const item of env.all ? [] : queue) if (item.rank === RANK.static || wall([...chosen, item]) <= env.budget) chosen.push(item); else deferred.push(item)
  const tasks = tasksOf(chosen), classes = chosen.filter(item => item.kind === 'postgres'), left = [...rest.left]
  left.unshift(`${found.opsTotal - tasks.filter(item => item.id.startsWith('ops:')).length} of ${found.opsTotal} tests/ops scripts`)
  if (rest.selection.classes) left.push(`${plural(rest.selection.classes - new Set(classes.map(item => item.name)).size, 'PostgreSQL class')} (about ${Math.round((rest.selection.postgresTotal - sum(classes)) / 60)} min of tests)`)
  left.push('image builds and scans, compose checks, backup chain, PostgreSQL boot, package audits, full dotnet format')
  const selection = { ...rest.selection, postgres: classes.map(item => item.name), postgresSeconds: sum(classes) }
  return { ...rest, tasks, deferred, left, selection, estimate: tasks.length ? rules.simulate(tasks, env.cores, !env.cloud) : 0, budget: env.budget }
}

/** What to run for a change. `env`: { cloud, cores, browser, chromium, postgres, budget, all, webReady, shellcheck, built } (readEnvironment). */
export async function makePlan(root, change, base, env) {
  const speed = Math.max(0.4, Math.min(1.6, 4 / env.cores))
  return fit(await gather(root, change, base, env, env.all || env.budget > (env.built ? COST.rebuild : COST.build) * speed + COST.unitStart), env)
}

const quiet = { FeatureFlags__ExternalWrites: 'false', DOTNET_CLI_TELEMETRY_OPTOUT: '1', DOTNET_CLI_UI_LANGUAGE: 'en' }
const testCommand = filter => ['dotnet', 'test', `${TESTS}MarketplaceHub.Application.Tests.csproj`, '--no-build', '--nologo', '--filter', filter]
const testLike = file => /\.test\.[cm]?[jt]sx?$|^tests\/MarketplaceHub/.test(file)
const chunk = (list, size) => Array.from({ length: Math.ceil(list.length / size) }, (_, index) => list.slice(index * size, (index + 1) * size))

/** The chosen items as tasks: PostgreSQL classes spread over lanes (a server each), one run per browser check. */
function groupTasks(items, env, root) {
  const speed = Math.max(0.4, Math.min(1.6, 4 / env.cores))
  const of = kind => items.filter(item => item.kind === kind)
  const why = list => { const all = [...new Set(list.map(item => item.why))]; return `${all[0]}${all.length > 1 ? ' ...' : ''}` }
  const out = of('task').map(item => item.task)
  for (const item of of('ops')) out.push({ id: `ops:${path.posix.basename(item.name)}`, title: item.name, why: item.why, seconds: item.seconds, cores: 1, cmds: [['bash', item.name]], needs: [], heavy: false, cwd: root, env: {} })
  const classes = of('postgres')
  if (classes.length) {
    const count = Math.max(1, Math.min(env.lanes, Math.ceil(sum(classes) / 30)))
    const lanes = Array.from({ length: count }, () => ({ seconds: 0, items: [] }))
    for (const item of [...classes].sort((a, b) => b.seconds - a.seconds)) { const lane = lanes.reduce((low, next) => (next.seconds < low.seconds ? next : low)); lane.seconds += item.seconds + 0.4; lane.items.push(item) }
    lanes.forEach((lane, number) => {
      const filter = `Category=PostgreSql&PostgreSqlLane!=Load&(${lane.items.map(item => `FullyQualifiedName~.${item.name}.`).join('|')})`
      out.push({ id: `pg-${number + 1}`, title: `PostgreSQL${count > 1 ? ` lane ${number + 1}` : ''}: ${plural(lane.items.length, 'class')}`, why: why(lane.items), names: lane.items, seconds: Math.round(COST.laneStart + lane.seconds), cores: 1.3, needs: ['build'], heavy: true, lane: env.cloud, counts: true,
        cwd: root, env: quiet, cmds: [env.cloud ? testCommand(filter) : ['bash', '.claude/scripts/test-pg.sh', '--filter', filter, '--', '--no-build']] })
    })
  }
  const browser = (kind, title, start, ...command) => {
    const list = of(kind), names = list.map(item => item.name)
    if (list.length) out.push({ id: `ui-${kind}`, title: `${title}: ${names.length > 6 ? plural(names.length, 'screen') : names.join(', ')}`, why: why(list), names: list, seconds: Math.round(start * speed + sum(list)), cores: env.cores, needs: ['web-build'], heavy: true, env: {}, cwd: path.join(root, WEB),
      cmds: [['node', ...command, '--only', names.join(',')]] })
  }
  browser('layout', 'layout rules', 12, 'tests/visual/layout.mjs', '--no-build', '--baseline')
  browser('design', 'design sweep', 5, 'tests/visual/design-sweep.mjs', '--no-build')
  browser('layers', 'phone layers', 3, 'tests/visual/phone-layers.mjs')
  browser('sheets', 'phone sheets', 3, 'tests/visual/phone-sheets.mjs')
  return out
}

// --- printing --------------------------------------------------------------------------------------------------------------------

const kinds = { task: ['', ''], postgres: ['PostgreSQL', 'class'], ops: ['tests/ops', 'script'], layout: ['layout rules', 'screen'], design: ['design sweep', 'screen'], layers: ['phone layers', 'screen'], sheets: ['phone sheets', 'screen'] }
function deferredLines(plan) {
  return Object.entries(kinds).flatMap(([kind, [title, word]]) => {
    const list = plan.deferred.filter(item => item.kind === kind)
    if (!word) return list.map(item => `${item.name} (about ${minutes(item.seconds)})`)
    return list.length ? [`${title}: ${list.slice(0, 12).map(item => item.name).join(', ')}${list.length > 12 ? ` and ${list.length - 12} more` : ''} (${plural(list.length, word)}, about ${minutes(sum(list))})`] : []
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

async function runTask(task, folder, deadline = Infinity) {
  const started = Date.now(), log = path.join(folder, `${task.id.replace(/[^\w.-]/g, '-')}.log`)
  let text = '', code = 0
  const env = { ...task.env }
  const onText = part => { text += part; fs.appendFileSync(log, part) }
  try {
    if (task.lane) env.MARKETPLACEHUB_TEST_CONNECTION = task.connection ?? await laneServer(task.id.slice(3))
    for (const command of task.cmds) { code = await runCommand(command, { cwd: task.cwd, env, limit: Math.max(1, Math.min(Math.max(600, task.seconds * 6), (deadline - Date.now()) / 1000)), onText }); if (code) break }
  } catch (error) { onText(`${error.message}\n`); code = 1 }
  let detail = ''
  if (code && Date.now() >= deadline) return { task, ok: false, skipped: true, why: `stopped after ${minutes((Date.now() - started) / 1000)}: out of the time budget` }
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
  // The budget is a promise: a check that takes much longer than expected is stopped and named, and the release's Validate runs it. The static ones end.
  const deadline = env.all ? Infinity : started + plan.budget * 1500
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
        void runTask(task, folder, task.fixed ? Infinity : deadline).then(result => {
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
    cloud, cores, all: options.all, budget: options.budget * 60, browser: options.browser,
    chromium: pretend || (fs.existsSync(browsers) && fs.readdirSync(browsers).some(name => name.startsWith('chromium'))),
    postgres: server, postgresWhy: 'no PostgreSQL: MARKETPLACEHUB_TEST_CONNECTION is not set (bash .claude/scripts/cloud-session-start.sh, then source ~/.cache/ravencia-cloud/session-env.sh)',
    lanes: twin && cloud ? Math.max(1, Math.min(6, Math.floor(cores * 0.75))) : 1, ownServers: twin,
    webReady: pretend || fs.existsSync(path.join(root, WEB, 'node_modules')), shellcheck: pretend || works('shellcheck', '--version'),
    built: fs.existsSync(path.join(root, TESTS, 'bin/Debug')),
  }
}

const ALL = 1e9
export function readOptions(argv) {
  const options = { plan: false, json: false, all: false, browser: false, references: false, budget: 5, base: null, as: null, cores: null, root: null }
  for (let index = 0; index < argv.length; index++) {
    const name = argv[index].replace(/^--/, '')
    if (name === 'ship') options.budget = SHIP_BUDGET / 60
    else if (['plan', 'json', 'all', 'browser', 'references'].includes(name)) options[name] = true
    else if (['base', 'as', 'root'].includes(name) && argv[index + 1]) options[name] = argv[++index]
    else if (['budget', 'cores'].includes(name) && Number(argv[index + 1]) > 0) options[name] = Number(argv[++index])
    else throw new Error(`unknown or incomplete option ${argv[index]} (see the head of .claude/scripts/ready.sh)`)
  }
  if (options.as && !['cloud', 'local'].includes(options.as)) throw new Error('--as is cloud or local')
  return options
}

// --- what was green already -------------------------------------------------------------------------------------------------------

/** The working tree as git would commit it now: its tree id, and the commit when nothing is uncommitted. */
export function treeOf(root) {
  const index = path.resolve(root, git(root, 'rev-parse', '--git-path', 'index').trim()), copy = path.join(os.tmpdir(), `ravencia-ready-index-${process.pid}`)
  try {
    fs.copyFileSync(index, copy)
    const own = (...args) => execFileSync('git', ['-C', root, ...args], { encoding: 'utf8', env: { ...process.env, GIT_INDEX_FILE: copy }, stdio: ['ignore', 'pipe', 'ignore'] }).trim()
    own('add', '-A')
    return { tree: own('write-tree'), head: git(root, 'status', '--porcelain').trim() ? null : git(root, 'rev-parse', 'HEAD').trim() }
  } finally { fs.rmSync(copy, { force: true }) }
}
const greenFile = root => path.resolve(root, git(root, 'rev-parse', '--git-path', 'ready-green.json').trim())
function readGreen(root) { try { return JSON.parse(fs.readFileSync(greenFile(root), 'utf8')) } catch { return {} } }

/** What a green run leaves to do for the same files: 'nothing', the checks that read the commits ('commits'), or 'all'. */
export function stillToRun(green, now, budget) {
  if (!green.tree || green.tree !== now.tree || green.budget < budget) return 'all'
  return green.head && green.head === now.head ? 'nothing' : 'commits'
}

async function main() {
  let options
  try { options = readOptions(process.argv.slice(2)) } catch (error) { console.error(`ready: ${error.message}`); process.exit(2) }
  const root = options.root ? path.resolve(options.root) : path.resolve(import.meta.dirname, '../..')
  if (!options.base && !options.plan && !options.references) { try { execFileSync('git', ['-C', root, 'fetch', '-q', 'origin', 'main'], { stdio: 'ignore', timeout: 60_000 }) } catch { console.log('ready: origin/main could not be fetched, the local copy is the base') } }
  const base = git(root, 'merge-base', 'HEAD', options.base ?? 'origin/main').trim()
  const change = readChange(root, base)
  if (options.references) { const broken = brokenReferences(change.repo); for (const line of broken) console.log(line); return broken.length ? 1 : 0 }
  const env = readEnvironment(root, options)
  const now = treeOf(root), green = readGreen(root), rest = options.plan || options.json || options.browser ? 'all' : stillToRun(green, now, options.all ? ALL : env.budget)
  if (rest === 'nothing') { console.log(`ready: green already for this commit (${green.summary}); nothing runs again`); return 0 }
  const plan = await makePlan(root, change, base, rest === 'commits' ? { ...env, all: false, budget: SHIP_BUDGET } : env)
  if (options.json) { console.log(JSON.stringify(plan)); return 0 }
  if (options.plan) {
    printPlan(plan, env)
    printEnd(plan)
    console.log(`ready: nothing was run (--plan). Only the release's Validate runs: ${plan.left.join('; ')}.`)
    return 0
  }
  if (!plan.files.length) { console.log('ready: nothing changed against origin/main'); return 0 }
  if (rest === 'commits') {
    console.log(`ready: green already for these files (${green.summary}); only the checks that read the commits run`)
    Object.assign(plan, { tasks: plan.tasks.filter(task => task.commits), deferred: [], left: ['what that run named'] })
  }
  if (!env.ownServers) for (const task of plan.tasks) if (task.lane) task.connection = process.env.MARKETPLACEHUB_TEST_CONNECTION
  if (!now.head) console.log('ready: uncommitted changes: the gates over the commits (shadow code, move purity, baseline raise, release note) do not see them; the ship runs those again.')
  console.log(`ready: ${plural(plan.files.length, 'changed file')}, ${plural(plan.tasks.length, 'check')}, about ${minutes(plan.estimate)} expected on ${plural(env.cores, 'core')} (--plan says why each was chosen)`)
  if (plan.estimate > plan.budget * 1.15) console.log(`ready: larger than the ${minutes(plan.budget)} budget`)
  const code = await run(plan, env)
  // Files edited while it ran were not what it checked.
  if (!code && treeOf(root).tree === now.tree) fs.writeFileSync(greenFile(root), JSON.stringify(rest === 'commits' ? { ...green, head: now.head } : { ...now, budget: options.all ? ALL : env.budget, summary: `${plural(plan.tasks.length, 'check')}, ${options.all ? 'all of them' : `budget ${minutes(env.budget)}`}` }))
  return code
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  for (const signal of ['SIGINT', 'SIGTERM', 'SIGHUP']) process.on(signal, () => { cleanUp(); process.exit(130) })
  process.on('exit', cleanUp)
  process.exitCode = await main()
}
