import type { AppNotification, NotificationSubject } from './notifications'

const resultWords = { success: 'Başarılı', skipped: 'Atlandı', error: 'Hata' } as const
export const NOTIFICATION_ITEMS_SHOWN = 10

/** The records a notification touched: the first ten with their result ("Başarılı", "Atlandı", "Hata: reason") and the rest as a count. */
export function notificationItemList(notification: AppNotification) {
  const items = notification.items ?? []
  return {
    total: items.length,
    shown: items.slice(0, NOTIFICATION_ITEMS_SHOWN).map(item => ({
      ...item,
      note: item.result ? `${resultWords[item.result]}${item.reason ? `: ${item.reason.replace(/[.\s]+$/u, '')}` : ''}` : null
    })),
    more: Math.max(0, items.length - NOTIFICATION_ITEMS_SHOWN)
  }
}

export type NotificationItemEntry = NotificationSubject & { note: string | null }
/** One row of "Etkilenen Kayıtlar": records that share a label (a model's colour cards) as one row. */
export type NotificationItemGroup = { key: string; name: string; code: string | null; entries: NotificationItemEntry[]; colours: string[] | null }

/** "Kadın Bluz (SLR007VCD)" as its name and model code; a label without a trailing (code) is all name. */
function splitItemLabel(label: string) {
  const match = /^(.*\S)\s+\(([^()]+)\)$/u.exec(label)
  return match ? { name: match[1], code: match[2] } : { name: label, code: null }
}

/**
 * The records a notification touched, one row per label: the colour cards of one model share their label, so seven colours
 * are one row. `colours` lists them when every entry of a multi-entry row has one; a notification saved before colours
 * were kept has none, and its row says only how many records it is ("7 kayıt"). A row with a record that failed comes first.
 */
export function notificationItemGroups(notification: AppNotification, limit = NOTIFICATION_ITEMS_SHOWN) {
  const items = notification.items ?? []
  const groups = new Map<string, NotificationItemGroup>()
  for (const item of items) {
    const key = `${item.kind}:${item.label}`
    const entry: NotificationItemEntry = { ...item, note: item.result ? `${resultWords[item.result]}${item.reason ? `: ${item.reason.replace(/[.\s]+$/u, '')}` : ''}` : null }
    const group = groups.get(key)
    if (group) group.entries.push(entry)
    else groups.set(key, { key, ...splitItemLabel(item.label), entries: [entry], colours: null })
  }
  const all = Array.from(groups.values()).map(group => ({ ...group, colours: group.entries.length > 1 && group.entries.every(entry => entry.colour) ? group.entries.map(entry => entry.colour!) : null }))
  const failed = (group: NotificationItemGroup) => group.entries.some(entry => entry.result === 'error')
  all.sort((left, right) => Number(failed(right)) - Number(failed(left)))
  return { total: items.length, groups: all.slice(0, limit), more: Math.max(0, all.length - limit) }
}
