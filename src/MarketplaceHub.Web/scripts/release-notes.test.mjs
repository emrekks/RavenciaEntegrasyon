// @vitest-environment node
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { describe, expect, it } from 'vitest'
import { collectReleaseNotes, keptReleaseNotes, readReleaseNotes, releaseNotesPlugin } from './release-notes.mjs'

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

  it('stops the build on a file that breaks the rules', () => {
    expect(() => collectReleaseNotes([file('notlar.md')])).toThrow(/yyyy-mm-dd-topic/)
    expect(() => collectReleaseNotes([file('2026-12-18-Buyuk.md')])).toThrow(/yyyy-mm-dd-topic/)
    expect(() => collectReleaseNotes([file('2026-12-18-bos.md', '\n\n')])).toThrow(/one to three/)
    expect(() => collectReleaseNotes([file('2026-12-18-uzun.md', 'a\nb\nc\nd')])).toThrow(/one to three/)
    expect(() => collectReleaseNotes([file('2026-12-18-uzun.md', 'x'.repeat(91))])).toThrow(/longer than 90/)
    expect(() => collectReleaseNotes([file('2026-12-18-nokta.md', 'Bir · iki')])).toThrow(/middle dot/)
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

  it('the shipped notes follow the rules', () => {
    expect(readReleaseNotes().length).toBeGreaterThan(0)
  })
})
