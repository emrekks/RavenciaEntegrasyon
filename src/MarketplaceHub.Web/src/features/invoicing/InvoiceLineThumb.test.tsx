import { act } from 'react'
import { afterEach, describe, expect, it } from 'vitest'
import { cleanup, render } from '../../test/render'
import { InvoiceLineThumb } from './InvoiceWorkspaceParts'

afterEach(() => cleanup())

describe('InvoiceLineThumb (a small invoice-line photo)', () => {
  const trendyol = 'https://cdn.dsmcdn.com/ty1/product/media/images/a/b.jpg'
  it('asks Trendyol for its small copies, lazily, and falls back to the original, then the icon', () => {
    const { host } = render(<InvoiceLineThumb url={trendyol} frameWidth={40} height={60} />)
    const first = host.querySelector('img')!
    expect(first.getAttribute('src')).toBe('https://cdn.dsmcdn.com/mnresize/256/384/ty1/product/media/images/a/b.jpg')
    expect(first.getAttribute('srcset')).toContain('128w')
    expect(first.getAttribute('loading')).toBe('lazy')
    expect(first.getAttribute('decoding')).toBe('async')
    act(() => { first.dispatchEvent(new Event('error')) })
    expect(host.querySelector('img')!.getAttribute('src')).toBe(trendyol)
    expect(host.querySelector('img')!.hasAttribute('srcset')).toBe(false)
    act(() => { host.querySelector('img')!.dispatchEvent(new Event('error')) })
    expect(host.querySelector('img')).toBeNull()
  })
  it('asks for the 168 copy of an own photo', () => {
    const own = '/api/v1/files/product-media/0a1b2c3d-4e5f-6789-abcd-ef0123456789/content'
    const { host } = render(<InvoiceLineThumb url={own} frameWidth={48} />)
    expect(host.querySelector('img')!.getAttribute('src')).toBe(`${own}?w=168`)
  })
})
