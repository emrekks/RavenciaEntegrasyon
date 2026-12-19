// @vitest-environment node
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { describe, expect, it, vi } from 'vitest'
import { characterCount, collectReleaseNotes, keptReleaseNotes, readReleaseNoteFiles, readReleaseNotes, releaseNoteProblems, releaseNotesPlugin } from './release-notes.mjs'

const file = (name, text = 'Bir satır') => ({ name, text })

describe('release notes', () => {
  it('collects every file as an entry with its id, date and lines, newest first', () => {
    const notes = collectReleaseNotes([
      file('2026-12-17-eski.md', 'Eski satır\n'),
      file('2026-12-18-b-konu.md', '- Birinci satır\r\n\r\n- İkinci satır\n'),
      file('2026-12-18-a-konu.md'),
      file('README.md', 'Kurallar'),
    ])
    expect(notes).toEqual([
      { id: '2026-12-18-b-konu', date: '2026-12-18', lines: ['Birinci satır', 'İkinci satır'] },
      { id: '2026-12-18-a-konu', date: '2026-12-18', lines: ['Bir satır'] },
      { id: '2026-12-17-eski', date: '2026-12-17', lines: ['Eski satır'] },
    ])
  })

  it('keeps only the newest entries', () => {
    const files = Array.from({ length: keptReleaseNotes + 5 }, (_, index) => file(`2026-12-${String(1 + (index % 28)).padStart(2, '0')}-n${index}.md`))
    const notes = collectReleaseNotes(files)
    expect(notes).toHaveLength(keptReleaseNotes)
    expect(notes[0].date).toBe('2026-12-28')
  })

  // The line that turned nine Validate jobs red on 19 Dec 2026 (run 50488173169): 91 characters.
  const tooLong = 'Ürün Bilgilerini Güncelle penceresi sadeleşti: üst yazı, açıklama ve nokta ayraçları kalktı'

  it('names every broken rule of a note file (check:release-note fails on them)', () => {
    const problems = files => releaseNoteProblems(files).join('\n')
    expect(problems([file('notlar.md')])).toMatch(/yyyy-mm-dd-topic/)
    expect(problems([file('2026-12-18-Buyuk.md')])).toMatch(/yyyy-mm-dd-topic/)
    expect(problems([file('2026-12-18-bos.md', '\n\n')])).toMatch(/one to three lines \(found 0\)/)
    expect(problems([file('2026-12-18-uzun.md', 'a\nb\nc\nd')])).toMatch(/one to three lines \(found 4\)/)
    expect(problems([file('2026-12-18-uzun.md', 'x'.repeat(91))])).toMatch(/a line is 91 characters, at most 90/)
    expect(problems([file('2026-12-19-guncelle-penceresi-sade.md', tooLong)])).toMatch(/a line is 91 characters, at most 90/)
    expect(problems([file('2026-12-18-nokta.md', 'Bir · iki')])).toMatch(/middle dot/)
    expect(releaseNoteProblems([file('2026-12-18-iyi.md', '- Bir satır\n- İki satır\n'), file('README.md', 'x'.repeat(200))])).toEqual([])
  })

  it('counts a line in characters, not bytes or UTF-16 units: a decomposed "ü" is one character', () => {
    expect(characterCount('ğüşıöçİ')).toBe(7)
    expect(characterCount('u\u0308')).toBe(1)
    const turkish = 'ş'.repeat(45) + 'u\u0308'.repeat(45)
    expect(characterCount(turkish)).toBe(90)
    expect(releaseNoteProblems([file('2026-12-18-tam.md', turkish)])).toEqual([])
    expect(releaseNoteProblems([file('2026-12-18-tam.md', `${turkish}a`)]).join()).toMatch(/91 characters/)
  })

  it('never stops the build: a broken file is read as far as it can be, a misnamed or empty one is left out', () => {
    const broken = [file('notlar.md'), file('2026-12-18-bos.md', '\n'), file('2026-12-19-guncelle-penceresi-sade.md', tooLong), file('2026-12-18-dort.md', 'a\nb\nc\nd')]
    expect(() => collectReleaseNotes(broken)).not.toThrow()
    expect(collectReleaseNotes(broken)).toEqual([
      { id: '2026-12-19-guncelle-penceresi-sade', date: '2026-12-19', lines: [tooLong] },
      { id: '2026-12-18-dort', date: '2026-12-18', lines: ['a', 'b', 'c', 'd'] },
    ])
  })

  it('warns in the build and still writes the list when a note is broken', () => {
    const folder = mkdtempSync(join(tmpdir(), 'release-notes-'))
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => {})
    try {
      writeFileSync(join(folder, '2026-12-19-uzun.md'), `${tooLong}\n`)
      const config = releaseNotesPlugin(folder).config()
      expect(JSON.parse(config.define.__RV_RELEASE_NOTE_IDS__)).toEqual(['2026-12-19-uzun'])
      expect(warn).toHaveBeenCalledWith(expect.stringMatching(/check:release-note fails on it.*91 characters/))
    } finally {
      warn.mockRestore()
      rmSync(folder, { recursive: true, force: true })
    }
  })

  it('reads a folder, defines the known ids and emits release-notes.json', () => {
    const folder = mkdtempSync(join(tmpdir(), 'release-notes-'))
    try {
      writeFileSync(join(folder, '2026-12-18-yeni.md'), 'Yeni satır\n')
      writeFileSync(join(folder, '2026-12-01-eski.md'), 'Eski satır\n')
      writeFileSync(join(folder, 'not-a-note.txt'), 'ignored')
      expect(readReleaseNotes(folder).map(note => note.id)).toEqual(['2026-12-18-yeni', '2026-12-01-eski'])
      const plugin = releaseNotesPlugin(folder)
      const config = plugin.config()
      expect(JSON.parse(config.define.__RV_RELEASE_NOTE_IDS__)).toEqual(['2026-12-18-yeni', '2026-12-01-eski'])
      const emitted = []
      plugin.generateBundle.call({ emitFile: asset => emitted.push(asset) })
      expect(emitted).toHaveLength(1)
      expect(emitted[0].fileName).toBe('release-notes.json')
      expect(JSON.parse(emitted[0].source)[0]).toEqual({ id: '2026-12-18-yeni', date: '2026-12-18', lines: ['Yeni satır'] })
    } finally {
      rmSync(folder, { recursive: true, force: true })
    }
  })

  it('reads the shipped notes (their rules are check:release-note\'s)', () => {
    expect(readReleaseNotes().length).toBeGreaterThan(0)
    expect(readReleaseNoteFiles().length).toBeGreaterThan(readReleaseNotes().length - 1)
  })
})
