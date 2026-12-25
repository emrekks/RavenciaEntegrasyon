// @vitest-environment node
import { describe, expect, it } from 'vitest'
import { changesWhatOwnerSees, isNoteFile, judgeBranch, parseLog } from './check-release-note.mjs'

const web = 'src/MarketplaceHub.Web/'
const change = (path, status = 'M') => ({ status, path })
const commit = (sha, message, files, merge = false) => ({ sha: sha.padEnd(40, '0'), message, files, merge })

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
    expect(judgeBranch({ changed: [change(`${web}src/app/A.test.tsx`), change(`${web}scripts/x.mjs`), change('docs/a.md')], commits: [commit('a1', 'Tests only', [`${web}src/app/A.test.tsx`])] }).ok).toBe(true)
    expect(judgeBranch({ changed: [], commits: [] }).ok).toBe(true)
  })

  it('fails a branch that changes visible source without a new note', () => {
    const verdict = judgeBranch({ changed: [change(`${web}src/app/A.tsx`), change(`${web}src/app/a.css`)], commits: [commit('a1', 'Change A', [`${web}src/app/A.tsx`, `${web}src/app/a.css`])] })
    expect(verdict.ok).toBe(false)
    expect(verdict.files).toEqual([`${web}src/app/A.tsx`, `${web}src/app/a.css`])
  })

  it('passes when the branch adds a note, but not when it only edits or deletes one, or adds the README', () => {
    const source = change(`${web}src/app/A.tsx`)
    expect(judgeBranch({ changed: [source, change(`${web}release-notes/2026-12-18-a.md`, 'A')], commits: [] }).ok).toBe(true)
    expect(judgeBranch({ changed: [source, change(`${web}release-notes/2026-12-18-a.md`, 'M')], commits: [] }).ok).toBe(false)
    expect(judgeBranch({ changed: [source, change(`${web}release-notes/2026-12-18-a.md`, 'D')], commits: [] }).ok).toBe(false)
    expect(judgeBranch({ changed: [source, change(`${web}release-notes/README.md`, 'A')], commits: [] }).ok).toBe(false)
  })

  describe('the "Release note: none" line', () => {
    const a = `${web}src/app/A.tsx`
    const b = `${web}src/app/B.tsx`

    it('counts only as a whole line', () => {
      const judge = message => judgeBranch({ changed: [change(a)], commits: [commit('a1', message, [a])] }).ok
      expect(judge('Refactor A\n\nRelease note: none')).toBe(true)
      expect(judge('Second\n\n  release note: None  \n')).toBe(true)
      expect(judge('Say Release note: none in prose')).toBe(false)
      expect(judge('Release note: none of these')).toBe(false)
    })

    it('frees the files of its own commit and no others', () => {
      const quiet = commit('a1', 'Refactor A\n\nRelease note: none', [a])
      expect(judgeBranch({ changed: [change(a), change(b)], commits: [quiet, commit('b1', 'Change B', [b])] })).toMatchObject({ ok: false, files: [b] })
      expect(judgeBranch({ changed: [change(a)], commits: [quiet, commit('b1', 'Change A', [a])] })).toMatchObject({ ok: false, files: [a] })
      expect(judgeBranch({ changed: [change(a), change(b)], commits: [quiet, commit('b1', 'Move B\n\nRelease note: none', [b])] }).ok).toBe(true)
    })

    it('does not ask for a file the branch changed and put back', () => {
      expect(judgeBranch({ changed: [change(a)], commits: [commit('a1', 'x\n\nRelease note: none', [a]), commit('b1', 'Try B', [b]), commit('b2', 'Undo B', [b])] }).ok).toBe(true)
    })

    it('frees an earlier commit named by its sha', () => {
      const first = commit('abc1234', 'Refactor A', [a])
      expect(judgeBranch({ changed: [change(a)], commits: [commit('ffff', 'Empty\n\nRelease note: none abc1234', []), first] }).ok).toBe(true)
      expect(judgeBranch({ changed: [change(a)], commits: [commit('ffff', 'Empty\n\nRelease note: none abc9999', []), first] }).ok).toBe(false)
      expect(judgeBranch({ changed: [change(a)], commits: [commit('ffff', 'Empty\n\nRelease note: none', []), first] }).ok).toBe(false)
    })

    it('reads a train and a merge of main: merges repeat their parents, a merge\'s own change counts', () => {
      const quiet = commit('a1', 'Refactor A\n\nRelease note: none', [a])
      expect(judgeBranch({ changed: [change(a)], commits: [commit('e1', 'Ship train: codex/a codex/x', [], true), quiet] }).ok).toBe(true)
      expect(judgeBranch({ changed: [change(a)], commits: [commit('e1', "Merge branch 'main' into codex/a", [a], true), quiet] }).ok).toBe(true)
      expect(judgeBranch({ changed: [change(a), change(b)], commits: [commit('e1', 'Merge', [b], true), quiet] })).toMatchObject({ ok: false, files: [b] })
      expect(judgeBranch({ changed: [change(a), change(b)], commits: [commit('e1', 'Ship train: codex/a codex/b', [], true), quiet, commit('b1', 'Change B', [b])] })).toMatchObject({ ok: false, files: [b] })
    })
  })

  it('reads the commits out of git log', () => {
    const log = '\x01aa\x02p1\x02First\n\nRelease note: none\n\x03\n\nsrc/x.ts\nsrc/y.ts\n\x01bb\x02p1 p2\x02Merge\n\x03\n'
    expect(parseLog(log)).toEqual([
      { sha: 'aa', merge: false, message: 'First\n\nRelease note: none\n', files: ['src/x.ts', 'src/y.ts'] },
      { sha: 'bb', merge: true, message: 'Merge\n', files: [] },
    ])
  })
})
