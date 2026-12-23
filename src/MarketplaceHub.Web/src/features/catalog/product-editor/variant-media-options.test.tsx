import { act } from 'react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { cleanup, click, render } from '../../../test/render'
import { sizeChartKey } from './size-chart-order'
import { MediaOptionThumb, toggleVariantMediaRef, variantMediaHint, withoutChartOnly, type ProductMediaOption } from './variant-media-options'

afterEach(() => cleanup())

const picture = (name: string) => `https://cdn.dsmcdn.com/mz051byc/${name}.jpg`
const chart = picture('beden-tablosu')
const chartKey = sizeChartKey(chart)
const options: ProductMediaOption[] = ['siyah-1', 'siyah-2', 'siyah-3'].map((name, index) => ({ value: `url|${picture(name)}`, url: picture(name), label: `Görsel 0${index + 1}` }))
  .concat({ value: `url|${chart}`, url: chart, label: 'Görsel 04' })
const [one, two, three, chartRef] = options.map(option => option.value)

describe('the size chart tile of Varyant Görsellerini Seç (MZ051BYC Siyah)', () => {
  it('is ticked and locked with "Otomatik eklenir (sonda)", and a click does nothing', () => {
    const onClick = vi.fn()
    const { host } = render(<MediaOptionThumb option={options[3]} selected={false} automatic onClick={onClick} />)
    const tile = host.querySelector<HTMLButtonElement>('.variant-media-option')!
    expect(tile.classList.contains('selected')).toBe(true)
    expect(tile.classList.contains('is-automatic')).toBe(true)
    expect(tile.getAttribute('aria-pressed')).toBe('true')
    expect(tile.getAttribute('aria-disabled')).toBe('true')
    expect(tile.querySelector('.variant-media-option-note')?.textContent).toBe('Otomatik')
    expect(tile.querySelector('.variant-media-option-note')?.getAttribute('title')).toBe('Otomatik eklenir (sonda)')
    expect(tile.querySelector('.variant-media-option-label')?.textContent).toBe('Beden Tablosu')
    expect(tile.title).toContain('otomatik')
    expect(tile.querySelector('i .ui-icon')).not.toBeNull()
    click(tile)
    expect(onClick).not.toHaveBeenCalled()
  })

  it('leaves an ordinary tile a choice', () => {
    const onClick = vi.fn()
    const { host } = render(<MediaOptionThumb option={options[0]} selected={false} onClick={onClick} />)
    const tile = host.querySelector<HTMLButtonElement>('.variant-media-option')!
    expect(tile.getAttribute('aria-pressed')).toBe('false')
    expect(tile.hasAttribute('aria-disabled')).toBe(false)
    expect(tile.querySelector('.variant-media-option-note')).toBeNull()
    click(tile)
    expect(onClick).toHaveBeenCalledOnce()
  })

  it('never toggles the chart, keeps the strip order, and an assignment left with the chart alone is none', () => {
    expect(toggleVariantMediaRef(options, [one, three], chartRef, chartKey)).toEqual([one, three])
    expect(toggleVariantMediaRef(options, [three], one, chartKey)).toEqual([one, three])
    expect(toggleVariantMediaRef(options, [one, chartRef], one, chartKey)).toEqual([])
    expect(toggleVariantMediaRef(options, [one, chartRef], two, chartKey)).toEqual([one, two, chartRef])
    expect(withoutChartOnly([chartRef], chartKey)).toEqual([])
    expect(withoutChartOnly([one, chartRef], chartKey)).toEqual([one, chartRef])
  })

  it('says the row icon count as "N görsel + beden tablosu", the count with the chart', () => {
    expect(variantMediaHint({ refs: [one, two, three, chartRef], assigned: true }, chartKey))
      .toEqual({ count: 4, hint: 'Bu varyanta atanan 3 görsel + beden tablosu ile gider (beden tablosu sonda, otomatik)' })
    expect(variantMediaHint({ refs: [one, two, three, chartRef], assigned: false }, chartKey).hint)
      .toBe('Atama yok: kartın galerisinden 3 görsel + beden tablosu ile gider (diğer renklere atananlar hariç; beden tablosu sonda, otomatik)')
    expect(variantMediaHint({ refs: [one, two], assigned: false }, null))
      .toEqual({ count: 2, hint: 'Atama yok: kartın galerisinden 2 görsel ile gider (diğer renklere atananlar hariç)' })
    expect(variantMediaHint({ refs: [], assigned: false }, chartKey)).toEqual({ count: 0, hint: 'Atama yok, gidecek görsel yok' })
  })
  it('an unassigned row of a gallery shared by several colours shows 0 with a plain hint; assigned and one-colour rows are unchanged', () => {
    expect(variantMediaHint({ refs: [one, two, three], assigned: false }, null, { trimmed: false }))
      .toEqual({ count: 0, hint: 'Bu varyanta görsel atanmadı: görselsiz sayılır (galerideki 3 görsel ortak), görsel isteyen gönderimler atamanızı bekler. Renge göre ayırmak için Seçeneklere Görsel Ata.' })
    expect(variantMediaHint({ refs: [one, two, three, chartRef], assigned: false }, chartKey, { trimmed: false }))
      .toEqual({ count: 0, hint: 'Bu varyanta görsel atanmadı: görselsiz sayılır (galerideki 3 görsel ortak; beden tablosu sonda, otomatik), görsel isteyen gönderimler atamanızı bekler. Renge göre ayırmak için Seçeneklere Görsel Ata.' })
    expect(variantMediaHint({ refs: [one], assigned: false }, null, { trimmed: false }).hint)
      .toBe('Bu varyanta görsel atanmadı: görselsiz sayılır (galerideki görsel ortak), görsel isteyen gönderimler atamanızı bekler. Renge göre ayırmak için Seçeneklere Görsel Ata.')
    expect(variantMediaHint({ refs: [one, two], assigned: true }, null, { trimmed: false }).count).toBe(2)
    expect(variantMediaHint({ refs: [one, two], assigned: false }, null).count).toBe(2)
    expect(variantMediaHint({ refs: [], assigned: false }, chartKey, { trimmed: false })).toEqual({ count: 0, hint: 'Atama yok, gidecek görsel yok' })
  })
  it('names what is left when some pictures of the shared gallery are assigned to other colours, and when none is left', () => {
    expect(variantMediaHint({ refs: [one, two], assigned: false }, null, { trimmed: true }))
      .toEqual({ count: 0, hint: 'Bu varyanta görsel atanmadı: görselsiz sayılır (başka renge atanmamış 2 görsel var), görsel isteyen gönderimler atamanızı bekler. Renge göre ayırmak için Seçeneklere Görsel Ata.' })
    expect(variantMediaHint({ refs: [one, chartRef], assigned: false }, chartKey, { trimmed: true }).hint)
      .toBe('Bu varyanta görsel atanmadı: görselsiz sayılır (başka renge atanmamış 1 görsel var; beden tablosu sonda, otomatik), görsel isteyen gönderimler atamanızı bekler. Renge göre ayırmak için Seçeneklere Görsel Ata.')
    expect(variantMediaHint({ refs: [], assigned: false }, null, { trimmed: true }))
      .toEqual({ count: 0, hint: 'Bu varyanta görsel atanmadı: görselsiz kalır, galeridekilerin hepsi başka renklere atanmış; görsel isteyen gönderimler atamanızı bekler. Renge göre ayırmak için Seçeneklere Görsel Ata.' })
    expect(variantMediaHint({ refs: [chartRef], assigned: false }, chartKey, { trimmed: true }).hint)
      .toBe('Bu varyanta görsel atanmadı: görselsiz kalır, galeridekilerin hepsi başka renklere atanmış (yalnız beden tablosu var); görsel isteyen gönderimler atamanızı bekler. Renge göre ayırmak için Seçeneklere Görsel Ata.')
  })
})

describe('the picture a tile loads (Seçeneklere Görsel Ata was slow: it loaded 33 originals)', () => {
  const own = '/api/v1/files/product-media/0a1b2c3d-4e5f-6789-abcd-ef0123456789/content'
  const tile = (option: ProductMediaOption) => render(<MediaOptionThumb option={option} selected={false} onClick={() => {}} />).host.querySelector('img')!

  it('asks for the small copies of an own photo: 168 w by default, the 480 one on a dense screen, lazily and off the main thread', () => {
    const image = tile({ value: `url|${own}`, url: own, label: 'Görsel 01' })
    expect(image.getAttribute('src')).toBe(`${own}?w=168`)
    expect(image.getAttribute('srcset')).toBe(`${own}?w=168 168w, ${own}?w=480 480w`)
    expect(image.getAttribute('sizes')).toBe('(max-width: 760px) 148px, 117px')
    expect(image.getAttribute('loading')).toBe('lazy')
    expect(image.getAttribute('decoding')).toBe('async')
  })

  it("asks Trendyol's CDN for its resized copies, with the 480 one for these wide frames", () => {
    const image = tile({ value: `url|${picture('siyah-1')}`, url: picture('siyah-1'), label: 'Görsel 01' })
    expect(image.getAttribute('src')).toBe('https://cdn.dsmcdn.com/mnresize/256/384/mz051byc/siyah-1.jpg')
    expect(image.getAttribute('srcset')).toBe('https://cdn.dsmcdn.com/mnresize/128/192/mz051byc/siyah-1.jpg 128w, https://cdn.dsmcdn.com/mnresize/256/384/mz051byc/siyah-1.jpg 256w, https://cdn.dsmcdn.com/mnresize/480/720/mz051byc/siyah-1.jpg 480w')
  })

  it('falls back to the original when the small copy fails, then to the icon; an address it cannot shrink loads as it is', () => {
    const { host } = render(<MediaOptionThumb option={{ value: `url|${own}`, url: own, label: 'Görsel 01' }} selected={false} onClick={() => {}} />)
    act(() => { host.querySelector('img')!.dispatchEvent(new Event('error')) })
    const original = host.querySelector('img')!
    expect(original.getAttribute('src')).toBe(own)
    expect(original.hasAttribute('srcset')).toBe(false)
    act(() => { original.dispatchEvent(new Event('error')) })
    expect(host.querySelector('img')).toBeNull()
    expect(host.querySelector('.variant-media-icon')).not.toBeNull()
    expect(tile({ value: 'url|https://img.example.com/a.jpg', url: 'https://img.example.com/a.jpg', label: 'Görsel 02' }).getAttribute('src')).toBe('https://img.example.com/a.jpg')
  })

  it('keeps the object URL of a picked file', () => {
    const create = vi.fn(() => 'blob:picked'); const revoke = vi.fn()
    Object.assign(URL, { createObjectURL: create, revokeObjectURL: revoke })
    const image = tile({ value: 'file|a', file: new File(['x'], 'a.jpg'), label: 'Görsel 03' })
    expect(image.getAttribute('src')).toBe('blob:picked')
    expect(image.hasAttribute('srcset')).toBe(false)
  })
})
