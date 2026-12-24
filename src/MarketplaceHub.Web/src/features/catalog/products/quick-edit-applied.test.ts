import { describe, expect, it } from 'vitest'
import { appliedText } from './quick-edit-applied'

describe('the text after Uygula', () => {
  it('stock: add, subtract and set', () => {
    expect(appliedText('Siyah', 3, { kind: 'stock', action: 'ADD', amount: 4 })).toBe('Siyah: 3 varyanta +4 adet eklendi.\nKaydet’e basınca kaydedilir.')
    expect(appliedText('Siyah', 2, { kind: 'stock', action: 'SUBTRACT', amount: 1 })).toBe('Siyah: 2 varyanttan 1 adet düşüldü.\nKaydet’e basınca kaydedilir.')
    expect(appliedText('2 renk', 6, { kind: 'stock', action: 'SET', amount: 10 })).toBe('2 renk: 6 varyantın stoğu 10 yapıldı.\nKaydet’e basınca kaydedilir.')
  })
  it('price: write, percent and amount', () => {
    expect(appliedText('', 6, { kind: 'price', label: 'satış fiyatı', operation: 'PERCENT_UP', text: '10' })).toBe('6 varyantın satış fiyatı %10 artırıldı.\nKaydet’e basınca kaydedilir.')
    expect(appliedText('Bej', 2, { kind: 'price', label: 'liste fiyatı', operation: 'AMOUNT_DOWN', text: '25' })).toBe('Bej: 2 varyantın liste fiyatı ₺25 azaltıldı.\nKaydet’e basınca kaydedilir.')
    expect(appliedText('Bej', 2, { kind: 'price', label: 'satış fiyatı', operation: 'SET', text: '1.250,00' })).toBe('Bej: 2 varyantın satış fiyatı 1.250,00 yapıldı.\nKaydet’e basınca kaydedilir.')
  })
  it('says so when nothing changed', () => {
    expect(appliedText('Siyah', 0, { kind: 'stock', action: 'SET', amount: 4 })).toBe('Değer zaten aynı; değişiklik yok')
  })
})
