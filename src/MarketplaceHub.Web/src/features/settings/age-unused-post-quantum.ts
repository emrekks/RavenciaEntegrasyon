// The build and the tests put this in place of '@noble/post-quantum/hybrid.js' inside typage (vite.config.ts,
// leaveOutUnusedAgeRecipients). Only the post-quantum recipients and identities (age1pq1…, AGE-SECRET-KEY-PQ-1…) reach it,
// and the panel has none: a saved public key is an X25519 one (62 characters), a key file is read for AGE-SECRET-KEY-1 only
// and the browser only makes keys and opens copies. Any use throws: it never answers with an empty or a wrong result.
const unused = new Proxy({}, { get() { throw new Error('Desteklenmeyen anahtar türü: kuantum sonrası (PQ) age anahtarları bu panelde yok.') } })

export const MLKEM768X25519 = unused
export const MLKEM768P256 = unused
