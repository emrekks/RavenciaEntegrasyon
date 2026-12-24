import { beforeEach, describe, expect, it, vi } from 'vitest'

const reload = vi.hoisted(() => ({ reloadIfBuildReplaced: vi.fn(() => Promise.resolve(true)) }))
vi.mock('../../../shared/lazy-page', async importOriginal => ({ ...await importOriginal<typeof import('../../../shared/lazy-page')>(), reloadIfBuildReplaced: reload.reloadIfBuildReplaced }))

import { loadedFilter, tagLoadFailedToast, whenOpen } from './product-tags-lazy'

const settled = () => new Promise(resolve => setTimeout(resolve, 0))

// Review L-b: a popover whose code could not be loaded used to do nothing at all (the rejection was swallowed).
describe('opening a tag popover whose code is not loaded yet', () => {
  beforeEach(() => reload.reloadIfBuildReplaced.mockClear())

  it('tells the caller when the load fails, so the press is answered with a toast', async () => {
    const open = vi.fn()
    const failed = vi.fn()
    whenOpen('filter', open, failed, () => Promise.reject(new Error('Bağlantı kesildi')))
    await settled()
    expect(open).not.toHaveBeenCalled()
    expect(failed).toHaveBeenCalledTimes(1)
    expect(reload.reloadIfBuildReplaced).not.toHaveBeenCalled()
    expect(tagLoadFailedToast).toMatchObject({ kind: 'error', title: 'Etiketler Açılamadı' })
    expect(loadedFilter()).toBeNull()
  })

  it('reloads for the new build when a deploy replaced the code, as a screen does', async () => {
    const open = vi.fn()
    const failed = vi.fn()
    whenOpen('filter', open, failed, () => Promise.reject(new TypeError('Failed to fetch dynamically imported module: /assets/ProductTagFilterPop-abc.js')))
    await settled()
    expect(reload.reloadIfBuildReplaced).toHaveBeenCalledTimes(1)
    expect(open).not.toHaveBeenCalled()
    expect(failed).not.toHaveBeenCalled()
    // No reload possible (one was made a moment ago): the caller is told instead.
    reload.reloadIfBuildReplaced.mockResolvedValueOnce(false)
    whenOpen('filter', open, failed, () => Promise.reject(new TypeError('Failed to fetch dynamically imported module: /assets/ProductTagFilterPop-abc.js')))
    await settled()
    expect(failed).toHaveBeenCalledTimes(1)
  })

  it('opens after the code loaded', async () => {
    const open = vi.fn()
    const failed = vi.fn()
    whenOpen('filter', open, failed)
    await vi.waitFor(() => expect(open).toHaveBeenCalledTimes(1))
    expect(failed).not.toHaveBeenCalled()
    expect(loadedFilter()?.ProductTagFilterPop).toBeTypeOf('function')
    // Loaded: the next open is at once.
    whenOpen('filter', open, failed)
    expect(open).toHaveBeenCalledTimes(2)
  })
})
