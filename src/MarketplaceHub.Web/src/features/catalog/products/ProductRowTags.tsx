// A products list row's tags: the first chip on the line under the model code, "+N" for the rest (every name in the tooltip), or a
// small tag button when the row has none. Pressing it opens Etiket Ata for the row's model (all its colour cards); the popover
// loads with its stylesheet on the first press (product-tags-lazy.ts).
import { memo } from 'react'
import { useToastStack } from '../../../shared/components/toast-stack-context'
import { RrAnchor, RrIcon } from '../../../shared/ui/rr-components'
import { loadedAssign, tagLoadFailedToast, whenOpen } from './product-tags-lazy'
import { rowTags, type TagCard } from './product-tags'
import './product-tags.css'

const SHOWN = 1
// The shared rr button rule (rr-components.css, unlayered) squares every button and pads it 1px 6px; this one keeps its 7 px.
const buttonBox = { borderRadius: 7, padding: '0 2px' }

export const ProductRowTags = memo(function ProductRowTags({ cards, title }: { cards: readonly TagCard[]; title: string }) {
  const toast = useToastStack()
  const tags = rowTags(cards)
  const names = tags.map(tag => tag.name).join(', ')
  const chips = <>{tags.slice(0, SHOWN).map(tag => <span key={tag.id} className="ptag-chip">{tag.name}</span>)}{tags.length > SHOWN && <span className="ptag-chip ptag-more">+{tags.length - SHOWN}</span>}</>
  const label = tags.length ? `${title}: etiketler ${names}; düzenle` : `${title}: etiket ekle`
  return <RrAnchor className="ptag-anchor" trigger={(open, toggle) => <button type="button" className={`ptag-row ptag-trigger${tags.length ? '' : ' ptag-empty'}${open ? ' ptag-open' : ''}`}
    aria-haspopup="dialog" aria-expanded={open} style={buttonBox} title={tags.length ? `Etiketler: ${names}` : 'Etiket Ekle'} aria-label={label}
    onClick={() => open ? toggle() : whenOpen('assign', toggle, () => toast.show(tagLoadFailedToast))}>
    {tags.length ? chips : <RrIcon name="price" size={14} />}
  </button>}>{close => { const Pop = loadedAssign()?.TagAssignPopover; return Pop ? <Pop productIds={cards.map(card => card.id)} cards={cards} rowCount={1} close={close} /> : null }}</RrAnchor>
})
