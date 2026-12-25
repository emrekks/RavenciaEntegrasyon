// What offsite-backup-crypto.ts uses of typage (age-encryption). A dynamic import of the package itself keeps every export
// (armor, WebAuthn, the encrypter) in the download; through this module only these three and what they need are built.
export { Decrypter, generateX25519Identity, identityToRecipient } from 'age-encryption'
