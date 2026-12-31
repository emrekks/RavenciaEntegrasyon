import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter, Route, Routes } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { ApiAnswer } from '../../../shared/api/api-answer'

const apiState = vi.hoisted(() => ({ unanswered: [] as string[] }))

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const at = '2026-12-01T09:00:00Z'
  // Every answer is typed by the API contract (generated/api-types.ts).
  const connection: ApiAnswer<'getConnectionsById'> = {
    id: 'h1', publicId: 'h1', platformCode: 'HEPSIBURADA', environment: 'PRODUCTION', displayName: 'Hepsiburada Test', externalStoreId: '9999', status: 'ACTIVE', apiVersion: 'V1',
    lastTestedAt: null, lastSuccessAt: null, lastErrorCode: null, hasCredential: true, externalWritesEnabled: true, version: 1, invoiceCreationEnabled: false,
    n11ShipmentTemplate: null, n11PreparingDay: null, disabledAt: null, lastErrorAt: null, webhookNotice: null, webhookNoticeCode: null, invoiceTrackingEnabled: true,
    opensItself: false, storeIdEditable: false, firstSendState: null, firstSendAt: null, check: null
  }
  const capability = (code: string, supportLevel: string, verifiedForConnection: boolean): ApiAnswer<'getConnectionsByIdCapabilities'>[number] => (
    { code, supportLevel, apiVersion: 'V1', environment: 'PRODUCTION', storeScope: '9999', sourceUrl: null, verifiedAt: at, constraintsJson: null, evidenceNote: null, version: 1, verifiedForConnection }
  )
  // The price and stock pair is verified; the shipment and return pair is refused to this store.
  const capabilities: ApiAnswer<'getConnectionsByIdCapabilities'> = [
    capability('PRICE_WRITE', 'SUPPORTED', true),
    capability('INVENTORY_WRITE', 'SUPPORTED', true),
    capability('SHIPMENT_WRITE', 'NOT_SUPPORTED', false),
    capability('RETURN_WRITE', 'NOT_SUPPORTED', false)
  ]
  const notifications: ApiAnswer<'getConnectionsByIdInstantNotifications'> = {
    state: 'OFF', endpoint: 'https://panel.example.invalid/hooks/h1', registeredAt: null, lastReceivedAt: null, receivedLast24Hours: 0, message: null, setup: null, lastRejectedAt: null, lastRejectedReason: null,
    previousPreparedAt: null, adoptableFrom: null, routeOnly: false, previousLastReceivedAt: null, previousLastRefusedAt: null, previousClosedByHandAt: null
  }
  const priceOffers: ApiAnswer<'getConnectionsByIdPanelPriceOffers'> = {
    connectionId: 'h1', platformCode: 'HEPSIBURADA', opensOffers: false, automaticWritesOpen: false, linkedWithoutOffer: 0, openable: 0, missingPanelPrice: 0, missingVat: 0, following: 0, followingAtOtherPrice: 0,
    followingWithoutPanelPrice: 0, customPrice: 0, differences: [], priceChangesOnFirstStockSend: 0
  }
  const answers: Record<string, unknown> = {
    '/connections/h1': connection,
    '/connections/h1/sync-policies': [] satisfies ApiAnswer<'getConnectionsByIdSyncPolicies'>,
    '/connections/h1/capabilities': capabilities,
    '/connections/h1/instant-notifications': notifications,
    '/connections/h1/panel-price-offers': priceOffers,
    '/connections/h1/write-permission': { connectionId: 'h1', platformCode: 'HEPSIBURADA', evaluatedAt: at, lines: [], note: '' } satisfies ApiAnswer<'getConnectionsByIdWritePermission'>,
    '/connections/h1/full-reset': { items: [], keptProducts: 0, job: null } satisfies ApiAnswer<'getConnectionsByIdFullReset'>,
    '/price-stock-monitor': { generatedAt: at, connections: [] } satisfies ApiAnswer<'getPriceStockMonitor'>,
    '/auth/security-status': { totpState: 'DISABLED', recoveryCodesRemaining: 0, mfaRequired: false } satisfies ApiAnswer<'getAuthSecurityStatus'>,
    '/connections/full-stock-reconcile?connectionId=h1': [] satisfies ApiAnswer<'getConnectionsFullStockReconcile'>
  }
  const api = vi.fn(async (path: string, init?: RequestInit) => {
    if ((init?.method ?? 'GET') === 'GET' && path in answers) return answers[path]
    apiState.unanswered.push(`${init?.method ?? 'GET'} ${path}`)
    throw new Error(`Test API fixture does not handle ${path}`)
  })
  return { ...original, hubApi: api, hubPoll: api }
})

import { IntegrationDetailPage } from './IntegrationPages'
import { settleWhileBusy } from '../../../test/render'

let container: HTMLDivElement
let root: Root
let client: QueryClient

beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  apiState.unanswered = []
  Element.prototype.scrollIntoView = vi.fn()
  container = document.createElement('div')
  document.body.append(container)
})

afterEach(() => {
  act(() => root?.unmount())
  client?.clear()
  container.remove()
  expect(apiState.unanswered).toEqual([])
})

describe('IntegrationDetailPage write capabilities', () => {
  it('labels each write group by what the capabilities answer says for the connection', async () => {
    client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
    root = createRoot(container)
    await act(async () => {
      root.render(<QueryClientProvider client={client}><MemoryRouter initialEntries={['/integrations/h1']}><Routes><Route path="/integrations/:id" element={<IntegrationDetailPage />} /></Routes></MemoryRouter></QueryClientProvider>)
    })
    await settleWhileBusy(client, 1, 20)
    await settleWhileBusy(client, 1, 20)
    act(() => { Array.from(container.querySelectorAll<HTMLButtonElement>('button')).find(button => button.textContent?.includes('Pazaryerine Yazma'))!.click() })

    const label = (group: string) => container.querySelector(`[data-external-write-group="${group}"] .sync-policy-card-switch span`)?.textContent
    expect(label('automatic-external-writes')).toBe('Kapalı')
    expect(label('manual-external-writes')).toBe('Hepsiburada izni eksik')
  })
})
