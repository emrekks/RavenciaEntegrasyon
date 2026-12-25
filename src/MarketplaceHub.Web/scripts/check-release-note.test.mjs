// @vitest-environment node
import { execFileSync } from 'node:child_process'
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { dirname, join } from 'node:path'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { changesWhatOwnerSees, isNoteFile, judgeBranch, readBranch } from './check-release-note.mjs'

const web = 'src/MarketplaceHub.Web/'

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

  describe('on a real repository', () => {
    const a = `${web}src/app/A.tsx`
    const b = `${web}src/app/B.tsx`
    const note = `${web}release-notes/2026-12-18-a.md`
    const lines = (...changed) => Array.from({ length: 30 }, (_, index) => (changed.includes(index) ? `changed ${index}` : `line ${index}`)).join('\n') + '\n'
    const none = '\n\nRelease note: none'
    let folder = ''
    const git = (...args) => execFileSync('git', ['-c', 'user.name=t', '-c', 'user.email=t@example.invalid', '-c', 'commit.gpgsign=false', ...args], { cwd: folder, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }).trim()
    const write = (path, text) => { mkdirSync(dirname(join(folder, path)), { recursive: true }); writeFileSync(join(folder, path), text) }
    const commit = (message, files = {}) => {
      for (const [path, text] of Object.entries(files)) if (text === null) git('rm', '-q', path); else write(path, text)
      git('add', '-A')
      git('commit', '-q', '--allow-empty', '-m', message)
      return git('rev-parse', 'HEAD')
    }
    const start = (name, from = 'main') => git('checkout', '-q', '-b', name, from)
    // The train as .github/ship/train.sh builds it: main and every branch as parents, the tree of merging them in turn.
    const train = (...branches) => {
      let current = git('rev-parse', 'main')
      for (const branch of branches) current = git('commit-tree', git('merge-tree', '--write-tree', current, branch), '-p', current, '-p', branch, '-m', 'train step')
      return git('commit-tree', `${current}^{tree}`, ...['main', ...branches].flatMap(parent => ['-p', git('rev-parse', parent)]), '-m', 'Ship train: x')
    }
    const judge = (head = 'HEAD') => judgeBranch(readBranch(git('merge-base', 'main', head), head, folder))

    beforeEach(() => {
      folder = mkdtempSync(join(tmpdir(), 'release-note-'))
      git('init', '-q', '-b', 'main')
      commit('Start', { [a]: lines(), [b]: lines(), 'docs/x.md': 'x', [note.replace('-a.md', '-old.md')]: 'old' })
      start('codex/a')
    })
    afterEach(() => { rmSync(folder, { recursive: true, force: true }) })

    it('passes a branch with no visible change, fails one with a visible change and no note', () => {
      expect(judge().ok).toBe(true)
      commit('Tests only', { [`${web}src/app/A.test.tsx`]: 'x', 'docs/x.md': 'y' })
      expect(judge().ok).toBe(true)
      const sha = commit('Change', { [a]: lines(1), [b]: null })
      expect(judge()).toMatchObject({ ok: false, files: [a, b], commits: [sha] })
    })

    it('passes when the branch adds a note, not when it edits or deletes one or adds the README', () => {
      commit('Change', { [a]: lines(1), [note.replace('-a.md', '-old.md')]: 'edited', [`${web}release-notes/README.md`]: 'x' })
      expect(judge().ok).toBe(false)
      commit('Note', { [note]: 'x' })
      expect(judge().ok).toBe(true)
    })

    it('reads "Release note: none" only as a whole line', () => {
      for (const [message, ok] of [[`Refactor${none}`, true], ['Second\n\n  release note: None  \n', true], ['Say Release note: none in prose', false], ['Release note: none of these', false]]) {
        git('checkout', '-q', '-B', 'codex/line', 'main')
        commit(message, { [a]: lines(1) })
        expect(judge().ok, message).toBe(ok)
      }
    })

    it('frees its own commit and no others, a commit pushed without the line by its sha', () => {
      commit(`Refactor A${none}`, { [a]: lines(1) })
      expect(judge().ok).toBe(true)
      const second = commit('Change A again', { [a]: lines(1, 20) })
      expect(judge()).toMatchObject({ ok: false, files: [a], commits: [second] })
      commit(`Empty${none}`)
      expect(judge().ok).toBe(false)
      commit(`Named${none} ${second.slice(0, 9)}`)
      expect(judge().ok).toBe(true)
    })

    describe('a change that was taken back', () => {
      it('needs nothing, before, between or after freed commits', () => {
        commit('Try', { [a]: lines(1) })
        commit('Undo', { [a]: lines() })
        commit(`Refactor${none}`, { [a]: lines(9) })
        expect(judge().ok).toBe(true)
        commit('Try more', { [a]: lines(9, 15) })
        commit('And more', { [a]: lines(9, 15, 16) })
        expect(judge().ok).toBe(false)
        commit('Undo both', { [a]: lines(9) })
        expect(judge().ok).toBe(true)
      })

      it('does not make a freed change of another branch red in a train', () => {
        commit(`Refactor${none}`, { [a]: lines(9) })
        start('codex/b')
        commit('Try', { [a]: lines(1) })
        commit('Undo', { [a]: lines() })
        expect(judge(train('codex/a', 'codex/b')).ok).toBe(true)
        const kept = commit('Change', { [a]: lines(25) })
        expect(judge(train('codex/a', 'codex/b'))).toMatchObject({ ok: false, files: [a], commits: [kept] })
      })

      it('still needs the note while part of it is left, and does not free the undoing of a change main made', () => {
        const kept = commit('Try', { [a]: lines(1, 2) })
        const partly = commit('Undo half', { [a]: lines(1) })
        commit(`Refactor${none}`, { [a]: lines(1, 9) })
        expect(judge()).toMatchObject({ ok: false, commits: expect.arrayContaining([kept, partly]) })

        git('checkout', '-q', 'main')
        commit('Main changes B', { [b]: lines(5) })
        start('codex/undo', 'main~1')
        commit('Docs', { 'docs/y.md': 'y' })
        git('merge', '-q', '--no-edit', 'main')
        const undo = commit("Put B back to what the branch started from", { [b]: lines() })
        expect(judge()).toMatchObject({ ok: false, files: [b], commits: [undo] })
      })
    })

    describe('a file that main renamed', () => {
      const z = `${web}src/app/Z.tsx`
      const mainRenames = () => {
        git('checkout', '-q', 'main')
        commit('Rename A', { [a]: null, [z]: lines(28) })
        git('checkout', '-q', 'codex/a')
      }

      it('keeps the freedom of the commits under its old name, in the branch and in a train', () => {
        commit(`Refactor${none}`, { [a]: lines(3) })
        mainRenames()
        expect(judge(train('codex/a')).ok).toBe(true)
        git('merge', '-q', '--no-edit', 'main')
        expect(git('show', `HEAD:${z}`)).toBe(lines(3, 28).trim())
        expect(judge().ok).toBe(true)
      })

      it('keeps their need of a note too', () => {
        const change = commit('Change', { [a]: lines(3) })
        mainRenames()
        expect(judge(train('codex/a'))).toMatchObject({ ok: false, files: [z], commits: [change] })
        git('merge', '-q', '--no-edit', 'main')
        expect(judge()).toMatchObject({ ok: false, files: [z], commits: [change] })
      })
    })

    it('a rename the branch makes is judged like any change', () => {
      const z = `${web}src/app/Z.tsx`
      const change = commit('Change', { [a]: lines(3) })
      commit(`Rename${none}`, { [a]: null, [z]: lines(3) })
      expect(judge().commits).toEqual([change])
      commit(`Named${none} ${change.slice(0, 9)}`)
      expect(judge().ok).toBe(true)
    })

    it('asks a merge that changed a file itself, not one that only joins its sides or settles a conflict in a freed file', () => {
      commit(`Refactor${none}`, { [a]: lines(3) })
      git('checkout', '-q', 'main')
      commit('Main', { [a]: lines(4), [b]: lines(5) })
      git('checkout', '-q', 'codex/a')
      try { git('merge', '-q', '--no-edit', 'main') } catch { /* the conflict in A */ }
      write(a, lines(3, 4))
      git('add', '-A')
      git('commit', '-q', '-m', 'Merge main')
      expect(judge().ok).toBe(true)
      write(b, lines())
      git('add', '-A')
      git('commit', '-q', '--amend', '-m', 'Merge main, B as it was')
      expect(judge()).toMatchObject({ ok: false, files: [b] })
    })
  })
})
