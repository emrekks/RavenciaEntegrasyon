import { afterEach, describe, expect, it, vi } from 'vitest'
import turkey from './turkey-map.json'
import world from './world-map.json'

// The real loader (src/test/setup.ts gives the other tests the files directly): one fetch per scope, the file as it is.
const { mapOutlineLoaders } = await vi.importActual<typeof import('./sales-map-outlines')>('./sales-map-outlines')

afterEach(() => vi.unstubAllGlobals())

describe('the sales map outlines', () => {
  it('reads each scope from its own build asset without the session', async () => {
    const fetch = vi.fn(async (url: string, _init?: RequestInit) => new Response(JSON.stringify(url.includes('world') ? world : turkey)))
    vi.stubGlobal('fetch', fetch)
    const map = await mapOutlineLoaders.world()
    expect(map.viewBox).toBe('0 0 1010 666')
    expect(map.regions.find(region => region.code === 'SA')?.name).toBe('Saudi Arabia')
    expect((await mapOutlineLoaders.turkey()).regions).toHaveLength(82)
    expect(fetch).toHaveBeenCalledTimes(2)
    expect(fetch.mock.calls[0][0]).toMatch(/world-map\.json/)
    expect(fetch.mock.calls[0][1]).toMatchObject({ credentials: 'omit' })
  })

  it('fails when the file is not served, so the map says it could not load', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response('', { status: 404 })))
    await expect(mapOutlineLoaders.turkey()).rejects.toThrow(/404/)
  })
})
