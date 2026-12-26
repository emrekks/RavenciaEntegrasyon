// Runs jobs with `workers` at a time. A job may add more (`add`): they go first, and an idle worker waits for them while any job
// still runs. The phone checks give the openers of a route out in groups this way, so one long route (products, reports) is not
// left to a single worker while the others have nothing to do.
export async function runPool(jobs, workers, run) {
  const queue = [...jobs]
  let running = 0
  let wake = []
  const wakeAll = () => { const waiting = wake; wake = []; for (const go of waiting) go() }
  const add = more => { queue.unshift(...more); wakeAll() }
  await Promise.all(Array.from({ length: workers }, async () => {
    for (;;) {
      if (!queue.length) {
        if (!running) return
        await new Promise(go => wake.push(go))
        continue
      }
      const job = queue.shift()
      running += 1
      try { await run(job, add) } finally { running -= 1; wakeAll() }
    }
  }))
}

/** `list` in groups of `size`, in order. */
export function groupsOf(list, size) {
  return Array.from({ length: Math.ceil(list.length / size) }, (_, index) => list.slice(index * size, (index + 1) * size))
}
