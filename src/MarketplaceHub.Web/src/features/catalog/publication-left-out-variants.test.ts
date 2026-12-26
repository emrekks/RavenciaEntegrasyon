import { describe, expect, it } from 'vitest'
import { leftOutGap, vatGap } from '../../test/left-out-variants'
import { isLeftOutVariant, leftOutCount, leftOutCountText, leftOutReasons, leftOutSentence } from './publication-left-out-variants'
import { storeAnswer } from './publication-server-readiness'

describe('the variants a send goes without', () => {
  it('are the warnings with a stock code; a value the send leaves out stays an ordinary warning', () => {
    expect(isLeftOutVariant(vatGap('MZ1'))).toBe(true)
    expect(isLeftOutVariant(leftOutGap('MZ1', { variantSku: null }))).toBe(false)
    expect(isLeftOutVariant(leftOutGap('MZ1', { severity: 'BLOCK' }))).toBe(false)
  })

  it('count once each, however many reasons they have', () => {
    const gaps = [vatGap('MZ1'), leftOutGap('MZ1'), leftOutGap('MZ2')]
    expect(leftOutCount(gaps)).toBe(2)
    // Left out for the stock code itself: two without one are two, and so are two that hold the same one.
    expect(leftOutCount([leftOutGap('', { variantId: 'a' }), leftOutGap('', { variantId: 'b' }), leftOutGap('MZ1', { variantId: 'c' }), leftOutGap('MZ1', { variantId: 'd' })])).toBe(4)
    expect(leftOutCountText(2)).toBe('2 varyant gönderilmeyecek')
  })

  it('stand once a reason in the send’s own sentences, each with the stock codes', () => {
    expect(leftOutReasons([vatGap('MZ1'), leftOutGap('MZ1'), leftOutGap('MZ2'), vatGap('MZ3')]).map(({ skus, text }) => [skus, text])).toEqual([
      [['MZ1', 'MZ3'], "'MZ1' için KDV oranı 8,5; Trendyol için 0, 1, 10 veya 20 olmalıdır. 'MZ3' için KDV oranı 8,5; Trendyol için 0, 1, 10 veya 20 olmalıdır."],
      [['MZ1', 'MZ2'], 'MZ1, MZ2: MAIN stok kaydı yok.']
    ])
    expect(leftOutSentence('', 'Stok kodu boş ya da 100 karakterden uzun.')).toBe('Stok kodu olmayan varyant: Stok kodu boş ya da 100 karakterden uzun.')
  })

  it('come out of a card that can go, apart from its gaps', () => {
    const answer = storeAnswer([{ productId: 'p1', connectionId: 'ty', state: 'READY', gaps: [vatGap('MZ1')] }] as never, ['p1'])
    expect([answer.gaps, answer.partial, answer.leftOut]).toEqual([[], [], [vatGap('MZ1')]])
  })
})
