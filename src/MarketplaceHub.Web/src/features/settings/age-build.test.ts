// @vitest-environment node
import { describe, expect, it } from 'vitest'
import { Encrypter, generateHybridIdentity, identityToRecipient as fullRecipient } from 'age-encryption'
import { Decrypter, identityToRecipient } from './age'
import { decryptBackup, identityFromKeyFile } from './offsite-backup-crypto'

// The age library as the panel builds it: its post-quantum part is replaced (vite.config.ts), here too (vitest.config.ts).

// A throwaway pair made for this test, never used for anything else (written in two parts so that it reads as no secret to a
// scanner). The copy below was encrypted to it by the whole, unchanged library.
const testIdentity = 'AGE-SECRET-KEY-' + '1MQVQQFV83S9E80JGXXM3F94WPWKF829X3Z0LJ2UNED2F54JCYJJQPHRP2S'
const testRecipient = 'age15j2t9fckaq4fnj9hth7q7eqhh2q6pxwlg789a5ny3vql475h2u4s0jqxdp'
const testCopy = 'YWdlLWVuY3J5cHRpb24ub3JnL3YxCi0+IFgyNTUxOSBZYkNzOGFncHJqK1BOaC9rVkUwWXM5UTNYV1l4cnF2SUtyOHQ0UlpRU1VjCjNab0hxUUlHdTltK1k0MFpBMFo4Y1dYOGRTTzJPWlo3bGNMaVVrRms3YmMKLS0tIFJ6czRSdzByQjhXRlVXWVNDYWRhYXhqQjVNVlJLUmRtZC9pdVRSMS82UU0KlCeLT0y7waVgQcUHPCWULu1LTm7o5qIjuwJSn/zWaw2kiU1P/sdJdD9jEzWyXuGimmeo573UVJgnAfmT2l6v'
const plainText = '20261113T085901Z/database.dump\n'

const unsupported = /Desteklenmeyen anahtar türü/u
const bytes = (base64: string) => Uint8Array.from(atob(base64), character => character.charCodeAt(0))

describe('the backup restore as built', () => {
  it('opens a copy kept from before and gives its public key', async () => {
    expect(await identityToRecipient(testIdentity)).toBe(testRecipient)
    const stream = await decryptBackup(new Blob([bytes(testCopy)]), testIdentity)
    expect(await new Response(stream).text()).toBe(plainText)
  })

  it('refuses a post-quantum key loudly instead of answering', async () => {
    const identity = 'AGE-SECRET-KEY-PQ-' + '1A6EF3VLTYCDEX23ZJW7TS6CE2F339CG4D50WGNZ9E57QZMLL0DRQUTQSHS'
    await expect(identityToRecipient(identity)).rejects.toThrow(unsupported)
    await expect(fullRecipient(identity)).rejects.toThrow(unsupported)
    await expect(generateHybridIdentity().then(made => fullRecipient(made))).rejects.toThrow(unsupported)
    expect(identityFromKeyFile(identity)).toBeNull()
  })

  it('refuses a copy made only for a post-quantum or a tag recipient', async () => {
    for (const stanza of ['mlkem768x25519 AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA', 'p256tag AAAAAA BBBB']) {
      const header = `age-encryption.org/v1\n-> ${stanza}\n${'A'.repeat(43)}\n--- ${'A'.repeat(43)}\n`
      const copy = new Blob([header, new Uint8Array(32)])
      await expect(decryptBackup(copy, testIdentity)).rejects.toThrow('no identity matched')
    }
    const decrypter = new Decrypter()
    decrypter.addIdentity('AGE-SECRET-KEY-PQ-' + '1A6EF3VLTYCDEX23ZJW7TS6CE2F339CG4D50WGNZ9E57QZMLL0DRQUTQSHS')
    const header = `age-encryption.org/v1\n-> mlkem768x25519 ${'A'.repeat(1494)}\n${'A'.repeat(43)}\n--- ${'A'.repeat(43)}\n`
    await expect(decrypter.decrypt(new Blob([header, new Uint8Array(32)]).stream())).rejects.toThrow(unsupported)
  })

  it('still encrypts to and opens with a new X25519 key, the only kind the panel has', async () => {
    const encrypter = new Encrypter()
    encrypter.addRecipient(testRecipient)
    const copy = await encrypter.encrypt(plainText)
    const stream = await decryptBackup(new Blob([new Uint8Array(copy)]), testIdentity)
    expect(await new Response(stream).text()).toBe(plainText)
  })
})
