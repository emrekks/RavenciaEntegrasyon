// Pazaryerlerine Özel Fiyat as a window (owner, 29 Nov 2026: "aşağı açılmasın, popup olsun"). The cards are the ones the
// side column opened downward, on the same editor state (channelPricing, toggleCustomChannelPrice, updateChannelPrice):
// no price, payload or draft rule changes here. The window's own contract:
//   - it opens on the editor's current draft;
//   - Uygula keeps what was changed in it, in the editor's draft (saved only by Kaydet / Hızlı Güncelle, as before);
//   - Vazgeç, Esc and the cross put back the draft taken when it opened, the switches included (and the "untouched"
//     bases the switches set, so a switch turned on and back off leaves nothing behind);
//   - a click outside closes it only while nothing was changed in it (a stray click never throws edits away);
//   - the choice is made at the moment of the press: the first of Uygula and a discard wins, the closing motion after
//     it changes nothing.
import { useRef, useState } from 'react'
import { RrModal } from '../../../shared/ui/rr-components'
import { platformLogoClass, platformLogoSource } from '../../../shared/platform-logos'
import { channelPricingInputs, everyVariantStaged } from './marketplace-channel-pricing'
import { EditorFieldError } from './EditorBits'
import type { EditorContext } from './editor-context'
import { channelFieldKey, readMoneyField } from './seeded-fields'
import { customChannelFieldIssues, customChannelIssue } from './validate-editor'
import { channelFollowMix } from '../quick-price-edit'
import { keptPricesNote, rowsWithoutStagedPrice } from '../own-price-amount'
import { formatMoney } from '../../../shared/format-money'

export function ChannelPricingDialog({ editor }: { editor: EditorContext }) {
  const { variantChannelPricing, setVariantChannelPricing } = editor
  const { variantRows, selectedChannelIds, channelPricing, setChannelPricing, channelPricingBase, setMarketplacePricingOpen, platformCards, toggleCustomChannelPrice, updateChannelPrice, channelPriceEdited, channelPriceDraft } = editor
  // The draft as it was when the window opened.
  const [opened] = useState(() => ({ pricing: channelPricing, base: channelPricingBase.current, staged: variantChannelPricing }))
  const close = () => setMarketplacePricingOpen(false)
  const decided = useRef<'apply' | 'discard' | null>(null)
  // Put back at once (not after the window's closing motion), and only when Uygula was not pressed first.
  const discardNow = () => {
    if (decided.current) return decided.current === 'discard'
    decided.current = 'discard'
    channelPricingBase.current = opened.base
    setChannelPricing(opened.pricing)
    // A switch turned off took the marketplace's waiting variant prices with it.
    setVariantChannelPricing(opened.staged)
    return true
  }
  const apply = () => { if (decided.current) return; decided.current = 'apply'; close() }
  const changed = JSON.stringify([channelPricing, variantChannelPricing]) !== JSON.stringify([opened.pricing, opened.staged])
  // A card price saved for a marketplace becomes every variant's price there (a price waiting for one variant wins, so
  // that variant is not counted): said under its row when the card price was really changed. Text only; the save logic is untouched.
  const manyVariants = variantRows.length > 1
  const channelNote = (connectionId: string, name: string) => {
    if (!manyVariants || !(connectionId in channelPricing) || !channelPriceEdited(connectionId)) return null
    const sale = readMoneyField(channelFieldKey(connectionId, 'salePrice'), channelPriceDraft(connectionId).salePrice)
    if (!(sale > 0)) return null
    const reached = rowsWithoutStagedPrice(variantRows, variantChannelPricing, connectionId)
    if (!reached.length) return null
    const known = new Set(reached.flatMap(row => (row.platformStatuses ?? []).filter(status => status.connectionId === connectionId && status.salePrice != null).map(status => status.salePrice)))
    return <small className="marketplace-pricing-note"
      role="status">Kaydedince {name} pazaryerindeki {reached.length} varyantın fiyatı {formatMoney(sale)} olacak.{known.size > 1 && ' Şu an varyantlarda farklı fiyatlar var; bu fark silinir.'}
    </small>
  }
  // The prices the product file left waiting, when they differ by variant: the boxes do not show them.
  const keptNote = (connectionId: string) => {
    const text = connectionId in channelPricing ? keptPricesNote(variantRows, variantChannelPricing, connectionId) : null
    return text && <small className="marketplace-pricing-note" role="status">{text}</small>
  }
  return <RrModal title="Pazaryerlerine Özel Fiyat"
    desc="Kapalı olan pazaryerleri ana fiyatla satılır. Değişiklikler ürünün Kaydet düğmesiyle kaydedilir."
    size="lg"
    modalClass="channel-pricing-modal"
    container={
    document.querySelector('main')
  }
    onBeforeClose={
    discardNow
  }
    onClose={
    close
  }
    overlayCloses={
    !changed
  }
    foot={<><span className="rr-note" /><button type="button" className="rr-btn" onClick={() => { if (discardNow()) close() }}>Vazgeç</button><button type="button" className="rr-btn rr-primary" onClick={apply}>Uygula</button></>}>
    <div className="marketplace-pricing-bar-list">{platformCards.map(card => {
      const pricing = channelPricingInputs(channelPricing[card.connection.id])
      const selected = selectedChannelIds.includes(card.connection.id)
      const customPrice = card.connection.id in channelPricing
      const own = { id: card.connection.id, draft: pricing, variantsPriced: everyVariantStaged(variantRows, variantChannelPricing, card.connection.id) }
      const { listPrice: listIssue, salePrice: saleIssue } = customPrice ? customChannelFieldIssues(own) : { listPrice: null, salePrice: null }
      const cardIssue = customPrice ? customChannelIssue(own) : undefined
      return <fieldset className={`marketplace-pricing-bar${selected ? ' selected' : ''}`} key={card.connection.id} aria-label={`${card.name} pazaryeri fiyatlandırması`}>
        <div className="marketplace-pricing-bar-heading">
          <span className={
            `publish-platform-mark ${card.tone}`
          }>
            <img className={`publish-platform-logo ${platformLogoClass(card.connection.platformCode)}`} src={platformLogoSource(card.connection.platformCode) ?? '/platforms/trendyol.webp'} alt="" aria-hidden="true" />
          </span>
          <span>
            <strong title={card.name}>{card.name}</strong>
            <small>{customPrice ? (mix => mix.mixed ? `Özel fiyat ${mix.own} varyantta açık, ${mix.follows} varyant ana fiyatla` : 'Özel fiyat açık')(channelFollowMix(variantRows, card.connection.id)) : 'Ana fiyatla satılır'}</small>
          </span>
          <label className="marketplace-pricing-switch"
            title="Bu pazaryeri için özel fiyat">
            <input type="checkbox" role="switch" aria-label={`${card.name} için özel fiyat`} checked={customPrice} onChange={() => toggleCustomChannelPrice(card.connection.id)} />
          </label>
        </div>
        <div className="marketplace-pricing-fields">
          <label>Liste Fiyatı<input value={
              customPrice ? pricing.listPrice : ''
            }
              placeholder={
              customPrice ? undefined : channelPriceDraft(card.connection.id).listPrice
            }
              aria-invalid={
              listIssue !== null
            }
              disabled={
              !customPrice
            }
              onChange={
              event => updateChannelPrice(card.connection.id, 'listPrice', event.target.value)
            }
              type="text"
              inputMode="decimal"
              autoComplete="off" />
          </label>
          <label>Satış Fiyatı<input value={
              customPrice ? pricing.salePrice : ''
            }
              placeholder={
              customPrice ? undefined : channelPriceDraft(card.connection.id).salePrice
            }
              aria-invalid={
              saleIssue !== null
            }
              disabled={
              !customPrice
            }
              onChange={
              event => updateChannelPrice(card.connection.id, 'salePrice', event.target.value)
            }
              type="text"
              inputMode="decimal"
              autoComplete="off" />
          </label>
        </div>
        <EditorFieldError message={cardIssue} />{keptNote(card.connection.id)}{channelNote(card.connection.id, card.name)}
      </fieldset>
    })}</div>
  </RrModal>
}
