import { readdirSync, readFileSync } from 'node:fs'
import { join, relative } from 'node:path'
import { describe, expect, it } from 'vitest'

// A list that keeps the previous answer while a new question is read (keepPreviousData, placeholderData) has to show that
// it is the previous one (shared/stale.ts). Held for the screens listed here: their numbers belong to the filter on screen.
const features = join(import.meta.dirname, '../features')
const screens = ['reports', 'operations', 'questions']
const files = directory => readdirSync(directory, { withFileTypes: true }).flatMap(entry => {
  const full = join(directory, entry.name)
  return entry.isDirectory() ? files(full) : /(?<!\.test)\.tsx$/.test(entry.name) ? [full] : []
})

describe('screens that keep the previous answer while reading', () => {
  it('mark it as stale', () => {
    const keeping = screens.flatMap(screen => files(join(features, screen))).filter(file => /keepPreviousData|placeholderData:/.test(readFileSync(file, 'utf8')))
    expect(keeping.length).toBeGreaterThan(10)
    expect(keeping.filter(file => !readFileSync(file, 'utf8').includes('staleArea(')).map(file => relative(features, file))).toEqual([])
  })
})
