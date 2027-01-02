// The measured contract of Ürün Soruları' layout in a short window, in the format of css-contracts.mjs.
const page = '.app-shell.stitch-shell main .qi-page.qi-page'

export const questionsLayoutContract = {
  id: 'questions-short-window',
  note: 'Ürün Soruları yan çevrilmiş telefonda ve kısa pencerede de kullanılır (2 Oca 2027): gelen kutusu'
    + ' en az 480 px, üç sütunlu orta genişlikte (901-1279 px) en az 600 px\'tir, '
    + 'üstündeki süzgeç kartının altından başlar, Gönder düğmesi kutunun içinde kalır; yüksek pencerede kutu kalan yeri alır',
  states: [
    { name: '874x402', path: '/questions', width: 874, height: 402, touch: true, least: 480, ready: '.qi-inbox' },
    { name: '932x430', path: '/questions', width: 932, height: 430, touch: true, least: 600, ready: '.qi-composer-foot' },
    { name: '1024x600', path: '/questions', width: 1024, height: 600, touch: true, least: 600, ready: '.qi-composer-foot' },
    { name: '1440x900', path: '/questions', width: 1440, height: 900, least: 480, ready: '.qi-composer-foot' },
  ],
  async measure(page, state) {
    const found = await page.evaluate(({ least, threeColumns }) => {
      const found = []
      const inbox = document.querySelector('.qi-inbox').getBoundingClientRect()
      const above = document.querySelector('.qi-inbox').previousElementSibling.getBoundingClientRect()
      const foot = document.querySelector('.qi-composer-foot')?.getBoundingClientRect()
      if (inbox.height < least - 1) found.push(`gelen kutusu ${inbox.height.toFixed(0)} px; en az ${least} px olmalı`)
      if (above.bottom > inbox.top + 1) found.push(`süzgeç kartı gelen kutusunun ${(above.bottom - inbox.top).toFixed(0)} px üstüne biniyor`)
      if (threeColumns && foot && foot.bottom > inbox.bottom + 1) found.push(`Gönder satırı gelen kutusundan ${(foot.bottom - inbox.bottom).toFixed(0)} px taşıyor`)
      return found
    }, { least: state.least, threeColumns: state.width > 900 })
    return { found, data: null }
  },
  seeded: [
    { name: 'kutu yalnız kalan yeri alır (eski kural)', css: `${page} { grid-template-rows: repeat(3, max-content) minmax(0, 1fr) !important; }`, on: ['932x430', '1024x600'], expect: /gelen kutusu \d+ px; en az 600/ },
    { name: 'orta genişlikte de 480 px', css: `${page} { --qi-inbox-min: 480px !important; }`, on: ['932x430'], expect: /gelen kutusu 480 px; en az 600/ },
  ],
}
