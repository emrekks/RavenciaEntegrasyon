import { describe, expect, it } from 'vitest'
import { imageGapText, ofThem } from './gap-texts'

describe('gap texts', () => {
  it('writes the suffix the number is read with', () => {
    expect([1, 2, 3, 5, 6, 9, 10, 20, 30, 40, 70, 100, 121, 1000].map(ofThem)).toEqual(["1'inde", "2'sinde", "3'ünde", "5'inde", "6'sında", "9'unda", "10'unda", "20'sinde", "30'unda", "40'ında", "70'inde", "100'ünde", "121'inde", "1.000'inde"])
  })
  it('names the variants without a picture, or the missing product picture', () => {
    expect(imageGapText({ variantCount: 33, missingCount: 20 })).toBe("33 varyantın 20'sinde görsel yok")
    expect(imageGapText({ variantCount: 0, missingCount: 0 })).toBe('Ürün görseli yok')
  })
})
