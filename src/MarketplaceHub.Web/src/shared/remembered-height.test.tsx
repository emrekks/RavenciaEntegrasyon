import { afterEach, expect, it, vi } from 'vitest'
import { cleanup, render } from '../test/render'
import { useRememberedHeight } from './remembered-height'

afterEach(() => { cleanup(); vi.restoreAllMocks() })

it('writes the height only when it changed, not at every draw (38-3)', () => {
  let height = 120
  vi.spyOn(HTMLElement.prototype, 'getBoundingClientRect').mockImplementation(() => ({ height }) as DOMRect)
  const write = vi.spyOn(Storage.prototype, 'setItem')
  const List = ({ draw }: { draw: number }) => <div ref={useRememberedHeight<HTMLDivElement>('list', false).ref}>{draw}</div>
  const view = render(<List draw={1} />)
  view.rerender(<List draw={2} />)
  expect(write.mock.calls.map(call => call[1])).toEqual(['120'])
  height = 160
  view.rerender(<List draw={3} />)
  expect(write.mock.calls.map(call => call[1])).toEqual(['120', '160'])
})
