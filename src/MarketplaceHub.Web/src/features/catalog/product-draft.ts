import { variantCodeMatchKey } from './platform-code-rules'
import { cardPrices } from './product-editor/card-prices'
// Taslak Olarak Kaydet: a card kept before it is complete. Only a new card (a copy too) or a card that is still a draft
// is saved as one: a card on sale or closed may be live on a marketplace, and a draft is left out of every send and
// stock count. The server keeps the same rule (ProductDraftPolicy).
export function canSaveAsDraft(editing: boolean, savedStatus: string | null | undefined) {
  return !editing || savedStatus?.trim().toUpperCase() === 'DRAFT'
}

export function isDraftStatus(status: string | null | undefined) {
  return status?.trim().toUpperCase() === 'DRAFT'
}

// The status a draft's form starts with: the status the normal Kaydet gives it (Satışa Açık), as the draft's own status
// is set only by Taslak Olarak Kaydet.
export function editorStatusFor(savedStatus: string | null | undefined) {
  const status = savedStatus?.trim().toUpperCase()
  return !status || status === 'DRAFT' ? 'ACTIVE' : status
}

// A draft needs a name to be found in the Taslak list: the product name, else the model code, else "Taslak Ürün" with
// the date and time it was saved (Istanbul time, as the panel shows every time).
export function draftProductTitle(title: string, modelCode: string, now: Date) {
  const named = title.trim() || modelCode.trim()
  if (named) return named
  const stamp = new Intl.DateTimeFormat('tr-TR', { timeZone: 'Europe/Istanbul', day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' }).format(now)
  return `Taslak Ürün ${stamp}`
}

// What still stops a draft (malformed or clashing values the server refuses too). A missing field never does: the
// checks of the normal save come back as the list of what to complete before the card goes on sale. The one exception
// is the stock code: every variant row is stored with one (a NOT NULL, unique column), and the panel never makes one
// up, so a row without it stops the draft with what to do instead of being saved under an invented code or dropped.
// A number box of the variant table holding text its reader refused (B1: "1.25", "1,250", "2,5" stock): the row keeps NaN,
// which would go out as null. Every save stops on it, a draft too, with what to type.
type NumberRow = { salePrice: number; listPrice: number; stock?: number; costPrice?: number | null }
export function unreadableNumberIssues(rows: ReadonlyArray<NumberRow>): string[] {
  const issues: string[] = []
  if (
    rows.some(row => Number.isNaN(row.salePrice) || Number.isNaN(row.listPrice) || (row.costPrice != null && Number.isNaN(row.costPrice)))
  ) issues.push('Bir varyantın fiyatı ya da maliyeti okunamadı; 1.250,50 biçiminde yazın (nokta yalnız binlik ayırıcıdır, kuruş için virgül ve en çok iki hane; en çok 9.999.999,99).')
  // A typed stock the reader refused is NaN; a fractional or negative stock can only be the stored one and is kept (O2).
  if (rows.some(row => row.stock != null && Number.isNaN(row.stock))) issues.push('Bir varyantın stoğu okunamadı; 1.250 gibi sıfır veya pozitif bir tam sayı girin (en çok 999.999).')
  return issues
}
export function draftBlockingIssues(rows: ReadonlyArray<{ sku: string; barcode: string; optionSignature: string } & NumberRow>, prices: { listPrice: string; salePrice: string }) {
  const issues: string[] = [...unreadableNumberIssues(rows)]
  const cardPriceIssue = cardPrices(prices.listPrice, prices.salePrice).issue
  if (cardPriceIssue) issues.push(cardPriceIssue)
  if (rows.some(row => row.salePrice < 0 || row.listPrice < row.salePrice)) issues.push('Her varyantta liste fiyatı satış fiyatından küçük olamaz.')
  // Compared as the server compares them (variantCodeMatchKey), so a doubled code is told here and not after the save.
  const skus = rows.map(row => row.sku.trim())
  const missingSkus = skus.filter(sku => !sku).length
  if (missingSkus) issues.push(`Stok kodu boş ${missingSkus} varyant satırı var. Her varyant stok koduyla saklanır ve panel stok kodu üretmez; bu satırlara stok kodu girin veya satırları silin. Diğer alanlar taslakta boş kalabilir.`)
  const filledSkus = skus.filter(Boolean)
  if (new Set(filledSkus.map(variantCodeMatchKey)).size !== filledSkus.length) issues.push('Stok kodları benzersiz olmalıdır.')
  const barcodes = rows.map(row => row.barcode.trim()).filter(Boolean)
  if (new Set(barcodes.map(variantCodeMatchKey)).size !== barcodes.length) issues.push('Barkodlar benzersiz olmalıdır.')
  const signatures = rows.map(row => row.optionSignature)
  if (new Set(signatures).size !== signatures.length) issues.push('Aynı varyant kombinasyonu iki kez oluşturulamaz.')
  return issues
}

// Red variant codes (a marketplace's barcode or stock code rule) stop every save but Taslak Olarak Kaydet: a draft is
// never sent, so it may keep them until it is completed.
export function variantCodeRulesStopSave(saveDraft: boolean, codeRuleBlock: string | null | undefined) {
  return !saveDraft && Boolean(codeRuleBlock)
}

// The list of what the draft still lacks, split into its sentences, at most `shown` of them with the rest counted.
export function draftMissingSummary(issueText: string, shown = 3) {
  const issues = issueText.split(/(?<=\.)\s+/u).map(item => item.trim()).filter(Boolean)
  if (!issues.length) return { count: 0, lines: [] as string[] }
  const lines = issues.slice(0, shown)
  if (issues.length > shown) lines.push(`ve ${issues.length - shown} eksik daha`)
  return { count: issues.length, lines }
}
