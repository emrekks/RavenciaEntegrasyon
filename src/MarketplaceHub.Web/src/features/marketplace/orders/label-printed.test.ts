import { afterEach, describe, expect, it, vi } from 'vitest'

type Answer = { marked: number; refused: { orderId: string; code: string; message: string }[] }
const hubApi = vi.fn((_path: string, _init?: unknown): Promise<Answer> => Promise.resolve({ marked: 0, refused: [] }))
vi.mock('../../../shared/api', () => ({ hubApi: (path: string, init?: unknown) => hubApi(path, init) }))
const markShippingLabelPrinted = vi.fn()
const unmarkShippingLabelPrinted = vi.fn()
vi.mock('../../shipping', () => ({
  markShippingLabelPrinted: (id: string, format: string) => { markShippingLabelPrinted(id, format) },
  unmarkShippingLabelPrinted: (id: string, format: string) => { unmarkShippingLabelPrinted(id, format) }
}))
const appendNotification = vi.fn()
vi.mock('../../../shared/notifications', () => ({ appendNotification: (message: string, kind: string) => { appendNotification(message, kind) } }))

const { recordShippingLabelsPrinted, labelPrintedBatchSize } = await import('./label-printed')

describe('recording printed shipping labels', () => {
  afterEach(() => vi.clearAllMocks())

  it('records the whole print in one call and reads the order lists again once the server kept it', async () => {
    const invalidateQueries = vi.fn(() => Promise.resolve())
    const onPrinted = vi.fn()

    await recordShippingLabelsPrinted(['o1', 'o2'], 'sticker', onPrinted, { invalidateQueries })

    expect(markShippingLabelPrinted).toHaveBeenCalledWith('o1', 'sticker')
    expect(hubApi).toHaveBeenCalledExactlyOnceWith('/orders/label-printed', { method: 'POST', body: JSON.stringify({ orderIds: ['o1', 'o2'] }) })
    expect(invalidateQueries).toHaveBeenCalledWith({ queryKey: ['orders'] })
    expect(onPrinted).toHaveBeenCalledTimes(2)
    expect(unmarkShippingLabelPrinted).not.toHaveBeenCalled()
  })

  it('sends a print larger than one call carries in parts', async () => {
    const ids = Array.from({ length: labelPrintedBatchSize + 1 }, (_, index) => `o${index}`)
    await recordShippingLabelsPrinted(ids, 'sticker', vi.fn(), { invalidateQueries: vi.fn(() => Promise.resolve()) })
    expect(hubApi).toHaveBeenCalledTimes(2)
  })

  // SK-1: the server refuses to mark a micro-export order whose invoice must come first; the local mark goes again and the
  // server's reason is shown once.
  it('takes back the mark of an order the server refused and shows its reason', async () => {
    const reason = 'Mikro ihracat faturası kesilmeden kargo etiketi yazdırılamaz.'
    hubApi.mockResolvedValueOnce({ marked: 1, refused: [{ orderId: 'o2', code: 'LABEL_BLOCKED_BY_INVOICE', message: reason }] })

    await recordShippingLabelsPrinted(['o1', 'o2'], 'a4', vi.fn(), { invalidateQueries: vi.fn(() => Promise.resolve()) })

    expect(unmarkShippingLabelPrinted).toHaveBeenCalledExactlyOnceWith('o2', 'a4')
    expect(appendNotification).toHaveBeenCalledExactlyOnceWith(reason, 'error')
  })

  it('keeps the local marks when the call failed', async () => {
    hubApi.mockRejectedValueOnce(new Error('offline'))
    await recordShippingLabelsPrinted(['o1'], 'a4', vi.fn(), { invalidateQueries: vi.fn(() => Promise.resolve()) })
    expect(unmarkShippingLabelPrinted).not.toHaveBeenCalled()
    expect(appendNotification).not.toHaveBeenCalled()
  })
})
