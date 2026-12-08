import type { WritePermissionLineView } from '../../../shared/api/generated/api-types'

// Yazma Durumu (ARC-012): what one line of the connection's write diagnosis says. "Açık" only when every gate passes now;
// a gate checked when the send happens is never shown as open.
export type WritePermissionGlyph = 'done' | 'waiting' | 'none'

export function writePermissionStateLabel(state: string): string {
  if (state === 'OPEN') return 'Açık'
  if (state === 'CHECKED_AT_SEND') return 'Gönderim Anında Kontrol Edilir'
  return 'Kapalı'
}

export function writePermissionGlyph(state: string): WritePermissionGlyph {
  if (state === 'OPEN') return 'done'
  if (state === 'CHECKED_AT_SEND') return 'waiting'
  return 'none'
}

// The sub-line: every reason when closed, what is checked at send time otherwise, and the write delay.
export function writePermissionDetail(line: WritePermissionLineView): string {
  const parts = line.state === 'CLOSED' ? line.reasons.map(reason => reason.message) : line.sendTimeChecks.map(check => check.message)
  if (line.state !== 'CLOSED' && line.delaySeconds > 0) parts.push(`Gönderim ${line.delaySeconds} sn gecikmeyle kuyruğa alınır.`)
  return parts.join(' ')
}
