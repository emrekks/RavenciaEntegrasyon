// Answers the panel's API inside the browser: a signed-in owner and a fixed data set (fixtures.mjs). The realtime hub is
// refused (the panel keeps working without it). Requests no fixture covers get an empty list and are reported.
import { fixtures } from './fixtures.mjs'

// VISUAL_ME_ROLE=READONLY signs in as READONLY and answers the way the server does for it (CostProfitVisibility): the sales
// report without its cost and net VAT, the stock report without capital; the screens must not need them.
const readOnly = (process.env.VISUAL_ME_ROLE || 'OWNER').toUpperCase() === 'READONLY'
const withoutCost = (path, body) => {
  if (!readOnly || !body || typeof body !== 'object') return body
  if (path === '/reports/sales') {
    const bare = cost => ({ ...cost, costTotal: 0, grossProfit: 0, netProfit: 0, costedRevenue: 0, costedQuantity: 0 })
    const vat = costs => costs ? { ...costs, netVat: null } : costs
    return { ...body, cost: bare(body.cost), costs: vat(body.costs), previousAccount: body.previousAccount ? { ...body.previousAccount, cost: bare(body.previousAccount.cost), costs: vat(body.previousAccount.costs) } : body.previousAccount }
  }
  if (path === '/reports/stock') return { ...body, summary: { ...body.summary, capital: 0, capitalExVat: null, profit: null, margin: null, profitOnCost: null, missingCostVariants: 0, missingCostUnits: 0, deadCapital: 0 }, topCapital: [], dead: body.dead.map(item => ({ ...item, capital: null })), ...Object.fromEntries(['categories', 'colors', 'sizes', 'priceBands', 'cover'].map(key => [key, (body[key] ?? []).map(group => ({ ...group, capital: 0 }))])) }
  return body
}

const empty = { items: [], totalCount: 0, hasMore: false, nextCursor: null }
const me = { id: 'u1', email: 'ayse@example.invalid', displayName: 'Ayşe Yılmaz', role: process.env.VISUAL_ME_ROLE || 'OWNER', state: 'ACTIVE', tenantId: 't1', workspaceName: 'Örnek Giyim', twoFactorEnabled: true, mfaRequired: false }

export async function installApiMock(page, { signedIn = true, unhandled = new Set(), overrides = [], me: meOverride = {} } = {}) {
  // The signed-in browser holds the panel's session hint (rv-boot-session, src/shared/boot.ts), as after a reload: main.tsx then loads
  // the page's code with preloadRoute(). Without the hint every tool opened the page through React.lazy, and when its code came in at
  // once lazyPage() mounted the page again on its next render (the first filter pick writes the address), closing what an act had opened:
  // products-head-bulk waited 30 s for a panel that was gone (Validate, 25 Dec 2026). Set the page's clock before this call.
  if (signedIn) await page.addInitScript(() => { try { localStorage.setItem('rv-boot-session', String(Date.now())) } catch { /* no storage */ } })
  await page.route('**/hubs/**', route => route.abort())
  await page.route('**/api/**', async route => {
    const request = route.request()
    const url = new URL(request.url())
    const path = url.pathname.replace(/^\/api\/v1/, '')
    const method = request.method()
    const json = (body, status = 200) => route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) })
    if (path === '/auth/csrf') return json({ token: 'csrf' })
    if (path === '/auth/me') return signedIn ? json({ ...me, ...meOverride }) : json({ title: 'Oturum yok' }, 401)
    for (const [matcher, answer] of [...overrides, ...fixtures]) {
      const [matchMethod, pattern] = matcher.includes(' ') ? matcher.split(' ') : ['GET', matcher]
      if (matchMethod !== method) continue
      const match = typeof pattern === 'string' && pattern.startsWith('^') ? path.match(new RegExp(pattern)) : path === pattern ? [path] : null
      if (!match) continue
      const body = typeof answer === 'function' ? answer({ url, path, match, body: request.postData() }) : answer
      return body === undefined ? route.fulfill({ status: 204 }) : json(withoutCost(path, body))
    }
    unhandled.add(`${method} ${path}`)
    return method === 'GET' ? json(empty) : route.fulfill({ status: 204 })
  })
}

export { FIXTURE_SENTINEL } from './fixtures/sentinel.mjs'
