// The "Görüldü" control of a failed job row, a model group's row (job-acknowledgement.ts) and a Sorunlar row. Unseen: an
// eye button marks it (a model group's row carries the count of its unseen failures).
// Seen, in İşlem Takibi's list (owner, 21 Dec 2026: "işaretli feedbacki yok"): the row turns to the quiet seen tone
// (.is-seen), a "Geri Al" button stands beside the state and JobAckSeenLine below it says "Görüldü" with who and when.
// Seen, in Sorunlar (seenTitle given): the filled eye chip, its title who and when, is the Geri Al, as before.
// Owners and administrators get the buttons. A click never opens the row's detail.
import { UiIcon } from '../../shared/components'

type Props = {
  allowed: boolean
  pending: boolean
  unseen: readonly string[]
  seen: readonly string[]
  /** Sorunlar' compact seen chip: who and when, in its title. Left out, the job list's Geri Al button is drawn. */
  seenTitle?: string
  onMark: (ids: string[]) => void
  onClear: (ids: string[]) => void
}

export function JobAckControl({ allowed, pending, unseen, seen, seenTitle, onMark, onClear }: Props) {
  if (unseen.length > 0) {
    if (!allowed) return null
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
  const undoLabel = `Görüldü işaretini geri al${several ? ` (${seen.length} iş)` : ''}`
  if (seenTitle !== undefined) {
    if (!allowed) return <span className="jobs-ack-chip" role="img" aria-label={seenTitle} title={seenTitle}><UiIcon name="eye" size={14} /></span>
    return <button type="button"
      className="jobs-ack-chip"
      disabled={pending}
      aria-label={undoLabel}
      title={`${seenTitle}\nGeri Al: işaret kaldırılır, hata yeniden sayılır.`}
      onClick={event => { event.stopPropagation(); onClear([...seen]) }}
      onKeyDown={event => event.stopPropagation()}>
      <UiIcon name="eye" size={14} />
      {several && <span>{seen.length}</span>}
    </button>
  }
  if (!allowed) return null
  return <button type="button"
    className="jobs-ack-undo"
    disabled={pending}
    aria-label={undoLabel}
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
