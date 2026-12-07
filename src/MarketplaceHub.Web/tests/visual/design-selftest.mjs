// The design sweep's own test (design-sweep.mjs runs it before every sweep): each D rule that once judged something
// wrongly gets a bad and a good sample inside a real page; the rule must name the bad one and stay quiet on the good one.
//   10  D3   a visible 20 px text is off the scale (bad); a label hidden with font-size: 0 is not a size (good)
//   11  D12  "Beden tablosu" on a plain button breaks Title Case (bad); the same text as the name of a reply template,
//            which the owner typed himself, is not judged (good)
//   12  D9   a framed card stretched below its content beside a card at content height is a dead gap (bad); a side column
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

const d9 = state => state === 'bad'
  ? `<div data-case="12-bad" style="display:grid;grid-template-columns:1fr 1fr;gap:12px;align-items:stretch">${card(['Kısa'])}${card(tall)}</div>`
  : `<div data-case="12-good" style="display:grid;grid-template-columns:200px 1fr;gap:0;align-items:stretch"><aside style="display:flex;flex-direction:column;background:#222;border-right:1px solid #666;font-size:13px"><div>Kütüphane</div></aside>${card(tall)}</div>`

export const designSelfTestHtml = `<div class="dt-fixture" style="display:grid;gap:16px;padding:16px;font-family:system-ui,sans-serif;color:#ddd">${d3('bad')}${d3('good')}${d12('bad')}${d12('good')}${d9('bad')}${d9('good')}</div>`

/** What each case must (bad) and must not (good) produce. */
export const designSelfTestExpectations = [
  { case: '10', rule: 'D3', what: 'görünür 20 px yazı ölçek dışı; font-size: 0 ile gizlenen etiket boy sayılmaz' },
  { case: '11', rule: 'D12', what: 'düz düğmede "Beden tablosu" Title Case dışı; yanıt şablonunun (sahibin yazdığı) adı yargılanmaz' },
  { case: '12', rule: 'D9', what: 'çerçeveli kart yanındaki kartın yüksekliğine gerilirse ölü boşluk; tek çizgili yan sütun çalışma alanının yüksekliğini alır' },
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
