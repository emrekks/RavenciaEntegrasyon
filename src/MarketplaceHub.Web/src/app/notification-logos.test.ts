import { expect, it } from 'vitest'
import { platformLogoSource } from '../shared/platform-logos'

const files = Object.keys(import.meta.glob('../../public/platforms/tile/*.webp', { query: '?url' })).map(path => path.split('/').pop())

// NotificationRow asks for these by name (srcSet): a marketplace added without them would show a broken logo in the bell.
it.each(['N11', 'PTTAVM', 'PAZARAMA', 'TRENDYOL', 'HEPSIBURADA', 'SHOPIFY'])('has the bell tile sizes of the %s logo', code => {
  const name = platformLogoSource(code)!.split('/').pop()!.replace('.webp', '')
  for (const size of [36, 45, 54, 72]) expect(files).toContain(`${name}-${size}.webp`)
})
