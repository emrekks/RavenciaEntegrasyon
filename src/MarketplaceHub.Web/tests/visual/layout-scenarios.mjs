// The screens the layout check measures (plan §3, page level: 1, 4, 5, 6, 9, 10). `ready` is what must be on screen
// before measuring; `expect` names the containers the rules must find (a selector that finds nothing is a finding, so
// a renamed class cannot switch a rule off silently; `desktop: true` when the phone layout has no such part: the
// filter buttons live in the filter sheet, the invoice list is cards); `equalRows` holds card rows of one height whose
// parts line up.
export const layoutWidths = [1440, 1085, 375]
export const layoutThemes = ['dark', 'light']

const listPage = ({ name, path, table, strip = '.rr-metrics', widths }) => ({
  name, path, widths,
  ready: [`${strip} > *`, `${table} tbody tr`],
  expect: [
    { rule: 'K6', selector: '.rr-filters' },
    { rule: 'K6', selector: '.rr-fbtns', desktop: true },
    { rule: 'K9', selector: strip },
    { rule: 'K11', selector: table },
  ],
})

export const layoutScenarios = [
  listPage({ name: 'orders', path: '/orders', table: 'table.rr-tbl' }),
  listPage({ name: 'returns', path: '/returns', table: 'table.rr-tbl' }),
  ...[['invoices', '/invoices', undefined], ['invoices-cancelled', '/invoices?tab=CANCELLED', [1440]]].map(([name, path, widths]) => ({
    name, path, widths,
    ready: ['.invoice-reference-metrics > *', '.invoice-reference-row'],
    expect: [
      { rule: 'K6', selector: '.rr-filters' },
      { rule: 'K9', selector: '.invoice-reference-metrics' },
      { rule: 'K11', selector: '.invoice-reference-head', desktop: true },
    ],
  })),
  listPage({ name: 'products', path: '/products', table: 'table.rr-ptbl' }),
  {
    name: 'jobs', path: '/jobs',
    ready: ['.jobs-reference-table tbody tr'],
    expect: [
      { rule: 'K6', selector: '.rv-tabs' },
      { rule: 'K6', selector: '.jobs-category-segment' },
      { rule: 'K6', selector: '.rr-filters' },
      { rule: 'K11', selector: 'table.jobs-reference-table' },
    ],
  },
  {
    name: 'jobs-comparison', path: '/jobs?sekme=pazaryeri-karsilastirma',
    ready: ['.mpc-runs > .mpc-card'],
    expect: [
      { rule: 'K6', selector: '.rv-tabs' },
      { rule: 'K6', selector: '.mpc-card-foot' },
      { rule: 'K9', selector: '.mpc-runs' },
    ],
    equalRows: [{ container: '.mpc-runs', align: ['.mpc-card-figures', '.mpc-card-foot'], heightTol: 2 }],
    // The heading's action sits on the title's row, at the right, as wide as its content (not a full-width bar under the title), at every width.
    sameRow: [{ first: '.jobs-reference-heading h1', second: '.jobs-reference-heading-actions button', maxWidth: 260 }],
  },
  {
    name: 'reports-payouts', path: '/reports?view=payouts',
    ready: ['.reports-kpis > *', '.reports-payout-row'],
    expect: [{ rule: 'K9', selector: '.reports-kpis' }],
    // Payout days: every marketplace row of a day list is one height (owner, 3 Dec 2026), the amounts are never cut.
    equalRows: [{ container: '.reports-payout-rows', align: [], heightTol: 1 }],
  },
]

export const scenarioNames = layoutScenarios.map(scenario => scenario.name)
