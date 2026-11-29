import type { TipRow } from '../../../shared/ui/metric-store-tip'
import { returnPlatformName } from '../shared'

// The platforms behind the "Aksiyon Bekleyen" card, listed in its hover panel: the summary's per-platform split of the
// very count the card and the tab show (the server takes both in one pass). The biggest platform first, ties by name;
// platforms with none are left out, and a card that counts none lists nothing (no panel opens).
export function actionPlatformRows(split: Record<string, number> | null | undefined): TipRow[] {
  return Object.entries(split ?? {})
    .filter(([, count]) => count > 0)
    .map(([code, count]) => ({ key: code, code, name: returnPlatformName(code), count }))
    .sort((left, right) => right.count - left.count || left.name.localeCompare(right.name, 'tr'))
    .map(({ key, code, name, count }) => ({ key, code, name, value: `${count.toLocaleString('tr-TR')} iade` }))
}
