import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { describe, expect, it, vi } from 'vitest'
import { NotificationDetail } from './NotificationDetail'
// Loaded before the test: on a busy machine the lazy chunk came later than the wait below lasts.
import './NotificationChanges'
import type { AppNotification } from '../shared/notifications'

// Owner, 17 Dec 2026: a saved quick edit shows a clean before/after table and one muted sentence, no Sonuç or Ürün rows.
const notification: AppNotification = {
  id: 'n1', message: 'SLR008 modelinde 2 varyantın stoğu artırıldı (toplam +6 adet).', kind: 'success', createdAt: '2026-12-17T14:16:41.000Z', read: false,
  title: 'Stok Kaydedildi', operation: 'Hızlı Düzenleme', actor: 'Ravencia Admin',
  changes: {
    groups: [
      { title: 'Bej', rows: [{ label: 'L', before: '0', after: '4', change: '+4', tone: 'up', hint: '869003' }] },
      { title: 'Siyah', rows: [{ label: 'S', before: '5', after: '3', change: '−2', tone: 'down', hint: '869001' }] }
    ],
    more: 3
  }
}

describe('the Ayrıntı of a saved quick edit', () => {
  it('draws the table grouped by colour with pills, the barcode as a hint, and one muted sentence', async () => {
    const host = document.createElement('div'); document.body.append(host)
    const root = createRoot(host)
    await act(async () => root.render(<NotificationDetail notification={notification} onOpen={() => undefined} />))
    // The table is a lazy chunk: it is drawn once that has loaded.
    await vi.waitFor(() => expect(host.querySelector('thead th')).not.toBeNull())
    expect(Array.from(host.querySelectorAll('thead th')).map(item => item.textContent)).toEqual(['Beden', 'Önce', 'Sonra', 'Değişim'])
    expect(Array.from(host.querySelectorAll('.rv-notification-changes-group th')).map(item => item.textContent)).toEqual(['Bej', 'Siyah'])
    expect(Array.from(host.querySelectorAll('.rv-notification-pill')).map(item => [item.textContent, item.className.includes('is-up'), item.className.includes('is-down')])).toEqual([['+4', true, false], ['−2', false, true]])
    expect(host.querySelector('tr[title="869003"]')).not.toBeNull()
    expect(host.textContent).not.toContain('869003')
    expect(host.textContent).toContain('+3 varyant daha')
    expect(host.querySelector('.rv-notification-who')?.textContent).toMatch(/^Ravencia Admin, Hızlı Düzenleme ile kaydetti, \d\d:\d\d\.$/)
    expect(host.textContent).not.toContain('Sonuç')
    await act(async () => root.unmount()); host.remove()
  })
})
