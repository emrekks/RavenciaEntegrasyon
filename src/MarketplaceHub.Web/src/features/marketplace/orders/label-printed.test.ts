import { afterEach, describe, expect, it, vi } from 'vitest'

class ApiRequestError extends Error {
  constructor(message: string, public readonly status: number, public readonly code?: string) { super(message) }
}
const hubApi = vi.fn((_path: string, _init?: unknown) => Promise.resolve())
vi.mock('../../../shared/api', () => ({ ApiRequestError, hubApi: (path: string, init?: unknown) => hubApi(path, init) }))
const markShippingLabelPrinted = vi.fn()
const unmarkShippingLabelPrinted = vi.fn()
vi.mock('../../shipping', () => ({
  markShippingLabelPrinted: (id: string, format: string) => { markShippingLabelPrinted(id, format) },
  unmarkShippingLabelPrinted: (id: string, format: string) => { unmarkShippingLabelPrinted(id, format) }
}))
const appendNotification = vi.fn()
vi.mock('../../../shared/notifications', () => ({ appendNotification: (message: string, kind: string) => { appendNotification(message, kind) } }))

const { recordShippingLabelsPrinted } = await import('./label-printed')

describe('recording printed shipping labels', () => {
  afterEach(() => vi.clearAllMocks())

  it('reads the order lists again once the server kept the print', async () => {
    const invalidateQueries = vi.fn(() => Promise.resolve())
    const onPrinted = vi.fn()

    await recordShippingLabelsPrinted(['o1', 'o2'], 'sticker', onPrinted, { invalidateQueries })

    expect(markShippingLabelPrinted).toHaveBeenCalledWith('o1', 'sticker')
    expect(hubApi).toHaveBeenCalledWith('/orders/o2/label-printed', { method: 'POST' })
    expect(invalidateQueries).toHaveBeenCalledWith({ queryKey: ['orders'] })
    expect(onPrinted).toHaveBeenCalledTimes(2)
    expect(unmarkShippingLabelPrinted).not.toHaveBeenCalled()
  })

  // SK-1: the server refuses to mark a micro-export order whose invoice must come first; the local mark goes again and the
  // server's reason is shown once.
  it('takes back the mark of an order the server refused and shows its reason', async () => {
    const reason = 'Mikro ihracat faturası kesilmeden kargo etiketi yazdırılamaz.'
    hubApi.mockImplementation(path => path === '/orders/o2/label-printed' ? Promise.reject(new ApiRequestError(reason, 409, 'LABEL_BLOCKED_BY_INVOICE')) : Promise.resolve())

    await recordShippingLabelsPrinted(['o1', 'o2'], 'a4', vi.fn(), { invalidateQueries: vi.fn(() => Promise.resolve()) })

    expect(unmarkShippingLabelPrinted).toHaveBeenCalledExactlyOnceWith('o2', 'a4')
    expect(appendNotification).toHaveBeenCalledExactlyOnceWith(reason, 'error')
  })
})
