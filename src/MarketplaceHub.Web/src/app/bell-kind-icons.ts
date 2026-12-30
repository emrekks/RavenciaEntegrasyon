import type { UiIconName } from '../shared/components/UiIcon'
import type { BellKind } from '../shared/notification-kind'

/** One icon per kind, on its tab and on its rows: the ones the menu and İşlem Takibi's tabs use for the same things (owner, 30 Dec 2026). */
export const bellKindIcons: Record<BellKind, UiIconName> = { PROBLEM: 'alert', ORDER: 'orders', INFO: 'infoCircle' }
