// The selection rules of .claude/scripts/ready.sh on a small made-up repository, the names they hand over checked against the real one,
// and the runner on made-up commands. Run by tests/ops/test-ready.sh (node --test).
import assert from 'node:assert/strict'
import fs from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import { after, test } from 'node:test'
import * as rules from '../../.claude/scripts/ready-rules.mjs'
import { cssContracts, failureTail, laneServer, makePlan, readChange, readOptions, run } from '../../.claude/scripts/ready.mjs'

const real = path.resolve(import.meta.dirname, '../..')
const { WEB, TESTS } = rules
const infrastructure = 'src/MarketplaceHub.Infrastructure/Persistence/'
const work = fs.mkdtempSync(path.join(os.tmpdir(), 'ready-rules-'))
after(() => fs.rmSync(work, { recursive: true, force: true }))

const pgClass = (name, body) => `namespace MarketplaceHub.Application.Tests;\n\npublic sealed class ${name}\n{\n    [PostgreSqlFact]\n    public async Task Works()\n    {\n        ${body}\n    }\n}\n`
const unitClass = (name, body) => pgClass(name, body).replace('PostgreSqlFact', 'Fact')
const files = {
  'src/MarketplaceHub.Domain/InvoiceModels.cs': 'namespace X;\n\npublic sealed class Invoice\n{\n    public Guid Id { get; set; }\n    // a note\n    public string? VatRateChoices { get; set; }\n}\n\npublic sealed class LegacyNote\n{\n    public string Text { get; set; }\n}\n',
  [`${infrastructure}InvoicingModelConfiguration.cs`]: 'builder.Entity<Invoice>(entity =>\n{\n    entity.ToTable("invoices", "billing");\n});\nbuilder.Entity<Product>(entity =>\n{\n    entity.ToTable("products", "catalog");\n});\n',
  [`${infrastructure}VatRule.cs`]: 'namespace X;\n\ninternal static class VatRule\n{\n    public static decimal Rate(int code)\n    {\n        return code;\n    }\n}\n',
  [`${infrastructure}StockSender.cs`]: 'namespace X;\n\npublic sealed class StockSender\n{\n    public void Send() => VatRule.Rate(1);\n}\n',
  [`${infrastructure}Migrations/20260101000000_CleanNotes.cs`]: 'public partial class CleanNotes\n{\n    protected override void Up(MigrationBuilder b) { b.Sql("DELETE FROM billing.invoices"); }\n}\n',
  [`${TESTS}OrderListGoldenPostgreSqlTests.cs`]: pgClass('OrderListGoldenPostgreSqlTests', 'Verify("Orders/order-list.golden.json");'),
  [`${TESTS}StockGoldenPostgreSqlTests.cs`]: pgClass('StockGoldenPostgreSqlTests', 'Verify(new StockSender(), $"Stock/{name}.golden.json");'),
  [`${TESTS}FarGoldenPostgreSqlTests.cs`]: pgClass('FarGoldenPostgreSqlTests', 'Verify("Far/x.golden.json");'),
  [`${TESTS}CleanNotesPostgreSqlTests.cs`]: pgClass('CleanNotesPostgreSqlTests', 'new CleanNotes().Up();'),
  [`${TESTS}VatRulePostgreSqlTests.cs`]: pgClass('VatRulePostgreSqlTests', 'VatRule.Rate(8);'),
  [`${TESTS}OtherPostgreSqlTests.cs`]: pgClass('OtherPostgreSqlTests', 'Nothing();'),
  [`${TESTS}Helper.cs`]: 'namespace X;\n\ninternal static class SeedHelper\n{\n    public static void Seed() { }\n}\n',
  [`${TESTS}SeededPostgreSqlTests.cs`]: pgClass('SeededPostgreSqlTests', 'SeedHelper.Seed();'),
  [`${TESTS}QueueReplayTests.cs`]: unitClass('QueueReplayTests', 'Replay();'),
  [`${TESTS}SnapshotTests.cs`]: unitClass('SnapshotTests', 'File.ReadAllText(path);'),
  [`${TESTS}PlainTests.cs`]: unitClass('PlainTests', 'Assert.True(true);'),
  [`${TESTS}Fixtures/Orders/order-list.golden.delta`]: 'SELECT i.\\"Id\\" FROM billing.invoices AS i',
  [`${TESTS}Fixtures/Stock/one.golden.json`]: '{"catalog"."products": 1}',
  [`${TESTS}Fixtures/Far/x.golden.json`]: '{}',
  [`${WEB}src/main.tsx`]: "import { App } from './app/App'\nimport './styles/base.css'\n",
  [`${WEB}src/app/App.tsx`]: "import * as pages from './route-components'\nimport { Shell } from '../shared/Shell'\n",
  [`${WEB}src/app/route-components.ts`]: "export const OrdersPage = page(() => import('../features/orders/OrdersPage').then(m => m))\nexport const ReportsPage = page(() => import('../features/reports').then(m => m))\nconst routePages = [\n  [/^\\/orders$/, OrdersPage], [/^\\/reports$/, ReportsPage],\n]\n",
  [`${WEB}src/shared/Shell.tsx`]: 'export const Shell = 1\n',
  [`${WEB}src/shared/api-types.ts`]: 'export type A = 1\n',
  [`${WEB}src/shared/money.ts`]: "import type { A } from './api-types'\nexport const money = 1\n",
  [`${WEB}src/shared/money.test.ts`]: "import { money } from './money'\n",
  [`${WEB}src/styles/base.css`]: 'a { color: red }\n',
  [`${WEB}src/features/orders/OrdersPage.tsx`]: "import { money } from '../../shared/money'\nimport './orders.css'\n",
  [`${WEB}src/features/orders/orders.css`]: '.o { color: red }\n',
  [`${WEB}src/features/reports/index.ts`]: "export { ReportsPage } from './ReportsPage'\n",
  [`${WEB}src/features/reports/ReportsPage.tsx`]: 'export const ReportsPage = 1\n',
  [`${WEB}src/features/reports/ReportsPage.test.tsx`]: "import { ReportsPage } from '.'\n",
  [`${WEB}src/styles/guard.test.mjs`]: "import { readFileSync } from 'node:fs'\n",
  'deploy/scripts/lib.sh': 'echo lib\n',
  'deploy/scripts/deploy.sh': 'source "$here/lib.sh"\n',
  'tests/ops/test-deploy.sh': 'bash deploy/scripts/deploy.sh\n',
  'tests/ops/test-lib.sh': 'source deploy/scripts/lib.sh\n',
  'tests/ops/test-backup.sh': 'echo backup\n',
  'tests/ops/test-public-details.sh': 'git grep x\n',
  'docs/kilavuz/01.md': 'See `StockSender.cs` › `OldLimit`.\n',
}
for (const [file, text] of Object.entries(files)) { fs.mkdirSync(path.dirname(path.join(work, file)), { recursive: true }); fs.writeFileSync(path.join(work, file), text) }
const repo = rules.openRepo(work, Object.keys(files))
const index = rules.indexCSharp(repo)
const graph = rules.indexWeb(repo)
const table = { sets: { postgres: { seconds: { OrderListGoldenPostgreSqlTests: 2, OtherPostgreSqlTests: 9 } }, backend: { seconds: { 'QueueReplayTests.A': 20, 'QueueReplayTests.B': 30, PlainTests: 1 } } } }
const lineOf = (file, text) => files[file].split('\n').findIndex(row => row.includes(text)) + 1
// A change of the line that holds `text` in each file.
const change = (...pairs) => {
  const touched = new Map(), changed = []
  for (const [file, text] of pairs) {
    changed.push({ status: 'M', file })
    if (file.endsWith('.cs')) { const at = lineOf(file, text); touched.set(file, rules.touchedCSharp(files[file], { added: [[at, files[file].split('\n')[at - 1]]], removed: [] })) }
  }
  return { touched, changed }
}
const postgres = (...pairs) => { const { touched, changed } = change(...pairs); return rules.selectPostgres(repo, index, touched, changed, table) }
const ranks = result => Object.fromEntries(result.list.map(item => [item.name, item.rank]))

test('a diff is read per file, with the new line numbers', () => {
  const diff = rules.parseDiff('diff --git a/x.cs b/x.cs\n--- a/x.cs\n+++ b/x.cs\n@@ -3 +3,2 @@ class A\n-old\n+new\n+--- not a header\ndiff --git a/y.cs b/y.cs\n--- a/y.cs\n+++ /dev/null\n@@ -1 +0,0 @@\n-gone\n')
  assert.deepEqual(diff.get('x.cs'), { added: [[3, 'new'], [4, '--- not a header']], removed: [[3, 'old']] })
  assert.deepEqual(diff.get('y.cs').removed, [[0, 'gone']])
})

test('a changed line names its own type and member, a comment names nothing', () => {
  const invoice = change(['src/MarketplaceHub.Domain/InvoiceModels.cs', 'VatRateChoices']).touched.get('src/MarketplaceHub.Domain/InvoiceModels.cs')
  assert.deepEqual([[...invoice.types], [...invoice.members], invoice.any], [['Invoice'], ['VatRateChoices'], true])
  const body = change([`${infrastructure}VatRule.cs`, 'return code']).touched.get(`${infrastructure}VatRule.cs`)
  assert.deepEqual([[...body.types], [...body.members]], [['VatRule'], ['Rate']])
  assert.equal(change(['src/MarketplaceHub.Domain/InvoiceModels.cs', '// a note']).touched.get('src/MarketplaceHub.Domain/InvoiceModels.cs').any, false)
})

test('a new column on an entity selects every golden that reads its table, and the old migrations that touch it', () => {
  const result = postgres(['src/MarketplaceHub.Domain/InvoiceModels.cs', 'VatRateChoices'])
  assert.deepEqual([...result.tables.keys()], ['billing.invoices'])
  assert.equal(ranks(result).OrderListGoldenPostgreSqlTests, 2)
  assert.equal(ranks(result).CleanNotesPostgreSqlTests, 2)
  assert.equal(ranks(result).StockGoldenPostgreSqlTests, 4)
  assert.equal(ranks(result).OtherPostgreSqlTests, undefined)
  assert.match(result.list[0].why, /billing\.invoices/)
})

test('changed behaviour selects the classes that name the type, then every golden class, nearest first', () => {
  const result = postgres([`${infrastructure}VatRule.cs`, 'return code'])
  assert.deepEqual(result.list.map(item => item.name), ['VatRulePostgreSqlTests', 'StockGoldenPostgreSqlTests', 'OrderListGoldenPostgreSqlTests', 'FarGoldenPostgreSqlTests'].sort((a, b) => result.list.findIndex(item => item.name === a) - result.list.findIndex(item => item.name === b)))
  assert.deepEqual(result.list.slice(0, 2).map(item => item.name), ['VatRulePostgreSqlTests', 'StockGoldenPostgreSqlTests'])
  assert.match(result.list[1].why, /1 step/)
})

test('a changed test class, golden or shared helper selects the classes that run it', () => {
  assert.deepEqual(ranks(postgres([`${TESTS}OtherPostgreSqlTests.cs`, 'Nothing'])), { OtherPostgreSqlTests: 1 })
  assert.deepEqual(ranks(postgres([`${TESTS}Fixtures/Stock/one.golden.json`, ''])), { StockGoldenPostgreSqlTests: 1 })
  assert.deepEqual(ranks(postgres([`${TESTS}Helper.cs`, 'Seed()'])), { SeededPostgreSqlTests: 2 })
})

test('unit tests: slow classes far from the change are left out, those that read sources come first', () => {
  const { touched, changed } = change([`${infrastructure}VatRule.cs`, 'return code'])
  const unit = rules.selectUnit(index, touched, changed, table)
  assert.deepEqual(unit.left.map(item => item.name), ['QueueReplayTests'])
  assert.deepEqual(unit.first.map(item => item.name), ['SnapshotTests'])
  const own = change([`${TESTS}QueueReplayTests.cs`, 'Replay()'])
  assert.deepEqual(rules.selectUnit(index, own.touched, own.changed, table).left, [])
})

test('vitest: the tests that load a changed module and those that read files, not through a type-only import', () => {
  const pick = file => [...rules.selectVitest(repo, graph, [{ status: 'M', file }]).picks.keys()].map(name => path.posix.basename(name)).sort()
  assert.deepEqual(pick(`${WEB}src/features/reports/ReportsPage.tsx`), ['ReportsPage.test.tsx', 'guard.test.mjs'])
  assert.deepEqual(pick(`${WEB}src/shared/api-types.ts`), ['guard.test.mjs'])
  assert.deepEqual(pick('src/MarketplaceHub.Domain/InvoiceModels.cs'), [])
})

test('screens: a page file touches its own screen, the shell and shared styles every screen', () => {
  const routes = [['orders', '/orders'], ['reports', '/reports'], ['reports-profit', '/reports?view=profit']]
  const pick = file => { const result = rules.selectRoutes(repo, graph, [{ status: 'M', file }], routes); return [...result.picks].map(([name, item]) => `${name}:${item.own}`).join(' ') }
  assert.equal(pick(`${WEB}src/features/orders/orders.css`), 'orders:1')
  assert.equal(pick(`${WEB}src/features/reports/ReportsPage.tsx`), 'reports:1 reports-profit:1')
  assert.equal(pick(`${WEB}src/shared/Shell.tsx`), 'orders:0 reports:0 reports-profit:0')
  assert.equal(pick(`${WEB}src/styles/base.css`), 'orders:0 reports:0 reports-profit:0')
  assert.equal(pick(`${WEB}src/features/reports/ReportsPage.test.tsx`), '')
})

test('tests/ops: the scripts that name a changed file, those one step away apart', () => {
  const result = rules.selectOps(repo, [{ status: 'M', file: 'deploy/scripts/lib.sh' }])
  assert.deepEqual([...result.picks.keys()].sort(), ['tests/ops/test-deploy.sh', 'tests/ops/test-lib.sh', 'tests/ops/test-public-details.sh'])
  assert.deepEqual([...result.indirect], ['tests/ops/test-deploy.sh'])
})

test('documents: a document, or a file a document cites that is gone', () => {
  assert.match(rules.selectDocs(repo, [{ status: 'M', file: 'docs/kilavuz/01.md' }]), /01\.md changed/)
  assert.match(rules.selectDocs(repo, [{ status: 'M', file: '.claude/scripts/x.sh' }]), /x\.sh changed/)
  assert.equal(rules.selectDocs(repo, [{ status: 'A', file: '.claude/scripts/baseline-raises/x.json' }]), null)
  assert.match(rules.selectDocs(repo, [{ status: 'D', file: `${infrastructure}StockSender.cs` }]), /cites StockSender\.cs/)
  const sender = [{ status: 'M', file: `${infrastructure}StockSender.cs` }]
  const lost = row => rules.selectDocs(repo, sender, new Map([[sender[0].file, { added: [], removed: [[5, row]] }]]))
  assert.match(lost('public int OldLimit;'), /names OldLimit of StockSender\.cs/)
  assert.equal(lost('public int Unrelated;'), null)
})

test('the expected time respects cores, order of need and one heavy command at a time', () => {
  const tasks = [{ id: 'a', seconds: 10, cores: 2, heavy: true }, { id: 'b', seconds: 10, cores: 2, heavy: true }, { id: 'c', seconds: 5, cores: 1, needs: ['a'] }]
  assert.equal(rules.simulate(tasks, 4), 15)
  assert.equal(rules.simulate(tasks, 2), 25)
  assert.equal(rules.simulate(tasks, 4, true), 20)
  // Shares of a core add up inexactly; a check that takes the whole machine still starts after them.
  assert.equal(rules.simulate([...[1.3, 1.3, 1.3, 0.5, 0.1].map((cores, id) => ({ id, seconds: 1 + id, cores })), { id: 'all', seconds: 5, cores: 8 }], 8), 10)
})

test('the real repository still has what the rules read', async () => {
  const { repo: tree } = readChange(real, 'HEAD')
  const now = rules.indexCSharp(tree)
  assert.ok(now.tables.size > 100, `tables of the model configuration: ${now.tables.size}`)
  const orphans = [...now.goldens].filter(([file, golden]) => /\.golden\./.test(file) && !golden.classes.size).map(([file]) => file)
  // A few may be named in a way the scan cannot follow; many mean that it lost the goldens.
  assert.ok(orphans.length <= 10, `goldens without a test class: ${orphans.slice(0, 5).join(', ')}`)
  const configuration = [...now.tables].find(([, name]) => name === 'billing.invoices')?.[0]
  assert.equal(configuration, 'Invoice')
  const readers = [...now.goldens].filter(([, golden]) => golden.tables.has('billing.invoices')).flatMap(([, golden]) => [...golden.classes])
  assert.ok(readers.includes('OrderListGoldenPostgreSqlTests'), 'the order list golden reads billing.invoices')
  const visual = file => import(`../../${WEB}tests/visual/${file}`)
  const { routes } = await visual('routes.mjs')
  const pages = rules.routeModules(tree, rules.indexWeb(tree), routes)
  const lost = [...pages].filter(([, page]) => !page.module).map(([name]) => name)
  assert.ok(lost.length <= 3, `screens without a page module: ${lost.join(', ')}`)
  const contracts = cssContracts(tree)
  const blind = [...contracts].filter(([, list]) => !list.length).map(([id]) => id)
  assert.ok(contracts.size >= 15 && blind.length <= 3, `${contracts.size} CSS contracts, without a screen: ${blind.join(', ')}`)
})

test('a plan names what runs, why, what is over the budget and what stays with Validate', async () => {
  const { repo: tree } = readChange(real, 'HEAD')
  const file = `${infrastructure}CatalogText.cs`
  const env = { cloud: true, linux: true, cores: 4, lanes: 3, budget: 300, all: false, browser: true, chromium: true, postgres: true, webReady: true, shellcheck: true, built: true }
  const line = tree.read(file).split('\n').findIndex(row => /^\s+return /.test(row)) + 1
  const input = { changed: [{ status: 'M', file }], diff: new Map([[file, { added: [[line, 'return 1;']], removed: [] }]]), repo: tree }
  const plan = await makePlan(real, input, 'HEAD', env)
  const ids = plan.tasks.map(item => item.id)
  for (const id of ['gate-shadow', 'gate-purity', 'gate-baseline', 'format', 'build', 'unit', 'pg-1']) assert.ok(ids.includes(id), id)
  assert.ok(!ids.some(id => id.startsWith('web-')), 'no web check for a C# change')
  assert.ok(plan.tasks.every(item => item.why), 'every check says why')
  assert.ok(plan.deferred.length > 0 && plan.left.some(text => /PostgreSQL classes/.test(text)) && plan.left.some(text => /backup chain/.test(text)))
  const everything = await makePlan(real, input, 'HEAD', { ...env, all: true })
  assert.equal(everything.deferred.length, 0)
  const light = await makePlan(real, input, 'HEAD', { ...env, cloud: false, lanes: 1, browser: false })
  assert.ok(light.tasks.filter(item => item.id.startsWith('pg-')).every(item => item.cmds[0].includes('.claude/scripts/test-pg.sh')))
})

test('a document alone, or with a web change, always brings the document tests', async () => {
  const { repo: tree } = readChange(real, 'HEAD')
  const env = { cloud: true, cores: 4, lanes: 3, budget: 60, all: false, browser: true, chromium: true, postgres: true, webReady: true, shellcheck: true, built: false }
  for (const extra of [[], [`${WEB}src/app/App.tsx`], [`${infrastructure}CatalogText.cs`]]) {
    const changed = ['docs/CI-CD-DEPLOY.md', ...extra].map(file => ({ status: 'M', file }))
    const plan = await makePlan(real, { changed, diff: new Map(), repo: tree }, 'HEAD', env)
    const filter = plan.tasks.find(item => item.id === 'unit')?.cmds[0].at(-1) ?? ''
    for (const name of ['DocReferenceTests', 'GuideStructureTests']) assert.ok(filter.includes(`FullyQualifiedName~.${name}.`) || (filter.includes('!~') && !filter.includes(`~.${name}.`)), `${name} with ${extra[0] ?? 'nothing else'}`)
  }
})

test('options', () => {
  assert.equal(readOptions(['--plan', '--budget', '8']).budget, 8)
  assert.throws(() => readOptions(['--fast']), /unknown/)
  assert.throws(() => readOptions(['--as', 'moon']), /cloud or local/)
})

test('the runner: one line per check, a failure skips what needs it, shows its output and gives exit code 1', async () => {
  const node = (id, code, more = {}) => ({ id, title: id, why: 'x', seconds: 1, cores: 1, needs: [], heavy: false, cwd: work, env: {}, cmds: [['node', '-e', code]], ...more })
  const lines = [], log = console.log
  const plan = tasks => ({ tasks, skipped: [{ title: 'browser', why: 'no Chromium' }], deferred: [], left: ['the rest'], estimate: 1, budget: 300 })
  console.log = (...values) => lines.push(values.join(' '))
  let bad, good, empty
  try {
    bad = await run(plan([node('fine', '1'), node('broken', 'console.log("Expected 3");process.exit(1)'), node('after', '1', { needs: ['broken'] })]), { cores: 2, cloud: true })
    good = await run(plan([node('fine', '1')]), { cores: 2, cloud: true })
    empty = await run(plan([node('tests', 'console.log("No test matches")', { counts: true })]), { cores: 2, cloud: true })
  } finally { console.log = log }
  assert.deepEqual([bad, good, empty], [1, 0, 1])
  const text = lines.join('\n')
  assert.match(text, /ok +fine/)
  assert.match(text, /FAILED +broken/)
  assert.match(text, /skipped +after \(broken failed\)/)
  assert.match(text, /skipped +browser \(no Chromium\)/)
  assert.match(text, /Expected 3/)
  assert.match(text, /no test of this filter ran/)
  assert.match(text, /not the whole suite\. Only the release's Validate runs: the rest/)
})

test('a PostgreSQL lane in the cloud gets a server like the session\'s, on a port of its own', async () => {
  const calls = []
  const docker = (...args) => {
    calls.push(args)
    if (args[0] === 'inspect') return JSON.stringify({ Image: 'postgres:18@sha256:1', Cmd: ['-c', 'fsync=off'], Env: ['PATH=/bin', 'POSTGRES_USER=u'] })
    return args[0] === 'port' ? '127.0.0.1:49153\n' : ''
  }
  assert.equal(await laneServer(2, 'Host=127.0.0.1;Port=55432;Database=d', docker), 'Host=127.0.0.1;Port=49153;Database=d')
  const started = calls.find(args => args[0] === 'run').join(' ')
  assert.match(started, /--name ravencia-ready-pg-\d+-2 -p 127\.0\.0\.1::5432 -e POSTGRES_USER=u postgres:18@sha256:1 -c fsync=off$/)
})

test('the shown output keeps the lines that name a failure', () => {
  const text = failureTail(['  A.B.C [FAIL]', ...Array.from({ length: 60 }, (_, index) => `line ${index}`)].join('\n'))
  assert.match(text, /^A\.B\.C \[FAIL\]/)
  assert.match(text, /line 59$/)
  assert.doesNotMatch(text, /line 10\n/)
})
