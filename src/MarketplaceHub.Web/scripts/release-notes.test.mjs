// @vitest-environment node
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { describe, expect, it, vi } from 'vitest'
import { characterCount, collectReleaseHistory, isForEveryone, keptReleaseNotes, newestReleaseNoteDays, parseReleaseNote, readReleaseNoteFiles, releaseNoteProblems, releaseNotesPlugin } from './release-notes.mjs'

const file = (name, text = 'Bir satır') => ({ name, text })

describe('release notes', () => {
  it('collects every file as an entry with its id, date and lines, newest first', () => {
    const notes = collectReleaseHistory([
      file('2026-12-17-eski.md', 'Eski satır\n'),
      file('2026-12-18-b-konu.md', '- Birinci satır\r\n\r\n- İkinci satır\n'),
      file('2026-12-18-a-konu.md'),
      file('README.md', 'Kurallar'),
    ])
    expect(notes.map(({ id, date, lines }) => ({ id, date, lines }))).toEqual([
      { id: '2026-12-18-b-konu', date: '2026-12-18', lines: ['Birinci satır', 'İkinci satır'] },
      { id: '2026-12-18-a-konu', date: '2026-12-18', lines: ['Bir satır'] },
      { id: '2026-12-17-eski', date: '2026-12-17', lines: ['Eski satır'] },
    ])
  })

  it('puts only the newest days into the bundle, one entry a note', () => {
    const files = Array.from({ length: keptReleaseNotes + 5 }, (_, index) => file(`2026-12-${String(1 + (index % 28)).padStart(2, '0')}-n${index}.md`))
    const days = newestReleaseNoteDays(files)
    expect(days).toHaveLength(keptReleaseNotes)
    expect(days[0]).toBe('2026-12-28')
    expect(newestReleaseNoteDays([file('2026-12-18-a.md'), file('2026-12-18-b.md')])).toEqual(['2026-12-18', '2026-12-18'])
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
    expect(collectReleaseHistory(broken).map(({ id, date, lines }) => ({ id, date, lines }))).toEqual([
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
      expect(JSON.parse(config.define.__RV_RELEASE_NOTE_DAYS__).owner).toEqual(['2026-12-19'])
      expect(warn).toHaveBeenCalledWith(expect.stringMatching(/check:release-note fails on it.*91 characters/))
    } finally {
      warn.mockRestore()
      rmSync(folder, { recursive: true, force: true })
    }
  })

  it('reads a folder, defines the days alone and emits the owner\'s list beside the one for everyone', () => {
    const folder = mkdtempSync(join(tmpdir(), 'release-notes-'))
    try {
      writeFileSync(join(folder, '2026-12-18-yeni.md'), 'Kime: Herkes\n\nYeni satır\n')
      writeFileSync(join(folder, '2026-12-01-eski.md'), 'Eski satır\n')
      writeFileSync(join(folder, 'not-a-note.txt'), 'ignored')
      const plugin = releaseNotesPlugin(folder)
      const config = plugin.config()
      // The bundle is read without a session: it carries no name of a note.
      expect(config.define).toEqual({ __RV_RELEASE_NOTE_DAYS__: JSON.stringify({ owner: ['2026-12-18', '2026-12-01'], everyone: ['2026-12-18'] }) })
      const emitted = []
      plugin.generateBundle.call({ emitFile: asset => emitted.push(asset) })
      expect(emitted.map(asset => asset.fileName).sort()).toEqual(['owner/release-notes.json', 'release-notes.json'])
      const list = name => JSON.parse(emitted.find(asset => asset.fileName === name).source)
      expect(list('release-notes.json').map(note => note.id)).toEqual(['2026-12-18-yeni'])
      expect(list('owner/release-notes.json')).toHaveLength(2)
      expect(list('owner/release-notes.json')[1]).toMatchObject({ id: '2026-12-01-eski', category: 'Genel', title: 'Eski satır' })
    } finally {
      rmSync(folder, { recursive: true, force: true })
    }
  })

  it('reads the shipped notes (their rules are check:release-note\'s)', () => {
    expect(collectReleaseHistory(readReleaseNoteFiles()).length).toBeGreaterThan(0)
  })

  const detailed = `Kategori: Faturalar
Tür: Düzeltme
Başlık: Yurt Dışı Adresli Siparişte Fatura
Saat: 14:35

Özet bir
Özet iki

Ayrıntı:
Birinci paragrafın ilk satırı
ve devamı.

İkinci paragraf.
- Madde bir
- Madde iki
  devamı
`

  it('is the owner\'s alone unless it says "Kime: Herkes", and the check names any other word', () => {
    const said = word => file('2026-12-28-a.md', detailed.replace('Saat: 14:35', word === null ? 'Saat: 14:35' : `Kime: ${word}`))
    expect(isForEveryone(said('Herkes'))).toBe(true)
    for (const word of [null, 'Sahip', 'herkes', 'Herkese', '']) expect(isForEveryone(said(word)), String(word)).toBe(false)
    for (const word of [null, 'Sahip', 'Herkes']) expect(releaseNoteProblems([said(word)]), String(word)).toEqual([])
    expect(releaseNoteProblems([said('Herkese')]).join()).toMatch(/Kime must be one of: Herkes, Sahip \(found "Herkese"\)/)
  })

  it('reads the header, the short lines and the details of a detailed note', () => {
    const parsed = { category: 'Faturalar', kind: 'Düzeltme', title: 'Yurt Dışı Adresli Siparişte Fatura', time: '14:35', lines: ['Özet bir', 'Özet iki'],
      details: ['Birinci paragrafın ilk satırı ve devamı.', 'İkinci paragraf.', '- Madde bir', '- Madde iki devamı'] }
    expect(parseReleaseNote(detailed)).toEqual(parsed)
    expect(parseReleaseNote(`\uFEFF${detailed.replaceAll('\n', '\r\n')}`)).toEqual(parsed)
    expect(collectReleaseHistory([file('2026-12-26-a.md', detailed)])).toEqual([{ id: '2026-12-26-a', date: '2026-12-26', ...parsed, time: '14:35', at: '2026-12-26T14:35+03:00' }])
  })

  it('keeps the time a note says, and none for a wrong one, which the check names', () => {
    const timed = detailed.replace('14:35', '20:56')
    expect(collectReleaseHistory([file('2026-12-26-a.md', timed)])[0].time).toBe('20:56')
    expect(releaseNoteProblems([file('2026-12-26-a.md', timed)])).toEqual([])
    for (const wrong of ['Saat: 24:00\n', 'Saat: 9:5\n']) {
      const text = detailed.replace('Saat: 14:35\n', wrong)
      expect(collectReleaseHistory([file('2026-12-26-a.md', text)])[0]).not.toHaveProperty('time')
      expect(releaseNoteProblems([file('2026-12-26-a.md', text)]).join()).toContain('Saat must be')
    }
    const none = detailed.replace('Saat: 14:35\n', '')
    expect(releaseNoteProblems([file('2026-12-26-a.md', none)])).toEqual([])
    expect(collectReleaseHistory([file('2026-12-26-a.md', none)])[0]).not.toHaveProperty('time')
  })

  it('shows the server\'s recorded time before the note\'s own, and the note\'s own where the record has none', () => {
    const notes = [file('2026-12-26-a.md', detailed)]
    const time = times => collectReleaseHistory(notes, times)[0].time
    expect(time({ '2026-12-26-a': '18:05' })).toBe('18:05')
    expect(time({ '2026-12-26-a': '27.12 09:00' })).toBe('09:00')
    expect(collectReleaseHistory(notes, { '2026-12-26-a': '27.12 09:00' })[0].at).toBe('2026-12-27T09:00+03:00')
    expect(collectReleaseHistory([file('2026-12-31-a.md', detailed)], { '2026-12-31-a': '01.01 00:10' })[0].at).toBe('2027-01-01T00:10+03:00')
    for (const record of [{}, { '2026-12-26-a': '' }, { '2026-12-26-a': 'bozuk' }]) expect(time(record)).toBe('14:35')
    const nextDay = [file('2026-12-26-a.md', detailed.replace('14:35', '27.12 00:59'))]
    expect(collectReleaseHistory(nextDay)[0]).toMatchObject({ time: '00:59', at: '2026-12-27T00:59+03:00' })
    expect(releaseNoteProblems(nextDay)).toEqual([])
  })

  it('falls back for a short note and for a header that is wrong, and keeps "Sorunlar: …" a short line', () => {
    const fallback = { category: 'Genel', kind: 'İyileştirme', title: 'Sorunlar: kısa', lines: ['Sorunlar: kısa', 'İki'], details: ['Sorunlar: kısa', 'İki'] }
    expect(collectReleaseHistory([file('2026-12-18-a.md', 'Sorunlar: kısa\nİki\n')])[0]).toMatchObject(fallback)
    expect(collectReleaseHistory([file('2026-12-18-a.md', 'Kategori: Yok Böyle\nTür:\nBaşlık:\n\nSorunlar: kısa\nİki\n')])[0]).toMatchObject(fallback)
  })

  it('takes a text written beside "Ayrıntı:" as the first paragraph, whatever the date', () => {
    const parsed = parseReleaseNote('Kısa satır\n\nAyrıntı: Uzun anlatım\nsürüyor.\n- Madde\n')
    expect(parsed).toMatchObject({ lines: ['Kısa satır'], details: ['Uzun anlatım sürüyor.', '- Madde'] })
  })

  it('keeps every note in the history, past the bundle\'s limit', () => {
    const files = Array.from({ length: keptReleaseNotes + 5 }, (_, index) => file(`2026-12-18-n${index}.md`))
    expect(collectReleaseHistory(files)).toHaveLength(keptReleaseNotes + 5)
  })

  it('asks the header and the details of notes from 26 December on, not of earlier ones', () => {
    expect(releaseNoteProblems([file('2026-12-25-a.md')])).toEqual([])
    const missing = releaseNoteProblems([file('2026-12-26-a.md')]).join('\n')
    for (const part of [/Kategori must be/, /Tür must be/, /Başlık is missing/, /at least one paragraph/]) expect(missing).toMatch(part)
    expect(releaseNoteProblems([file('2026-12-26-a.md', detailed)])).toEqual([])
    expect(releaseNoteProblems([file('2027-01-02-a.md', detailed.replace(/Ayrıntı:[^]*/, 'Ayrıntı:\n- Yalnız madde\n'))]).join()).toMatch(/at least one paragraph/)
  })

  it('checks a written header, the title and the details whatever the date', () => {
    const problems = (from, to) => releaseNoteProblems([file('2026-12-20-a.md', detailed.replace(from, to))]).join('\n')
    expect(problems('Faturalar', 'Fatura')).toMatch(/Kategori must be one of.*found "Fatura"/)
    expect(problems('Düzeltme', 'Hata')).toMatch(/Tür must be one of.*found "Hata"/)
    expect(problems(/Başlık: .*/, `Başlık: ${'A'.repeat(71)}`)).toMatch(/71 characters, at most 70/)
    expect(problems(/Başlık: .*/, 'Başlık: Yurt dışı Fatura')).toMatch(/Title Case \("dışı"\)/)
    expect(problems(/Başlık: .*/, 'Başlık: Stok ve Fiyat iPhone’a da Geliyor')).toBe('')
    expect(problems('İkinci paragraf.', 'İkinci · paragraf.')).toMatch(/middle dot/)
  })
})
