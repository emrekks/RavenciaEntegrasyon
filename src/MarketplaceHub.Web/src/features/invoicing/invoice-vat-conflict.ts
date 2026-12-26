// "KDV Oranı Uyuşmuyor" (owner, 26 Dec 2026: "Dursun, bana sor"): a line whose marketplace reported another VAT rate than the
// panel holds. The invoice waits until the owner picks one of the rates; nothing is picked beforehand (InvoiceVatRateConflictPolicy).
export type VatRateConflict = { orderLineId: string; description: string; sku: string | null; reportedRate: number; storedRate: number; cardRate: number | null; chosenRate: number | null
  /** What he may pick (InvoiceVatRateConflictPolicy.Offered); the server takes no other. */
  offeredRates: number[] | null }
/** The pick with the rates it was made between: the server takes it only while they are still those. */
export type VatRateChoice = { orderLineId: string; vatRate: number; reportedRate: number; storedRate: number; cardRate: number | null }

export const vatRateChoice = ({ orderLineId, reportedRate, storedRate, cardRate }: VatRateConflict, vatRate: number): VatRateChoice => ({ orderLineId, vatRate, reportedRate, storedRate, cardRate })
