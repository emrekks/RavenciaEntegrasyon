import type { MappedCategory, VariantImageGap } from './gap-types'

export const count = (value: number) => value.toLocaleString('tr-TR')

// "20'sinde", "3'ünde": the suffix follows how the number's last word is read (yirmi, üç).
const unitSuffix = ['ında', 'inde', 'sinde', 'ünde', 'ünde', 'inde', 'sında', 'sinde', 'inde', 'unda']
const tenSuffix = ['', 'unda', 'sinde', 'unda', 'ında', 'sinde', 'ında', 'inde', 'inde', 'ında']
export function ofThem(value: number) {
  const suffix = value % 10 || value === 0 ? unitSuffix[value % 10] : value % 100 ? tenSuffix[value % 100 / 10] : value % 1000 ? 'ünde' : value % 1_000_000 ? 'inde' : 'unda'
  return `${count(value)}'${suffix}`
}

// A model with no picture at all has nothing to assign from: its pictures are uploaded on the product's page first.
export function imageGapText(gap: Pick<VariantImageGap, 'variantCount' | 'missingCount' | 'noPicture'>) {
  if (gap.noPicture) return 'Ürün görseli yok; önce ürün sayfasında görsel yükleyin'
  return gap.variantCount && gap.missingCount ? `${count(gap.variantCount)} varyantın ${ofThem(gap.missingCount)} görsel yok` : 'Ürün görseli yok'
}

// "Kadın Bluz, Gömlek ve 3 kategori daha": the categories a row serves, three at most.
export function categoriesText(names: readonly string[]) {
  return names.length > 4 ? `${names.slice(0, 3).join(', ')} ve ${count(names.length - 3)} kategori daha` : names.join(', ')
}

// What "Görsel Ata" and "Doldur" did, for their toasts.
const sentence = (parts: string[]) => parts.length ? `${parts.join(', ')}.` : ''
export const imagesAssignedText = (code: string, written: number, refused: number) =>
  sentence([written && `${code}: ${count(written)} varyanta görsel atandı`, refused && `${written ? '' : `${code}: `}${count(refused)} varyanta yazılamadı; nedeni satırında`].filter((part): part is string => Boolean(part)))
// left: models the server left as they were because they were filled meanwhile (Doldur never overwrites); not counted in written.
export const filledText = (label: string, written: number, refused: number, left = 0) =>
  sentence([
    written && `${label} ${count(written)} modele yazıldı`,
    refused && `${written ? '' : `${label} `}${count(refused)} modele yazılamadı; nedeni satırında`,
    left && `${count(left)} model bu arada doldurulmuş, olduğu gibi bırakıldı`
  ].filter((part): part is string => Boolean(part)))

// "Bebek Giyim / Kız Bebek / Gömlek & Bluz" → "Bebek Giyim / Kız Bebek": the path without the category's own name.
export function parentPath({ name, path = '' }: MappedCategory) {
  const own = path.trim()
  const above = own.toLocaleLowerCase('tr-TR').endsWith(name.trim().toLocaleLowerCase('tr-TR')) ? own.slice(0, own.length - name.trim().length) : own
  return above.replace(/[\s/>]+$/, '').split(/\s*[/>]\s*/).filter(Boolean).join(' / ')
}

// "3 adımın 1'i tamam": the possessive the number is read with (biri, ikisi, üçü, altısı, onu).
const unitOwn = ['ı', 'i', 'si', 'ü', 'ü', 'i', 'sı', 'si', 'i', 'u']
const tenOwn = ['', 'u', 'si', 'u', 'ı', 'si', 'ı', 'i', 'i', 'ı']
export function theirOwn(value: number) {
  const suffix = value % 10 || value === 0 ? unitOwn[value % 10] : value % 100 ? tenOwn[value % 100 / 10] : value % 1000 ? 'ü' : value % 1_000_000 ? 'i' : 'u'
  return `${count(value)}'${suffix}`
}

// "Bebek Giyim › Kız Bebek › Gömlek & Bluz": the mapped category's path in parts, its own name last.
export function pathParts({ name, path = '' }: MappedCategory) {
  const parts = path.split(/\s*[/>›]\s*/).map(part => part.trim()).filter(Boolean)
  const own = name.trim()
  return parts.length && parts[parts.length - 1].toLocaleLowerCase('tr-TR') === own.toLocaleLowerCase('tr-TR') ? parts : [...parts, own].filter(Boolean)
}

// "MZ066, MZ072" and "ve 2 model daha" past three: the models a category row or a step serves.
export function codesText(codes: readonly string[]) {
  return codes.length > 4 ? `${codes.slice(0, 3).join(', ')} ve ${count(codes.length - 3)} model daha` : codes.join(', ')
}

// The value column's head: "Sizin Bedeniniz" where the field's name is known, else the plain "Sizin Değeriniz".
const yours: Record<string, string> = { beden: 'Sizin Bedeniniz', renk: 'Sizin Renginiz', numara: 'Sizin Numaranız', yaş: 'Sizin Yaşınız', ölçü: 'Sizin Ölçünüz' }
export const yourValueText = (field: string) => yours[field.trim().toLocaleLowerCase('tr-TR')] ?? 'Sizin Değeriniz'

// What a step's save did, as its toast says it.
export const categorySavedText = (store: string, saved: number) => saved === 1 ? `${store} kategorisi kaydedildi` : `${store}: ${count(saved)} kategori kaydedildi`
export const valuesSavedText = (store: string, field: string, saved: number) => saved === 1 ? `${store} ${field} değeri kaydedildi` : `${store}: ${count(saved)} ${field} değeri kaydedildi`
export const refusedText = (refused: number) => `${count(refused)} seçim kaydedilemedi; nedeni satırında.`
