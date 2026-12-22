import { afterEach, expect, it, vi } from 'vitest'
import { bootReadsKey, finishRecording, recordReadsFor } from '../boot'
import { hubApi } from './client'

afterEach(() => { vi.unstubAllGlobals(); finishRecording(); localStorage.clear() })

it('a read marked notForNextLoad is sent as usual and not kept for the next load of the address', async () => {
  const fetch = vi.fn((url: string, init?: RequestInit) => { void url; void init; return Promise.resolve(new Response('{}', { headers: { 'content-type': 'application/json' } })) })
  vi.stubGlobal('fetch', fetch)
  recordReadsFor('/dashboard')
  await hubApi('/dashboard/performance?dateFrom=a')
  await hubApi('/dashboard/performance?dateFrom=b', { notForNextLoad: true })
  finishRecording()
  expect(fetch.mock.calls.map(call => call[0])).toEqual(['/api/v1/dashboard/performance?dateFrom=a', '/api/v1/dashboard/performance?dateFrom=b'])
  expect(fetch.mock.calls[1][1]).not.toHaveProperty('notForNextLoad')
  expect(JSON.parse(localStorage.getItem(bootReadsKey)!).reads['/dashboard']).toEqual(['/api/v1/dashboard/performance?dateFrom=a'])
})
