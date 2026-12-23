import { describe, expect, it } from 'vitest'
import { statusRequestText } from './BulkStatusModal'

describe('the line under Satışa Aç / Satışa Kapat', () => {
  it('counts models, and says renk kartı when only the cards are known', () => {
    expect(statusRequestText(1234, 'ACTIVE')).toBe('1.234 model satışa açılacak.')
    expect(statusRequestText(2, 'ARCHIVED')).toBe('2 model arşive alınacak.')
    expect(statusRequestText(25, 'ARCHIVED', 'filter')).toBe('Filtredeki 25 model satışa kapatılacak.')
    expect(statusRequestText(3, 'ACTIVE', 'selection', 'renk kartı')).toBe('3 renk kartı satışa açılacak.')
    expect(statusRequestText(3, 'ACTIVE', 'filter', 'renk kartı')).toBe('Filtredeki 3 renk kartı satışa açılacak.')
  })
})
