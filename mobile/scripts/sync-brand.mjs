// The app's brand pictures (lock cover, launch screen, app icon) are made from the web panel's files, never drawn here.
//   npm run sync:brand          makes them again after the web's symbol or wordmark changed; commit what it writes
//   npm run sync:brand -- --check   fails when a web file or a picture is not the one brand.json records (iOS workflow)
// Pictures and not the SVG itself: the icon has to be a PNG, and an asset catalog takes no .webp (the wordmark).
import { createHash } from 'node:crypto'
import { readFileSync, writeFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'

const repository = new URL('../../', import.meta.url)
const record = new URL('../brand.json', import.meta.url)
// The dark pair: what the sign-in page shows in its dark theme.
const symbol = 'src/MarketplaceHub.Web/public/pack/brand/ravencia-symbol-dark.svg'
const wordmark = 'src/MarketplaceHub.Web/public/pack/brand/ravencia-wordmark-dark.webp'
const catalog = 'mobile/ios/App/App/Assets.xcassets'
const scales = [1, 2, 3]

const file = path => fileURLToPath(new URL(path, repository))
const marks = scales.map(scale => ({ path: `${catalog}/BrandMark.imageset/BrandMark@${scale}x.png`, height: 72 * scale }))
// The launch screen names this size too: LaunchScreen.storyboard, <image name="Splash">.
const splashes = scales.map(scale => ({ path: `${catalog}/Splash.imageset/splash@${scale}x.png`, height: 160 * scale }))
const wordmarks = scales.map(scale => ({ path: `${catalog}/BrandWordmark.imageset/BrandWordmark@${scale}x.png`, height: 24 * scale }))
const icon = `${catalog}/AppIcon.appiconset/AppIcon-512@2x.png`
const pictures = [...marks, ...splashes, ...wordmarks].map(picture => picture.path).concat(icon)

// Git may check a text file out with other line ends on Windows.
function hash(path) {
  const content = readFileSync(file(path))
  return createHash('sha256').update(path.endsWith('.svg') ? content.toString('utf8').replaceAll('\r\n', '\n') : content).digest('hex')
}
const hashes = paths => Object.fromEntries(paths.map(path => [path, hash(path)]))
const current = () => ({ sources: hashes([symbol, wordmark]), pictures: hashes(pictures) })

if (process.argv.includes('--check')) {
  const recorded = JSON.parse(readFileSync(record, 'utf8'))
  const now = current()
  const changed = ['sources', 'pictures'].flatMap(kind => Object.keys(now[kind]).filter(path => now[kind][path] !== recorded[kind]?.[path]))
  if (changed.length > 0) {
    console.error(`The app's brand pictures are not made from the web's current files:\n  ${changed.join('\n  ')}\nRun "npm run sync:brand" in mobile/ and commit the result.`)
    process.exit(1)
  }
  console.log('The brand pictures match the web files.')
} else {
  const { default: sharp } = await import('sharp')
  // Drawn far larger than any picture needs, so every size is scaled down.
  const drawn = await sharp(file(symbol), { density: 600 }).png().toBuffer()
  for (const { path, height } of [...marks, ...splashes]) await sharp(drawn).resize({ height }).png().toFile(file(path))
  for (const { path, height } of wordmarks) await sharp(file(wordmark)).resize({ height, withoutEnlargement: true }).png().toFile(file(path))

  // The web's icon-512.png: the same tile, and the mark three quarters of its width. iOS rounds the corners itself and
  // takes no transparency.
  const tile = Buffer.from('<svg xmlns="http://www.w3.org/2000/svg" width="1024" height="1024"><defs><linearGradient id="g" x1="0" y1="0" x2="1" y2="1">'
    + '<stop offset="0" stop-color="#25252d"/><stop offset="1" stop-color="#0e0e12"/></linearGradient></defs><rect width="1024" height="1024" fill="url(#g)"/></svg>')
  const mark = await sharp(await sharp(drawn).trim().toBuffer()).resize({ width: 770 }).toBuffer()
  await sharp(tile).composite([{ input: mark }]).removeAlpha().png().toFile(file(icon))

  writeFileSync(record, `${JSON.stringify(current(), null, 2)}\n`)
  console.log(`Wrote ${pictures.length} pictures and brand.json.`)
}
