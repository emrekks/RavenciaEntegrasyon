// The production build puts this in place of '@noble/post-quantum/hybrid.js' inside typage (vite.config.ts,
// leaveOutUnusedAgeRecipients). Only the post-quantum recipients and identities (age1pq1…, AGE-SECRET-KEY-PQ-1…) reach it,
// and the panel has none: a saved public key is an X25519 one (62 characters) and a key file is read for AGE-SECRET-KEY-1 only.
const unused = new Proxy({}, { get() { throw new Error('Post-quantum age keys are not part of this build.') } })

export const MLKEM768X25519 = unused
export const MLKEM768P256 = unused
