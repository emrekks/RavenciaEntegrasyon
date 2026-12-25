import { mappingPreviewHint } from '../product-import-options'

// "Yalnız Eşleme Özeti" of the product import window (Ürün Eşleme on PttAVM).
export function MappingPreviewChoice({ on, onChange }: { on: boolean; onChange: (on: boolean) => void }) {
  return <label className={`rr-src${on ? ' rr-on' : ''}`}>
    <input type="checkbox" className="rr-cb" checked={on} onChange={event => onChange(event.target.checked)} />
    <span><b>Yalnız Eşleme Özeti</b><small>{mappingPreviewHint(on)}</small></span>
  </label>
}
