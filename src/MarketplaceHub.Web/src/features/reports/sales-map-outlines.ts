import { fetchBuildAsset } from '../../shared/api/client'
import type { MapRegion } from './sales-map-types'
import turkeyMapUrl from './turkey-map.json?url'
import worldMapUrl from './world-map.json?url'

export type MapScope = 'turkey' | 'world'
export type MapData = { viewBox: string; regions: MapRegion[] }

// The sales map outlines (generated, simplified; each file names its source and licence) are plain JSON files the build
// emits under /assets, read when the map is first shown, each scope on its own. As data rather than script chunks they stay
// out of the JavaScript bundle. Tests read the files directly (src/test/setup.ts).
async function read(url: string): Promise<MapData> {
  const response = await fetchBuildAsset(url)
  if (!response.ok) throw new Error(`Harita çizimi okunamadı: ${response.status}`)
  return await response.json() as MapData
}

export const mapOutlineLoaders: Record<MapScope, () => Promise<MapData>> = {
  turkey: () => read(turkeyMapUrl),
  world: () => read(worldMapUrl)
}
