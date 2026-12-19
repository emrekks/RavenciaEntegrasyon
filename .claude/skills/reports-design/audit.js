// Layout audit of the Raporlar page. Run it in the preview page (http://127.0.0.1:4319/reports) with the browser's
// javascript tool; it returns at once and fills window.__reportsAudit = { done, findings } in about two minutes.
// For each tab and width it loads the page in a hidden frame and lists:
//   HEIGHT  cards (panels) side by side in one row whose heights differ by more than 2px;
//   GAP     a vertical gap between rows of a grid other than 20px;
//   SCROLL  a page wider than the window (horizontal scroll);
//   EMPTY   a tab that rendered no report body;
//   CLIP    a metric value, its second line or a strip figure cut off (wider than its box or past its row's edge);
//   KPIHEIGHT  KPI boxes of more than one height on a tab (Genel Bakış apart);
//   KPIBAND  a row of KPI boxes whose fullest box has a dead band under its content; LABEL  a KPI box's label on two lines or cut.
// Pass widths as window.__reportsAuditWidths (e.g. [1000, 1100, 1200, 1280, 1366, 1440, 375]) to check others.
// An empty findings list means the layout follows the spacing rules.
window.__reportsAudit = { done: false, findings: [] };
(async () => {
  const views = ['', '?view=geo', '?view=products', '?view=products&sub=brands', '?view=profit', '?view=ops&sub=returns', '?view=ops&sub=cancellations',
    '?view=ops&sub=cargo', '?view=ops&sub=invoices', '?view=stock', '?view=payouts', '?view=orders', '?view=customers']
  const widths = window.__reportsAuditWidths ?? [1000, 1280, 1800]
  const findings = window.__reportsAudit.findings
  const box = item => item.matches('.reports-panel, .reports-card, section, .reports-stack') ? item : item.querySelector('.reports-panel, .reports-card, section') ?? item
  for (const width of widths) for (const view of views) {
    const frame = document.createElement('iframe')
    frame.style.cssText = `position:fixed;left:0;top:0;width:${width}px;height:900px;opacity:0;pointer-events:none`
    frame.src = `/reports${view}${view ? '&' : '?'}audit=${Math.random()}`
    document.body.append(frame)
    await new Promise(resolve => { frame.onload = resolve })
    await new Promise(resolve => setTimeout(resolve, 2500))
    const where = `${width}px ${view || '?view=overview'}`
    const doc = frame.contentDocument
    // Blocks below the first screen are drawn a moment later (reports-page/Deferred.tsx): wait for them, 10 s at most.
    for (let waited = 0; waited < 10000 && doc.querySelector('[data-deferred]'); waited += 100) await new Promise(resolve => setTimeout(resolve, 100))
    if (doc.querySelector('[data-deferred]')) findings.push(`DEFERRED ${where}: ${doc.querySelectorAll('[data-deferred]').length} blocks still waiting after 10 s`)
    const body = doc.querySelector('.reports-body')
    if (!body) { findings.push(`EMPTY ${where}`); frame.remove(); continue }
    if (doc.documentElement.scrollWidth > width + 1) findings.push(`SCROLL ${where}: ${doc.documentElement.scrollWidth}px wide`)
    for (const grid of body.querySelectorAll('.reports-grid, .reports-lists, .reports-summary, .reports-overview, .reports-overview-row, .reports-hero-grid')) {
      const items = [...grid.children].filter(item => item.offsetHeight > 0)
      const rows = {}
      for (const item of items) (rows[Math.round(item.getBoundingClientRect().top)] ??= []).push(item)
      for (const row of Object.values(rows)) {
        if (row.length < 2) continue
        const boxes = row.map(box)
        if (!boxes.every(item => /reports-(panel|card|stack)/.test(item.className))) continue
        const heights = boxes.map(item => Math.round(item.getBoundingClientRect().height))
        if (Math.max(...heights) - Math.min(...heights) > 2)
          findings.push(`HEIGHT ${where} .${grid.className.split(' ').join('.')}: ${boxes.map((item, index) => `${item.querySelector('h2')?.textContent ?? item.className} ${heights[index]}px`).join(' | ')}`)
      }
      const tops = Object.keys(rows).map(Number).sort((a, b) => a - b)
      for (let index = 1; index < tops.length; index++) {
        const bottom = Math.max(...rows[tops[index - 1]].map(item => item.getBoundingClientRect().bottom))
        // The next row's real top, not its rounded key: a card height ending in .5 made an exact 20px gap read 19 or 21.
        const gap = Math.round(Math.min(...rows[tops[index]].map(item => item.getBoundingClientRect().top)) - bottom)
        // Between cards 20px, on a phone (760px and under) the page's 12px.
        if (gap !== (width <= 760 ? 12 : 20)) findings.push(`GAP ${where} .${grid.className.split(' ').join('.')}: ${gap}px`)
      }
    }
    // A figure must never be cut: a value or its second line wider than its box, or running past its row's right edge.
    for (const element of body.querySelectorAll('.reports-metric-value, .reports-metric-main, .reports-metric-value strong, .reports-metric-sub, .reports-kpis strong, .reports-hero-value strong, .reports-hero-row strong:not(.is-text), .reports-period-facts strong')) {
      const row = element.closest('.reports-metric, .reports-kpis > div, .reports-hero-row, .reports-hero, .reports-period-facts > div')
      const clipped = element.scrollWidth > element.clientWidth + 1 || (row && element.getBoundingClientRect().right > row.getBoundingClientRect().right + 1)
      if (clipped) findings.push(`CLIP ${where} ${row?.querySelector('.reports-metric-name, .reports-kpi-label, .reports-hero-row-label, .reports-hero-aside, dt')?.textContent ?? element.className}: "${element.textContent}"`)
    }
    // A KPI box takes its content's height (owner, 1 Dec 2026): in every row of a strip the fullest box has about its
    // padding (16px) under its content; a row where even the fullest box has more than 24px of empty band is a dead gap.
    for (const strip of body.querySelectorAll('.reports-kpis')) {
      const rows = {}
      for (const item of strip.children) (rows[Math.round(item.getBoundingClientRect().top)] ??= []).push(item)
      for (const row of Object.values(rows)) {
        const kids = item => [...item.children].filter(child => !child.matches('.rv-card-bg, .reports-sr')).map(child => child.getBoundingClientRect())
        const slack = row.map(item => item.getBoundingClientRect().bottom - Math.max(...kids(item).map(box => box.bottom)))
        // A card without a note has its label and figure centred (skill rule 10): the band is then above the content as much as under it, which is no dead band.
        const lift = row.map(item => Math.min(...kids(item).map(box => box.top)) - item.getBoundingClientRect().top)
        if (Math.min(...slack) > 24 && Math.min(...slack.map((value, index) => value - lift[index])) > 8) findings.push(`KPIBAND ${where} ${strip.getAttribute('aria-label')}: ${Math.round(Math.min(...slack))}px empty under the fullest box`)
      }
    }
    // One tab, one KPI card height (owner, 1 Dec 2026), Genel Bakış's locked cards apart.
    const kpiHeights = [...new Set([...body.querySelectorAll('.reports-kpis > div')].filter(item => !item.closest('.reports-overview')).map(item => Math.round(item.getBoundingClientRect().height)))]
    if (kpiHeights.length > 1) findings.push(`KPIHEIGHT ${where}: ${kpiHeights.join(', ')}px`)
    // A label wraps, or pushes its (i) mark out of its card. A long label on a phone is cut with an ellipsis on purpose (the mark stays).
    for (const label of body.querySelectorAll('.reports-kpis .reports-kpi-label')) {
      const cell = label.closest('.reports-kpis > div'), mark = label.querySelector('.reports-tip-mark')
      if (label.getBoundingClientRect().height > 40 || (mark && cell && mark.getBoundingClientRect().right > cell.getBoundingClientRect().right - 8)) findings.push(`LABEL ${where}: "${label.textContent}" wraps or loses its mark`)
    }
    frame.remove()
  }
  window.__reportsAudit.done = true
})()
'started'
