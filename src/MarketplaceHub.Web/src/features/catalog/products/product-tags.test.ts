import { describe, expect, it } from 'vitest'
import { TagAssignPartialError, nextTagState, tagChanges, tagDisplayName, tagNameKey, tagNameProblem, tagPartialMessage, tagRequestChunks, tagStates } from './product-tag-edits'
import { appendTagParams, parseTagFilter, rowTags, tagFilterValue, tagSelectAllLabel } from './product-tags'

describe('product tag names', () => {
  it('folds case, the Turkish İ/ı/I/i, accents and punctuation as the server key does', () => {
    expect(tagNameKey('Penye Bluz')).toBe(tagNameKey('penye bluz'))
    expect(tagNameKey('PENYE-BLUZ')).toBe(tagNameKey('Penye Bluz'))
    expect(tagNameKey('İnce Kumaş')).toBe(tagNameKey('ince kumas'))
    expect(tagNameKey('IŞIK')).toBe(tagNameKey('ışık'))
    expect(tagNameKey('ışık')).toBe(tagNameKey('isik'))
    expect(tagNameKey('Gömlek')).not.toBe(tagNameKey('Gomlekler'))
  })

  it('keeps the name as typed, trimmed and with single spaces, and refuses an empty, too long or letterless one', () => {
    expect(tagDisplayName('  Penye   Bluz ')).toBe('Penye Bluz')
    expect(tagNameProblem('   ')).toBe('Etiket adı boş olamaz.')
    expect(tagNameProblem('x'.repeat(41))).toBe('Etiket adı en fazla 40 karakter olabilir.')
    expect(tagNameProblem('!!!')).toBe('Etiket adı en az bir harf veya rakam içermeli.')
    expect(tagNameProblem('Yazlık 2027')).toBeNull()
  })
})

describe('product tag states', () => {
  const penye = { id: 't1', name: 'Penye Bluz' }
  const yaz = { id: 't2', name: 'Yazlık' }

  it('is on when every picked row carries the tag and mixed when only some do; a row is a model, its colours one row', () => {
    const states = tagStates([
      { id: 'a1', familyKey: 'model:a', tags: [penye, yaz] },
      { id: 'a2', familyKey: 'model:a', tags: [penye, yaz] },
      { id: 'b1', familyKey: 'model:b', tags: [penye] }
    ])
    expect(states.get('t1')).toBe('on')
    expect(states.get('t2')).toBe('mixed')
    expect(states.has('t3')).toBe(false)
  })

  it('counts no tag as on every row while a picked record is not among the loaded cards (its tags are not known)', () => {
    const cards = [{ id: 'a1', familyKey: 'model:a', tags: [penye] }, { id: 'b1', familyKey: 'model:b', tags: [penye] }]
    expect(tagStates(cards, ['a1', 'b1']).get('t1')).toBe('on')
    expect(tagStates(cards, ['a1', 'b1', 'not-loaded']).get('t1')).toBe('mixed')
  })

  it('cycles a mixed tag through on and off back to mixed, and a plain tag between on and off', () => {
    expect(nextTagState('mixed', 'mixed')).toBe('on')
    expect(nextTagState('on', 'mixed')).toBe('off')
    expect(nextTagState('off', 'mixed')).toBe('mixed')
    expect(nextTagState('off', 'off')).toBe('on')
    expect(nextTagState('on', 'on')).toBe('off')
  })

  it('sends only what changed: a tag turned on is added, one turned off removed, a mixed one left alone', () => {
    const initial = new Map([['t1', 'on'], ['t2', 'mixed'], ['t3', 'mixed']] as const)
    const current = new Map([['t1', 'off'], ['t2', 'mixed'], ['t3', 'on'], ['t4', 'on'], ['t5', 'off']] as const)
    expect(tagChanges(initial, current)).toEqual({ add: ['t3', 't4'], remove: ['t1'] })
  })

  it('shows the union of a row\'s cards\' tags in Turkish order', () => {
    expect(rowTags([{ id: 'a', tags: [yaz] }, { id: 'b', tags: [penye, yaz] }]).map(tag => tag.name)).toEqual(['Penye Bluz', 'Yazlık'])
  })
})

describe('product tag filter', () => {
  it('writes any as plain ids and all with a prefix, all only for two or more tags', () => {
    expect(tagFilterValue(['t1', 't2'], false)).toBe('t1,t2')
    expect(tagFilterValue(['t1', 't2'], true)).toBe('all:t1,t2')
    expect(tagFilterValue(['t1'], true)).toBe('t1')
    expect(tagFilterValue([], true)).toBe('')
    expect(parseTagFilter('all:t1,t2')).toEqual({ ids: ['t1', 't2'], all: true })
  })

  it('asks GET /products for tags and tagMatch', () => {
    const params = new URLSearchParams()
    appendTagParams(params, 'all:t1,t2')
    expect(params.toString()).toBe('tags=t1%2Ct2&tagMatch=all')
    const any = new URLSearchParams()
    appendTagParams(any, 't1')
    expect(any.toString()).toBe('tags=t1')
  })

  it('names the select-all link by the number of tags', () => {
    expect(tagSelectAllLabel('t1', 1234)).toBe('Bu Etikete Sahip Tüm Ürünleri Seç (1.234)')
    expect(tagSelectAllLabel('t1,t2', 3)).toBe('Bu Etiketlere Sahip Tüm Ürünleri Seç (3)')
  })
})

describe('a large tag assignment', () => {
  it('sends a model\'s colour cards in one request, so the answers count each model once', () => {
    // Model A's two colours are the first and the last picked record: cut by position they would fall into two requests.
    const cards = [{ id: 'a1', familyKey: 'model:a' }, { id: 'b1', familyKey: 'model:b' }, { id: 'c1', familyKey: 'model:c' }, { id: 'a2', familyKey: 'model:a' }]
    expect(tagRequestChunks(['a1', 'b1', 'c1', 'a2'], cards, 3)).toEqual([['a1', 'a2', 'b1'], ['c1']])
    // A record that is not loaded stands alone, a repeated id goes once, and a model larger than a request is cut.
    expect(tagRequestChunks(['x', 'a1', 'x', 'a2'], cards, 3)).toEqual([['x', 'a1', 'a2']])
    expect(tagRequestChunks(['a1', 'a2', 'a3'], [{ id: 'a1', familyKey: 'm' }, { id: 'a2', familyKey: 'm' }, { id: 'a3', familyKey: 'm' }], 2)).toEqual([['a1', 'a2'], ['a3']])
    expect(tagRequestChunks([], cards)).toEqual([])
  })

  it('says how many product cards were reached and how many records are left when a later request fails', () => {
    const error = new TagAssignPartialError(1998, 412, new Error('Sunucuya ulaşılamadı.'))
    expect(tagPartialMessage(error, 'Sunucuya ulaşılamadı.')).toBe('1.998 ürün kartına uygulandı; kalan 412 katalog kaydına uygulanamadı: Sunucuya ulaşılamadı. Uygula ile yeniden deneyin (uygulananlar değişmez).')
  })
})
