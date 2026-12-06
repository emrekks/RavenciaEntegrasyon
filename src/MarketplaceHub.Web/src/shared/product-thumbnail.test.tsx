import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { logoUrl, previewSrcSet, thumbnailImage, thumbnailSources, thumbnailSrcSet, thumbnailUrl } from './product-thumbnail'
import { RrImagePreview, RrThumb } from './ui/rr-components'

const own = '/api/v1/files/product-media/019a1b2c-3d4e-7f00-8a9b-0c1d2e3f4a5b/content'

describe('our own product photos', () => {
  it('ask the server for the small WebP copy, absolute or relative', () => {
    expect(thumbnailUrl(own)).toBe(`${own}?w=168`)
    expect(thumbnailUrl(own, 480)).toBe(`${own}?w=480`)
    expect(thumbnailUrl(`https://panel.ravencia.com${own}`)).toBe(`https://panel.ravencia.com${own}?w=168`)
  })

  it('leave the marketplaces\' public address, an address with a query and unknown shapes alone', () => {
    const publicUrl = own.replace('/files/', '/public/')
    expect(thumbnailUrl(publicUrl)).toBe(publicUrl)
    expect(thumbnailUrl(`${own}?w=480`)).toBe(`${own}?w=480`)
    expect(thumbnailUrl('/api/v1/files/product-media/1/content')).toBe('/api/v1/files/product-media/1/content')
    expect(thumbnailUrl('blob:https://panel.ravencia.com/abc')).toBe('blob:https://panel.ravencia.com/abc')
  })

  it('offer both copies to the browser, and the original for a sharp preview', () => {
    expect(thumbnailSrcSet(`${own}?w=168`)).toBe(`${own}?w=168 168w, ${own}?w=480 480w`)
    expect(thumbnailSrcSet('https://other.example.com/a.jpg')).toBeUndefined()
    expect(previewSrcSet(own)).toBe(`${own}?w=480 480w, ${own} 1200w`)
    expect(previewSrcSet('https://other.example.com/a.jpg')).toBeUndefined()
  })

  it('fall back to the original when the copy does not load', () => {
    expect(thumbnailSources(own)).toEqual([`${own}?w=168`, own])
  })
})

describe('Trendyol CDN copies', () => {
  const original = 'https://cdn.dsmcdn.com/ty1/product/media/images/a/b.jpg'
  const copy = (width: number) => `https://cdn.dsmcdn.com/mnresize/${width}/${width * 1.5}/ty1/product/media/images/a/b.jpg`
  it('rewrites the original once, 256 by default and 480 on request', () => {
    expect(thumbnailUrl(original)).toBe(copy(256))
    expect(thumbnailUrl(original, 480)).toBe(copy(480))
    expect(thumbnailUrl(copy(256))).toBe(copy(256))
    expect(thumbnailUrl('https://cdn.dsmcdn.com//ty1/a.jpg')).toBe('https://cdn.dsmcdn.com/mnresize/256/384/ty1/a.jpg')
  })
  it('leaves other hosts alone', () => {
    const other = 'https://productimages.hepsiburada.net/s/1/222-222/a.jpg'
    expect(thumbnailUrl(other)).toBe(other)
    expect(thumbnailSrcSet(other)).toBeUndefined()
    expect(thumbnailImage(other, 40)).toEqual({ src: other })
  })
  it('offers 128 and 256 up to a 128 px frame, and 480 too above it', () => {
    const small = `${copy(128)} 128w, ${copy(256)} 256w`
    expect(thumbnailSrcSet(original, 24)).toBe(small)
    expect(thumbnailSrcSet(original, 74)).toBe(small)
    expect(thumbnailSrcSet(original, 128)).toBe(small)
    expect(thumbnailSrcSet(original, 200)).toBe(`${small}, ${copy(480)} 480w`)
  })
  it('derives the same set from a copy, never a copy of a copy', () => {
    expect(thumbnailSrcSet(copy(256), 40)).toBe(thumbnailSrcSet(original, 40))
    expect(previewSrcSet(copy(256))).toBeUndefined()
    expect(previewSrcSet(original)).toBe(`${copy(480)} 480w, ${original} 1200w`)
  })
  it('serves a small logo as the 256 px wide copy once, and leaves other hosts and copies alone', () => {
    const logo = 'https://cdn.dsmcdn.com/seller-center/oms/nexus/cargo-provider/4.png'
    expect(logoUrl(logo)).toBe('https://cdn.dsmcdn.com/mnresize/256/256/seller-center/oms/nexus/cargo-provider/4.png')
    expect(logoUrl(logoUrl(logo))).toBe(logoUrl(logo))
    expect(logoUrl('https://www.hepsijet.com/images/hepsijet.svg')).toBe('https://www.hepsijet.com/images/hepsijet.svg')
  })
  it('gives a plain img its src, srcset and sizes', () => {
    expect(thumbnailImage(original, 40)).toEqual({ src: copy(256), srcSet: `${copy(128)} 128w, ${copy(256)} 256w`, sizes: '40px' })
  })
})

describe('product frames', () => {
  let host: HTMLDivElement
  let root: Root
  beforeEach(() => { host = document.createElement('div'); document.body.append(host); root = createRoot(host) })
  afterEach(() => { act(() => root.unmount()); host.remove(); document.body.innerHTML = '' })

  it('load the first rows at once and first, with their size and both copies', () => {
    act(() => root.render(<RrThumb src={own} alt="Bluz" priority />))
    const image = host.querySelector('img')!
    expect(image.getAttribute('src')).toBe(`${own}?w=168`)
    expect(image.getAttribute('srcset')).toBe(`${own}?w=168 168w, ${own}?w=480 480w`)
    expect(image.getAttribute('sizes')).toBe('(max-width: 760px) 92px, 76px')
    expect(image.getAttribute('loading')).toBe('eager')
    expect(image.getAttribute('fetchpriority')).toBe('high')
    expect([image.getAttribute('width'), image.getAttribute('height')]).toEqual(['56', '84'])
  })

  it('leave the other rows lazy, and a Trendyol photo gets its 128 and 256 px copies for the frame width', () => {
    act(() => root.render(<RrThumb src="https://cdn.dsmcdn.com/ty1/a.jpg" alt="Bluz" />))
    const image = host.querySelector('img')!
    expect(image.getAttribute('loading')).toBe('lazy')
    expect(image.hasAttribute('fetchpriority')).toBe(false)
    expect(image.getAttribute('srcset')).toBe('https://cdn.dsmcdn.com/mnresize/128/192/ty1/a.jpg 128w, https://cdn.dsmcdn.com/mnresize/256/384/ty1/a.jpg 256w')
    expect(image.getAttribute('sizes')).toBe('(max-width: 760px) 92px, 56px')
    expect(image.getAttribute('src')).toBe('https://cdn.dsmcdn.com/mnresize/256/384/ty1/a.jpg')
  })

  it('says its own frame width in sizes and falls back plainly without looping', () => {
    act(() => root.render(<RrThumb src="https://cdn.dsmcdn.com/ty1/a.jpg" frame={24} alt="Renk" />))
    expect(host.querySelector('img')!.getAttribute('sizes')).toBe('24px')
    expect([host.querySelector('img')!.getAttribute('width'), host.querySelector('img')!.getAttribute('height')]).toEqual(['24', '36'])
    act(() => { host.querySelector('img')!.dispatchEvent(new Event('error')) })
    expect(host.querySelector('img')!.getAttribute('src')).toBe('https://cdn.dsmcdn.com/ty1/a.jpg')
    expect(host.querySelector('img')!.hasAttribute('srcset')).toBe(false)
    act(() => { host.querySelector('img')!.dispatchEvent(new Event('error')) })
    expect(host.querySelector('img')).toBeNull()
  })

  it('open our photo large as the 480 px copy, the original for dense screens', () => {
    act(() => root.render(<RrImagePreview title="Bluz" sources={[own]} onClose={() => {}} />))
    const image = document.querySelector<HTMLImageElement>('.rr-img-preview img')!
    expect(image.getAttribute('src')).toBe(`${own}?w=480`)
    expect(image.getAttribute('srcset')).toBe(`${own}?w=480 480w, ${own} 1200w`)
  })

  it('shows a loading frame until the photo is painted, then the loaded frame', () => {
    const cdn = 'https://cdn.dsmcdn.com/ty1998/prod/QC_PREP/1_org_zoom.jpg'
    act(() => root.render(null))
    act(() => root.render(<RrImagePreview title="Bluz" sources={[cdn]} onClose={() => {}} />))
    const frame = () => document.querySelector<HTMLElement>('.rr-img-preview')!
    expect(frame().dataset.state).toBe('loading')
    const image = frame().querySelector('img')!
    Object.defineProperty(image, 'naturalWidth', { value: 1200, configurable: true })
    act(() => { image.dispatchEvent(new Event('load')) })
    expect(frame().dataset.state).toBe('loaded')
  })

  it('tries the small copy when the photo fails and says so when nothing loads, never leaving a dark empty box', () => {
    const cdn = 'https://cdn.dsmcdn.com/ty1998/prod/QC_PREP/1_org_zoom.jpg'
    act(() => root.render(null))
    act(() => root.render(<RrImagePreview title="Bluz" sources={[cdn]} onClose={() => {}} />))
    expect(document.querySelector('.rr-img-preview img')!.getAttribute('src')).toContain('/mnresize/480/720/')
    expect(document.querySelector('.rr-img-preview img')!.getAttribute('srcset')).toBe(`https://cdn.dsmcdn.com/mnresize/480/720/ty1998/prod/QC_PREP/1_org_zoom.jpg 480w, ${cdn} 1200w`)
    act(() => { document.querySelector('.rr-img-preview img')!.dispatchEvent(new Event('error')) })
    expect(document.querySelector('.rr-img-preview img')!.getAttribute('src')).toContain('/mnresize/256/384/')
    act(() => { document.querySelector('.rr-img-preview img')!.dispatchEvent(new Event('error')) })
    expect(document.querySelector('.rr-img-preview img')).toBeNull()
    expect(document.querySelector('.rr-img-preview')!.getAttribute('data-state')).toBe('failed')
    expect(document.querySelector('.rr-img-fail')?.textContent).toBe('Görsel yüklenemedi')
  })

  it('treats a photo that loads with no size as failed', () => {
    const cdn = 'https://cdn.dsmcdn.com/ty1998/prod/QC_PREP/1_org_zoom.jpg'
    act(() => root.render(null))
    act(() => root.render(<RrImagePreview title="Bluz" sources={[cdn]} onClose={() => {}} />))
    const image = document.querySelector('.rr-img-preview img')!
    Object.defineProperty(image, 'naturalWidth', { value: 0, configurable: true })
    act(() => { image.dispatchEvent(new Event('load')) })
    expect(document.querySelector('.rr-img-preview img')!.getAttribute('src')).toContain('/mnresize/')
  })
})
