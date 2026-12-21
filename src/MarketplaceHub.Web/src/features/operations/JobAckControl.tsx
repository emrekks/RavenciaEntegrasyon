// The "Görüldü" control of a failed job row or a model group's row (job-acknowledgement.ts). Unseen: an eye button marks
// it (a model group's row carries the count of its unseen failures). Seen (owner, 21 Dec 2026: "işaretli feedbacki yok"):
// the row turns to the quiet seen tone (.is-seen), a "Geri Al" button stands beside the state and JobAckSeenLine below
// it says "Görüldü" with who and when. Owners and administrators get the buttons; other roles see the line only. A click
// never opens the row's detail.
import { UiIcon } from '../../shared/components'

type Props = {
  allowed: boolean
  pending: boolean
  unseen: readonly string[]
  seen: readonly string[]
  onMark: (ids: string[]) => void
  onClear: (ids: string[]) => void
}

export function JobAckControl({ allowed, pending, unseen, seen, onMark, onClear }: Props) {
  if (!allowed) return null
  if (unseen.length > 0) {
    const several = unseen.length > 1
    const label = several ? `${unseen.length} Hatayı Görüldü Olarak İşaretle` : 'Görüldü Olarak İşaretle'
    return <button type="button"
      className="jobs-ack-mark"
      disabled={pending}
      aria-label={label}
      title={`${label}: iş değişmez, listede kalır; Genel Bakış’taki hata sayımından çıkar.`}
      onClick={event => { event.stopPropagation(); onMark([...unseen]) }}
      onKeyDown={event => event.stopPropagation()}>
      <UiIcon name="eye" size={14} />
      {several && <span>{unseen.length}</span>}
    </button>
  }
  if (seen.length === 0) return null
  const several = seen.length > 1
  return <button type="button"
    className="jobs-ack-undo"
    disabled={pending}
    aria-label={`Görüldü işaretini geri al${several ? ` (${seen.length} iş)` : ''}`}
    title="Geri Al: görüldü işareti kaldırılır, hata yeniden sayılır."
    onClick={event => { event.stopPropagation(); onClear([...seen]) }}
    onKeyDown={event => event.stopPropagation()}>
    <UiIcon name="undo" size={14} />
    {several && <span>{seen.length}</span>}
  </button>
}

/** The seen row's line under its state: "Görüldü" in words, then who marked it and when (the whole text in the title). */
export function JobAckSeenLine({ title, line }: { title: string; line: string }) {
  return <small className="jobs-ack-by" title={title}><UiIcon name="eye" size={13} /><b>Görüldü</b>{line ? `, ${line}` : ''}</small>
}
