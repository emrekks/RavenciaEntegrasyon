import { describe, expect, it } from 'vitest'
import { missingUpdateRecordReason, pttAvmFamilyUpdateBlockReason } from './update-record'

describe('PttAVM update lock in the update window', () => {
  const variant = (status = 'ACTIVE') => ({ status })

  it('holds back a model family with variants, with why and where to change it', () => {
    expect(pttAvmFamilyUpdateBlockReason('PTTAVM', [variant(), variant()])).toBe('Varyantlı ürün: PttAVM varyantları tek tek vermiyor; PttAVM satıcı panelinden güncelleyin')
  })

  it('leaves a product without variants, an archived second variant and other marketplaces alone', () => {
    expect(pttAvmFamilyUpdateBlockReason('PTTAVM', [variant()])).toBeUndefined()
    expect(pttAvmFamilyUpdateBlockReason('PTTAVM', [variant(), variant('ARCHIVED')])).toBeUndefined()
    expect(pttAvmFamilyUpdateBlockReason('TRENDYOL', [variant(), variant()])).toBeUndefined()
    expect(pttAvmFamilyUpdateBlockReason('PTTAVM', undefined)).toBeUndefined()
  })

  it('says a missing record forms through the scan only for a product it can update', () => {
    expect(missingUpdateRecordReason('PTTAVM')).toBe('PttAVM yayın kaydı yok; tarama kaydı kurunca güncellenebilir')
  })
})
