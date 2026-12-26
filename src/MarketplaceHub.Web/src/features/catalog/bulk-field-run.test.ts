import { describe, expect, it } from 'vitest'
import {
  bulkFieldChunks, bulkFieldFilterConfirmation, bulkFieldHasEmptyState,
  bulkFieldIssue, bulkFieldOptions, bulkFieldOverwriteNote, bulkFieldPayloadValue, bulkFieldRequest, bulkFieldResultMessage, bulkFieldSummary, bulkFieldValueLabel, runBulkFieldChunks
} from './bulk-field-run'

describe('Toplu Değer Ata', () => {
  it('offers the owner’s fields in his order, KDV once', () => {
    expect(bulkFieldOptions.map(option => option.label)).toEqual(['KDV Oranı', 'KDV Dahil mi', 'Desi', 'Garanti Süresi (Ay)', 'Teslimat Süresi (Gün)', 'Satış Durumu', 'Marka', 'Kategori', 'Güvenlik Stoğu', 'Açıklama'])
  })

  it('checks each value as the product editor does', () => {
    expect(bulkFieldIssue('desi', '0,5')).toBeNull()
    // A two-decimal desi whose double is not exact (1,15 × 100 = 114,999…) is still two decimals (scan D-11).
    expect(bulkFieldIssue('desi', '1,15')).toBeNull()
    expect(bulkFieldIssue('desi', '4,35')).toBeNull()
    expect(bulkFieldIssue('desi', '1,155')).not.toBeNull()
    // A point is a thousands point, never a decimal point: "0.5" is refused, "1.250" is 1250 and "12.500" over the limit.
    expect(bulkFieldIssue('desi', '0.5')).not.toBeNull()
    expect(bulkFieldIssue('desi', '1.250')).toBeNull()
    expect(bulkFieldIssue('desi', '12.500')).not.toBeNull()
    expect(bulkFieldPayloadValue('desi', '1.250,5')).toBe('1250.5')
    // The confirmation names the number that goes: a typed thousands point is never turned into a decimal comma.
    expect(bulkFieldValueLabel('desi', '1.250')).toBe('1.250')
    expect(bulkFieldValueLabel('desi', '1250,5')).toBe('1.250,5')
    expect(bulkFieldValueLabel('desi', '0,5')).toBe('0,5')
    expect(bulkFieldIssue('desi', '0')).not.toBeNull()
    expect(bulkFieldIssue('desi', '0,555')).not.toBeNull()
    expect(bulkFieldIssue('desi', '')).not.toBeNull()
    expect(bulkFieldIssue('warrantyMonths', '0')).toBeNull()
    expect(bulkFieldIssue('warrantyMonths', '241')).not.toBeNull()
    expect(bulkFieldIssue('warrantyMonths', '1.5')).not.toBeNull()
    expect(bulkFieldIssue('deliveryDays', '0')).not.toBeNull()
    expect(bulkFieldIssue('deliveryDays', '30')).toBeNull()
    expect(bulkFieldIssue('safetyStock', '0')).toBeNull()
    expect(bulkFieldIssue('safetyStock', '100.000')).toBeNull()
    expect(bulkFieldIssue('safetyStock', '100.001')).toBe('Güvenlik stoğu 0-100.000 arasında tam sayı olmalıdır.')
    expect(bulkFieldIssue('safetyStock', '1.000')).toBeNull()
    expect(bulkFieldPayloadValue('safetyStock', '1.000')).toBe('1000')
    for (const text of ['1e3', '0x10', '2,5', '1,000']) expect(bulkFieldIssue('safetyStock', text), text).not.toBeNull()
    expect(bulkFieldIssue('safetyStock', '-1')).not.toBeNull()
    expect(bulkFieldIssue('vatRate', '18')).not.toBeNull()
    expect(bulkFieldIssue('vatRate', '10')).toBeNull()
    expect(bulkFieldIssue('vatRate', '8')).toBeNull()
    expect(bulkFieldIssue('brandId', '')).not.toBeNull()
    expect(bulkFieldIssue('description', '<p> </p>')).not.toBeNull()
    expect(bulkFieldIssue('description', '<p>Pamuklu</p>')).toBeNull()
  })

  it('sends a decimal comma as a point and the description cleaned', () => {
    expect(bulkFieldPayloadValue('desi', '0,5')).toBe('0.5')
    expect(bulkFieldPayloadValue('description', '<p onclick="x()">Yeni</p><script>alert(1)</script>')).toBe('<p>Yeni</p>')
  })

  it('names what will be written in one line', () => {
    expect(bulkFieldSummary(3, 12, 'desi', bulkFieldValueLabel('desi', '0.5'))).toBe('3 renk kartı (12 varyant) için Desi = 0,5 yalnız boş olanlara atanacak')
    expect(bulkFieldSummary(3, 12, 'desi', bulkFieldValueLabel('desi', '0.5'), true)).toBe('3 renk kartı (12 varyant) için Desi = 0,5 atanacak; dolu olanların üzerine yazılacak')
    // A state and a number that is 0 by default always hold a value: nothing to fill, every run sets them.
    expect(bulkFieldSummary(3, 12, 'status', bulkFieldValueLabel('status', 'ACTIVE'), true)).toBe('3 renk kartı (12 varyant) için Satış Durumu = Satışa Açık atanacak')
    expect(bulkFieldValueLabel('brandId', 'b1', { brands: [{ id: 'b1', name: 'Ravencia' }] })).toBe('Ravencia')
    expect(bulkFieldValueLabel('status', 'ARCHIVED')).toBe('Satışa Kapalı')
    expect(bulkFieldValueLabel('warrantyMonths', '0')).toBe('0 (garanti yok)')
  })

  it('fills the empty values only unless the run overwrites, and always says which in the request', () => {
    expect(bulkFieldOptions.filter(option => bulkFieldHasEmptyState(option.value)).map(option => option.value)).toEqual(['vatRate', 'vatInclusion', 'desi', 'warrantyMonths', 'deliveryDays', 'brandId', 'categoryId', 'description'])
    expect(bulkFieldRequest(['p1'], 'desi', '0.5', false)).toEqual({ productIds: ['p1'], field: 'desi', value: '0.5', overwrite: false })
    expect(bulkFieldRequest(['p1'], 'desi', '0.5', true)).toEqual({ productIds: ['p1'], field: 'desi', value: '0.5', overwrite: true })
    expect(bulkFieldRequest(['p1'], 'status', 'ARCHIVED', true).overwrite).toBe(false)
  })

  it('names what the overwrite tick does and how many models it writes over', () => {
    expect(bulkFieldOverwriteNote(false, { state: 'off', count: 0 })).toBe('Yalnız boş değerler doldurulur; dolu olanlara dokunulmaz.')
    expect(bulkFieldOverwriteNote(true, { state: 'loading', count: 0 })).toBe('Üzerine yazılacak modeller sayılıyor…')
    expect(bulkFieldOverwriteNote(true, { state: 'error', count: 0 })).toContain('okunamadı')
    expect(bulkFieldOverwriteNote(true, { state: 'ready', count: 3 })).toBe('3 modelin dolu değerinin üzerine yazılacak.')
    expect(bulkFieldOverwriteNote(true, { state: 'ready', count: 0 })).toBe('Üzerine yazılacak dolu model yok.')
  })

  it('keeps a model in one request', async () => {
    const chunks = bulkFieldChunks([['a1', 'a2'], ['b1'], ['c1', 'c2', 'c3']], 3)
    expect(chunks).toEqual([['a1', 'a2', 'b1'], ['c1', 'c2', 'c3']])
    const failed = await runBulkFieldChunks(chunks, async chunk => { if (chunk.includes('c1')) throw new Error('Sunucu hatası.') })
    expect(failed.doneIds).toEqual(['a1', 'a2', 'b1'])
    expect(failed.remainingIds).toEqual(['c1', 'c2', 'c3'])
  })

  it('lists the models it could not write by their codes', () => {
    const done = { doneIds: ['a'], remainingIds: [], error: null }
    expect(bulkFieldResultMessage(done, { updatedCount: 4, unchangedCount: 0, variantCount: 16, failures: [] }, 'desi'))
      .toEqual({ title: 'Desi Atandı', message: '4 ürün kartı güncellendi (16 varyant). Pazaryerlerine bir şey gönderilmedi.', kind: 'success' })
    expect(bulkFieldResultMessage(done, { updatedCount: 2, unchangedCount: 0, variantCount: 8, failures: [], leftFilledModels: 1, overwrittenModels: 0 }, 'desi').message)
      .toBe('2 ürün kartı güncellendi (8 varyant); 1 model dolu olduğu için değişmedi. Pazaryerlerine bir şey gönderilmedi.')
    expect(bulkFieldResultMessage(done, { updatedCount: 2, unchangedCount: 0, variantCount: 8, failures: [], leftFilledModels: 0, overwrittenModels: 1 }, 'desi').message)
      .toBe('2 ürün kartı güncellendi (8 varyant); 1 modelin dolu değerinin üzerine yazıldı. Pazaryerlerine bir şey gönderilmedi.')
    const partial = bulkFieldResultMessage(done, { updatedCount: 1, unchangedCount: 1, variantCount: 4, failures: [{ model: 'RAB01', message: 'Taslak ürün kartı.' }] }, 'status')
    expect(partial.kind).toBe('error')
    expect(partial.title).toBe('Satış Durumu Kısmen Atandı')
    expect(partial.message).toContain('RAB01: Taslak ürün kartı.')
  })
})

describe('Toplu Değer Ata over a whole filter', () => {
  it('asks once more with the number of products, the field and the value, and says nothing goes to a marketplace', () => {
    expect(bulkFieldFilterConfirmation(223, 'vatRate', '%20', true, 12)).toEqual({
      title: 'Filtredeki Ürünlere Uygula', confirmLabel: '223 Renk Kartına Uygula',
      lines: ['Filtredeki 223 renk kartının KDV oranı %20 yapılacak.', '12 modelin dolu değeri değişecek.', 'Pazaryerine bu işlemle bir şey gönderilmez; göndermek için Ürün Bilgilerini Güncelle.']
    })
    // Without the tick only the empty values are written, and the line says so.
    expect(bulkFieldFilterConfirmation(1250, 'desi', '2', false).lines[0]).toBe('Filtredeki 1.250 renk kartından desisi boş olanlara 2 yazılacak; dolu olanlar değişmez.')
    // Satış Durumu always holds a value: every product gets it, and the listings stay as they are.
    expect(bulkFieldFilterConfirmation(5, 'status', 'Satışa Kapalı', false).lines).toEqual(['Filtredeki 5 renk kartının satış durumu Satışa Kapalı yapılacak.', 'Pazaryerlerindeki ilanlar bu işlemle değişmez.'])
    expect(bulkFieldFilterConfirmation(5, 'description', '120 karakterlik metin', true, 0).lines[0]).toBe('Filtredeki 5 renk kartının açıklaması yazdığınız metinle değiştirilecek.')
  })
})
