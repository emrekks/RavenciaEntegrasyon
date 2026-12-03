// Layout findings the owner accepted, each with his dated words. An entry silences one rule on the elements its
// selector matches, on one screen (optionally one width and one theme):
//   { screen: 'orders', width: 375, theme: 'light', rule: 'K3', selector: '.rr-psize-btn', reason: '…',
//     approved: 'sahip, 2026-12-xx: "<the owner\'s words>"' }
// No wildcards (no '*' anywhere), no entry without the owner's approval. The number of entries may only go down
// (scripts/check-layout-allow.mjs, npm run check:layout-allow): fix the CSS instead of adding one here.
export const layoutAllow = []
