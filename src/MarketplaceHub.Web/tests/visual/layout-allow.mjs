// Layout findings the owner accepted, each with his dated words. An entry silences one rule on the elements its
// selector matches, on one screen (optionally one width and one theme):
//   { screen: 'orders', width: 375, theme: 'light', rule: 'K3', selector: '.rr-psize-btn', reason: '…',
//     approved: 'sahip, 2026-12-xx: "<the owner\'s words>"' }
// No wildcards (no '*' anywhere), no entry without the owner's approval. The number of entries may only go down
// (scripts/check-layout-allow.mjs, npm run check:layout-allow): fix the CSS instead of adding one here.
export const layoutAllow = [
  ...[1440, 1262].map(width => ({
    screen: 'returns', width, rule: 'K1', selector: '.rr-tblwrap',
    reason: 'İadeler tablosu sütunlarını korur ve 1262–1440 px\'te kendi kutusunda yana kayar (8 Kas kuralının liste tablosu istisnası; 5 Ara\'da yeniden onaylandı, denetim 06-ux §3.1 a). 1920 px\'te sığmalı: orada ölçülmeye devam eder.',
    approved: 'sahip, 2026-12-05: "şu an iyi"',
  })),
  {
    screen: 'dashboard', width: 1024, rule: 'K6', selector: '.rr-kc.rr-pick',
    reason: 'Genel Bakış kartları (Başlıkta Rakam tasarımı) kilitli; 1024 px\'te "Net Adet" etiketi iki satıra bölünüyor. Tasarım değişmeden düzeltilemez; sahip kartı yeniden açarsa buradan çıkar.',
    approved: 'sahip, 2026-11-07: "Başlıkta Rakam kartları onaylandı, yeniden tasarlanmasın"',
  },
]
