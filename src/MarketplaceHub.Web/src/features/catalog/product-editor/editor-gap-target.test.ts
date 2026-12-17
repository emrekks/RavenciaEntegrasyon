import { afterEach, describe, expect, it } from 'vitest'
import { editorGapElement, gapElementStep, productGapHref, showGapField } from './editor-gap-target'

const form = (html: string) => { document.body.innerHTML = `<form id="product-creation-form">${html}</form>` }
afterEach(() => { document.body.innerHTML = '' })

describe('where a publish gap is fixed in the editor', () => {
  it('finds the field and the step of the pane that holds it', () => {
    form(`<div data-editor-step="1"><div class="product-media-card"><button id="clear">Tümünü Temizle</button><button class="media-add-tile" id="add">Görsel Ekle</button></div></div>
      <div data-editor-step="2"><article data-attribute-id="mat"><button>Değer Seçin</button></article></div>
      <div data-editor-step="3"><article data-attribute-id="renk"><button>Renk</button></article>
        <div class="variant-table-row"><input class="barcode-value" value="869"><button class="variant-media-button has-media"></button></div>
        <div class="variant-table-row"><input class="barcode-value" id="empty" value=" "><button class="variant-media-button" id="picture"></button></div></div>`)
    expect(gapElementStep('attribute:mat')).toBe(2)
    expect(gapElementStep('attribute:renk')).toBe(3)
    expect(editorGapElement('images')?.id).toBe('add')
    expect([editorGapElement('barcode')?.id, gapElementStep('barcode')]).toEqual(['empty', 3])
    expect(editorGapElement('variantImages')?.id).toBe('picture')
    showGapField('attribute:renk')
    expect(document.activeElement?.textContent).toBe('Renk')
  })

  it("takes the card's own barcode when no row misses one, and a step for a field not on the page yet", () => {
    form('<div data-editor-step="1"><section class="product-basics-card"><input class="barcode-value" id="own"></section></div>')
    expect(editorGapElement('barcode')?.id).toBe('own')
    expect([gapElementStep('attribute:mat'), gapElementStep('variants'), gapElementStep('desi')]).toEqual([2, 3, 1])
    expect(editorGapElement('constructor')).toBeNull()
  })

  it('links to the field on the product page', () => {
    expect(productGapHref('p1', 'attribute:mat')).toBe('/products/p1?alan=attribute%3Amat')
  })
})
