import { useLayoutEffect, useRef, useState } from 'react'

type Handlers = Record<string, (...args: never[]) => void>

/**
 * The handlers as one object that never changes: each call runs the handler of the latest render. For rows drawn once and
 * kept (React.memo), which would otherwise all be drawn again whenever the page renders. The names are those of the first render.
 */
export function useStableHandlers<T extends Handlers>(handlers: T): T {
  const latest = useRef<Handlers>(handlers)
  useLayoutEffect(() => { latest.current = handlers })
  const [stable] = useState(() => Object.fromEntries(Object.keys(handlers).map(name => [name, (...args: never[]) => latest.current[name](...args)])) as T)
  return stable
}
