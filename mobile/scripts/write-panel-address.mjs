// Capacitor's `capacitor:copy:after` hook: the copied offline page gets the address the app was built for, so its
// "Yeniden Dene" button opens the same panel as `server.url` in capacitor.config.ts.
import { readFileSync, writeFileSync } from 'node:fs'
import { join } from 'node:path'

const { CAPACITOR_CONFIG, CAPACITOR_ROOT_DIR } = process.env
const page = join(CAPACITOR_ROOT_DIR, 'ios/App/App/public/offline.html')
const { href: address, protocol } = new URL(JSON.parse(CAPACITOR_CONFIG).server.url)
if (protocol !== 'https:') throw new Error(`The panel address must be https: ${address}`)

const html = readFileSync(page, 'utf8')
const linked = html.replace(/(<a role="button" href=")[^"]*(")/, (_, before, after) => before + address + after)
if (!linked.includes(`href="${address}"`)) throw new Error(`No retry button in ${page}`)
writeFileSync(page, linked)
