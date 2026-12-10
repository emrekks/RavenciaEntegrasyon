// The flat computed-style snapshot of a screen: one line per element and property, sorted, so two snapshots are compared
// by a merge and every difference reads as "element path | property: before -> after".
//
//   <element path>[::before|::after] TAB <property> TAB <value>
//
// Besides the computed properties an element has three bookkeeping lines: `@class` (its class attribute), `@box` (its
// rectangle) and, on the pseudo-elements, nothing more than their style (they exist only where they draw, `content` set).
// The page's scroll size is `#page @scroll`. Custom properties (--x) are left out like in capture.mjs: what a
// custom property does shows in the computed properties that read it. The files are gzip text (a screen is ~1 M lines).
import { gunzipSync, gzipSync } from 'node:zlib'
import { readFileSync, writeFileSync } from 'node:fs'

// React's useId() names (`:r1:`, written `_r_1_` in a CSS url(#...) or an id) depend on how many components rendered before: the
// same build gives `cbi-_r_v_` in one run and `cbi-_r_15_` in the next, so they are masked (`_r_*_`) when written and when read.
const maskVolatile = text => text.replace(/_r_[0-9a-z]+_/g, '_r_*_')
// A strip that fades out at the edge it can still scroll to (the tab rows, the page's top fade) sets its mask from a scroll listener, so
// `none` or a `linear-gradient(...)` depends on how far the last run had scrolled: both read `scroll-fade`.
const scrollFade = line => (/\t(?:-webkit-)?mask(?:-image)?\t(?:none|linear-gradient\()/.test(line) ? line.replace(/(\t(?:-webkit-)?mask(?:-image)?\t).*$/, '$1scroll-fade') : line)
const clean = value => maskVolatile(String(value).replace(/[\t\r\n]+/g, ' '))

/** The sorted lines of one capture.mjs-style snapshot (`snapshot()` of capture-lib.mjs). */
export function flatten(data) {
  const lines = [`#page\t@scroll\t${data.scroll.join(',')}`]
  const vectors = new Map()
  const styleLines = id => {
    let cached = vectors.get(id)
    if (!cached) {
      const vector = data.vectors[id].split(',').map(Number)
      cached = data.properties.map((name, index) => [name, clean(data.values[vector[index]])])
      vectors.set(id, cached)
    }
    return cached
  }
  for (const [path, className, style, box, before, after] of data.elements) {
    lines.push(`${path}\t@class\t${clean(className)}`, `${path}\t@box\t${box}`)
    for (const [name, value] of styleLines(style)) lines.push(`${path}\t${name}\t${value}`)
    for (const [suffix, id] of [['::before', before], ['::after', after]]) {
      if (id >= 0) for (const [name, value] of styleLines(id)) lines.push(`${path}${suffix}\t${name}\t${value}`)
    }
  }
  return lines.map(scrollFade).sort(byKey)
}

// The key is "path TAB property": sorting on it alone keeps the order independent of the values.
const keyOf = line => line.slice(0, line.indexOf('\t', line.indexOf('\t') + 1))
const byKey = (a, b) => {
  const left = keyOf(a)
  const right = keyOf(b)
  return left < right ? -1 : left > right ? 1 : 0
}

export function writeFlat(file, lines) {
  writeFileSync(file, gzipSync(`${lines.join('\n')}\n`, { level: 6 }))
}

export function readFlat(file) {
  return maskVolatile(gunzipSync(readFileSync(file)).toString('utf8')).split('\n').filter(Boolean).map(scrollFade)
}

/**
 * Compares two sorted snapshots. Returns the differences as `{ path, property, before, after }`; a line missing on one
 * side has `before` or `after` null (an element that appeared or went away shows every one of its properties).
 */
export function compareLines(before, after) {
  const changes = []
  let i = 0
  let j = 0
  while (i < before.length || j < after.length) {
    const left = i < before.length ? before[i] : null
    const right = j < after.length ? after[j] : null
    const leftKey = left === null ? null : keyOf(left)
    const rightKey = right === null ? null : keyOf(right)
    if (left !== null && (right === null || leftKey < rightKey)) { changes.push(split(left, 'before')); i += 1 }
    else if (right !== null && (left === null || rightKey < leftKey)) { changes.push(split(right, 'after')); j += 1 }
    else {
      if (left !== right) {
        const [path, property, was] = left.split('\t')
        changes.push({ path, property, before: was, after: right.split('\t')[2] })
      }
      i += 1
      j += 1
    }
  }
  return changes
}

function split(line, side) {
  const [path, property, value] = line.split('\t')
  return side === 'before' ? { path, property, before: value, after: null } : { path, property, before: null, after: value }
}

/** The changes grouped by "property: before -> after", biggest group first, each with its element count and an example path. */
export function groupChanges(changes) {
  const groups = new Map()
  for (const change of changes) {
    const key = `${change.property}: ${change.before ?? '(absent)'} -> ${change.after ?? '(absent)'}`
    const group = groups.get(key) ?? { key, paths: new Set() }
    group.paths.add(change.path)
    groups.set(key, group)
  }
  return [...groups.values()].sort((a, b) => b.paths.size - a.paths.size || (a.key < b.key ? -1 : 1))
}
