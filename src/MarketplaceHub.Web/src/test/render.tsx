import { act, type ReactNode } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { matchMutation, matchQuery, type MutationFilters, type QueryClient, type QueryFilters } from '@tanstack/react-query'

;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

const mounted: Array<{ root: Root; host: HTMLElement }> = []

/** Renders into a fresh element in the document; `cleanup()` (call it in afterEach) unmounts everything. */
export function render(element: ReactNode) {
  const host = document.createElement('div')
  document.body.append(host)
  const root = createRoot(host)
  act(() => root.render(element))
  mounted.push({ root, host })
  return { host, rerender: (next: ReactNode) => act(() => root.render(next)), unmount: () => act(() => root.unmount()) }
}

export function cleanup() {
  for (const { root, host } of mounted.splice(0)) {
    act(() => root.unmount())
    host.remove()
  }
}

/** Lets pending promises and React updates settle. */
export async function flush(times = 3) {
  for (let index = 0; index < times; index += 1) await act(async () => { await Promise.resolve() })
}

/**
 * Lets a page settle until it is quiet (W3): React updates are flushed in short rounds until `activity()` (the mocked
 * requests made so far) has not moved for `quietRounds` rounds in a row. A fixed number of 10 ms rounds re-rendered a
 * heavy page (the product editor) dozens of times for nothing on a fast machine and could still end too early on a loaded
 * one; this ends as soon as the request chain is done and keeps going while it is not (bounded by rounds, not by time).
 */
export async function settleUntilQuiet(activity: () => number, { quietRounds = 3, maxRounds = 200, stepMs = 5 } = {}) {
  let last = activity()
  let quiet = 0
  for (let round = 0; round < maxRounds && quiet < quietRounds; round += 1) {
    await act(async () => { await new Promise(resolve => setTimeout(resolve, stepMs)) })
    const now = activity()
    quiet = now === last ? quiet + 1 : 0
    last = now
  }
}

export function byText<T extends HTMLElement = HTMLElement>(root: ParentNode, selector: string, text: string) {
  const found = Array.from(root.querySelectorAll<T>(selector)).find(element => element.textContent?.includes(text))
  if (!found) throw new Error(`No ${selector} containing “${text}”`)
  return found
}

export function click(element: HTMLElement) {
  act(() => { element.dispatchEvent(new MouseEvent('click', { bubbles: true })) })
}

/**
 * Enter in a box as a browser plays it (the HTML form rule, which jsdom leaves out): the key goes down on the box and, unless
 * something stopped it, the form's first submit button is pressed, a hidden one too; a disabled one presses nothing.
 */
export async function pressEnter(box: HTMLInputElement) {
  await act(async () => {
    box.focus()
    if (!box.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true })) || !box.form) return
    const button = Array.from(box.form.elements).find((item): item is HTMLButtonElement => item instanceof HTMLButtonElement && item.type === 'submit')
    if (button && !button.disabled) button.click()
  })
}

export function key(target: EventTarget, keyName: string, init: KeyboardEventInit = {}) {
  act(() => { target.dispatchEvent(new KeyboardEvent('keydown', { key: keyName, bubbles: true, cancelable: true, ...init })) })
}

/** Types into a controlled input the way React listens for it. */
export function type(input: HTMLInputElement | HTMLTextAreaElement, value: string) {
  const prototype = input instanceof HTMLTextAreaElement ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype
  act(() => {
    Object.getOwnPropertyDescriptor(prototype, 'value')?.set?.call(input, value)
    input.dispatchEvent(new Event('input', { bubbles: true }))
  })
}

/** Waits (real timers) until the check stops throwing or returns a truthy value. */
export async function waitFor<T>(check: () => T, timeoutMs = 2000): Promise<NonNullable<T>> {
  const started = Date.now()
  let lastError: unknown
  while (Date.now() - started < timeoutMs) {
    try {
      const value = check()
      if (value !== false && value !== null && value !== undefined) return value as NonNullable<T>
    } catch (error) { lastError = error }
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 10)) })
  }
  throw lastError ?? new Error('waitFor timed out')
}

/** Waits (real timers) until `ready()` is truthy; a time-out names what never showed up. How long reads and lazy chunks take depends on machine load, so tests wait for the content, never a fixed time. */
export async function until(ready: () => unknown, what: string, timeoutMs = 15000) {
  const deadline = Date.now() + timeoutMs
  while (!ready()) {
    if (Date.now() > deadline) throw new Error(`Timed out waiting for ${what}`)
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 5)) })
  }
}

/**
 * The old fixed settle (`rounds` rounds of `stepMs`) as a minimum, then keeps going while the query client still has a
 * request or mutation in flight, so a slow machine no longer ends the wait before the answer arrived.
 */
export async function settleWhileBusy(client: BusySource | null, rounds = 1, stepMs = 10, timeoutMs = 15000) {
  const deadline = Date.now() + timeoutMs
  for (let round = 0; round < rounds; round += 1) await act(async () => { await new Promise(resolve => setTimeout(resolve, stepMs)) })
  while (client && client.isFetching() + client.isMutating() > 0 && Date.now() < deadline) await act(async () => { await new Promise(resolve => setTimeout(resolve, 5)) })
  // The client is quiet the moment the last answer is stored, but TanStack hands it to React on its next timer tick:
  // one more turn lets the page draw that answer before the test reads it.
  await act(async () => { await new Promise(resolve => setTimeout(resolve, 0)) })
}

export type BusySource = { isFetching: () => number; isMutating: () => number }

/**
 * The client as `settleWhileBusy` sees it, without the queries and mutations a test holds on purpose: a request it
 * leaves unanswered, or a read that keeps retrying on its own clock. The wait then ends once everything else is in,
 * instead of running into the time-out. Each list entry is a TanStack filter (`queryKey`, `predicate`, …).
 */
export function busyExcept(client: QueryClient, held: { queries?: QueryFilters[]; mutations?: MutationFilters[] }): BusySource {
  return {
    isFetching: () => client.getQueryCache().findAll({ fetchStatus: 'fetching' }).filter(query => !(held.queries ?? []).some(filter => matchQuery(filter, query))).length,
    isMutating: () => client.getMutationCache().findAll({ status: 'pending' }).filter(mutation => !(held.mutations ?? []).some(filter => matchMutation(filter, mutation))).length
  }
}

/** Types letter after letter with no pause between them, each onto what the field shows at that moment (wrap it in `act`). */
export function typeLetters(field: HTMLInputElement, text: string) {
  for (const letter of text) {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(field, field.value + letter)
    field.dispatchEvent(new Event('input', { bubbles: true }))
  }
}
