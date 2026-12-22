import { useState } from 'react'
import { RrModal } from '../../../shared/ui/rr-components'
import { CategoryFieldsFixWindow } from '../CategoryFieldsFixWindow'
import type { MarketplaceConnection } from '../shared'
import '../missing-value-mapping-dialog.css'
import type { WarningPlace } from './bulk-warning-places'

// A yellow warning of the bulk window, fixed over the window: the category fields window on that field, as on a single product's card.
// A field missing in several of the selected categories is a short list: each category opens the same window and comes back here,
// with the ones done marked. `left`: the categories that still lack it; null while the store is checked again.
export function BulkWarningFix({ connection, storeName, attribute, places, left, onChecked, onClose }: {
  connection: Pick<MarketplaceConnection, 'id' | 'platformCode'>
  storeName: string
  attribute: string
  places: readonly WarningPlace[]
  left: ReadonlySet<string> | null
  onChecked: () => void
  onClose: () => void
}) {
  const single = places.length === 1
  const [open, setOpen] = useState<WarningPlace | null>(single ? places[0] : null)
  if (open) return <CategoryFieldsFixWindow platformCode={connection.platformCode} connectionId={connection.id} categoryId={open.categoryId} items={open.items}
    gap={{ externalAttributeId: open.externalAttributeId, fieldName: open.fieldName, title: attribute, detail: open.detail }}
    onClose={() => { onChecked(); if (single) onClose(); else setOpen(null) }} />
  const next = left && places.find(place => left.has(place.categoryId))
  return <RrModal label={`${attribute} Eşlemesi`} title={`${attribute} Eşlemesi`} desc={`${storeName}: seçili ürünlerin ${places.length} kategorisinde eksik; sırayla eşleyin`} size="md" modalClass="bulk-warning-fix" onClose={onClose}
    foot={<>
      <button type="button" className="rr-btn" onClick={onClose}>Kapat</button>
      <button type="button" className="rr-btn rr-primary" disabled={!next} onClick={() => next && setOpen(next)}>{left && !next ? 'Hepsi Eşlendi' : 'Sıradakini Eşle'}</button>
    </>}>
    <ul className="bulk-warning-fix-list">{places.map(place => <li key={place.categoryId}>
      <span><strong>{place.categoryName}</strong><small>{place.models.join(', ')}</small></span>
      {left && !left.has(place.categoryId) ? <em>Eşlendi</em>
        : <button type="button" className="rr-btn" disabled={!left} aria-label={`${place.categoryName}: ${attribute} alanını eşle`} onClick={() => setOpen(place)}>{left ? 'Alanı Eşle' : 'Kontrol Ediliyor…'}</button>}
    </li>)}</ul>
  </RrModal>
}
