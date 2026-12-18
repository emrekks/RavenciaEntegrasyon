import { afterEach, describe, expect, it, vi } from 'vitest'
import { cleanup, click, render, type } from '../../../test/render'
import { draftsKeptAfterSave, failedLocalIds, groupSavedSelections, rebaseSelections, runInBatches, selectionsDiffer, valueDraftOperations, webColorDraftSelections, webColorSelectionsFromDraft, withoutFailedRow } from './value-drafts'
import { ValuePicker, pickerOptions, rankPickerMatches } from './ValuePicker'

afterEach(cleanup)

describe('value drafts', () => {
  const saved = [{ localId: 'red', externalId: 'r1', version: 3, snapshotId: 'snap' }, { localId: 'navy', externalId: 'r2', version: 1, snapshotId: 'old' }]

  it('plans removals of dropped pairs and the new or outdated pairs, skipping values the list no longer has', () => {
    const operations = valueDraftOperations({ valueScope: 'c/renk', fieldName: 'Renk', saved, snapshotId: 'snap', knownExternalIds: ['r1', 'r2', 'r3'],
      selections: { r2: ['navy'], r3: ['red'], gone: ['blue'] } })
    expect(operations).toEqual([
      { kind: 'DELETE', valueScope: 'c/renk', localId: 'red', externalId: 'r1', version: 3 },
      { kind: 'PUT', valueScope: 'c/renk', localId: 'navy', externalId: 'r2', snapshotId: 'snap', version: 1 },
      { kind: 'PUT', valueScope: 'c/renk', localId: 'red', externalId: 'r3', snapshotId: 'snap', version: null }
    ])
  })

  it('keeps after Kaydet only the drafts of fields with a refused request', async () => {
    const renk = { valueScope: 'c/renk', fieldName: 'Renk', saved, snapshotId: 'snap', knownExternalIds: ['r1', 'r2', 'r3'], selections: { r3: ['red'] } }
    const beden = { valueScope: 'c/beden', fieldName: 'Beden', saved: [], snapshotId: 'snap', knownExternalIds: ['s'], selections: { s: ['small'] } }
    const operations = [renk, beden].flatMap(valueDraftOperations)
    // One of Renk's requests is refused (a version conflict); Beden's goes through.
    const result = await runInBatches(operations, 4, async operation => { if (operation.valueScope === 'c/renk' && operation.kind === 'PUT') throw new Error('409') })
    const kept = draftsKeptAfterSave([renk, beden], result.failures.map(failure => failure.item))
    expect([...kept.keys()]).toEqual(['c/renk'])
    // The draft is kept as it was, with the refused pair named for its row.
    expect(kept.get('c/renk')).toEqual({ ...renk, failed: [{ localId: 'red', externalId: 'r3' }] })
    expect(draftsKeptAfterSave([renk, beden], []).size).toBe(0)
  })

  it('marks the rows of refused pairs until the user changes them', () => {
    const failed = [{ localId: 'red', externalId: 'r3' }, { localId: 'red', externalId: 'r1' }, { localId: 'navy', externalId: 'r2' }]
    expect([...failedLocalIds(failed)]).toEqual(['red', 'navy'])
    expect(failedLocalIds(undefined).size).toBe(0)
    expect(withoutFailedRow(failed, 'red')).toEqual([{ localId: 'navy', externalId: 'r2' }])
    // A row that was not refused leaves the list as it is.
    expect(withoutFailedRow(failed, 'blue')).toBe(failed)
  })

  it('tells a changed choice from the saved one', () => {
    const grouped = groupSavedSelections(saved)
    expect(selectionsDiffer({ r1: ['red'], r2: ['navy'] }, grouped)).toBe(false)
    expect(selectionsDiffer({ r1: ['red'] }, grouped)).toBe(true)
  })

  it('lets untouched values follow the server and keeps the ones the user changed', () => {
    const baseline = { r1: ['red'] }
    const server = { r1: ['red'], r2: ['navy'], r4: ['blue'] }
    // the user moved red to r3 and cleared nothing else; the server added navy and blue meanwhile
    expect(rebaseSelections({ r3: ['red'] }, baseline, server)).toEqual({ r3: ['red'], r2: ['navy'], r4: ['blue'] })
    expect(rebaseSelections(baseline, baseline, server)).toEqual(server)
    // a value the user picked themselves is not overwritten by a different server pair
    expect(rebaseSelections({ r1: ['red'], r5: ['blue'] }, baseline, server)).toEqual({ r1: ['red'], r5: ['blue'], r2: ['navy'] })
  })

  it('attempts every request and reports the refused ones', async () => {
    const result = await runInBatches([1, 2, 3, 4, 5], 2, async item => { if (item === 4) throw new Error('refused') })
    expect(result.saved).toBe(4)
    expect(result.failures.map(failure => failure.item)).toEqual([4])
  })
})

describe('value picker', () => {
  it('searches the marketplace values with Turkish letters and punctuation folded, and clears a choice', () => {
    const onChange = vi.fn()
    const options = pickerOptions([{ externalId: 'a', name: 'Kırık Beyaz' }, { externalId: 'b', name: 'Lacivert - Kahverengi' }, { externalId: 'c', name: 'Siyah' }])
    render(<ValuePicker value="" options={options} label="Renk" onChange={onChange} />)
    const trigger = document.querySelector<HTMLButtonElement>('.vp-trigger')!
    expect(trigger.classList.contains('is-empty')).toBe(true)
    click(trigger)
    type(document.querySelector<HTMLInputElement>('.vp-search')!, 'kirik')
    expect(Array.from(document.querySelectorAll('.vp-list [role="option"]')).map(item => item.textContent)).toEqual(['Kırık Beyaz'])
    type(document.querySelector<HTMLInputElement>('.vp-search')!, 'lacivert kahve')
    click(document.querySelector<HTMLButtonElement>('.vp-list [role="option"]')!)
    expect(onChange).toHaveBeenCalledWith('b')
  })

  // 26 Oct 2026 (live): Escape in the list also closed the mapping window around it, and its unsaved choices.
  it('closes only the list on Escape, so the window around it stays open', () => {
    const windowEscape = vi.fn()
    document.addEventListener('keydown', windowEscape)
    render(<ValuePicker value="" options={pickerOptions([{ externalId: 'a', name: 'Siyah' }])} label="Renk" onChange={() => undefined} />)
    click(document.querySelector<HTMLButtonElement>('.vp-trigger')!)
    document.querySelector<HTMLInputElement>('.vp-search')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }))
    document.removeEventListener('keydown', windowEscape)
    expect(windowEscape).not.toHaveBeenCalled()
  })

  // 26 Oct 2026 (live): "sarı" listed 682 values A–Z and "Sarı" itself was past the first two hundred.
  it('lists the searched value first, then values starting with it, then values with it as a word', () => {
    const options = pickerOptions([...Array.from({ length: 300 }, (_, index) => ({ externalId: `c${index}`, name: `${String(index).padStart(3, '0')}S-Sarı` })),
      { externalId: 'mavi-sari', name: 'Açık Mavi - Sarı' }, { externalId: 'sari-beyaz', name: 'Sarı - Beyaz' }, { externalId: 'sari', name: 'Sarı' }, { externalId: 'sarimsi', name: 'Sarımsı' }])
    expect(rankPickerMatches(options, 'sari').slice(0, 4).map(option => option.label)).toEqual(['Sarı', 'Sarı - Beyaz', 'Sarımsı', '000S-Sarı'])
    expect(rankPickerMatches(options, 'sari')).toHaveLength(304)
  })

  it('draws only the first three hundred values of a long list, A–Z, and asks for letters for the rest', () => {
    const options = pickerOptions(Array.from({ length: 1500 }, (_, index) => ({ externalId: `v${index}`, name: `Renk ${index}` })))
    render(<ValuePicker value="v3" options={options} label="Renk" onChange={() => undefined} />)
    click(document.querySelector<HTMLButtonElement>('.vp-trigger')!)
    const drawn = [...document.querySelectorAll('.vp-list [role="option"]')].map(item => item.textContent)
    expect(drawn).toHaveLength(300)
    expect(drawn.slice(0, 3)).toEqual(['Renk 0', 'Renk 1', 'Renk 2'])
    expect(document.querySelector('.vp-list .vp-none:last-child')!.textContent).toBe('1.200 değer daha var; daha fazlası için yazın.')
    expect(document.querySelector('.vp-clear')?.textContent).toBe('Seçimi Kaldır')
  })
})

describe('Web Color choices as the window draft', () => {
  it('turns the editor pairs into the draft and back, so the window Kaydet saves them', () => {
    const editor = { fume: '6999', gri: '6999', ekru: '7014', bos: '' }
    const draft = webColorDraftSelections(editor)
    expect(draft).toEqual({ 6999: ['fume', 'gri'], 7014: ['ekru'] })
    expect(webColorSelectionsFromDraft(draft)).toEqual({ fume: '6999', gri: '6999', ekru: '7014' })
    const operations = valueDraftOperations({
      valueScope: '598/348',
      fieldName: 'Web Color',
      selections: draft,
      saved: [{ localId: 'fume', externalId: '7009', version: 3, snapshotId: 's1' }],
      snapshotId: 's1',
      knownExternalIds: ['6999', '7014', '7009']
    })
    expect(operations.map(item => `${item.kind}:${item.localId}:${item.externalId}`)).toEqual(['DELETE:fume:7009', 'PUT:fume:6999', 'PUT:gri:6999', 'PUT:ekru:7014'])
  })
})
