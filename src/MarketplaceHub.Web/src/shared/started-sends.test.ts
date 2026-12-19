import { beforeEach, describe, expect, it, vi } from 'vitest'
import { rememberStartedSends, runningSendsPath, startedSendIds, startedSendKeptMs, startedSendLimit, startedSendsEvent } from './started-sends'

// The jobs this browser's screens follow (coordinator, 19 Dec 2026): Çalışanlar asks for them too, so an automatic job a
// "Stok ve Fiyatı Gönder" got back is listed for the person who pressed it until it ends.
describe('started sends', () => {
  beforeEach(() => localStorage.clear())

  it('keeps each job once, newest last, at most the limit, for a day', () => {
    const now = Date.UTC(2026, 11, 19, 12)
    rememberStartedSends(['a', 'b'], now - startedSendKeptMs)
    rememberStartedSends(['c', 'a', ''], now)
    expect(startedSendIds(now)).toEqual(['c', 'a'])
    rememberStartedSends(Array.from({ length: startedSendLimit + 5 }, (_, index) => `j${index}`), now)
    const kept = startedSendIds(now)
    expect(kept).toHaveLength(startedSendLimit)
    expect(kept.at(-1)).toBe(`j${startedSendLimit + 4}`)
  })

  it('tells Çalışanlar at once, and asks the server for them by id', () => {
    const heard = vi.fn()
    window.addEventListener(startedSendsEvent, heard)
    rememberStartedSends(['01a28dda-a2f8-7083-9a05-c299f2212670'])
    rememberStartedSends([])
    window.removeEventListener(startedSendsEvent, heard)
    expect(heard).toHaveBeenCalledTimes(1)
    expect(runningSendsPath([])).toBe('/notifications/running-sends')
    expect(runningSendsPath(startedSendIds())).toBe('/notifications/running-sends?jobIds=01a28dda-a2f8-7083-9a05-c299f2212670')
  })
})
