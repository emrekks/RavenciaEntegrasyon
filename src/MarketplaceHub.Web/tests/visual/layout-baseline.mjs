// The layout check's baseline (layout-baseline.json): the open findings known on the day the check became a CI step,
// each a defect waiting for its screen fix or an owner decision. In --baseline mode (CI) a run fails only on a finding
// that is NOT in it, so a new layout regression turns the job red the day it appears while the known ones are fixed one
// by one. The list may only shrink: --write-baseline keeps only the keys that still occur (a fixed finding leaves it and
// can never come back unnoticed); a key is never added by hand. Owner-accepted exceptions belong in layout-allow.mjs,
// with his dated words, not here.
import { existsSync, readFileSync, writeFileSync } from 'node:fs'

/**
 * A finding's identity, stable across machines: screen, width, theme, rule and the element (tag, classes and text, all
 * from the fixtures) or, for a finding without an element, its message with the measured pixel values left out (Linux and
 * Windows Chromium round text differently).
 */
export function findingKey({ screen, width, theme, rule, el, msg }) {
  const what = el ?? String(msg ?? '').replace(/-?\d+(?:[.,]\d+)?\s*px/g, '# px').replace(/-?\d+\.\d+/g, '#')
  return [screen, width, theme, rule, what].join('|')
}

/** Splits open findings into new ones (not in the baseline) and known ones, and lists baseline keys that no longer occur. */
export function compareWithBaseline(findings, baselineKeys) {
  const known = new Set(baselineKeys)
  const seen = new Set()
  const fresh = []
  const old = []
  for (const finding of findings) {
    const key = findingKey(finding)
    seen.add(key)
    ;(known.has(key) ? old : fresh).push(finding)
  }
  return { fresh, known: old, gone: [...known].filter(key => !seen.has(key)).sort() }
}

/** The keys to record: every current key when there is no baseline yet, otherwise only the recorded ones that still occur. */
export function nextBaseline(findings, baselineKeys) {
  const current = [...new Set(findings.map(findingKey))].sort()
  return baselineKeys === null ? current : current.filter(key => baselineKeys.includes(key))
}

export const readBaseline = file => existsSync(file) ? JSON.parse(readFileSync(file, 'utf8')).keys : null
export const writeBaseline = (file, keys) => writeFileSync(file, `${JSON.stringify({ count: keys.length, keys }, null, 2)}\n`)
