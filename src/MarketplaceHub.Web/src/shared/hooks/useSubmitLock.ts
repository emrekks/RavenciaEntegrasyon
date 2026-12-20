import { useState } from 'react'

// One write at a time for a button, a form or a window (write-flow review, 20 Dec 2026): a second click, Enter or submit
// that arrives before the first one's busy state is drawn starts nothing. A busy state alone does not stop it: both
// handlers run with the state of the same render. The lock is taken synchronously and let go when the write ends,
// succeeded or failed.
export type SubmitLock = {
  /** True while a write holds the lock. */
  readonly held: boolean
  /** Takes the lock; false when a write already holds it. */
  take: () => boolean
  /** Lets the lock go (a write that took it with take ends). */
  release: () => void
  /** Runs `action` under the lock and lets it go when the action ends or fails; undefined, running nothing, while held. */
  run: <T>(action: () => Promise<T>) => Promise<T | undefined>
}

export function createSubmitLock(): SubmitLock {
  let held = false
  const take = () => {
    if (held) return false
    held = true
    return true
  }
  const release = () => { held = false }
  return {
    get held() { return held },
    take,
    release,
    async run(action) {
      if (!take()) return undefined
      try {
        return await action()
      } finally {
        release()
      }
    }
  }
}

/** The component's lock, the same object for its whole life. */
export function useSubmitLock(): SubmitLock {
  const [lock] = useState(createSubmitLock)
  return lock
}
