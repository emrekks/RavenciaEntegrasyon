import { afterEach, describe, expect, it, vi } from 'vitest'
import { countReleases, markReleasesSeen, onReleasesSeen, unseenReleases } from './release-notes-seen'
import { clearPersonalStorage, setStorageScope } from './storage-scope'

afterEach(() => { localStorage.clear(); setStorageScope(null, null) })
const counts = { '2026-12-22': 2, '2026-12-23': 3, '2026-12-24': 1 }

describe('the releases a person has opened', () => {
  it('counts the notes of each day by their ids', () => {
    expect(countReleases(['2026-12-24-a', '2026-12-23-b', '2026-12-23-a'])).toEqual({ '2026-12-24': 1, '2026-12-23': 2 })
    expect(unseenReleases({})).toEqual([])
  })

  it('has only the newest unseen before the first opening, and none after it was opened', () => {
    expect(unseenReleases(counts)).toEqual(['2026-12-24'])
    markReleasesSeen(['2026-12-24'], counts)
    expect(unseenReleases(counts)).toEqual([])
  })

  it('shows later releases, and a day that has grown since; each goes when it is opened, the others stay', () => {
    markReleasesSeen(['2026-12-24'], counts)
    const later = { ...counts, '2026-12-24': 2, '2026-12-25': 1, '2026-12-26': 4 }
    expect(unseenReleases(later)).toEqual(['2026-12-26', '2026-12-25', '2026-12-24'])
    markReleasesSeen(['2026-12-26'], later)
    expect(unseenReleases(later)).toEqual(['2026-12-25', '2026-12-24'])
    markReleasesSeen(['2026-12-25', '2026-12-24'], later)
    expect(unseenReleases(later)).toEqual([])
  })

  it('tells who listens once, and nothing when there was nothing new to mark', () => {
    const heard = vi.fn()
    const stop = onReleasesSeen(heard)
    markReleasesSeen(['2026-12-24'], counts)
    markReleasesSeen(['2026-12-24'], counts)
    stop()
    expect(heard).toHaveBeenCalledTimes(1)
  })

  it('is kept per person, outlasts sign-out, and a broken entry reads as never opened', () => {
    setStorageScope('t', 'u1')
    markReleasesSeen(['2026-12-24'], counts)
    setStorageScope('t', 'u2')
    expect(unseenReleases(counts)).toEqual(['2026-12-24'])
    clearPersonalStorage()
    setStorageScope('t', 'u1')
    expect(unseenReleases(counts)).toEqual([])
    localStorage.setItem('rv-release-notes-seen@t:u1', '{broken')
    expect(unseenReleases(counts)).toEqual(['2026-12-24'])
  })

  it('stays bounded: only the newest days are kept, older ones count as seen', () => {
    const many = Object.fromEntries(Array.from({ length: 90 }, (_, index) => [new Date(Date.UTC(2027, 0, 1 + index)).toISOString().slice(0, 10), 1]))
    markReleasesSeen(Object.keys(many), many)
    expect(Object.keys(JSON.parse(localStorage.getItem('rv-release-notes-seen@anonymous')!))).toHaveLength(60)
    expect(unseenReleases(many)).toEqual([])
  })
})
