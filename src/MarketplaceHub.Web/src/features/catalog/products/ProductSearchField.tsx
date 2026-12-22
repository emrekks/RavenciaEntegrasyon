import { useRef } from 'react'
import { SearchInput } from '../../../shared/components/SearchInput'
import { useToastStack } from '../../../shared/components/toast-stack-context'
import { UiIcon } from '../../../shared/components/UiIcon'
import { closeTouchKeyboard } from '../../../shared/focus'
import { nativeHas } from '../../../shared/native-app'
import { scanBarcode } from '../../../shared/native-barcode'
import { RrIcon } from '../../../shared/ui/rr-modal'

/** Ürün Ara of the Ürünler filter bar. In the iOS app Barkod Oku inside the field scans with the camera: as if the code were typed and Enter pressed. */
export function ProductSearchField({ value, onChange, onSearch }: { value: string; onChange: (text: string) => void; onSearch: (text: string) => void }) {
  const toasts = useToastStack()
  const input = useRef<HTMLInputElement>(null)
  const scanning = useRef(false)
  const canScan = nativeHas('barcode')

  async function scan() {
    if (scanning.current) return
    scanning.current = true
    try {
      const text = await scanBarcode()
      if (text === null) return
      onChange(text)
      onSearch(text)
      if (input.current) closeTouchKeyboard(input.current)
    } catch (reason) {
      const denied = (reason as { code?: unknown }).code === 'CAMERA_DENIED'
      const message = denied ? "Kamera izni kapalı. iPhone Ayarlar'dan Ravencia için kamerayı açın." : 'Barkod okunamadı.'
      toasts.show({ kind: 'error', message, key: 'barcode-scan', durationMs: 8000 })
    } finally { scanning.current = false }
  }

  return <label className="rr-fld rr-search"><small>Ürün Ara</small><span style={{ position: 'relative' }}>
    <RrIcon name="search" style={{ position: 'absolute', left: 11, top: 10, color: 'var(--rr-subtle)' }} />
    <SearchInput ref={input} className="rr-in" style={{ paddingLeft: 34, paddingRight: canScan ? 40 : undefined }} aria-label="Ürün ara" placeholder="Ürün adı, stok kodu veya barkod ara"
      value={value} onChange={event => onChange(event.target.value)} onSearch={onSearch} />
    {/* The holder is placed, not the button: phone-spacing.css positions every .rr-icon-btn itself. Centred: the field is 44 px high in the phone's filter sheet. */}
    {canScan && <span style={{ position: 'absolute', top: 0, right: 0, bottom: 0, display: 'grid', alignItems: 'center' }}>
      <button type="button" className="rr-icon-btn" style={{ width: 36, height: 36 }} aria-label="Barkod Oku" onClick={() => void scan()}><UiIcon name="barcode" size={18} /></button>
    </span>}
  </span></label>
}
