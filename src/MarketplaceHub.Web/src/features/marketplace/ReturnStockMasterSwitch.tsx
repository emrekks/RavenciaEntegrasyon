/** Where the products that may go back to stock stand: all on, all off, or some of each. */
export function stockMasterState(eligibleKeys: string[], onKeys: string[]): 'on' | 'off' | 'mixed' {
  const on = eligibleKeys.filter(key => onKeys.includes(key)).length
  return on === 0 ? 'off' : on === eligibleKeys.length ? 'on' : 'mixed'
}

/** The stock keys after the master switch: all on turns every eligible product off, otherwise every eligible one on. */
export function stockMasterToggle(eligibleKeys: string[], onKeys: string[]) {
  return stockMasterState(eligibleKeys, onKeys) === 'on'
    ? onKeys.filter(key => !eligibleKeys.includes(key))
    : [...new Set([...onKeys, ...eligibleKeys])]
}

type Props = {
  /** The products that may go back to stock (mapped to a local stock record). */
  eligibleKeys: string[]
  onKeys: string[]
  /** Products the switch leaves alone: they map to no local stock record. */
  skipped: number
  disabled?: boolean
  onChange: (keys: string[]) => void
}

/**
 * "Tümünü Stoğa Ekle" (owner, 1 Dec 2026: "Toplu Stoğa Ekle'yi açabilmem lazım"): one switch over every product's own
 * "Stoğa Ekle", which stay. Mixed when some are on; products that cannot go to stock are skipped and counted.
 */
export function ReturnStockMasterSwitch({ eligibleKeys, onKeys, skipped, disabled, onChange }: Props) {
  const state = stockMasterState(eligibleKeys, onKeys)
  return <div className="rr-stock-all">
    {skipped > 0 && <small>{skipped.toLocaleString('tr-TR')} ürün yerel stok kaydıyla eşleşmediği için atlanır.</small>}
    <button type="button" role="checkbox" aria-checked={state === 'on' ? true : state === 'mixed' ? 'mixed' : false} disabled={disabled || eligibleKeys.length === 0}
      className={`rr-switch${state === 'on' ? ' rr-on' : state === 'mixed' ? ' rr-mixed' : ''}`} onClick={() => onChange(stockMasterToggle(eligibleKeys, onKeys))}>
      <i aria-hidden="true" /><span>Tümünü Stoğa Ekle</span>
    </button>
  </div>
}
