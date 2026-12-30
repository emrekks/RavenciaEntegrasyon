import { readdirSync, readFileSync } from 'node:fs'
import { join } from 'node:path'
import { expect, it } from 'vitest'

// A file that asks for the current password also says whose it is (reauth's PasswordOwnerField, or its own username field); without
// it the browser writes the saved user name into the text field before the password.
it('names the password owner wherever the current password is asked', () => {
  const root = join(process.cwd(), 'src')
  const files = readdirSync(root, { recursive: true, encoding: 'utf8' }).filter(name => name.endsWith('.tsx') && !name.includes('.test.'))
  const asking = files.filter(name => readFileSync(join(root, name), 'utf8').includes('autoComplete="current-password"'))
  expect(asking.length).toBeGreaterThan(3)
  expect(asking.filter(name => !/autoComplete="username"|<PasswordOwnerField \/>/.test(readFileSync(join(root, name), 'utf8')))).toEqual([])
})
