import { mappingPreviewHints, type MappingStart } from '../product-import-options'

// "Yalnız Eşleme Özeti" of the product import window (Ürün Eşleme with PttAVM among the picked marketplaces). It opens ticked: a
// summary by mistake changes nothing, a mapping by mistake changes PttAVM's stock.
export function MappingPreviewChoice({ start, onChange }: { start: MappingStart; onChange: (on: boolean) => void }) {
  const on = start !== 'mapping'
  return <label className={`rr-src${on ? ' rr-on' : ''}`}>
    <input type="checkbox" className="rr-cb" checked={on} onChange={event => onChange(event.target.checked)} />
    <span><b>Yalnız Eşleme Özeti</b><small>{mappingPreviewHints[start]}</small></span>
  </label>
}
