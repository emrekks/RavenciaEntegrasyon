import { expect, it } from 'vitest'
import { longListTexts } from './quick-edit-long-list'

const none = { stock: new Map<string, { value: string }>(), cost: new Map<string, { value: string }>(), price: new Map<string, { value: { sale: string; list: string } }>() }

it('a draft of a row not drawn yet counts for its own column, as the box shows it', () => {
  const price = new Map([['a|PANEL', { value: { sale: '125000', list: '' } }], ['b|PANEL', { value: { sale: 'x', list: '9' } }], ['a|store', { value: { sale: '7777777', list: '' } }]])
  expect(longListTexts([['500,00'], ['600,00']], 'both', 'PANEL', { ...none, price })).toEqual([['500,00', '125.000,00'], ['600,00', '9,00']])
  expect(longListTexts([['600,00']], 'list', 'PANEL', { ...none, price })).toEqual([['600,00', '9,00']])
  expect(longListTexts([['4']], 'stock', 'PANEL', { ...none, stock: new Map([['a', { value: '12345' }], ['b', { value: '12345' }]]) })).toEqual([['4', '12345']])
  expect(longListTexts(undefined, 'stock', 'PANEL', none)).toBeUndefined()
})
