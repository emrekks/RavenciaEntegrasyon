// @vitest-environment node
import { expect, it } from 'vitest'
import { sweepCoverage } from './design-sweep-coverage.mjs'

const page = extra => ({ route: 'orders', width: 402, height: 874, openers: 0, layers: [], ...extra })

it('counts only the measured layers and names the openers nobody pressed', () => {
  expect(sweepCoverage([
    page({ openers: 4, layers: [{}, { error: 'closed' }], unpressed: ['Filtrele', 'Sırala'] }),
    page({ route: 'returns', openers: 1, layers: [{}], unpressed: [] }),
    page({ route: 'login' }),
  ])).toEqual({ layers: 2, unmeasured: 1, openers: 5, unpressed: 2, lines: ['orders@402x874: "Filtrele", "Sırala"'] })
})
