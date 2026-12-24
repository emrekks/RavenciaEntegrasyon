// The hints beside Fiyat Hesapla's Komisyon Oranı, Kargo Ücreti and Hizmet Bedeli: the marketplaces' published figures
// for women's clothing, one short value each (owner, 6 Nov 2026: "kısa kısa, uyarı olmasın"). Sources (6 Nov 2026):
// commission Ideasoft / Paraşüt (Oct 2026); cargo the marketplaces' contracted cargo lists (Oct 2026, 1–3 desi, KDV
// included); fees docs/KARGO-TARIFELERI-2026.md. The measured endpoint (GET /reports/price-assumptions) stays unused.
// The window names the month and the category under them (assumptionSource): they are published figures, not the seller's own.
export type HintContent = ReadonlyArray<readonly [store: string, value: string]>

const stores = ['Trendyol', 'Hepsiburada', 'N11', 'Pazarama', 'PttAVM', 'Shopify']
const hint = (...values: string[]): HintContent => stores.map((store, index) => [store, values[index]] as const)

export const commissionHint = hint('%21,5', '%21,6', '%20', '%19', '%15', '%6,29')
export const cargoHint = hint('98,34 ₺', '98,39 ₺', '100,50 ₺', '112,33 ₺', '81,25 ₺', '120 ₺')
export const serviceFeeHint = hint('13,19 ₺', '13,19 ₺', '%2', '8,28 ₺', '%1,5', '0 ₺')
export const assumptionSource = 'Kadın giyim, Ekim 2026’da yayınlanan değerler; sizinki farklı olabilir.'
