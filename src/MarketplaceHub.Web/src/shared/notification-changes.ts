// A small before/after table for the Ayrıntı of a save (the quick edit window): rows grouped under a header (a colour), each with its change as a pill.
export type NotificationChangeRow = { label: string; before: string; after: string; change: string; tone?: 'up' | 'down'; hint?: string }
export type NotificationChangeTable = { groups: Array<{ title: string; rows: NotificationChangeRow[] }>; more?: number }
// Kept as the quick edit window built it (it cuts it to 60 rows and short texts); a stored value of another shape is dropped.
export const readChangeTable = (value: unknown) => Array.isArray((value as NotificationChangeTable | null)?.groups) ? value as NotificationChangeTable : undefined
