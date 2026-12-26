import { QueryClient, QueryObserver } from '@tanstack/react-query'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { categoryRequirementsStaleTimeMs } from './category-requirements-query'

afterEach(() => vi.useRealTimers())

describe('category requirements query', () => {
  // An opening is an observer, as useQuery makes one; a closed window's answer is kept for the client's gcTime (5 minutes).
  it('does not read again on a reopening soon after, and reads again when a mapping change invalidates it', async () => {
    vi.useFakeTimers()
    const client = new QueryClient()
    let reads = 0
    const open = () => new QueryObserver(client, { queryKey: ['category-requirements', 'c1'], queryFn: async () => ++reads, staleTime: categoryRequirementsStaleTimeMs }).subscribe(() => {})
    const close = open()
    await vi.advanceTimersByTimeAsync(0)
    close()
    await vi.advanceTimersByTimeAsync(4 * 60_000)
    const again = open()
    await vi.advanceTimersByTimeAsync(0)
    expect(reads).toBe(1)
    await client.invalidateQueries({ queryKey: ['category-requirements'] })
    expect(reads).toBe(2)
    again()
    client.clear()
  })
})
