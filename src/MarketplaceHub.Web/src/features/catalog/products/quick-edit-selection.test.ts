import { describe, expect, it } from 'vitest'
import { emptySelection, headState, pickVariants, selectedIds, selectsNothing, tickAll, tickHead, type MatrixSelection, type SelectableCell } from './quick-edit-selection'
import { dropSaved } from './quick-edit-saved-ticks'

// Bordo, Gri and Haki in L, XL and 4XL; Kahve has no 4XL.
const cells: SelectableCell[] = ['Bordo', 'Gri', 'Haki', 'Kahve'].flatMap(color => ['L', 'XL', '4XL'].filter(size => color !== 'Kahve' || size !== '4XL').map(size => ({ id: `${color}-${size}`, color, size })))
type Step = (current: MatrixSelection) => MatrixSelection
const color = (key: string, on = true): Step => current => tickHead(cells, current, 'color', key, on)
const size = (key: string, on = true): Step => current => tickHead(cells, current, 'size', key, on)
const pick = (id: string, on = true): Step => current => pickVariants(cells, current, [id], on)
const all = (on = true): Step => () => tickAll(cells, on)
const run = (...steps: Step[]) => steps.reduce((current, step) => step(current), emptySelection)
const ids = (selection: MatrixSelection) => selectedIds(cells, selection).sort()
const row = (key: string) => cells.filter(cell => cell.color === key).map(cell => cell.id)
const column = (key: string) => cells.filter(cell => cell.size === key).map(cell => cell.id)
const colorBox = (selection: MatrixSelection, key: string) => headState(cells, selection, 'color', key)
const sizeBox = (selection: MatrixSelection, key: string) => headState(cells, selection, 'size', key)

describe('the colour × size selection', () => {
  it('takes whole rows for colours alone and whole columns for sizes alone', () => {
    expect(ids(run(color('Bordo'), color('Gri')))).toEqual([...row('Bordo'), ...row('Gri')].sort())
    expect(ids(run(size('L')))).toEqual(column('L').sort())
    expect(ids(run(size('L'), size('4XL')))).toEqual([...column('L'), ...column('4XL')].sort())
  })

  it('takes only the sizes of the ticked colours once both are ticked (owner, 16 Dec 2026)', () => {
    const l = run(color('Bordo'), color('Gri'), size('L'))
    expect(ids(l)).toEqual(['Bordo-L', 'Gri-L'])
    const both = size('XL')(l)
    expect(ids(both)).toEqual(['Bordo-L', 'Bordo-XL', 'Gri-L', 'Gri-XL'])
    const xl = size('L', false)(both)
    expect(ids(xl)).toEqual(['Bordo-XL', 'Gri-XL'])
    // The last size unticked: every size of the ticked colours again.
    expect(ids(size('XL', false)(xl))).toEqual([...row('Bordo'), ...row('Gri')].sort())
    // The last colour unticked: the ticked size in every colour.
    expect(ids(run(color('Bordo'), size('L'), color('Bordo', false)))).toEqual(column('L').sort())
  })

  it('gives the same result in any order', () => {
    const steps = [color('Bordo'), size('L'), color('Haki'), size('4XL')]
    const orders = (list: Step[]): Step[][] => list.length < 2 ? [list] : list.flatMap((step, index) => orders([...list.slice(0, index), ...list.slice(index + 1)]).map(rest => [step, ...rest]))
    for (const order of orders(steps)) expect(ids(run(...order))).toEqual(['Bordo-4XL', 'Bordo-L', 'Haki-4XL', 'Haki-L'])
  })

  it('narrows when every colour is ticked one by one too', () => {
    const every = run(color('Bordo'), color('Gri'), color('Haki'), color('Kahve'))
    // L is not ticked: its variants came with the colours. Were its box full, a click would take L out instead of keeping only L.
    expect(sizeBox(every, 'L')).toBe('mixed')
    expect(ids(size('L')(every))).toEqual(column('L').sort())
  })

  it('skips a size a colour does not have, and is empty (not "everything") when no ticked colour has it', () => {
    expect(ids(run(color('Bordo'), color('Kahve'), size('4XL')))).toEqual(['Bordo-4XL'])
    const none = run(color('Kahve'), size('4XL'))
    expect(ids(none)).toEqual([])
    expect(selectsNothing(cells, none)).toBe(true)
    expect([colorBox(none, 'Kahve'), sizeBox(none, '4XL')]).toEqual(['on', 'on'])
    expect(selectsNothing(cells, emptySelection)).toBe(false)
  })

  it('keeps a variant toggled by hand until the next colour or size tick', () => {
    const base = run(color('Bordo'), color('Gri'), size('L'))
    const byHand = pick('Gri-L', false)(pick('Haki-XL')(base))
    expect(ids(byHand)).toEqual(['Bordo-L', 'Haki-XL'])
    // Gri had only its L: taken out, Gri is no longer ticked; Haki's XL was an exception and leaves with the next tick.
    expect(ids(size('XL')(byHand))).toEqual(['Bordo-L', 'Bordo-XL'])
    const extra = pick('Haki-XL')(base)
    expect(ids(size('XL')(extra))).toEqual(['Bordo-L', 'Bordo-XL', 'Gri-L', 'Gri-XL'])
    expect(ids(pick('Haki-XL', false)(extra))).toEqual(['Bordo-L', 'Gri-L'])
  })

  it('shows on the boxes what was ticked: full for a ticked one, a dash for one only partly taken', () => {
    const narrowed = run(color('Bordo'), size('L'))
    expect(['Bordo', 'Gri'].map(key => colorBox(narrowed, key))).toEqual(['on', 'off'])
    expect(['L', 'XL'].map(key => sizeBox(narrowed, key))).toEqual(['on', 'off'])
    // Only a size: the colours are touched, not ticked.
    expect(colorBox(run(size('L')), 'Bordo')).toBe('mixed')
    // A variant taken out by hand: its ticked row and column are no longer whole.
    const less = pick('Bordo-L', false)(run(color('Bordo'), color('Gri'), size('L'), size('XL')))
    expect([colorBox(less, 'Bordo'), colorBox(less, 'Gri'), sizeBox(less, 'L'), sizeBox(less, 'XL')]).toEqual(['mixed', 'on', 'mixed', 'on'])
    // A click on a ticked box showing a dash completes it again.
    expect(ids(color('Bordo')(less))).toEqual(['Bordo-L', 'Bordo-XL', 'Gri-L', 'Gri-XL'])
    // A row completed by hand is full, and unticking it takes the row out.
    const whole = run(size('L'), pick('Kahve-XL'))
    expect(colorBox(whole, 'Kahve')).toBe('on')
    expect(ids(color('Kahve', false)(whole))).toEqual(['Bordo-L', 'Gri-L', 'Haki-L'])
  })

  it('lets go of a colour whose last variant is taken out by hand, and of everything when nothing is left', () => {
    const left = pick('Bordo-L', false)(run(color('Bordo'), color('Gri'), size('L')))
    expect(colorBox(left, 'Bordo')).toBe('off')
    expect(ids(size('XL')(left))).toEqual(['Gri-L', 'Gri-XL'])
    expect(pick('Bordo-L', false)(run(color('Bordo'), size('L')))).toEqual(emptySelection)
  })

  it('"Tümünü Seç" works as before: everything, then a colour, a size or a variant is taken out and put back', () => {
    expect(ids(run(all()))).toEqual(cells.map(cell => cell.id).sort())
    expect([colorBox(run(all()), 'Gri'), sizeBox(run(all()), 'XL')]).toEqual(['on', 'on'])
    const withoutL = run(all(), size('L', false))
    expect(ids(withoutL)).toEqual(cells.filter(cell => cell.size !== 'L').map(cell => cell.id).sort())
    expect(ids(size('L')(withoutL))).toEqual(cells.map(cell => cell.id).sort())
    const withoutGri = run(all(), color('Gri', false))
    expect(ids(withoutGri)).toEqual(cells.filter(cell => cell.color !== 'Gri').map(cell => cell.id).sort())
    // A colour ticked and unticked again takes its whole row out, picked variants too.
    expect(ids(color('Bordo', false)(color('Bordo')(withoutL)))).toEqual(cells.filter(cell => cell.size !== 'L' && cell.color !== 'Bordo').map(cell => cell.id).sort())
    expect(run(color('Bordo'), size('L'), all(false))).toEqual(emptySelection)
  })

  it('a variant ticked by hand before any colour or size stays with what is ticked next', () => {
    expect(ids(run(pick('Haki-XL'), color('Bordo'), size('L')))).toEqual(['Bordo-L', 'Haki-XL'])
  })

  describe('after a Kaydet', () => {
    const drop = (selection: MatrixSelection, ...saved: string[]) => dropSaved(cells, selection, new Set(saved))

    it('lets go of everything once all of it was saved, and of nothing when none of it was', () => {
      const everything = run(all())
      expect(drop(everything, ...cells.map(cell => cell.id))).toEqual(emptySelection)
      expect(drop(everything)).toBe(everything)
      expect(drop(run(color('Bordo'), size('L')), 'Bordo-L')).toEqual(emptySelection)
    })

    it('keeps the colour ticked for the next ones a colour: a size ticked after it narrows it', () => {
      const next = drop(run(color('Gri'), color('Bordo')), ...row('Gri'))
      expect(next).toEqual(run(color('Bordo')))
      expect(ids(size('L')(next))).toEqual(['Bordo-L'])
      const both = drop(run(color('Gri'), color('Bordo'), size('L'), size('XL')), 'Gri-L', 'Gri-XL')
      expect(both).toEqual(run(color('Bordo'), size('L'), size('XL')))
    })

    it('keeps a partly saved colour as single ticks, beside a colour still whole', () => {
      const next = drop(run(color('Gri'), color('Bordo')), 'Gri-L')
      expect(ids(next)).toEqual([...row('Bordo'), 'Gri-4XL', 'Gri-XL'].sort())
      expect([next.color, next.size]).toEqual([['Bordo'], []])
      expect(ids(drop(run(color('Gri')), 'Gri-L', 'not ticked'))).toEqual(['Gri-4XL', 'Gri-XL'])
    })

    it('keeps a colour with a variant taken out by hand: a size ticked after it still narrows it', () => {
      const next = drop(run(color('Gri'), color('Bordo'), pick('Bordo-L', false)), ...row('Gri'))
      expect([next.color, next.picks]).toEqual([['Bordo'], []])
      expect(ids(next)).toEqual(row('Bordo').filter(id => id !== 'Bordo-L').sort())
      expect(ids(size('XL')(next))).toEqual(['Bordo-XL'])
    })

    it('leaves exactly what was ticked and not saved, whatever was ticked and however', () => {
      let seed = 7
      const random = (below: number) => { seed = (seed * 1103515245 + 12345) % 2147483648; return Math.floor(seed / 2147483648 * below) }
      const any = <T,>(list: readonly T[]) => list[random(list.length)]
      for (let round = 0; round < 2000; round++) {
        const steps = Array.from({ length: 1 + random(6) }, (): Step => any([() => color(any(['Bordo', 'Gri', 'Haki', 'Kahve']), random(4) > 0), () => size(any(['L', 'XL', '4XL']), random(4) > 0), () => pick(any(cells).id, random(3) > 0), () => all()])())
        const before = run(...steps); const part = random(3)
        const saved = new Set(cells.filter(cell => part === 0 ? cell.color === 'Gri' : part === 1 ? random(2) : random(4)).map(cell => cell.id))
        expect(ids(dropSaved(cells, before, saved))).toEqual(ids(before).filter(id => !saved.has(id)))
      }
    })
  })
})
