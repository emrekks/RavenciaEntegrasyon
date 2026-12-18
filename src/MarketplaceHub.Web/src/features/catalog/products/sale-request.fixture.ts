// Made-up stores of POST /products/sale-status/preview for the tests of the sale menu and window; nothing reaches a marketplace.
import type { SalePreview, SaleStore } from './sale-request'

const direction = { models: 0, cards: 0, variants: 0, extraCards: 0, waitingModels: 0, alreadyModels: 0, blockedModels: 0, blockedReason: null }

export const pttStore: SaleStore = {
  connectionId: 'c-ptt', platformCode: 'PTTAVM', displayName: 'PttAVM', ready: true, notReadyReason: null, wholeFamily: true, pausesPriceStock: false, reportsSaleState: true, notLinkedModels: 1, closesByArchive: false, withoutCodeVariants: 0,
  closesAsDraft: false, stockBeforeOpening: false, codeLabel: 'ürün numarası',
  open: { ...direction, models: 2, cards: 3, variants: 48, extraCards: 5, alreadyModels: 4 },
  close: { ...direction, models: 4, cards: 4, variants: 60, alreadyModels: 2 }
}
export const pazaramaStore: SaleStore = {
  connectionId: 'c-pzr', platformCode: 'PAZARAMA', displayName: 'Pazarama', ready: true, notReadyReason: null, wholeFamily: false, pausesPriceStock: true, reportsSaleState: false, notLinkedModels: 0, closesByArchive: false, withoutCodeVariants: 0,
  closesAsDraft: false, stockBeforeOpening: false, codeLabel: 'barkodu',
  open: { ...direction, alreadyModels: 7 },
  close: { ...direction, models: 7, cards: 9, variants: 70 }
}
export const salePreview = (...connections: SaleStore[]): SalePreview => ({ modelCount: 7, cardCount: 9, connections })
