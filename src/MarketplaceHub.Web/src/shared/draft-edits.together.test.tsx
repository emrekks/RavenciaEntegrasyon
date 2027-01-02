import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { expect, it } from 'vitest'
import { useDraftEdits, type DraftEdits } from './draft-edits'

// A value applied to thousands of rows is one change of the drafts; its result is the one the same calls give one by one.
it('does everything of one piece of work as one change, with the result of the calls one by one', async () => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  const seen: Record<string, DraftEdits<string>> = {}
  let renders = 0
  const One = ({ name }: { name: string }) => { seen[name] = useDraftEdits<string>(); renders += 1; return null }
  const root = createRoot(document.createElement('div'))
  await act(async () => { root.render(<><One name="single" /><One name="together" /></>) })
  const work = (edits: DraftEdits<string>) => {
    edits.set('a', '1', '0'); edits.set('b', '5', '5'); edits.set('a', '2', '9'); edits.set('c', '3', '0'); edits.remove(['c']); edits.set('c', '4', '1'); edits.set('d', '1', '0'); edits.set('d', '0', '0')
  }
  await act(async () => { work(seen.single) })
  renders = 0
  await act(async () => { seen.together.together(() => { work(seen.together); seen.together.together(() => seen.together.set('a', '2', '9')) }) })
  expect(renders).toBe(1)
  expect([...seen.together.entries]).toEqual([['a', { value: '2', original: '0' }], ['c', { value: '4', original: '1' }]])
  expect([...seen.together.entries]).toEqual([...seen.single.entries])
  // What was gathered before an error is kept, and later changes go through again.
  await act(async () => { expect(() => seen.together.together(() => { seen.together.set('e', '1', '0'); throw new Error('stop') })).toThrow('stop') })
  await act(async () => { seen.together.set('f', '1', '0') })
  expect([...seen.together.entries.keys()]).toEqual(['a', 'c', 'e', 'f'])
  await act(async () => { root.unmount() })
})
