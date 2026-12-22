// The Actions log is public and the Apple account is a person's: codesign and xcodebuild name them in certificates, teams and
// errors. Everything those tools say goes through here, and only what is known to be harmless comes out.
//   node scripts/apple-log.mjs signature < codesign -dvvv   who signed, by kind of certificate
//   node scripts/apple-log.mjs errors < xcodebuild          the result and the error lines
//   node scripts/apple-log.mjs all < anything               every line
// tests/ops/test-ios-signing.sh runs it on made-up names.
import { readFileSync } from 'node:fs'
import { pathToFileURL } from 'node:url'

const kind = '(?:(?:Apple|iPhone|iOS|Mac|Developer ID|3rd Party Mac) )?(?:Distribution|Development|Developer|Application|Installer|App Distribution)'
const authorities = ['Apple Worldwide Developer Relations Certification Authority', 'Apple Root CA']
// Capitalised words Apple's messages are made of. Any other capitalised word may be a name.
const known = new Set(`A API An App Apple Application Archive Authentication Authority Bundle CA CN Certificate Certificates Certification Choose Cloud Code
  CodeSign Connect Could Create Created Debug DerivedData Developer Development Description Distribution Domain ENTITY ERROR EXPORT Enable Entitlements Error
  Exported FAILED FORBIDDEN Failed Frameworks ID Identifier Info Installer Invalid Managed NOT_AUTHORIZED NFC NFD No None O OU OSBarcodeLib OSStatus Payload
  PARAMETER_ERROR Please Profile Profiles Provisioning Push Notifications Relations Release Request Requirement Root SDK SUCCEEDED STATE_ERROR Signing Store TIMEOUT
  Team TestFlight The There This Try Unable Underlying Unknown User UserInfo Users Warning Worldwide Xcode You Your Ravencia`.split(/\s+/))
const identifier = /^[A-Za-z0-9_-]+(\.[A-Za-z0-9_-]+)+$/

const harmless = word => !/^[\p{Lu}\p{Lt}]/u.test(word) && /^[\x00-\x7f]*$/.test(word) && !/^0x[0-9a-f]{8,}$/i.test(word)
const words = text => text.replace(/[\p{L}\p{M}\p{N}_]+/gu, word => (known.has(word) || harmless(word) || /^(IDE|NS)[A-Z]\w+$/.test(word) ? word : '…'))
const quoted = text => (identifier.test(text) || text.split(/\s+/).every(word => known.has(word) || word === 'iOS') ? `"${text}"` : '"(hidden)"')

export function safeLine(line) {
  const parts = []
  const keep = text => `\u0000${parts.push(text) - 1}\u0000`
  const text = line
    .replace(/[\u0000-\u0008\u000b-\u001f]/g, ' ')
    // A certificate's name, up to its team or the end of the line, whatever stands in between.
    .replace(new RegExp(`(${kind}): .*?(?:\\([A-Z0-9]{10}\\)|$)`, 'gu'), (_, name) => keep(`${name}: (name hidden)`))
    .replace(/\bteam (?:"[^"]*"|“[^”]*”|'.*?'(?!\p{L})|[^".]*?\([A-Z0-9]{10}\))/giu, () => keep('team (name hidden)'))
    .replace(/(subject\.[A-Za-z]+\]\s*=\s*)("(?:[^"\\]|\\.)*"|\S+)/g, (_, field) => keep(`${field}(hidden)`))
    .replace(/"((?:[^"\\]|\\.)*)"|“([^”]*)”/g, (_, straight, curly) => keep(quoted(straight ?? curly)))
    .replace(/(?<![\p{L}\p{N}])'([^']*)'(?![\p{L}\p{N}])/gu, (_, inner) => keep(quoted(inner)))
  // A quote nobody closed: what follows it is not known.
  const open = text.search(/["“]/)
  return words(open < 0 ? text : `${text.slice(0, open)}(hidden)`).replace(/\u0000(\d+)\u0000/g, (_, index) => parts[index])
}

function signatureLine(line) {
  if (/^(CodeDirectory v=[0-9a-f]+ size=\d+ flags=\S+ hashes=\S+ location=embedded|Signature size=\d+|Signature=adhoc|TeamIdentifier=([A-Z0-9]{10}|not set))$/.test(line)) return line
  const authority = /^Authority=(.*)$/.exec(line)?.[1]
  if (authority === undefined) return undefined
  if (authorities.includes(authority)) return line
  return `Authority=${new RegExp(`^(${kind}): `).exec(authority)?.[1] ?? 'another certificate'}: (name hidden)`
}

if (import.meta.url === pathToFileURL(process.argv[1] ?? '').href) {
  const lines = readFileSync(0, 'utf8').split(/\r?\n/).filter(line => line.trim() !== '')
  const mode = process.argv[2]
  if (!['signature', 'errors', 'all'].includes(mode)) throw new Error('signature, errors or all?')
  for (const line of lines) {
    const safe = mode === 'signature' ? signatureLine(line)
      : mode === 'all' || /error|\*\* EXPORT /i.test(line) ? safeLine(line) : undefined
    if (safe !== undefined) console.log(safe)
  }
}
