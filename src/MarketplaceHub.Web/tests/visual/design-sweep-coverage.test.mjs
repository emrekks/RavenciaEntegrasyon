// @vitest-environment node
import { expect, it } from 'vitest'
import { sweepCoverage, unpressedOpeners } from './design-sweep-coverage.mjs'

const page = extra => ({ route: 'orders', width: 402, height: 874, openers: 0, layers: [], ...extra })

it('counts only the measured layers and names the openers nobody pressed', () => {
  expect(sweepCoverage([
    page({ openers: 4, layers: [{}, { error: 'closed' }], unpressed: ['Filtrele', 'Sırala'] }),
    page({ route: 'returns', openers: 1, layers: [{}], unpressed: [] }),
    page({ route: 'login' }),
  ])).toEqual({ layers: 2, unmeasured: 1, openers: 5, unpressed: 2, lines: ['orders@402x874: "Filtrele", "Sırala"'] })
})

it('leaves an opener that threw to its finding and names the ones nobody pressed', () => {
  const [pressed, threw, left, nameless] = [{ kind: 'a', text: 'Filtrele' }, { kind: 'b', text: 'Sırala' }, { kind: 'c', text: 'Ekle' }, { kind: 'd', text: '' }]
  expect(unpressedOpeners([pressed, threw, left, nameless], new Set([pressed]), [{ kind: 'a' }, { kind: 'b', error: 'closed' }])).toEqual(['Ekle', 'd'])
})
