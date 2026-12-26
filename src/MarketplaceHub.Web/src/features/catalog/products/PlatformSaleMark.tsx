// A platform's mark in the products table ("Platform Durumu"). Where the marketplace takes a sale request and the role may, the mark
// opens a small card: the marketplace and its state, the facts the hover tip lists as label and value rows, and one action,
// "Satış Durumunu Güncelle", which opens the Satış Durumunu Güncelle window on this marketplace (owner, 19 Dec 2026: one action, the
// direction is chosen there). While the marketplace no longer finds some of its variants, two more stand above it (owner, 25 Dec 2026):
// "Eşleştirmeyi Dene" and "Bağlantıyı Kopar" (PlatformLinkFlow); while some were never matched there, "Eşleştirmeyi Dene" alone, which links
// what it finds; while some are cut, "Bağlantıyı Geri Al", with "Eşleştirmeyi Dene" where that search cut them. While that search runs the mark turns a ring over its logo and says so. The hover tip stays as it was and gives way while the card is open. Every other mark is the plain tip.
import { useSyncExternalStore } from 'react'
import { RowTip } from '../../../shared/components/RowTip'
import { plainTip, richTip } from './platform-tip-rich'
import { RrAnchor, RrIcon, RrLogo } from '../../../shared/ui/rr-components'
import { isLinkSearched, subscribeLinkSearches } from './link-wait'
import type { LinkAction } from './PlatformLinkFlow'
import type { SaleChoices } from './sale-request'
import './sale-status.css'

export type PlatformMark = { code: string; name: string; state: string; tip: string; sale?: SaleChoices; /** Variants the marketplace no longer finds. */ lost?: number; /** Variants whose link the owner cut there. */ unlinked?: number
  /** Of the unlinked ones, those Eşleştirmeyi Dene cut: it may ask about them again. */ notHeld?: number; /** Variants never matched there. */ unmatched?: number; /** Why they cannot be looked for now. */ matchBlocked?: string }

export const saleUpdateLabel = 'Satış Durumunu Güncelle'

// The state chip's text takes the mark's tone (the dot's colour: productPlatformMarkTone); none keeps the chip's own.
const toneColour: Record<string, string> = { on: 'var(--rv-color-accent)', part: 'var(--rv-color-warning)', off: 'var(--rv-color-warning)', busy: 'var(--rv-color-info)', err: 'var(--rv-color-danger)' }

// The tip's head ("**Hepsiburada** {{on|Ürün Yayında}}"): the name and the state with its tone; a head without the marks is the name.
function headOf(line: string, fallback: string) {
  const parts = /^\*\*(.+?)\*\*(?: \{\{([^|}]*)\|([^}]*)\}\})?$/.exec(line)
  return parts ? { name: parts[1], tone: parts[2] ?? 'none', state: parts[3] ?? '' } : { name: fallback, tone: 'none', state: line.replace(`${fallback}: `, '') }
}

// "24 varyant: 24 eşleşti" → a row "24 Varyant" / "24 eşleşti"; a line without a label ("Satışa açma istendi (…), kontrol ediliyor") is a note.
const capital = (text: string) => text.split(' ').map(word => word ? word[0].toLocaleUpperCase('tr-TR') + word.slice(1) : word).join(' ')
function factOf(line: string) {
  const at = line.indexOf(': ')
  return at > 0 ? { label: capital(line.slice(0, at)), value: line.slice(at + 2) } : { note: line }
}

/** retryWait: the minutes left until Eşleştirmeyi Dene may be pressed again, read when the card opens. */
export function PlatformSaleMark({ mark, productIds, onSale, onLink, retryWait }: { mark: PlatformMark; productIds: readonly string[];
  onSale: (platformCode: string) => void; onLink: (platformCode: string, action: LinkAction) => void; retryWait?: (platformCode: string) => number }) {
  const plain = plainTip(mark.tip)
  const searching = useSyncExternalStore(subscribeLinkSearches, () => isLinkSearched(productIds, mark.code)) && `${mark.name}, eşleştirme aranıyor`
  const shared = searching ? { className: `rr-pm rr-${mark.state} rr-seek`, tip: searching }
    : { className: `rr-pm rr-${mark.state}`, tip: plain, content: richTip(mark.tip), label: plain.replace('\n', '. ').replaceAll('\n', ', ') }
  const face = <><RrLogo code={mark.code} /><i /></>
  const { sale } = mark
  if (!sale) return <RowTip {...shared}>{face}</RowTip>
  const [headLine, ...lines] = mark.tip.split('\n')
  const head = headOf(headLine, mark.name)
  const facts = lines.map(factOf)
  // Only what the marketplace's list said; a variant it has not named stays unknown and is never guessed (ListingSaleState).
  const unknown = facts.some(fact => 'label' in fact && fact.label === 'Satış Durumu' && fact.value.includes('bilinmiyor'))
  const can = sale.open || sale.close
  const asked = mark.lost || mark.notHeld
  return <RrAnchor className="rr-sale-anchor" trigger={(open, toggle) => <RowTip {...shared} menuOpen={open} onPress={toggle}>{face}</RowTip>}>
    {() => { const wait = (asked || mark.unmatched) && retryWait ? retryWait(mark.code) : 0; return <div className="rr-menu rr-sale-menu" role="menu" aria-label={`${mark.name} satış durumu`}>
      <div className="rr-sale-head">
        <RrLogo code={mark.code} />
        <span className="rr-sale-name">{head.name}</span>
        {head.state && <span className="rr-chip rr-sale-state" style={{ color: toneColour[head.tone] }}>{head.state}</span>}
      </div>
      {facts.map(fact => 'label' in fact
        ? <div key={fact.label} className="rr-sale-row"><span>{fact.label}</span><span>{fact.value}</span></div>
        : <div key={fact.note} className="rr-sale-why">{fact.note}</div>)}
      {unknown && <div className="rr-sale-why">Bilinmiyor: {mark.name} bu varyantların satış durumunu henüz bildirmedi; panel tahmin etmez.</div>}
      <hr />
      {Boolean(asked || mark.unmatched) && <button type="button" role="menuitem" disabled={Boolean(searching) || wait > 0 || !asked && Boolean(mark.matchBlocked)}
        onClick={() => onLink(mark.code, mark.unmatched && !mark.matchBlocked ? 'match' : 'retry')}><RrIcon name="search" />Eşleştirmeyi Dene{wait > 0 && ` (${wait} dk Sonra)`}</button>}
      {Boolean(mark.unmatched && !asked) && mark.matchBlocked && <div className="rr-sale-why">{mark.matchBlocked}</div>}
      {Boolean(mark.lost) && <button type="button" role="menuitem" className="rr-danger" onClick={() => onLink(mark.code, 'unlink')}><RrIcon name="ban" />Bağlantıyı Kopar</button>}
      {Boolean(mark.unlinked) && <button type="button" role="menuitem" onClick={() => onLink(mark.code, 'relink')}><RrIcon name="on" />Bağlantıyı Geri Al</button>}
      <button type="button" role="menuitem" disabled={!can} onClick={() => onSale(mark.code)}><RrIcon name="refresh" />{saleUpdateLabel}</button>
      {sale.reason && <div className="rr-sale-why">{sale.reason}</div>}
    </div> }}
  </RrAnchor>
}
