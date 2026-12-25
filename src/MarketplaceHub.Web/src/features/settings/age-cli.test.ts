// @vitest-environment node
import { afterAll, describe, expect, it } from 'vitest'
import { decryptBackup, identityFromKeyFile } from './offsite-backup-crypto'

// A copy as the server makes it (deploy/backup/offsite-copy.sh: `age --encrypt --recipients-file`, binary, from a pipe),
// opened the way Ayarlar opens a downloaded one: the key file, then decryptBackup with the age library as built. It needs
// the age program: Validate's frontend job installs it and sets AGE_REQUIRED, so there the test can never pass by skipping.

type Bytes = Uint8Array<ArrayBuffer>
type Node = {
  env: Record<string, string | undefined>
  stderr: { write(text: string): void }
  getBuiltinModule(name: 'node:child_process'): { execFileSync(file: string, args: string[], options?: { input?: Bytes; maxBuffer?: number; stdio?: 'pipe' }): Bytes }
  getBuiltinModule(name: 'node:fs'): { mkdtempSync(prefix: string): string; writeFileSync(path: string, data: string): void; readFileSync(path: string, encoding: 'utf8'): string; rmSync(path: string, options: { recursive: true; force: true }): void }
  getBuiltinModule(name: 'node:os'): { tmpdir(): string }
}
const node = (globalThis as unknown as { process: Node }).process
const { execFileSync } = node.getBuiltinModule('node:child_process')
const fs = node.getBuiltinModule('node:fs')

function hasAge() {
  try { execFileSync('age', ['--version'], { stdio: 'pipe' }); execFileSync('age-keygen', ['--version'], { stdio: 'pipe' }); return true } catch { return false }
}
const available = hasAge()
if (!available && !node.env.AGE_REQUIRED) node.stderr.write('SKIPPED: age yok (age ve age-keygen kurulu değil)\n')

const work = fs.mkdtempSync(`${node.getBuiltinModule('node:os').tmpdir()}/rv-age-`)
afterAll(() => fs.rmSync(work, { recursive: true, force: true }))

describe('a copy encrypted by the age program', () => {
  it.skipIf(!available && !node.env.AGE_REQUIRED)('is opened byte for byte with its key file', async () => {
    const keyFile = `${work}/key.txt`
    execFileSync('age-keygen', ['-o', keyFile], { stdio: 'pipe' })
    const keyText = fs.readFileSync(keyFile, 'utf8')
    const recipientFile = `${work}/recipient.txt`
    fs.writeFileSync(recipientFile, `${/# public key: (age1[0-9a-z]+)/u.exec(keyText)![1]}\n`)

    // 5 MiB and a part: 81 of age's 64 KiB blocks, the last one short.
    const plain: Bytes = new Uint8Array(5 * 1024 * 1024 + 1234)
    for (let index = 0, seed = 7; index < plain.length; index++) { seed = (seed * 1103515245 + 12345) % 2147483648; plain[index] = seed >>> 16 }
    const copy = execFileSync('age', ['--encrypt', '--recipients-file', recipientFile], { input: plain, maxBuffer: 16 * 1024 * 1024 })

    const identity = identityFromKeyFile(keyText)
    expect(identity).not.toBeNull()
    const opened = new Uint8Array(await new Response(await decryptBackup(new Blob([new Uint8Array(copy)]), identity!)).arrayBuffer())
    expect(opened.length).toBe(plain.length)
    expect(opened.every((value, index) => value === plain[index])).toBe(true)
  }, 60_000)
})
