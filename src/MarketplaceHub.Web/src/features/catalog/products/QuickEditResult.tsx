// The outcome of the last apply or save of the quick edit window ("3 kaydedildi.", "Başarısız: …"). It sits in the window's foot, a
// fixed-height bar, so it never moves or resizes the window; a failure is read out at once and drawn in red. The full text is the tooltip.
export function QuickEditResult({ notice }: { notice: string }) {
  const failed = notice.startsWith('Başarısız:')
  return <span className={`rr-qe-result${failed ? ' rv-draftbar-warn' : ''}`} role={failed ? 'alert' : undefined} title={notice}>{notice}</span>
}
