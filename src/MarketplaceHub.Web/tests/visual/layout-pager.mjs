// K16 sayfalama: ortak Pager (nav.rr-pager) çok sayfalı bir listede (Ürünler, sahte toplam 1200 adet) 375 ve 1440 px'te:
// numaralar tek satırda, düğmeler eşit yükseklikte ve genişlikleri sayıdan başka bir şeyle değişmez, hiçbir şey kutudan taşmaz,
// 1. sayfada beklenen pencere (dar telefonda ≤420 px yalnız ilk, geçerli ve son sayfa: "1 … N"; 760 px'e kadar ±1; geniş ekranda ±2) vardır ve DOM'da gizlenmiş sayfa düğmesi yoktur.
import { catalog } from './fixtures/catalog.mjs'

const productPage = catalog.find(([matcher]) => matcher === 'GET /products')[1]
/** installApiMock override: the products list answers with a long list (page 1 real items, total 1200). */
export const longProductList = ['GET /products', context => ({ ...productPage(context), totalCount: 1200, hasMore: true, nextCursor: '20' })]

export const pagerPath = '/products'
export const pagerReady = ['table.rr-ptbl tbody tr', '.rr-pager .rr-pages button[aria-current="page"]']

export function pagerAudit() {
  const out = []
  const pager = document.querySelector('.rr-pager')
  const pages = pager?.querySelector('.rr-pages')
  if (!pager || !pages) return ['sayfalama bulunamadı']
  const narrow = window.innerWidth <= 420
  const phone = window.innerWidth <= 760
  const buttons = [...pages.children]
  const tops = buttons.map(el => el.getBoundingClientRect().top)
  if (Math.max(...tops) - Math.min(...tops) > 1) out.push(`numaralar tek satırda değil (üst kenar farkı ${(Math.max(...tops) - Math.min(...tops)).toFixed(1)} px)`)
  const heights = buttons.map(el => el.getBoundingClientRect().height)
  if (Math.max(...heights) - Math.min(...heights) > 1) out.push(`düğme yükseklikleri eşit değil (${Math.min(...heights).toFixed(1)}–${Math.max(...heights).toFixed(1)})`)
  const numbers = buttons.filter(el => el.tagName === 'BUTTON' && /^\d+$/.test(el.textContent.trim()))
  const widths = numbers.filter(el => el.textContent.trim().length === 1).map(el => el.getBoundingClientRect().width)
  if (widths.length > 1 && Math.max(...widths) - Math.min(...widths) > 1) out.push('tek haneli düğmeler eşit genişlikte değil')
  const text = buttons.map(el => el.textContent.trim() || '‹›').join(' ')
  const expected = narrow ? /^‹› 1 … \d+ ‹›$/ : phone ? /^‹› 1 2 … \d+ ‹›$/ : /^‹› 1 2 3 … \d+ ‹›$/
  if (!expected.test(text)) out.push(`1. sayfada beklenen pencere yok: "${text}"`)
  for (const el of buttons) if (el.scrollWidth > el.clientWidth + 1) out.push(`"${el.textContent.trim()}" düğmesinin içeriği taşıyor`)
  for (const el of buttons) { const hidden = getComputedStyle(el).display === 'none'; if (hidden) out.push('gizlenmiş sayfa düğmesi var (pencere CSS ile değil bileşenle belirlenmeli)') }
  const box = pager.getBoundingClientRect()
  for (const el of pager.querySelectorAll('*')) { const r = el.getBoundingClientRect(); if (r.width && (r.right > box.right + 1 || r.left < box.left - 1)) { out.push(`${el.className || el.tagName} sayfalama kutusundan taşıyor`); break } }
  if (document.documentElement.scrollWidth > window.innerWidth + 1) out.push('sayfa yatay kayıyor')
  return out
}

// A pager inside a bordered list card keeps the card's own inset: its content never touches the card's left, right or bottom
// edge (at least 8 px inside the border). A card without a border (tablet and phone lists) is not a card edge to keep off.
export function pagerCardInsetAudit() {
  const pager = document.querySelector('.rr-pager')
  const card = pager?.closest('.rr-panel')
  if (!pager || !card) return []
  const style = getComputedStyle(card)
  if (!parseFloat(style.borderLeftWidth)) return []
  const box = card.getBoundingClientRect()
  const kids = [...pager.children].map(el => el.getBoundingClientRect()).filter(r => r.width && r.height)
  if (!kids.length) return []
  const gaps = { left: Math.min(...kids.map(r => r.left)) - box.left, right: box.right - Math.max(...kids.map(r => r.right)), bottom: box.bottom - Math.max(...kids.map(r => r.bottom)) }
  return Object.entries(gaps).filter(([, gap]) => gap < 8).map(([side, gap]) => `sayfalama kartın ${side} kenarına ${gap.toFixed(1)} px yakın (en az 8 px içeride olmalı)`)
}
