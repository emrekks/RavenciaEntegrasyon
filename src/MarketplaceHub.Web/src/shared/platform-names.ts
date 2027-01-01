/**
 * The one place that names the platforms on screen. Codes ('N11', 'PTTAVM') are stored identifiers and never change;
 * only the label shown to the user comes from here. "PTT Kargo" is a cargo company, not a platform, and is not listed.
 */
export const TRENDYOL_EFATURAM_CODE = 'TRENDYOL_EFATURAM'

/** Marketplaces in the order every platform list shows them. */
export const platformDisplayOrder = ['TRENDYOL', 'HEPSIBURADA', 'N11', 'PAZARAMA', 'PTTAVM', 'SHOPIFY'] as const
export type MarketplaceCode = typeof platformDisplayOrder[number]

/** Whether a code is exactly one of the six marketplaces (the stored upper-case code; no trimming, no case folding). */
export function isMarketplaceCode(code: string | null | undefined): code is MarketplaceCode {
  return (platformDisplayOrder as readonly string[]).includes(code ?? '')
}

/** The marketplaces whose customer questions the panel reads, as the API’s platform table has them (PlatformProfile.Questions). */
export const questionPlatformCodes: readonly MarketplaceCode[] = ['TRENDYOL', 'HEPSIBURADA', 'N11', 'PAZARAMA']

/** Whether the panel reads the customer questions of an exact stored code. */
export function readsQuestions(code: string | null | undefined): code is MarketplaceCode {
  return (questionPlatformCodes as readonly string[]).includes(code ?? '')
}

/** The marketplaces that take "Satışa Aç" / "Satışa Kapat" from the panel, as the API has them (SaleStatusPlatforms). */
export const saleStatusPlatformCodes: readonly MarketplaceCode[] = ['TRENDYOL', 'HEPSIBURADA', 'N11', 'PAZARAMA', 'PTTAVM', 'SHOPIFY']

/** Whether a product can be opened and closed for sale from the panel on an exact stored code. */
export function takesSaleStatus(code: string | null | undefined): code is MarketplaceCode {
  return (saleStatusPlatformCodes as readonly string[]).includes(code ?? '')
}

/**
 * The marketplaces, Trendyol's statement apart, whose finance records the reports read, as the API’s platform table has them
 * (PlatformProfile.OrderCommissionSource), each with its name in the genitive.
 */
const financeRecordOwners: Record<string, string> = { HEPSIBURADA: 'Hepsiburada\'nın', N11: 'N11\'in', PAZARAMA: 'Pazarama\'nın' }

/** "Hepsiburada'nın" for a marketplace whose finance records the reports read; null for another. */
export const financeRecordOwner = (code: string): string | null => financeRecordOwners[code] ?? null

/** The marketplaces whose finance records name no payout amount, so a paid day's amount is only its records' sum. */
const withoutPayoutAmount: ReadonlySet<string> = new Set(['PAZARAMA'])
export const reportsNoPayoutAmount = (code: string): boolean => withoutPayoutAmount.has(code)

/** The marketplaces that pay each of their regions (Türkiye-Körfez, Avrupa, Azerbaycan) in a payout of its own. */
const regionalPayouts: ReadonlySet<string> = new Set(['TRENDYOL'])
export const paysByRegion = (code: string): boolean => regionalPayouts.has(code)

/** Shopify's row picks the package it shows from the order's fulfillments (orderDisplayShipment); the others show the first in display order. */
const withoutWaitingPackageFirst: ReadonlySet<string> = new Set(['SHOPIFY'])
export const showsWaitingPackageFirst = (code: string): boolean => !withoutWaitingPackageFirst.has(code)

/** The marketplace whose rates Fiyat Hesapla prices with (its profit has the items of Komisyon Tarifeleri). */
export const priceCalculatorPlatform: MarketplaceCode = 'TRENDYOL'

export const platformDisplayNames: Record<MarketplaceCode | typeof TRENDYOL_EFATURAM_CODE, string> = {
  TRENDYOL: 'Trendyol',
  HEPSIBURADA: 'Hepsiburada',
  N11: 'N11',
  PAZARAMA: 'Pazarama',
  PTTAVM: 'PttAVM',
  SHOPIFY: 'Shopify',
  TRENDYOL_EFATURAM: 'Trendyol E-Faturam'
}

/** "Trendyol, Hepsiburada, N11, Pazarama, PttAVM, Shopify": the marketplaces of saleStatusPlatformCodes as the screen names them. */
export const saleStatusPlatformNames = saleStatusPlatformCodes.map(code => platformDisplayNames[code]).join(', ')

/** The display name of a platform code; null for a code the panel does not know. */
export function knownPlatformName(code: string | null | undefined): string | null {
  const normalized = code?.trim().toUpperCase() ?? ''
  return (platformDisplayNames as Record<string, string>)[normalized] ?? null
}

/** The display name of a platform code, or `fallback` (the code itself by default) when it is unknown. */
export function platformDisplayName(code: string | null | undefined, fallback?: string): string {
  return knownPlatformName(code) ?? fallback ?? code ?? ''
}

/** A comparer that sorts platform codes in the display order; the invoice provider and unknown codes go last. */
export function comparePlatformCodes(a: string, b: string): number {
  const rank = (code: string) => {
    const normalized = code.trim().toUpperCase()
    const index = (platformDisplayOrder as readonly string[]).indexOf(normalized)
    return index >= 0 ? index : platformDisplayOrder.length + (normalized === TRENDYOL_EFATURAM_CODE ? 0 : 1)
  }
  return rank(a) - rank(b) || a.localeCompare(b, 'tr-TR')
}

/** The title of a connection card: its own name, except that the invoice provider's generic "E-Faturam" reads in full. */
export function connectionTitle(platformCode: string | null | undefined, displayName: string): string {
  if (platformCode?.trim().toUpperCase() === TRENDYOL_EFATURAM_CODE && /^e-?faturam$/iu.test(displayName.trim())) return platformDisplayNames.TRENDYOL_EFATURAM
  return displayName
}
