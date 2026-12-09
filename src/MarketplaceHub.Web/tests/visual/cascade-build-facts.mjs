// What the real build links, for cascade-load-order.test.mjs: builds the panel in memory (nothing is written) and prints
// JSON with the stylesheets of dist/index.html in link order (href, media, the source stylesheets inside it) and, for every
// lazy chunk that lists its stylesheets, the files in the order the bundler concatenated them. A child process, because a
// build inside vitest would run with NODE_ENV=test.
//
//   node tests/visual/cascade-build-facts.mjs
import { resolve } from 'node:path'
import { build } from 'vite'

const web = resolve(import.meta.dirname, '../..')
const output = await build({ root: web, logLevel: 'silent', build: { write: false } })
const items = (Array.isArray(output) ? output[0] : output).output
const relative = id => id.replaceAll('\\', '/').replace(`${web.replaceAll('\\', '/')}/`, '')
const sourceCss = ids => ids.filter(id => /\.css$/.test(id)).map(relative)
const bySheet = new Map(items.filter(item => item.type === 'asset' && item.fileName.endsWith('.css')).map(item => [`/${item.fileName}`, item]))
// The chunk that imports an asset in its own right lists the stylesheet modules it bundled (a chunk's `importedCss`).
const chunkFiles = new Map()
for (const item of items) {
  if (item.type !== 'chunk') continue
  const files = sourceCss(item.moduleIds)
  if (!files.length) continue
  const own = [...(item.viteMetadata?.importedCss ?? [])].find(name => name.split('/').pop().startsWith(`${item.name}-`))
  chunkFiles.set(own ? `/${own}` : item.fileName, files)
}
const html = items.find(item => item.fileName === 'index.html').source.toString()
const sheets = [...html.matchAll(/<link rel="stylesheet"[^>]*>/g)].map(match => {
  const href = /href="([^"]+)"/.exec(match[0])[1]
  const media = /media="([^"]*)"/.exec(match[0])?.[1] ?? null
  const asset = bySheet.get(href)
  return { href, media, files: href.startsWith('/assets/') ? (chunkFiles.get(href) ?? sourceCss((asset?.originalFileNames ?? []).map(relative))) : [] }
}).filter(sheet => sheet.href.startsWith('/assets/'))
const lazy = [...chunkFiles].filter(([name]) => !sheets.some(sheet => sheet.href === name)).map(([asset, files]) => ({ asset, files }))
process.stdout.write(JSON.stringify({ sheets, lazy }))
