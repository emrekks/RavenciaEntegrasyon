import { describe, expect, it } from 'vitest'
import type { InstantNotificationStatus } from '../marketplace/instant-notification-status'
import { webhookCell } from './integration-health'

const status = (state: InstantNotificationStatus['state'], extra: Partial<InstantNotificationStatus> = {}): InstantNotificationStatus =>
  (
    {
      state,
      endpoint: null,
      registeredAt: null,
      lastReceivedAt: null,
      receivedLast24Hours: 0,
      message: null,
      setup: null,
      lastRejectedAt: null,
      lastRejectedReason: null,
      previousPreparedAt: null,
      previousLastReceivedAt: null,
      previousLastRefusedAt: null,
      previousClosedByHandAt: null,
      adoptableFrom: null,
      routeOnly: false,
      ...extra
    }
  )
const since = (value: string | null) => value ? '3 dk önce' : null

describe('webhookCell', () => {
  it('says a marketplace without webhooks has none, without calling it off', () => {
    expect(webhookCell(status('UNSUPPORTED'), false, since)).toMatchObject({ tone: 'na', text: 'Desteklenmiyor' })
  })

  it('shows a working webhook by its last notification', () => {
    expect(webhookCell(status('ACTIVE', { lastReceivedAt: '2026-11-01T10:00:00Z' }), false, since)).toMatchObject({ tone: 'ok', text: '3 dk önce' })
    expect(webhookCell(status('ACTIVE'), false, since)).toMatchObject({ tone: 'ok', text: 'Açık' })
  })

  it('marks stopped and missing registrations and turned-away deliveries for attention', () => {
    expect(webhookCell(status('MISSING'), false, since).tone).toBe('bad')
    expect(webhookCell(status('CONNECTION_INACTIVE'), false, since).tone).toBe('bad')
    expect(webhookCell(status('PASSIVE'), false, since).tone).toBe('warn')
    expect(webhookCell(status('QUIET'), false, since).tone).toBe('warn')
    const rejected = webhookCell(status('ACTIVE', { lastRejectedAt: '2026-11-01T09:00:00Z', lastRejectedReason: 'Kimlik doğrulanamadı.' }), false, since)
    expect(rejected).toMatchObject({ tone: 'warn', text: 'Reddedilen Var' })
    expect(rejected.title).toContain('Kimlik doğrulanamadı.')
  })

  it('keeps an off, unconfirmed or unread webhook neutral', () => {
    expect(webhookCell(status('OFF'), false, since)).toMatchObject({ tone: 'off', text: 'Kapalı' })
    expect(webhookCell(status('WAITING'), false, since)).toMatchObject({ tone: 'off', text: 'Bekleniyor' })
    expect(webhookCell(status('UNKNOWN', { message: 'Trendyol’daki durum okunamadı' }), false, since)).toMatchObject({ tone: 'off', text: 'Okunamadı' })
    expect(webhookCell(undefined, true, since)).toMatchObject({ tone: 'off', text: 'Okunamadı' })
    expect(webhookCell(undefined, false, since)).toMatchObject({ tone: 'off', text: '…' })
  })

  it('puts the integration page label and explanation in the hover text', () => {
    expect(webhookCell(status('QUIET', { message: 'Son bildirimden sonra gelen sipariş için bildirim gelmedi.' }), false, since).title)
      .toBe('Webhook · Son siparişin bildirimi gelmedi · Son bildirimden sonra gelen sipariş için bildirim gelmedi.')
  })

  it('names the webhook’s own marketplace, not Trendyol, in the hover text', () => {
    expect(webhookCell(status('PASSIVE'), false, since, 'SHOPIFY').title).toBe('Webhook · Shopify durdurdu')
    expect(webhookCell(status('MISSING'), false, since, 'TRENDYOL').title).toBe('Webhook · Trendyol’da kayıt yok')
    expect(webhookCell(status('MISSING'), false, since).title).toBe('Webhook · Pazaryerinde kayıt yok')
  })

  it('marks a webhook still waiting for its first notification only when deliveries were turned away', () => {
    expect(webhookCell(status('WAITING'), false, since).tone).toBe('off')
    expect(webhookCell(status('WAITING', { lastRejectedAt: '2026-11-02T23:14:30Z', lastRejectedReason: 'Shopify webhook imzası doğrulanamadı.' }), false, since))
      .toMatchObject({ tone: 'warn', text: 'Reddedilen Var' })
  })

  it('marks a marketplace that keeps calling a closed address as refused, saying it once', () => {
    const cell = webhookCell(status('CALLED_WHILE_OFF', { lastRejectedAt: '2026-11-23T10:00:00Z', lastRejectedReason: 'Mağaza bildirimi reddedildi.', message: 'Bu adrese istek geliyor (son: 23.11.2026 13:00).' }), false, since, 'HEPSIBURADA')
    expect(cell).toMatchObject({ tone: 'bad', text: 'İstek Reddediliyor' })
    expect(cell.title).toBe('Webhook · Kapalı adrese istek geliyor · Bu adrese istek geliyor (son: 23.11.2026 13:00).')
  })
})

describe('nightly check line on Genel Bakış (phase A4)', () => {
  it('counts the open lines of the stores that ran a nightly check and lists their lines in the title', async () => {
    const { nightlyCheckLine } = await import('./IntegrationStatusPanel')
    const store = (
      name: string,
      open: number | null,
      line: string | null
    ) => (
      { connectionId: name, platformCode: 'TRENDYOL', displayName: name, mode: 'SHADOW', diffAllowed: true, diffRefusedReason: null, line, gate: { nights: 1, missedByDiff: 0, unreadableShare: 0, fallbacks: 0, ready: false, reasons: [] },
      openDiffProblem: open === null ? 0 : open + 2, lastRun: open === null ? null : { nightly: { openDiff: open, notProven: 1 } } }) as never
    expect(nightlyCheckLine([])).toBeNull()
    // The open records' own counts and, apart, the lines not proven: never one sum.
    expect(nightlyCheckLine([store('Mağaza A', 2, '3 okundu · 2 kapanmadı'), store('Mağaza B', null, null)])).toEqual({ open: 4, notProven: 1, title: 'Mağaza A: 3 okundu · 2 kapanmadı' })
  })
})
