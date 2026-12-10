import { describe, expect, it } from 'vitest'
import { compareLines, flatten, groupChanges } from './style-flat.mjs'

// A capture-lib snapshot of two elements: a div with a ::before, and its span child.
const snapshot = (overrides = {}) => ({
  scroll: [1280, 800],
  properties: ['color', 'display'],
  values: ['red', 'block', 'blue', 'inline', overrides.color ?? 'green'],
  vectors: ['0,1', '2,3', '4,1'],
  elements: [
    ['html>body>div', 'card  wide', 0, '0,0,100,20', 2, -1],
    ['html>body>div>span', '', 1, '0,0,10,10', -1, -1],
  ],
})

describe('flat computed-style snapshot', () => {
  it('writes one sorted line per element and property, with the class, the box and the pseudo-elements that draw', () => {
    const lines = flatten(snapshot())
    const keys = lines.map(line => line.split('\t').slice(0, 2).join('\t'))
    expect(keys).toEqual([...keys].sort())
    expect(lines).toContain('html>body>div\tcolor\tred')
    expect(lines).toContain('html>body>div\t@class\tcard  wide')
    expect(lines).toContain('html>body>div\t@box\t0,0,100,20')
    expect(lines).toContain('html>body>div::before\tcolor\tgreen')
    expect(lines.some(line => line.startsWith('html>body>div::after'))).toBe(false)
    expect(lines).toContain('#page\t@scroll\t1280,800')
  })

  it('masks React useId names, which differ between two runs of the same build', () => {
    const run = id => flatten({ ...snapshot(), values: ['red', 'block', 'blue', 'inline', `url("#cbi-_r_${id}_")`], vectors: ['0,1', '2,3', '4,1'] })
    expect(compareLines(run('v'), run('15'))).toEqual([])
  })

  it('finds nothing between two identical snapshots', () => {
    expect(compareLines(flatten(snapshot()), flatten(snapshot()))).toEqual([])
  })

  it('names the element, the property and both values of a change, and an element that is gone', () => {
    const before = flatten(snapshot())
    const after = flatten(snapshot({ color: 'purple' }))
    expect(compareLines(before, after)).toEqual([{ path: 'html>body>div::before', property: 'color', before: 'green', after: 'purple' }])
    const without = flatten({ ...snapshot(), elements: snapshot().elements.slice(0, 1) })
    const gone = compareLines(before, without)
    expect(gone.length).toBeGreaterThan(0)
    expect(gone.every(change => change.path === 'html>body>div>span' && change.after === null)).toBe(true)
  })

  it('groups the same change over many elements into one line', () => {
    const groups = groupChanges([
      { path: 'a', property: 'color', before: 'red', after: 'blue' },
      { path: 'b', property: 'color', before: 'red', after: 'blue' },
      { path: 'a', property: 'gap', before: '1px', after: '2px' },
    ])
    expect(groups.map(group => [group.key, group.paths.size])).toEqual([['color: red -> blue', 2], ['gap: 1px -> 2px', 1]])
  })
})
