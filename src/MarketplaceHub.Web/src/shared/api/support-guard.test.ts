import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { onViewOnlyTold, setSupportView } from '../support-view'
import { setStorageScope } from '../storage-scope'
import { api, hubApi, hubFile, setUnauthorizedHandler } from './client'

const told = vi.fn()
let sent: string[]
let answer: () => Response
let stop: () => void
beforeEach(() => {
  sent = []
  answer = () => new Response('{}', { headers: { 'Content-Type': 'application/json' } })
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => { sent.push(`${init?.method ?? 'GET'} ${url}`); return url.endsWith('/csrf') ? new Response(JSON.stringify({ token: 't' })) : answer() }))
  told.mockClear()
  stop = onViewOnlyTold(told)
  setStorageScope('firma', 'yonetici', false)
  setSupportView({ tenantName: 'Örnek Butik', endsAt: '2026-12-30T13:00:00Z' })
})
afterEach(() => { stop(); setSupportView(null); setStorageScope(null, null); vi.unstubAllGlobals() })

const refused = { status: 403, code: 'SUPPORT_VIEW_ONLY', message: 'Mağazanın işini firma yapar; burada yalnız panel ayarlarını değiştirebilirsin.' }

it('sends no write of the shop\'s own work from a firm\'s panel, and says so', async () => {
  await expect(hubApi('/orders/o1/process', { method: 'POST', body: '{}' })).rejects.toMatchObject(refused)
  await expect(hubApi('/products/p1', { method: 'DELETE' })).rejects.toMatchObject(refused)
  await expect(hubApi('/invoices/i1/upload', { method: 'POST', body: new FormData() })).rejects.toMatchObject(refused)
  await expect(hubFile('/reports/export', { method: 'POST', body: '{}' })).rejects.toMatchObject(refused)
  await expect(api('/change-password', { method: 'POST', body: '{}' })).rejects.toMatchObject(refused)
  expect(sent).toEqual([])
  expect(told).toHaveBeenCalledTimes(5)
})

it('sends the panel\'s settings and nothing near them', async () => {
  const open = [
    'PATCH /connections/c1', 'PUT /connections/c1/active', 'PUT /connections/c1/credential', 'POST /connections/c1/test-jobs', 'PUT /connections/c1/external-write-group',
    'PUT /connections/c1/sync-policies/ORDERS', 'PUT /connections/c1/cost-figures', 'PUT /connections/c1/order-costs', 'PUT /connections/c1/full-stock-reconcile/schedule',
    'PUT /settings/appearance', 'PUT /settings/shipping-label', 'PUT /settings/shipping-label-templates'
  ]
  for (const item of open) { const [method, path] = item.split(' '); await hubApi(path, { method, body: '{}' }) }
  expect(sent.filter(item => !item.endsWith('/csrf'))).toEqual(open.map(item => item.replace(' ', ' /api/v1')))
  expect(told).not.toHaveBeenCalled()
  sent = []
  const closed = [
    'PUT /connections/c1/sync-policies/ORDER_INVOICE_RECONCILIATION', 'POST /connections/c1/sync-policies/ORDERS/runs', 'POST /connections', 'DELETE /connections/c1', 'POST /connections/c1/deep-delete',
    'POST /connections/c1/initial-data-sync-jobs', 'POST /connections/c1/panel-price-offers', 'POST /connections/c1/instant-notifications', 'PUT /connections/c1/credential/x', 'DELETE /settings/appearance',
    'PUT /settings/security-policy', 'POST /connections/full-stock-reconcile/runs', 'PATCH /connections/c1/orders', 'POST /orders/o1/cancel'
  ]
  for (const item of closed) { const [method, path] = item.split(' '); await expect(hubApi(path, { method, body: '{}' })).rejects.toMatchObject(refused) }
  expect(sent).toEqual([])
})

it('sends reads, a POST that only reads, the way back and the sign-out', async () => {
  await hubApi('/orders')
  await hubApi('/invoices/preview', { method: 'POST', read: true, body: '{}' })
  await api('/support/end', { method: 'POST' })
  await api('/logout', { method: 'POST' })
  expect(sent.filter(item => !item.endsWith('/csrf'))).toEqual(['GET /api/v1/orders', 'POST /api/v1/invoices/preview', 'POST /api/v1/auth/support/end', 'POST /api/v1/auth/logout'])
  expect(told).not.toHaveBeenCalled()
})

it('writes as before outside a firm\'s panel', async () => {
  setSupportView(null)
  await hubApi('/orders/o1/process', { method: 'POST', body: '{}' })
  expect(sent.at(-1)).toBe('POST /api/v1/orders/o1/process')
})

it('tells the app that the support session is over, from any request', async () => {
  const handler = vi.fn()
  const release = setUnauthorizedHandler(handler)
  answer = () => new Response(JSON.stringify({ code: 'SUPPORT_SESSION_ENDED', title: 'Bitti.' }), { status: 401 })
  await expect(hubApi('/orders')).rejects.toMatchObject({ code: 'SUPPORT_SESSION_ENDED' })
  await expect(api('/me')).rejects.toMatchObject({ code: 'SUPPORT_SESSION_ENDED' })
  expect(handler.mock.calls).toEqual([[false, true], [false, true]])
  release()
})

it('goes back at the first press although the token of the ended session is refused', async () => {
  await api('/logout', { method: 'POST' })
  sent.length = 0
  const answers = [new Response(JSON.stringify({ code: 'REQUEST_VERIFICATION_FAILED', title: 'x' }), { status: 400 }), new Response(null, { status: 204 })]
  answer = () => answers.shift()!
  await api('/support/end', { method: 'POST' })
  expect(sent).toEqual(['POST /api/v1/auth/support/end', 'GET /api/v1/auth/csrf', 'POST /api/v1/auth/support/end'])
})
