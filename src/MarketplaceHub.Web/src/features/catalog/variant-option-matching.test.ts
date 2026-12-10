import { describe, expect, it } from 'vitest'
import {
  colourFirstOptions,
  displayVariantOptionEntries,
  displayVariantOptionEntriesFromSignature,
  formatColorOptionValue,
  joinVariantOptionLabels,
  matchingVariantOptionValues,
  mergeVariantOptionEntries,
  mergeVariantOptionValues,
  normalizeVariantOptionValue,
  parseVariantOptionSignature
} from './variant-option-matching'
import { variantOptionParts } from './variant-option-label'

describe('variant option matching', () => {
  it('joins displayed variant option labels with a hyphen separator', () => {
    expect(joinVariantOptionLabels(['Beden: M', 'Renk: Siyah'])).toBe('Beden: M - Renk: Siyah')
  })

  it('treats Turkish dotted and ASCII-uppercase I spellings as the same option value', () => {
    expect(normalizeVariantOptionValue('HAKI')).toBe(normalizeVariantOptionValue('Haki'))
    expect(normalizeVariantOptionValue('  Haki   ')).toBe(normalizeVariantOptionValue('Haki'))
  })

  it('formats color labels in Turkish title case', () => {
    expect(formatColorOptionValue('BORDO')).toBe('Bordo')
    expect(formatColorOptionValue('  AÇIK   MAVİ ')).toBe('Açık Mavi')
    expect(formatColorOptionValue('KIRMIZI-BEYAZ')).toBe('Kırmızı-Beyaz')
  })

  it('shows only bed and real color dimensions in the product variant table', () => {
    expect(displayVariantOptionEntries([
      { name: 'Beden', value: 'M' },
      { name: 'Renk', value: 'Siyah' },
      { name: 'Astar Durumu', value: 'Astarsız' },
      { name: 'Desen', value: 'Çiçekli' },
      { name: 'Menşei', value: 'TR' },
    ])).toEqual([
      { name: 'Renk', value: 'Siyah' },
      { name: 'Beden', value: 'M' },
    ])
  })

  it('parses middle-dot separated option signatures before hiding non-color and non-size features', () => {
    expect(displayVariantOptionEntries(parseVariantOptionSignature('Beden: M · Renk: Siyah · Astar Durumu: Astarsız'))).toEqual([
      { name: 'Renk', value: 'Siyah' },
      { name: 'Beden', value: 'M' },
    ])
  })

  it('parses bullet-separated option signatures before hiding category features', () => {
    expect(displayVariantOptionEntriesFromSignature('Beden: M • Renk: Siyah • Astar Durumu: Astarsız • Desen: Çiçekli')).toEqual([
      { name: 'Renk', value: 'Siyah' },
      { name: 'Beden', value: 'M' },
    ])
  })

  it('uses saved variant options when a signature is stale, while keeping only size and color', () => {
    expect(displayVariantOptionEntriesFromSignature(
      'Beden: M • Renk: Lacivert • Astar Durumu: Astarsız',
      { Beden: 'XL', Renk: 'İndigo', 'Astar Durumu': 'Astarsız' }
    )).toEqual([
      { name: 'Renk', value: 'İndigo' },
      { name: 'Beden', value: 'XL' },
    ])
  })

  it('prefers the real Renk axis and skips Web Color and duplicate color axes', () => {
    expect(displayVariantOptionEntries([
      { name: 'Web Color', value: 'Lacivert' },
      { name: 'Color', value: 'Blue' },
      { name: 'Renk', value: 'İndigo' },
      { name: 'Size', value: 'XL' },
      { name: 'Beden', value: '2XL' },
    ])).toEqual([
      { name: 'Renk', value: 'İndigo' },
      { name: 'Beden', value: '2XL' },
    ])
  })

  it('returns no display dimensions when a signature contains only category features', () => {
    expect(displayVariantOptionEntries([
      { name: 'Astar Durumu', value: 'Astarsız' },
      { name: 'Desen', value: 'Çiçekli' },
    ])).toEqual([])
  })

  it('matches imported uppercase Turkish variant values to catalog values when inferring selections', () => {
    const catalogColors = [
      { id: 'bordo', value: 'Bordo' },
      { id: 'gri', value: 'Gri' },
      { id: 'haki', value: 'Haki' },
      { id: 'kahverengi', value: 'Kahverengi' },
      { id: 'lacivert', value: 'Lacivert' },
      { id: 'mor', value: 'Mor' },
      { id: 'siyah', value: 'Siyah' },
    ]

    expect(matchingVariantOptionValues(catalogColors, ['BORDO', 'GRI', 'HAKI', 'KAHVERENGI', 'LACIVERT', 'MOR', 'SIYAH']))
      .toEqual(catalogColors)
  })

  it('keeps options missing from a partial variant signature', () => {
    expect(mergeVariantOptionEntries(
      [{ name: 'Renk', value: 'HAKI' }, { name: 'Beden', value: 'XL' }],
      [{ name: 'Beden', value: 'XL' }]
    )).toEqual([{ name: 'Renk', value: 'HAKI' }, { name: 'Beden', value: 'XL' }])
  })

  it('keeps persisted color values over stale signature values and Web Color', () => {
    expect(mergeVariantOptionEntries(
      [{ name: 'Renk', value: 'Indigo' }, { name: 'Beden', value: 'L' }],
      [{ name: 'Renk', value: 'Lacivert' }, { name: 'Web Color', value: 'Lacivert' }]
    )).toEqual([{ name: 'Renk', value: 'Indigo' }, { name: 'Beden', value: 'L' }])
  })

  it('keeps Web Color only when no real color option is available', () => {
    expect(mergeVariantOptionEntries(
      [],
      [{ name: 'Web Color', value: 'Indigo' }, { name: 'Beden', value: 'L' }]
    )).toEqual([{ name: 'Web Color', value: 'Indigo' }, { name: 'Beden', value: 'L' }])
  })

  it('merges category colors with variant-row colors while keeping one entry for normalized duplicates', () => {
    expect(mergeVariantOptionValues(
      [{ id: 'bordo-id', value: 'Bordo' }, { id: 'mor-id', value: 'Mor' }],
      [
        { id: 'gri', value: 'Gri' },
        { id: 'haki', value: 'HAKI' },
        { id: 'kahverengi', value: 'Kahverengi' },
        { id: 'lacivert', value: 'Lacivert' },
        { id: 'siyah', value: 'Siyah' },
        { id: 'gri-duplicate', value: 'GRI' },
      ]
    )).toEqual([
      { id: 'bordo-id', value: 'Bordo' },
      { id: 'mor-id', value: 'Mor' },
      { id: 'gri', value: 'Gri' },
      { id: 'haki', value: 'HAKI' },
      { id: 'kahverengi', value: 'Kahverengi' },
      { id: 'lacivert', value: 'Lacivert' },
      { id: 'siyah', value: 'Siyah' },
    ])
  })

  // Owner, 11 Nov 2026: a variant reads colour first, then size ("Bordo - 2XL"), whatever order its signature has.
  it('puts the colour before the size, then the other options in their own order', () => {
    expect(displayVariantOptionEntriesFromSignature('Beden:2XL_Renk:Bordo')).toEqual([{ name: 'Renk', value: 'Bordo' }, { name: 'Beden', value: '2XL' }])
    expect(colourFirstOptions([
      { name: 'Boy', value: 'Regular' },
      { name: 'Beden', value: 'L' },
      { name: 'Cinsiyet', value: 'Kadın' },
      { name: 'Color', value: 'Red' }
    ])).toEqual([
      { name: 'Color', value: 'Red' },
      { name: 'Beden', value: 'L' },
      { name: 'Boy', value: 'Regular' },
      { name: 'Cinsiyet', value: 'Kadın' }
    ])
    expect(variantOptionParts('Beden:2XL_Renk:Bordo').map(part => part.value)).toEqual(['2XL', 'Bordo'])
  })
})
