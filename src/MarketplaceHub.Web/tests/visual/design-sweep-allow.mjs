// The design sweep's backlog (design-sweep.mjs): findings recorded for the page work packages, one key per
// rule | route | width | page or layer | element. The list may only shrink (npm run check:design-allow): fix the CSS and
// write it again with --write-allow; never add a key by hand.
export const designAllow = [
  "D3|reports|1262|page|strong",
  "D3|reports|1920|page|strong",
  "D3|reports|402|page|strong",
  "D9|reports-geo|1262|page|section.reports-panel",
  "D9|reports-geo|1920|page|section.reports-panel",
  "D9|reports-ops|1262|page|section.reports-panel.reports-list",
  "D9|reports-ops|1920|page|section.reports-panel.reports-list",
  "D9|reports-products|1262|page|section.reports-panel.reports-list",
  "D9|reports-products|1920|page|section.reports-panel.reports-list",
  "D9|reports|1262|page|section.reports-card.reports-hero-card",
  "D9|reports|1920|page|section.reports-card.reports-hero-card",
  "K1|promotions|1262|page|div.commission-table-wrap",
  "K1|reports-products|1262|page|div.reports-table-wrap",
  "K1|reports-products|1920|page|div.reports-table-wrap",
  "K1|reports-profit|1262|page|div.reports-table-wrap",
  "K1|returns|1262|page|div.rr-tblwrap",
  "K6|jobs-bildirimler|1262|page|div.rr-fld",
  "K9|reports-products|402|page|div",
  "K9|reports-profit|1262|page|div",
  "K9|reports-profit|402|page|div",
  "K9|reports-stock|1262|page|div",
  "K9|reports-stock|1920|page|div",
]
