import { afterEach, describe, expect, it, vi } from 'vitest'
import { byText, cleanup, click, render, type, waitFor } from '../../../../test/render'

vi.mock('../../../../shared/api', async importOriginal => ({
  ...(await importOriginal<typeof import('../../../../shared/api')>()),
  hubApi: vi.fn(async () => ({ jobId: 'job' }))
}))

import type { Connection } from '../../shared'
import { SingleOrderSyncModal } from './OrderShippingModals'

afterEach(cleanup)

const connection = { id: 'c1', platformCode: 'TRENDYOL', displayName: 'Mağaza', environment: 'PRODUCTION', externalStoreId: '1', status: 'ACTIVE' } as unknown as Connection

// A number typed under "Tekil Sipariş Çek" and left there is not what "Yeni Siparişleri Çek" asked for: the notice must not name it.
describe('the order sync window', () => {
  it('hands the order number on only when it was sent', async () => {
    const onSuccess = vi.fn()
    render(<SingleOrderSyncModal activeConnection={[connection]} onClose={() => undefined} onSuccess={onSuccess} />)
    click(byText(document.body, 'button', 'Tekil Sipariş Çek'))
    type(document.querySelector<HTMLInputElement>('input[data-autofocus]')!, '10000000001')
    click(byText(document.body, 'button', 'Yeni Siparişleri Çek'))
    click(document.querySelector<HTMLButtonElement>('button[type="submit"]')!)
    await waitFor(() => onSuccess.mock.calls.length > 0)
    expect(onSuccess).toHaveBeenLastCalledWith(1, '')
  })
})
