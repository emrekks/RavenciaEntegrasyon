// Reads records many at a time: what is asked in one tick, and what waits while `atOnce` requests are out, goes in requests of `size`.
export function recordBatcher<T>(read: (ids: string[], signal: AbortSignal) => Promise<(id: string) => T>, size: number, atOnce: number) {
  type Waiting = { id: string; resolve: (answer: T) => void; reject: (reason: unknown) => void }
  let waiting: Waiting[] = []
  let running = 0
  let scheduled = false
  const stopping = new AbortController()
  const ended = () => new Error('Okuma durduruldu.')
  const send = async (batch: Waiting[]) => {
    running += 1
    try {
      const answerOf = await read(batch.map(item => item.id), stopping.signal)
      if (stopping.signal.aborted) throw ended()
      for (const item of batch) item.resolve(answerOf(item.id))
    } catch (reason) { for (const item of batch) item.reject(reason) } finally { running -= 1; next() }
  }
  const next = () => {
    scheduled = false
    while (running < atOnce && waiting.length) { const batch = waiting.slice(0, size); waiting = waiting.slice(size); void send(batch) }
  }
  return {
    ask: (id: string) => new Promise<T>((resolve, reject) => {
      if (stopping.signal.aborted) { reject(ended()); return }
      waiting.push({ id, resolve, reject })
      if (!scheduled) { scheduled = true; setTimeout(next, 0) }
    }),
    /** Its window closed, or its selection changed: requests on their way are aborted, what waits is dropped, and nothing more is asked. */
    stop: () => { stopping.abort(); const dropped = waiting; waiting = []; for (const item of dropped) item.reject(ended()) }
  }
}
