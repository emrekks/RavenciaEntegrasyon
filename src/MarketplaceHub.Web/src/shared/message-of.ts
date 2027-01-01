/** What a failed request says for itself, or the screen's own sentence when it says nothing readable. */
export function messageOf(reason: unknown, fallback: string) {
  return reason instanceof Error ? reason.message : fallback
}
