import { describe, expect, it } from 'vitest'
import { EMPTY_EDITOR_FORM } from './editor-form'
import { REQUIRED_EDITOR_FIELDS, requiredEditorFieldLabels } from './required-fields'
import { customChannelIssues, emptyRequiredAttributesHint, requiredFieldsOutcome, validateEditor, type EditorSaveValidationInput } from './validate-editor'
import type { VariantDraft } from './editor-types'

// node:fs without @types/node, the way dashboard-sade-css.test.ts reads files; the URL is built from a variable so the
// bundler does not turn it into an asset address.
const fs = (globalThis as unknown as { process: { getBuiltinModule(name: string): unknown } }).process.getBuiltinModule('node:fs') as { readFileSync(path: URL, encoding: 'utf8'): string }
const testFileUrl = import.meta.url

// The server's list of the editor's required fields (ProductRequiredFields.Fields), read from its source so the two
// cannot drift apart: the field names come from its constants, the labels from the Fields table. KDV Oranı (vatRate) is
// not one of the eleven editor fields (the editor checks it apart) and is left out.
function serverRequiredFields() {
  const source = fs.readFileSync(new URL('../../../../../MarketplaceHub.Application/ProductRequiredFields.cs', testFileUrl), 'utf8')
  const constants = new Map([...source.matchAll(/public const string (\w+) = "([^"]+)";/g)].map(match => [match[1], match[2]]))
  const table = /Fields =\s*\[([\s\S]*?)\];/.exec(source)?.[1] ?? ''
  return [...table.matchAll(/\((\w+), "([^"]+)"\)/g)]
    .map(match => ({ field: constants.get(match[1]) ?? `?${match[1]}`, label: match[2] }))
    .filter(item => item.field !== 'vatRate')
}

const complete = { ...EMPTY_EDITOR_FORM, title: 'Elbise', brandId: 'b1', categoryId: 'c1', modelCode: 'M1', baseSku: 'S1', barcode: 'B1', listPrice: '100', salePrice: '90', vatRate: '20' }
const row = (extra: Partial<VariantDraft> = {
  }): VariantDraft => (
  { key: 'r1', optionSignature: 'Tek Ürün', options: {}, attributeValueIds: {}, sku: 'S1', barcode: 'B1', stock: 0, salePrice: 90, listPrice: 100, costPrice: null, mediaRefs: [], ...extra }
)
const saveInput = (extra: Partial<EditorSaveValidationInput> = {}): EditorSaveValidationInput => ({
  form: { ...complete, description: '<p>Açıklama</p>' }, automaticBarcodes: false, hasVariants: false, rows: [row()], editing: false, initialDesi: 1, cardPriceIssue: null, variantAttributeIds: [], requirements: [],
  colorOptionRequirement: undefined,
  webColorRequirement: undefined,
  webColor: { autoEnabled: true, manualValueId: '' },
  attributeSelections: {},
  attributeTextValues: {},
  mediaUrls: [],
  mediaFileCount: 0,
  copySourceVariants: null,
  selectedChannels: [],
  ...extra
})

describe('the required fields', () => {
  it('names an empty required attribute instead of stopping when the save does not require it', () => {
    const input = saveInput({ attributeSelections: {}, attributeTextValues: {}, requirements: [{ attributeId: 'a-mensei', isRequired: true, role: 'ATTRIBUTE', allowsCustomValue: false, displayOrder: 1, isWebColor: false,
      attribute: { id: 'a-mensei', code: 'MENSEI', name: 'Menşei', dataType: 'SINGLE_SELECT', values: [] } }] as never })
    const issues = (requireAttributes?: boolean) => validateEditor(input, { kind: 'save', requireCompleteCatalog: true, requirePublicationReadiness: false, requireAttributes }).issues
    expect(issues()).toContain('Menşei zorunludur.')
    expect(issues(true)).toContain('Menşei zorunludur.')
    expect(issues(false)).not.toContain('Menşei zorunludur.')
    expect(emptyRequiredAttributesHint(input)).toBe('Menşei zorunlu ve boş. Mağazanın varsayılanı yoksa bu alanı isteyen gönderim, doldurulana kadar gitmez.')
    expect(emptyRequiredAttributesHint({ ...input, attributeTextValues: { 'a-mensei': 'TR' } })).toBeUndefined()
  })

  it('are the server’s eleven, in its order and with its labels', () => {
    const server = serverRequiredFields()
    expect(server).toHaveLength(11)
    expect(REQUIRED_EDITOR_FIELDS.map(field => ({ field, label: requiredEditorFieldLabels[field] }))).toEqual(server)
  })

  it('count a price of 0 as missing: prices must be above 0', () => {
    expect(validateEditor({ form: complete, automaticBarcodes: false, hasVariants: false }, { kind: 'live' }).missingRequired).toEqual([])
    expect(validateEditor({ form: { ...complete, listPrice: '0', salePrice: '0,00' }, automaticBarcodes: false, hasVariants: false }, { kind: 'live' }).missingRequired).toEqual(['listPrice', 'salePrice'])
    expect(validateEditor(
      { form: { ...EMPTY_EDITOR_FORM, warrantyMonths: '', desi: '' }, automaticBarcodes: false, hasVariants: false },
      { kind: 'live' }
    ).missingRequired).toEqual([
      ...REQUIRED_EDITOR_FIELDS.filter(field => field !== 'deliveryDays')
    ])
  })

  it('let a draft be incomplete, keep a new card or a draft as a draft on Kaydet, and stop an active card’s save', () => {
    const missing = validateEditor({ form: { ...complete, brandId: '' }, automaticBarcodes: false, hasVariants: false }, { kind: 'live' }).missingRequired
    expect(missing).toEqual(['brandId'])
    expect(requiredFieldsOutcome(missing, { explicitDraft: true, plainSave: false, draftAllowed: true })).toEqual({ missing: [], autoDraft: false, stop: false })
    expect(requiredFieldsOutcome(missing, { explicitDraft: false, plainSave: true, draftAllowed: true })).toEqual({ missing: ['brandId'], autoDraft: true, stop: false })
    // A card on sale (no draft allowed) and publishing (not a plain save) stop.
    expect(requiredFieldsOutcome(missing, { explicitDraft: false, plainSave: true, draftAllowed: false })).toEqual({ missing: ['brandId'], autoDraft: false, stop: true })
    expect(requiredFieldsOutcome(missing, { explicitDraft: false, plainSave: false, draftAllowed: true })).toEqual({ missing: ['brandId'], autoDraft: false, stop: true })
    expect(requiredFieldsOutcome([], { explicitDraft: false, plainSave: false, draftAllowed: false }).stop).toBe(false)
  })
})

describe('validateEditor', () => {
  it('names an invalid VAT apart from the eleven', () => {
    expect(validateEditor({ form: { ...complete, vatRate: '' }, automaticBarcodes: false, hasVariants: false }, { kind: 'live' }).vatRateIssue).toBeTruthy()
    expect(validateEditor({ form: complete, automaticBarcodes: false, hasVariants: false }, { kind: 'live' }).vatRateIssue).toBeUndefined()
  })

  it('passes a complete card and refuses a variant price of 0 or a list price below the sale price', () => {
    expect(validateEditor(saveInput(), { kind: 'save', requireCompleteCatalog: true, requirePublicationReadiness: true }).issues).toEqual([])
    expect(validateEditor(saveInput({ rows: [row({ salePrice: 0, listPrice: 0 })] }), { kind: 'save', requireCompleteCatalog: true, requirePublicationReadiness: true }).issues).toEqual(['Her varyantta liste ve satış fiyatı 0\'dan büyük olmalı.'])
    expect(validateEditor(saveInput({ rows: [row({ salePrice: 120 })] }), { kind: 'save', requireCompleteCatalog: false, requirePublicationReadiness: false }).issues).toEqual(['Her varyantta liste fiyatı satış fiyatından küçük olamaz.'])
  })

  it('asks for the description only when the catalog must be complete', () => {
    const input = saveInput({ form: { ...complete, description: '' } })
    expect(validateEditor(input, { kind: 'save', requireCompleteCatalog: true, requirePublicationReadiness: false }).issues).toEqual(['Açıklama zorunludur.'])
    expect(validateEditor(input, { kind: 'save', requireCompleteCatalog: false, requirePublicationReadiness: false }).issues).toEqual([])
  })

  it('checks a picked marketplace’s price before publishing', () => {
    const input = saveInput({ mediaUrls: ['https://cdn.example.com/a.jpg'], selectedChannels: [{ id: 'ty', name: 'Trendyol Mağaza', platformCode: 'TRENDYOL', draft: { listPrice: '80', salePrice: '90' } }] })
    expect(validateEditor(input, { kind: 'save', requireCompleteCatalog: true, requirePublicationReadiness: true }).issues).toEqual(['Trendyol Mağaza için liste fiyatı satış fiyatından küçük olamaz; satış fiyatı sıfırdan büyük olmalıdır.'])
    expect(validateEditor(input, { kind: 'save', requireCompleteCatalog: true, requirePublicationReadiness: false }).issues).toEqual([])
  })

  // L41-4, VLY-2: Trendyol's name length and Web Color stopped a publish to other marketplaces, and a card created with none.
  it('checks the name length and Web Color only for a marketplace that asks for them', () => {
    const webColorRequirement = { attributeId: 'wc', isRequired: false, attribute: { id: 'wc', name: 'Web Color', values: [{ id: 'w1', value: 'Bej', isActive: true }] } } as never
    const issues = (codes: string[], extra: Partial<EditorSaveValidationInput> = {}) => validateEditor(saveInput({ mediaUrls: ['https://cdn.example.com/a.jpg'], ...extra,
      selectedChannels: codes.map(platformCode => ({ id: platformCode, name: platformCode, platformCode, draft: { listPrice: '100', salePrice: '90' } })) }), { kind: 'save', requireCompleteCatalog: true, requirePublicationReadiness: true }).issues
    const long = { form: { ...complete, description: '<p>Açıklama</p>', title: 'E'.repeat(101) } }
    expect(issues(['HEPSIBURADA', 'N11'], long)).toEqual([])
    expect(issues(['HEPSIBURADA', 'TRENDYOL'], long)).toEqual(['Trendyol için ürün adı en fazla 100 karakter olabilir.'])
    expect(issues(['TRENDYOL', 'PAZARAMA'], long)).toEqual(['Trendyol ve Pazarama için ürün adı en fazla 100 karakter olabilir.'])
    const noColour = { webColorRequirement, webColor: { autoEnabled: false, manualValueId: '' } }
    expect(issues([], noColour)).toEqual([])
    expect(issues(['HEPSIBURADA'], noColour)).toEqual([])
    expect(issues(['TRENDYOL'], noColour)).toEqual(['Manuel Web Color aktarımı için gönderilecek panel renk değerini seçin.'])
    // Hızlı Güncelle's stores count too: the server refuses that send after the product is saved.
    expect(issues([], { ...noColour, updatePlatformCodes: ['HEPSIBURADA'] })).toEqual([])
    expect(issues([], { ...noColour, updatePlatformCodes: ['TRENDYOL'] })).toEqual(['Manuel Web Color aktarımı için gönderilecek panel renk değerini seçin.'])
    expect(issues([], { webColorRequirement })).toEqual([])
    expect(issues(['TRENDYOL'], { webColorRequirement })).toHaveLength(1)
  })

  // The words named Trendyol whichever marketplace was picked, and its 40-character model code held the others back.
  it('names no marketplace that is not picked, and holds a long model code back only for Trendyol', () => {
    const issues = (platformCode: string, form = complete) => validateEditor(saveInput({ form, mediaUrls: [], selectedChannels: [{ id: 'x', name: platformCode, platformCode, draft: { listPrice: '100', salePrice: '90' } }] }),
      { kind: 'save', requireCompleteCatalog: true, requirePublicationReadiness: true }).issues
    const long = { ...complete, description: '<p>Açıklama</p>', modelCode: 'M'.repeat(41), brandId: '' }
    expect(issues('N11', long)).toEqual(['Yayınlamak için marka zorunludur.', 'Yayınlamak için en az bir ürün görseli ekleyin.'])
    expect(issues('TRENDYOL', long)).toContain('Trendyol için model kodu en fazla 40 karakter olabilir.')
  })

  // L100-3: 45 days were saved as 1 with no word of it.
  it('stops a draft at delivery days typed out of range, not at empty ones', () => {
    const draft = (deliveryDays: string) => validateEditor(saveInput({ form: { ...complete, deliveryDays } }), { kind: 'draft' }).issues
    expect(draft('45')).toEqual(['Teslimat süresi 1-30 gün arasında tam sayı olmalıdır.'])
    expect(draft('')).toEqual([])
    expect(draft('7')).toEqual([])
  })

  // 99-3: "kirmizi-1" and "KIRMIZI 1" are one code on the server.
  it('counts codes the server reads as one as doubled, i and ı and separators included', () => {
    const rows = [row({ sku: 'kirmizi-1', barcode: 'kirmizi-1' }), row({ key: 'r2', optionSignature: 'Beden: M', sku: 'KIRMIZI 1', barcode: 'KIRMIZI 1' })]
    expect(validateEditor(saveInput({ rows }), { kind: 'draft' }).issues).toEqual(['Stok kodları benzersiz olmalıdır.', 'Barkodlar benzersiz olmalıdır.'])
    expect(validateEditor(saveInput({ rows }), { kind: 'save', requireCompleteCatalog: false, requirePublicationReadiness: false }).issues).toEqual(['Stok kodları benzersiz olmalıdır.', 'Barkodlar benzersiz olmalıdır.'])
  })

  // O1: an unreadable Özel Fiyat card price stops a draft and every save; an empty one is left to the existing rules.
  it('stops a draft and a save on an unreadable Özel Fiyat card price', () => {
    const customChannels = [{ id: 'ty', name: 'Trendyol', draft: { listPrice: '1.25', salePrice: '' } }]
    const message = expect.stringContaining('Trendyol Özel Fiyat: Fiyat okunamadı')
    expect(validateEditor(saveInput({ form: { ...EMPTY_EDITOR_FORM, title: 'Taslak' }, customChannels }), { kind: 'draft' }).issues).toEqual([message])
    expect(customChannelIssues(customChannels)).toEqual([message])
  })

  // ORTA-3 (review 23 Nov): an unreadable Desi Hesapla measure stops the save; a desi typed with a point says "virgül".
  it('stops a save on an unreadable calculator measure and names a desi written with a point', () => {
    const save = { kind: 'save', requireCompleteCatalog: false, requirePublicationReadiness: false } as const
    const measured = { ...complete, desi: '2,5', width: '12.5', length: '10', height: '20' }
    expect(validateEditor(saveInput({ form: measured, calculateDesi: true }), save).issues).toContain('Ölçü okunamadı; 12,5 biçiminde yazın (ondalık için virgül).')
    expect(validateEditor(saveInput({ form: measured, calculateDesi: true }), { kind: 'draft' }).issues).toContain('Ölçü okunamadı; 12,5 biçiminde yazın (ondalık için virgül).')
    expect(validateEditor(saveInput({ form: { ...complete, desi: '1.5' } }), save).issues).toContain('Desi okunamadı; virgül kullanın (ör. 1,5).')
    expect(validateEditor(saveInput({ form: { ...complete, desi: '0' } }), save).issues).toContain('Desi sıfırdan büyük olmalıdır.')
  })

  // Owner, 23 Dec 2026: Özel Fiyat that is on needs its amount on every save; the price held before never stands for it. A draft
  // keeps neither the switch nor the amount, so it does not wait.
  it('stops a save, not a draft, on an Özel Fiyat without its amount: empty or 0, one side or both', () => {
    const missing = ["Trendyol Özel Fiyat: Tutar yazın ya da Özel Fiyat'ı kapatın."]
    const issues = (listPrice: string, salePrice: string, variantsPriced = false) => {
      const customChannels = [{ id: 'ty', name: 'Trendyol', draft: { listPrice, salePrice }, variantsPriced }]
      const draft = validateEditor(saveInput({ form: { ...EMPTY_EDITOR_FORM, title: 'Taslak' }, customChannels }), { kind: 'draft' }).issues
      expect(draft).toEqual([])
      return customChannelIssues(customChannels)
    }
    for (const [list, sale] of [['', ''], ['0', '0'], ['130', ''], ['130', '0'], ['', '120']]) expect(issues(list, sale)).toEqual(missing)
    expect(issues('130', '120')).toEqual([])

    // Every variant has a price of its own waiting there: the card's amount is not asked.
    expect(issues('0', '0', true)).toEqual([])
  })

  it('stops a draft only on what the server refuses', () => {
    expect(validateEditor(saveInput({ form: { ...EMPTY_EDITOR_FORM, title: 'Taslak' } }), { kind: 'draft' }).issues).toEqual([])
    expect(validateEditor(saveInput({ rows: [row({ sku: '' })], form: { ...EMPTY_EDITOR_FORM, warrantyMonths: '300' } }), { kind: 'draft' }).issues).toEqual([
      'Stok kodu boş 1 varyant satırı var. Her varyant stok koduyla saklanır ve panel stok kodu üretmez; bu satırlara stok kodu girin veya satırları silin. Diğer alanlar taslakta boş kalabilir.',
      'Garanti süresi 0-240 ay arasında tam sayı olmalıdır.'
    ])
  })
})
