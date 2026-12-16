import type { GapModel, VariantImageGap } from './gap-types'

export const count = (value: number) => value.toLocaleString('tr-TR')

// "20'sinde", "3'ünde": the suffix follows how the number's last word is read (yirmi, üç).
const unitSuffix = ['ında', 'inde', 'sinde', 'ünde', 'ünde', 'inde', 'sında', 'sinde', 'inde', 'unda']
const tenSuffix = ['', 'unda', 'sinde', 'unda', 'ında', 'sinde', 'ında', 'inde', 'inde', 'ında']
export function ofThem(value: number) {
  const suffix = value % 10 || value === 0 ? unitSuffix[value % 10] : value % 100 ? tenSuffix[value % 100 / 10] : value % 1000 ? 'ünde' : value % 1_000_000 ? 'inde' : 'unda'
  return `${count(value)}'${suffix}`
}

export function imageGapText(gap: Pick<VariantImageGap, 'variantCount' | 'missingCount'>) {
  return gap.variantCount && gap.missingCount ? `${count(gap.variantCount)} varyantın ${ofThem(gap.missingCount)} görsel yok` : 'Ürün görseli yok'
}

// "5 model seçili: MZ057, MZ067": the codes in the selection's order, each once.
export function modelCodesText(models: readonly Pick<GapModel, 'key' | 'code'>[]) {
  const codes = [...new Map(models.map(model => [model.key, model.code])).values()]
  return codes.length ? `${count(codes.length)} model seçili: ${codes.join(', ')}` : ''
}
