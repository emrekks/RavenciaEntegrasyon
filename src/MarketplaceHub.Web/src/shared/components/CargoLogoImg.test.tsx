import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { CargoLogoImg, CargoProviderIcon, cargoCarrier } from './CargoProviderIcon'

const original = 'https://cdn.dsmcdn.com/seller-center/oms/nexus/cargo-provider/4.png'
const small = 'https://cdn.dsmcdn.com/mnresize/256/256/seller-center/oms/nexus/cargo-provider/4.png'

describe('carrier logos', () => {
  let host: HTMLDivElement
  let root: Root
  beforeEach(() => { host = document.createElement('div'); document.body.append(host); root = createRoot(host) })
  afterEach(() => { act(() => root.unmount()); host.remove() })

  it('ask the CDN for the small copy and fall back to the original once', () => {
    act(() => root.render(<CargoLogoImg className="rr-cargo-img" url={original} alt="Yurtiçi Kargo" />))
    const image = host.querySelector('img')!
    expect(image.getAttribute('src')).toBe(small)
    expect(image.getAttribute('loading')).toBe('lazy')
    act(() => { image.dispatchEvent(new Event('error')) })
    expect(host.querySelector('img')!.getAttribute('src')).toBe(original)
    act(() => { host.querySelector('img')!.dispatchEvent(new Event('error')) })
    expect(host.querySelector('img')!.getAttribute('src')).toBe(original)
  })

  it('serve the provider icon and leave a non-CDN logo as it is', () => {
    act(() => root.render(<CargoProviderIcon value="YKMP" />))
    expect(host.querySelector('img')!.getAttribute('src')).toBe(small)
    act(() => root.render(<CargoLogoImg url="https://www.hepsijet.com/images/hepsijet.svg" />))
    expect(host.querySelector('img')!.getAttribute('src')).toBe('https://www.hepsijet.com/images/hepsijet.svg')
    expect(cargoCarrier('YKMP')?.iconUrl).toBe(original)
  })
})
