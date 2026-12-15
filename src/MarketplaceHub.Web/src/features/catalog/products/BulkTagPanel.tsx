// Ürünler › selection bar › Etiket: the tag list of Etiket Ata for the selected products, inside the bar's panel (the Etiket
// button on a wide bar, the Etiketler item of Diğer on a medium bar and of the phone sheet). A tag every selected row carries
// is ticked, one only some carry is mixed; Uygula adds the newly ticked, removes the unticked and leaves the mixed as they are.
// The list's code loads on the first open (product-tags-lazy.ts), like the row's popover.
import { useEffect, useState } from 'react'
import type { BulkPanelProps } from './bulk-actions'
import { loadedAssign, whenOpen } from './product-tags-lazy'

export function BulkTagPanel({ context, close }: BulkPanelProps) {
  const [module, setModule] = useState(loadedAssign)
  const [failed, setFailed] = useState(false)
  useEffect(() => {
    if (module) return
    let live = true
    whenOpen('assign', () => { if (live) setModule(loadedAssign()) }, () => { if (live) setFailed(true) })
    return () => { live = false }
  }, [module])
  const Pop = module?.TagAssignPopover
  if (!Pop) return <p className="pbulk-note" role={failed ? 'alert' : 'status'}>{failed ? 'Etiketler açılamadı. Bağlantınızı kontrol edip yeniden deneyin.' : 'Etiketler yükleniyor…'}</p>
  return <Pop embedded productIds={context.ids} cards={context.tagCards} rowCount={context.cardCount} close={close} />
}
