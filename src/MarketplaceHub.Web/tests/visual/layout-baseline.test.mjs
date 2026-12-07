import { describe, expect, it } from 'vitest'
import { compareWithBaseline, findingKey, nextBaseline } from './layout-baseline.mjs'

const finding = (over = {}) => ({ screen: 'invoices', width: 1085, theme: 'dark', rule: 'K2', el: 'button.summary "2 adet"', msg: 'kutusundan 2.1 px taşıyor', ...over })

describe('layout baseline', () => {
  it('keys a finding by its element, not by the measured pixels', () => {
    expect(findingKey(finding())).toBe(findingKey(finding({ msg: 'kutusundan 1.5 px taşıyor' })))
    expect(findingKey(finding())).not.toBe(findingKey(finding({ theme: 'light' })))
  })

  it('keys a finding without an element by its message without pixel values', () => {
    const a = finding({ el: null, rule: 'K15', msg: 'price modal w: 0-acik durumunda 732.6, düzenlemede 814.0 (fark 81.4 px)' })
    const b = finding({ el: null, rule: 'K15', msg: 'price modal w: 0-acik durumunda 733.1, düzenlemede 814.0 (fark 80.9 px)' })
    expect(findingKey(a)).toBe(findingKey(b))
    expect(findingKey(finding({ el: null, rule: 'K11', msg: 'kart 1 Sorun: kesiliyor' }))).not.toBe(findingKey(finding({ el: null, rule: 'K11', msg: 'kart 2 Sorun: kesiliyor' })))
  })

  it('fails only on findings missing from the baseline and lists the fixed ones', () => {
    const known = finding()
    const fresh = finding({ screen: 'orders' })
    const fixed = findingKey(finding({ screen: 'returns' }))
    const result = compareWithBaseline([known, fresh], [findingKey(known), fixed])
    expect(result.fresh).toEqual([fresh])
    expect(result.known).toEqual([known])
    expect(result.gone).toEqual([fixed])
  })

  it('only shrinks: a new finding never enters an existing baseline', () => {
    const known = finding()
    const fresh = finding({ screen: 'orders' })
    expect(nextBaseline([known, fresh], [findingKey(known), findingKey(finding({ screen: 'returns' }))])).toEqual([findingKey(known)])
    expect(nextBaseline([known, fresh], null)).toEqual([findingKey(known), findingKey(fresh)].sort())
  })
})
