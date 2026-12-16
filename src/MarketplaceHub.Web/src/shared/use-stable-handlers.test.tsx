import { afterEach, describe, expect, it, vi } from 'vitest'
import { cleanup, render } from '../test/render'
import { useStableHandlers } from './use-stable-handlers'

afterEach(cleanup)

describe('stable handlers', () => {
  it('stay the same object and run the handler of the latest render with its arguments', () => {
    const seen: Array<{ pick: (id: string, close: boolean) => void }> = []
    function Page({ pick }: { pick: (id: string, close: boolean) => void }) { seen.push(useStableHandlers({ pick })); return null }
    const [first, second] = [vi.fn(), vi.fn()]
    const { rerender } = render(<Page pick={first} />)
    rerender(<Page pick={second} />)
    expect(new Set(seen).size).toBe(1)
    seen[0].pick('p1', true)
    expect(first).not.toHaveBeenCalled()
    expect(second.mock.calls).toEqual([['p1', true]])
  })
})
