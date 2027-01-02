import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { useGrowingRows } from './growing-rows'

const numbers = Array.from({ length: 400 }, (_, index) => index)
const few = numbers.slice(0, 10)
let reach: (() => void) | null = null
function Table({ rows }: { rows: readonly number[] }) {
  const { shown, pending } = useGrowingRows(rows, 1)
  return <table><tbody>{shown.map(row => <tr key={row} className="row"><td>{row}</td></tr>)}{pending}</tbody></table>
}
let container: HTMLDivElement
let root: Root
const show = (rows: readonly number[]) => act(async () => { root.render(<Table rows={rows} />) })
const drawn = () => container.querySelectorAll('.row').length
const pending = () => container.querySelectorAll('tr[aria-hidden]').length
beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  container = document.createElement('div'); document.body.append(container); root = createRoot(container)
})
afterEach(async () => { await act(async () => { root.unmount() }); container.remove(); vi.unstubAllGlobals() })

it('draws the first rows and adds the next as the end comes near, and starts over with other rows', async () => {
  vi.stubGlobal('IntersectionObserver', class { constructor(seen: (entries: Array<{ isIntersecting: boolean }>) => void) { reach = () => seen([{ isIntersecting: true }]) } observe() {} disconnect() {} })
  await show(numbers)
  expect([drawn(), pending()]).toEqual([60, 1])
  await act(async () => { reach!() })
  expect([drawn(), pending()]).toEqual([180, 1])
  await act(async () => { reach!() }); await act(async () => { reach!() })
  expect([drawn(), pending()]).toEqual([400, 0])
  await show([...numbers].reverse())
  expect([drawn(), pending()]).toEqual([60, 1])
  await show(few)
  expect([drawn(), pending()]).toEqual([10, 0])
})

it('draws every row where nothing can watch the end', async () => {
  await show(numbers)
  expect([drawn(), pending()]).toEqual([400, 0])
})
