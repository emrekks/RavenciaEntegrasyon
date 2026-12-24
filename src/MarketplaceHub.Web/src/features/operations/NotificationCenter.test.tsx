import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'

const api = vi.hoisted(() => ({ hubPoll: vi.fn(), hubApi: vi.fn() }))
vi.mock('../../shared/api', async original => ({ ...await original<object>(), hubPoll: api.hubPoll, hubApi: api.hubApi }))

import { appendNotification, readNotificationHistory } from '../../shared/notifications'
import { cleanup, click, render, waitFor } from '../../test/render'
import { NotificationCenter } from './NotificationCenter'

afterEach(cleanup)
beforeEach(() => { localStorage.clear(); api.hubPoll.mockReset(); api.hubApi.mockReset() })

// L52-9: a mark the server did not take used to vanish without a word, and the bell showed it as read.
it('says that a read mark was not saved and leaves the bell unread, and marks both once it is', async () => {
  const saved = appendNotification({ message: 'Sipariş paketlendi.', kind: 'success', title: 'Paketlendi', record: true })!
  const row = { id: 'n1', clientKey: saved.id, severity: 'SUCCESS', category: 'ORDER', title: 'Paketlendi', message: 'Sipariş paketlendi.', count: 1, readAt: null, dismissedAt: null, createdAt: '2026-12-20T10:00:00Z', updatedAt: '2026-12-20T10:00:00Z' }
  api.hubPoll.mockImplementation(async (path: string) => path.startsWith('/notifications/summary') ? { total: 1, unread: 1, errors: 0 } : { items: [row], hasMore: false, nextCursor: null })
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  const { host: container } = render(<QueryClientProvider client={client}><MemoryRouter><NotificationCenter /></MemoryRouter></QueryClientProvider>)
  const inBell = () => readNotificationHistory().find(item => item.id === saved.id)!.read
  await waitFor(() => expect(container.querySelector('.ncl-row')).not.toBeNull())

  for (const button of ['.ncl-row .ncl-btn:last-child', '.ncl-mark-all']) {
    api.hubApi.mockRejectedValueOnce(new Error('offline'))
    click(container.querySelector<HTMLButtonElement>(button)!)
    await waitFor(() => expect(container.querySelector('[role="alert"]')?.textContent).toBe('Okundu işareti kaydedilemedi. Yeniden deneyin.'))
    expect(inBell()).toBe(false)
  }

  api.hubApi.mockResolvedValue({})
  click(container.querySelector<HTMLButtonElement>('.ncl-row .ncl-btn:last-child')!)
  await waitFor(() => expect(inBell()).toBe(true))
  expect(container.querySelector('[role="alert"]')).toBeNull()
})
