import { describe, expect, it } from 'vitest'
import { categoriesText, filledText, imageGapText, imagesAssignedText, ofThem, parentPath, savedText } from './gap-texts'

describe('gap texts', () => {
  it('names the path above a mapped category, whatever the store separates it with', () => {
    expect(parentPath({ externalId: '1', name: 'Gömlek & Bluz', path: 'Bebek Giyim / Kız Bebek / Gömlek & Bluz' })).toBe('Bebek Giyim / Kız Bebek')
    expect(parentPath({ externalId: '2', name: 'Kadın Bluz', path: 'Giyim > Kadın Bluz' })).toBe('Giyim')
    expect(parentPath({ externalId: '3', name: 'Bluz' })).toBe('')
  })
  it('writes the suffix the number is read with', () => {
    expect([1, 2, 3, 5, 6, 9, 10, 20, 30, 40, 70, 100, 121, 1000].map(ofThem)).toEqual(["1'inde", "2'sinde", "3'ünde", "5'inde", "6'sında", "9'unda", "10'unda", "20'sinde", "30'unda", "40'ında", "70'inde", "100'ünde", "121'inde", "1.000'inde"])
  })
  it('names the variants without a picture, or the missing product picture', () => {
    expect(imageGapText({ variantCount: 33, missingCount: 20 })).toBe("33 varyantın 20'sinde görsel yok")
    expect(imageGapText({ variantCount: 0, missingCount: 0 })).toBe('Ürün görseli yok')
    // Nothing to assign from: the pictures are uploaded on the product's page first.
    expect(imageGapText({ variantCount: 33, missingCount: 33, noPicture: true })).toBe('Ürün görseli yok; önce ürün sayfasında görsel yükleyin')
  })
})

describe('the foot and the categories of a row', () => {
  it('say what was written, what was not, and four categories at most', () => {
    expect([savedText(2, 0), savedText(1, 3), savedText(0, 0)]).toEqual(['2 seçim kaydedildi.', '1 seçim kaydedildi, 3 seçim kaydedilemedi; nedeni satırında.', ''])
    expect([filledText('Desi', 4, 0), filledText('Desi', 0, 1)]).toEqual(['Desi 4 modele yazıldı.', 'Desi 1 modele yazılamadı; nedeni satırında.'])
    // Doldur never overwrites: a model filled meanwhile is left as it is, and said so.
    expect([filledText('Desi', 0, 0, 2), filledText('Desi', 3, 0, 1)]).toEqual(['2 model bu arada doldurulmuş, olduğu gibi bırakıldı.', 'Desi 3 modele yazıldı, 1 model bu arada doldurulmuş, olduğu gibi bırakıldı.'])
    expect([imagesAssignedText('MZ067-05', 20, 0), imagesAssignedText('MZ067-05', 4, 1), imagesAssignedText('MZ067-05', 0, 2)]).toEqual([
      'MZ067-05: 20 varyanta görsel atandı.', 'MZ067-05: 4 varyanta görsel atandı, 1 varyanta yazılamadı; nedeni satırında.', 'MZ067-05: 2 varyanta yazılamadı; nedeni satırında.'
    ])
    expect(categoriesText(['Bluz', 'Elbise', 'Etek', 'Ceket'])).toBe('Bluz, Elbise, Etek, Ceket')
    expect(categoriesText(['Bluz', 'Elbise', 'Etek', 'Ceket', 'Mont'])).toBe('Bluz, Elbise, Etek ve 2 kategori daha')
  })
})
