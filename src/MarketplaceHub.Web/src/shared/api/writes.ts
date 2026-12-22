// Counts the panel's own writes: hubApi notes every one when it ends, whatever came of it (a refused or unanswered write may have
// saved part of its work). An answer read before a write is not one after it. Every save goes through hubApi (writes.test.ts), so a
// read that must follow any save watches this instead of asking each save path to name it.
let ended = 0
const listeners = new Set<() => void>()

/** How many of the panel's writes have ended so far. */
export const writesEnded = () => ended

export function noteWriteEnded() {
  ended += 1
  listeners.forEach(listener => listener())
}

export function onWriteEnded(listener: () => void) {
  listeners.add(listener)
  return () => { listeners.delete(listener) }
}
