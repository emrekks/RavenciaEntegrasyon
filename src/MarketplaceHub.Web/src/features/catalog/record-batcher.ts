/** The run that asked ended before the record was read. */
export class ReadStopped extends Error { constructor() { super('Okuma durduruldu.') } }

// Reads records many at a time: what is asked in one tick, and what waits while `atOnce` requests are out, goes in requests of `size`.
export function recordBatcher<T>(read: (ids: string[]) => Promise<(id: string) => T>, size: number, atOnce: number) {
  type Waiting = { id: string; resolve: (answer: T) => void; reject: (reason: unknown) => void }
  let waiting: Waiting[] = []
  let running = 0
  let scheduled = false
  const send = async (batch: Waiting[]) => {
    running += 1
    try {
      const answerOf = await read(batch.map(item => item.id))
      for (const item of batch) item.resolve(answerOf(item.id))
    } catch (reason) { for (const item of batch) item.reject(reason) } finally { running -= 1; next() }
  }
  const next = () => {
    scheduled = false
    while (running < atOnce && waiting.length) { const batch = waiting.slice(0, size); waiting = waiting.slice(size); void send(batch) }
  }
  return {
    ask: (id: string) => new Promise<T>((resolve, reject) => {
      waiting.push({ id, resolve, reject })
      if (!scheduled) { scheduled = true; setTimeout(next, 0) }
    }),
    /** Drops what has not been sent: its window closed, or its selection changed. */
    stop: () => { const dropped = waiting; waiting = []; for (const item of dropped) item.reject(new ReadStopped()) }
  }
}
