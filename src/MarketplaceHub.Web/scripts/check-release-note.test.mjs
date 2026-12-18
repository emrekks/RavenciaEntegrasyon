// @vitest-environment node
import { describe, expect, it } from 'vitest'
import { changesWhatOwnerSees, isNoteFile, judgeBranch } from './check-release-note.mjs'

const web = 'src/MarketplaceHub.Web/'
const change = (path, status = 'M') => ({ status, path })

describe('release note check', () => {
  it('counts source files of the web the owner can see, not tests, declarations, generated code or other folders', () => {
    for (const path of ['src/app/NewBuildNotice.tsx', 'src/shared/release-notes.ts', 'src/features/x/x.css']) expect(changesWhatOwnerSees(`${web}${path}`), path).toBe(true)
    for (const path of ['src/app/NewBuildNotice.test.tsx', 'src/test/render.tsx', 'src/shared/api/generated/api-types.ts', 'src/vite-env.d.ts', 'src/a/__tests__/b.ts', 'src/a/b.json']) expect(changesWhatOwnerSees(`${web}${path}`), path).toBe(false)
    for (const path of [`${web}scripts/check-size.mjs`, `${web}tests/visual/layout.mjs`, 'src/MarketplaceHub.Api/Program.cs']) expect(changesWhatOwnerSees(path), path).toBe(false)
  })

  it('recognises a note file, not the README or a nested file', () => {
    expect(isNoteFile(`${web}release-notes/2026-12-18-konu.md`)).toBe(true)
    expect(isNoteFile(`${web}release-notes/README.md`)).toBe(false)
    expect(isNoteFile(`${web}release-notes/old/2026-12-18-konu.md`)).toBe(false)
    expect(isNoteFile(`${web}release-notes/2026-12-18-konu.txt`)).toBe(false)
  })

  it('passes a branch with no owner-visible change', () => {
    expect(judgeBranch({ changed: [change(`${web}src/app/A.test.tsx`), change(`${web}scripts/x.mjs`), change('docs/a.md')], messages: ['Tests only'] }).ok).toBe(true)
    expect(judgeBranch({ changed: [], messages: [] }).ok).toBe(true)
  })

  it('fails a branch that changes visible source without a new note', () => {
    const verdict = judgeBranch({ changed: [change(`${web}src/app/A.tsx`), change(`${web}src/app/a.css`)], messages: ['Change A'] })
    expect(verdict.ok).toBe(false)
    expect(verdict.files).toEqual([`${web}src/app/A.tsx`, `${web}src/app/a.css`])
  })

  it('passes when the branch adds a note, but not when it only edits or deletes one, or adds the README', () => {
    const source = change(`${web}src/app/A.tsx`)
    expect(judgeBranch({ changed: [source, change(`${web}release-notes/2026-12-18-a.md`, 'A')], messages: [] }).ok).toBe(true)
    expect(judgeBranch({ changed: [source, change(`${web}release-notes/2026-12-18-a.md`, 'M')], messages: [] }).ok).toBe(false)
    expect(judgeBranch({ changed: [source, change(`${web}release-notes/2026-12-18-a.md`, 'D')], messages: [] }).ok).toBe(false)
    expect(judgeBranch({ changed: [source, change(`${web}release-notes/README.md`, 'A')], messages: [] }).ok).toBe(false)
  })

  it('passes on a "Release note: none" line in any commit message, only as a whole line', () => {
    const changed = [change(`${web}src/app/A.tsx`)]
    expect(judgeBranch({ changed, messages: ['Refactor A\n\nRelease note: none'] }).ok).toBe(true)
    expect(judgeBranch({ changed, messages: ['First', 'Second\n\n  release note: None  \n'] }).ok).toBe(true)
    expect(judgeBranch({ changed, messages: ['Say Release note: none in prose'] }).ok).toBe(false)
    expect(judgeBranch({ changed, messages: ['Release note: none of these'] }).ok).toBe(false)
  })
})
