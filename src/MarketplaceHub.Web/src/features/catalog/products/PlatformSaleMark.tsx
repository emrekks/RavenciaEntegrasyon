// A platform's mark in the products table ("Platform Durumu"). Where the marketplace takes it (PttAVM, Pazarama) and the role may,
// the mark opens a small menu: the state as the hover tip says it, then "Satışa Aç" / "Satışa Kapat" there. The hover tip stays
// as it was and gives way while the menu is open. Every other mark is the plain tip.
import { RowTip } from '../../../shared/components/RowTip'
import { plainTip, richTip } from './platform-tip-rich'
import { RrAnchor, RrIcon, RrLogo } from '../../../shared/ui/rr-components'
import { saleActionLabel, type SaleChoices } from './sale-request'
import './sale-status.css'

export type PlatformMark = { code: string; name: string; state: string; tip: string; sale?: SaleChoices }

export function PlatformSaleMark({ mark, onSale }: { mark: PlatformMark; onSale: (platformCode: string, close: boolean) => void }) {
  const plain = plainTip(mark.tip)
  const shared = { className: `rr-pm rr-${mark.state}`, tip: plain, content: richTip(mark.tip), label: plain.replace('\n', '. ').replaceAll('\n', ', ') }
  const face = <><RrLogo code={mark.code} /><i /></>
  const { sale } = mark
  if (!sale) return <RowTip {...shared}>{face}</RowTip>
  const [head, ...lines] = plain.split('\n')
  return <RrAnchor className="rr-sale-anchor" trigger={(open, toggle) => <RowTip {...shared} menuOpen={open} onPress={toggle}>{face}</RowTip>}>
    {() => <div className="rr-menu rr-sale-menu" role="menu" aria-label={`${mark.name} satış durumu`}>
      <div className="rr-sale-head"><span className="rr-sale-name">{head}</span>{lines.map(line => <span className="rr-sale-line" key={line}>{line}</span>)}</div>
      <hr />
      {sale.open && <button type="button" role="menuitem" onClick={() => onSale(mark.code, false)}><RrIcon name="on" />{saleActionLabel(mark.name, false)}</button>}
      {sale.close && <button type="button" role="menuitem" className="rr-danger" onClick={() => onSale(mark.code, true)}><RrIcon name="off" />{saleActionLabel(mark.name, true)}</button>}
      {sale.reason && <div className="rr-sale-why">{sale.reason}</div>}
    </div>}
  </RrAnchor>
}
