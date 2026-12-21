// The design sweep's own test (design-sweep.mjs runs it before every sweep): each D rule that once judged something
// wrongly gets a bad and a good sample inside a real page; the rule must name the bad one and stay quiet on the good one.
//   10  D3   a visible 20 px text is off the scale (bad); a label hidden with font-size: 0 is not a size (good)
//   11  D12  "Beden tablosu" on a plain button breaks Title Case (bad); the same text as the name of a reply template,
//            which the owner typed himself, is not judged (good)
//   13  D4   a card with other padding than the cards beside it (bad); a tab row and a heading divided by one border line
//            keep their own padding (good)
//   14  D6   a block pulled over its sibling by a negative margin overlaps (bad); a sticky bar rests over content (good)
//   15  D12  "Seçili ürün" (a counted noun used as a word) breaks Title Case (bad); "3 ürün", "Süre (gün)" and "Ürün ve Marka" are fine (good)
//   16  D3   three twins at 12 px and one at 13 px: the odd one is flagged (bad); an even 2 / 2 split sets no norm (good)
//   12  D9  a framed card stretched below its content beside a card at content height is a dead gap (bad); a side column
//            of a workbench (one divider border, no radius) takes the workbench's height by design (good)

const frame = 'border:1px solid #666;border-radius:12px;padding:8px;box-sizing:border-box'
const card = lines => `<div style="${frame};font-size:13px">${lines.map(line => `<div>${line}</div>`).join('')}</div>`

const tall = ['Uzun', 'içerik', 'satırları', 'yan kartı', 'uzatır', 'burada', 'bitiyor', 'şimdi']

const d3 = state => state === 'bad'
  ? '<div data-case="10-bad" style="display:flex;gap:8px"><span style="font-size:20px">Büyük Metin</span></div>'
  : '<div data-case="10-good" style="display:flex;gap:8px"><span style="display:inline-block;width:24px;height:24px;font-size:0">Trendyol</span><span style="font-size:13px">Aktif</span></div>'

const d12 = state => state === 'bad'
  ? '<div data-case="11-bad"><button type="button" style="font-size:13px">Beden tablosu</button></div>'
  : '<div data-case="11-good"><div class="rv-question-bubbles"><button type="button" style="font-size:13px">Beden tablosu</button></div></div>'

const d15 = state => state === 'bad'
  ? '<div data-case="15-bad"><button type="button" style="font-size:13px">Seçili ürün</button></div>'
  : '<div data-case="15-good" style="display:flex;gap:8px"><button type="button" style="font-size:13px">3 ürün</button><button type="button" style="font-size:13px">Süre (gün)</button><button type="button" style="font-size:13px">Ürün ve Marka</button></div>'

const twins = (id, sizes) => `<div data-case="${id}" style="display:flex;gap:8px">${sizes.map(size => `<span class="dt-twin" style="font-size:${size}px">Metin</span>`).join('')}</div>`
const d16 = state => state === 'bad' ? twins('16-bad', [12, 12, 12, 13]) : twins('16-good', [12, 12, 13, 13])

const d9 = state => state === 'bad'
  ? `<div data-case="12-bad" style="display:grid;grid-template-columns:1fr 1fr;gap:12px;align-items:stretch">${card(['Kısa'])}${card(tall)}</div>`
  : `<div data-case="12-good" style="display:grid;grid-template-columns:200px 1fr;gap:0;align-items:stretch"><aside style="display:flex;flex-direction:column;background:#222;border-right:1px solid #666;font-size:13px"><div>Kütüphane</div></aside>${card(tall)}</div>`

const padded = (pad, text) => `<div style="border:1px solid #666;border-radius:12px;padding:${pad}px;box-sizing:border-box;font-size:13px;min-height:56px"><div>${text}</div></div>`
const d4 = state => state === 'bad'
  ? `<div data-case="13-bad" style="display:grid;gap:8px">${padded(8, 'Bir')}${padded(8, 'İki')}${padded(8, 'Üç')}${padded(20, 'Dört')}</div>`
  : `<div data-case="13-good" style="display:grid;gap:8px">${padded(8, 'Bir')}${padded(8, 'İki')}${padded(8, 'Üç')}<div class="rv-tabs" style="border:1px solid #666;padding:0 4px;min-height:56px;font-size:13px"><a>Sekme</a><a>Sekme 2</a></div><header style="border-bottom:1px solid #666;padding:0 0 20px;min-height:56px;font-size:13px"><span>Başlık</span><span>Eylem</span></header><div style="display:grid;gap:8px">${padded(0, 'Liste')}${padded(0, 'Liste 2')}${padded(12, 'Filtre')}</div></div>`

const overlapBox = (extra, text) => `<div style="border:1px solid #666;border-radius:12px;padding:8px;box-sizing:border-box;font-size:13px;min-height:56px;${extra}">${text}</div>`
const d6 = state => state === 'bad'
  ? `<div data-case="14-bad" style="display:block">${overlapBox('', 'Üst blok')}${overlapBox('margin-top:-24px', 'Üste binen blok')}</div>`
  : `<div data-case="14-good" style="display:block">${overlapBox('', 'Üst blok')}${overlapBox('margin-top:-24px;position:sticky;bottom:0', 'Yapışkan çubuk')}</div>`

// D13 runs on opened layers only (layer: true, scope .dt-layer): a plain absolute box the page scrolled out of the window
// (the top bar's running-jobs trigger) is not a misplaced layer; a fixed layer partly above the window is.
export const designLayerSelfTestHtml = `<div class="dt-layer" data-case="17-good" style="position:absolute;top:-300px;left:20px;width:120px;height:40px;font-size:13px">Kayan çubuk</div><div class="dt-layer" data-case="17-bad" style="position:fixed;top:-20px;left:200px;width:160px;height:60px;font-size:13px">Taşan menü</div>`

// Case 18: the top bar is fixed, but the page slid it above the window (translateY): the icon ring (absolute svg) that appears in it while a job runs is page chrome, not a layer; a real menu inside the bar that overflows still is.
export const designChromeSelfTestHtml = `<div class="rv-topbar" style="position:fixed;top:0;left:0;width:300px;height:62px;transform:translateY(-100px);transition:none"><button type="button" style="position:relative;width:44px;height:44px"><svg class="dt-layer" data-case="18-good" style="position:absolute;top:10px;left:10px;width:20px;height:20px"></svg></button></div><div class="rv-topbar" style="position:fixed;top:0;left:320px;width:300px;height:62px;transition:none"><div class="dt-layer" data-case="18-bad" role="dialog" style="position:absolute;top:-50px;left:0;width:160px;height:60px;opacity:1;visibility:visible;transform:none;animation:none;transition:none;font-size:13px">Taşan menü</div></div>`

export const designSelfTestHtml = `<div class="dt-fixture" style="display:grid;gap:16px;padding:16px;font-family:system-ui,sans-serif;color:#ddd">${d3('bad')}${d3('good')}${d12('bad')}${d12('good')}${d9('bad')}${d9('good')}${d4('bad')}${d4('good')}${d6('bad')}${d6('good')}${d15('bad')}${d15('good')}${d16('bad')}${d16('good')}</div>`

/** What each case must (bad) and must not (good) produce. */
export const designSelfTestExpectations = [
  { case: '10', rule: 'D3', what: 'görünür 20 px yazı ölçek dışı; font-size: 0 ile gizlenen etiket boy sayılmaz' },
  { case: '11', rule: 'D12', what: 'düz düğmede "Beden tablosu" Title Case dışı; yanıt şablonunun (sahibin yazdığı) adı yargılanmaz' },
  { case: '12', rule: 'D9', what: 'çerçeveli kart yanındaki kartın yüksekliğine gerilirse ölü boşluk; tek çizgili yan sütun çalışma alanının yüksekliğini alır' },
  { case: '13', rule: 'D4', what: 'yanındakilerden başka iç boşluklu kart; sekme satırı (.rv-tabs) ve tek çizgiyle ayrılan başlık kendi boşluğunu korur' },
  { case: '15', rule: 'D12', what: 'sayılan isim ("ürün") kendi başına kelime olarak küçük harfle yazılırsa Title Case dışı; sayıdan sonra ("3 ürün") ve parantezli birimde ("(gün)") serbest' },
  { case: '16', rule: 'D3', what: 'aynı sınıftaki üç kardeş 12 px, biri 13 px: aykırı olan bulgu; 2 / 2 bölünme norm kurmaz (hangi yarının yanlış olduğu DOM sırasına bağlı olurdu)' },
  { case: '17', rule: 'D13', what: 'pencerenin üstüne taşan açık katman (menü) bulgu; sayfa kayınca pencere dışında kalan sıradan mutlak kutu (üst çubuk) katman sayılmaz' },
  { case: '18', rule: 'D13', what: 'sayfanın pencere dışına kaydırdığı üst çubuktaki simge halkası (çalışan iş göstergesi) katman sayılmaz; çubuğun içinde pencereden taşan gerçek bir katman (dialog) bulgu verir' },
  { case: '14', rule: 'D6', what: 'negatif kenar boşluğuyla üst bloğa binen blok; yapışkan çubuk içeriğin üstünde durur' },
]

/** Compares the findings ({ rule, case, msg }) with the expectations; returns the failures. */
export function judgeDesignSelfTest(findings) {
  const failures = []
  for (const { case: id, rule, what } of designSelfTestExpectations) {
    if (!findings.some(finding => finding.case === `${id}-bad` && finding.rule === rule)) failures.push(`tasarım öz-testi ${id} (${what}): ${rule} hatalı örneği yakalamadı`)
    const loud = findings.filter(finding => finding.case === `${id}-good` && finding.rule === rule)
    if (loud.length) failures.push(`tasarım öz-testi ${id} (${what}): ${rule} doğru örneğe de bulgu verdi: ${loud.map(finding => finding.msg).join('; ')}`)
  }
  return failures
}
