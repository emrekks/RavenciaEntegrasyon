import { expect, it } from 'vitest'
import { restReason } from './publish-rest-reason'

const card = { ready: true, blocked: false, rest: 5, unit: 'varyant', gaps: 0, leftOut: 0 }

it('never calls a variant ready that the send goes without', () => {
  expect(restReason(card)!.text).toBe('Kalan 5 varyant yayına hazır')
  expect(restReason({ ...card, leftOut: 2 })!.text).toBe("Kalan 5 varyantın 3'ü yayına hazır")
  expect(restReason({ ...card, leftOut: 5 })).toBeNull()
  // Colours are not counted against variants.
  expect(restReason({ ...card, unit: 'renk', leftOut: 1 })).toBeNull()
  expect(restReason({ ...card, ready: false, blocked: true, gaps: 2 })!.text).toBe('Kalan 5 varyantta 2 eksik')
})
