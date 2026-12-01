// The "Görüldü" control of a failed job row or a model group's row (job-acknowledgement.ts): an eye button marks what is
// unseen; once everything is seen a quiet "Görüldü" chip says who and when, and is the "Geri Al" button. Owners and
// administrators get the buttons; other roles see the chip only. The click never opens the row's detail.
import { UiIcon } from '../../shared/components'

type Props = {
  allowed: boolean
  pending: boolean
  unseen: readonly string[]
  seen: readonly string[]
  seenTitle: string
  onMark: (ids: string[]) => void
  onClear: (ids: string[]) => void
}

export function JobAckControl({ allowed, pending, unseen, seen, seenTitle, onMark, onClear }: Props) {
  if (unseen.length > 0) {
    if (!allowed) return null
    const several = unseen.length > 1
    const label = several ? `${unseen.length} Hatayı Görüldü Olarak İşaretle` : 'Görüldü Olarak İşaretle'
    return <button type="button" className="jobs-ack-mark" disabled={pending} aria-label={label} title={`${label}: iş değişmez, listede kalır; Genel Bakış’taki hata sayımından çıkar.`} onClick={event => { event.stopPropagation(); onMark([...unseen]) }} onKeyDown={event => event.stopPropagation()}><UiIcon name="eye" size={15} />{several && <span>{unseen.length}</span>}</button>
  }
  if (seen.length === 0) return null
  if (!allowed) return <span className="jobs-ack-chip" title={seenTitle}>Görüldü</span>
  return <button type="button" className="jobs-ack-chip" disabled={pending} aria-label={`Görüldü işaretini geri al${seen.length > 1 ? ` (${seen.length} iş)` : ''}`} title={`${seenTitle}\nGeri Al: işaret kaldırılır, hata yeniden sayılır.`} onClick={event => { event.stopPropagation(); onClear([...seen]) }} onKeyDown={event => event.stopPropagation()}>Görüldü</button>
}
