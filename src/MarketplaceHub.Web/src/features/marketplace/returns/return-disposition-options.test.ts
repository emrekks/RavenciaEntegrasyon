import { describe, expect, it } from 'vitest'
import { RETURN_DISPOSITION_OPTIONS } from './return-disposition-options'

describe('return stock disposition options', () => {
  // The server reads ReturnStockDispositionKind by name only: NOT_RECEIVED was a 422, so "Teslim Alınmadı" never saved.
  it('sends the server names of the four decisions', () => {
    expect(RETURN_DISPOSITION_OPTIONS.map(option => option.value)).toEqual(['PASS', 'QUARANTINE', 'DAMAGED', 'NOTRECEIVED'])
    expect(RETURN_DISPOSITION_OPTIONS.find(option => option.label === 'Teslim Alınmadı')?.value).toBe('NOTRECEIVED')
  })
})
