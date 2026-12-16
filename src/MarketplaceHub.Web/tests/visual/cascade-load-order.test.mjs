import { execFileSync } from 'node:child_process'
import { readFileSync } from 'node:fs'
import { join, resolve } from 'node:path'
import { describe, expect, it } from 'vitest'
import { declaredLayers, loadGroups, workingTree } from './cascade.mjs'

// The cascade model's load order against the real build: the build is run in memory (cascade-build-facts.mjs) and the
// stylesheets it links in dist/index.html — their order, their media queries and the files inside each — must be the
// ones loadGroups derives from the sources. When the bundler splits another chunk off the entry, a stylesheet moves to
// another sheet, a media query changes or the import order of main.tsx changes, this goes red until the model is right,
// instead of the cascade check going on proving things about a load order the page no longer has.
const web = resolve(import.meta.dirname, '../..')
const groups = loadGroups(workingTree(web))
const facts = JSON.parse(execFileSync(process.execPath, [join(import.meta.dirname, 'cascade-build-facts.mjs')], { cwd: web, encoding: 'utf8', maxBuffer: 256 * 1024 * 1024 }))
const lazyGroups = groups.filter(group => !group.media && group.name !== 'shared' && group.name !== 'main')
const appImports = new Set([...readFileSync(join(web, 'src/app.css'), 'utf8').matchAll(/@import\s+'\.\/([^']+)'/g)].map(match => `src/${match[1]}`))

// The model lists src/app.css as the stylesheets it @imports; the bundle lists src/app.css itself.
const collapse = files => files.reduce((list, file) => (appImports.has(file) ? (list.includes('src/app.css') ? list : [...list, 'src/app.css']) : [...list, file]), [])

describe('cascade model load order equals the real build', () => {
  it('links the same stylesheets in the same order, with the same media queries and files', () => {
    const model = groups.filter(group => group.name === 'shared' || group.name === 'main' || group.media).map(group => ({ media: group.media ?? null, files: collapse(group.files.map(entry => entry.file)) }))
    expect(facts.sheets.map(sheet => ({ media: sheet.media, files: sheet.files }))).toEqual(model)
  })

  it('has no stylesheet of the first load among the lazy groups, and every lazy stylesheet the build lists is modelled', () => {
    const first = new Set(facts.sheets.flatMap(sheet => sheet.files))
    const modelled = new Set(lazyGroups.flatMap(group => group.files.map(entry => entry.file)))
    for (const file of modelled) expect(first.has(file), `${file} is in a lazy group but the page links it up front`).toBe(false)
    const missing = facts.lazy.flatMap(chunk => chunk.files).filter(file => !first.has(file) && !modelled.has(file))
    expect(missing).toEqual([])
  })

  it('keeps the order of a group\'s files inside the lazy chunk that bundles them', () => {
    for (const group of lazyGroups) {
      const names = group.files.map(entry => entry.file)
      for (const chunk of facts.lazy) {
        const inChunk = chunk.files.filter(file => names.includes(file))
        expect(inChunk, `${group.name} in ${chunk.asset}`).toEqual(names.filter(file => inChunk.includes(file)))
      }
    }
  })

  it('states the layer order in the built page before every stylesheet and script, exactly as the model declares it', () => {
    const { layerOrder } = facts
    // One inline style, the statement: nothing else may come to sit ahead of it unnoticed.
    expect(layerOrder.inlineStyles).toBe(1)
    expect(layerOrder.statement.replace(/\s+/g, '').replace(/;$/, '')).toBe(`@layer${declaredLayers.join(',')}`)
    expect(layerOrder.statementAt).toBeGreaterThan(-1)
    // The shared chunk's sheet is the first stylesheet the page links (the entry's comes second): the statement precedes it,
    // and every script, so no lazy chunk can append a stylesheet before it either.
    expect(layerOrder.firstStylesheetAt).toBeGreaterThan(layerOrder.statementAt)
    expect(layerOrder.firstScriptAt).toBeGreaterThan(layerOrder.statementAt)
  })

  it('uses only declared layers in every built stylesheet, first-load and lazy', () => {
    const used = Object.entries(facts.layerOrder.layersByAsset).flatMap(([asset, names]) => names.map(name => [asset, name]))
    expect(used.length).toBeGreaterThan(0)
    expect(used.filter(([, name]) => !declaredLayers.includes(name.split('.')[0]))).toEqual([])
    // No sub-layer (`legacy.features`): a layered block wrapped by another layer would change who it beats.
    expect(used.filter(([, name]) => name.includes('.'))).toEqual([])
  })

  it('declares the cascade layers the way layer-order.css does', () => {
    const declared = /@layer\s+([^;]+);/.exec(readFileSync(join(web, 'src/styles/layer-order.css'), 'utf8'))[1].split(',').map(name => name.trim())
    expect(declaredLayers).toEqual(declared)
  })

  it('shows the model is not blind: an unrelated media query or file order would be caught', () => {
    const model = groups.filter(group => group.name === 'shared' || group.name === 'main' || group.media).map(group => ({ media: group.media ?? null, files: collapse(group.files.map(entry => entry.file)) }))
    const wrongMedia = model.map(sheet => (sheet.media === '(max-width: 1024px)' ? { ...sheet, media: '(max-width: 1100px)' } : sheet))
    expect(wrongMedia).not.toEqual(facts.sheets.map(sheet => ({ media: sheet.media, files: sheet.files })))
    const lateShared = [...model.slice(1), model[0]]
    expect(lateShared).not.toEqual(facts.sheets.map(sheet => ({ media: sheet.media, files: sheet.files })))
  })
}, 120_000)
