// Ürünler › the list head's Toplu İşlemler › Fiyat Düzenle / Stok Düzenle over every product of the filter (owner, 19 Dec 2026):
// a short window, loaded on its first opening, in place of the quick edit's matrix. One rule for every variant: the price
// (Değeri Yaz, Yüzde Artır / Azalt, Tutar Artır / Azalt) on the panel price or one store's, or the stock (Değeri Yaz, Artır, Azalt).
// The window reads the filter's variants (use-filter-variants.ts), says what changes and what is left out with its reason,
// asks once more with the count, and writes through the quick edit's Kaydet (filter-price-stock.ts). A variant the server refuses
// (another person changed it, an order moved its stock) is named in the result.
import { useMemo, useState } from 'react'
import { useConfirmDialog } from '../../../shared/components'
import { newIdempotencyKey } from '../../../shared/idempotency'
import { useSubmitLock } from '../../../shared/hooks/useSubmitLock'
import { PanelSelect } from '../../../shared/PanelSelect'
import type { NotificationDetail } from '../../../shared/notifications'
import { RrModal } from '../../../shared/ui/rr-components'
import { PANEL_PRICE_CHOICE, quickPriceColumns } from '../quick-price-edit'
import type { MarketplaceConnection } from '../shared'
import { saveVariantStockSets } from '../variant-stock-set'
import type { BulkTarget } from './bulk-selection'
import { failureDetails, planFilterPrices, planFilterStock, priceConfirmation, stockActionOptions, stockConfirmation, type FilterSkip, type StockAction } from './filter-price-stock'
import { productFamilyKey } from './product-family-key'
import { savePriceCells } from './quick-edit-price-save'
import { mirroredListHint, priceOperationOptions, type PriceOperation } from './quick-price-operations'
import { useFilterVariants } from './use-filter-variants'
import './filter-price-stock.css'

export type FilterEditNotice = { title: string; message: string; kind: 'success' | 'error' | 'warning'; details?: NotificationDetail[] }
type Props = { mode: 'price' | 'stock'; target: BulkTarget; connections: MarketplaceConnection[]; onClose: () => void; onDone: (notice: FilterEditNotice) => void }

const count = (value: number) => value.toLocaleString('tr-TR')
const skippedCount = (skipped: readonly FilterSkip[]) => skipped.reduce((sum, group) => sum + group.skus.length, 0)

export function FilterPriceStockWindow({ mode, target, connections, onClose, onDone }: Props) {
  const read = useFilterVariants(target.records)
  const [confirm, confirmDialog] = useConfirmDialog()
  const columns = useMemo(() => quickPriceColumns(connections), [connections])
  const [columnId, setColumnId] = useState(PANEL_PRICE_CHOICE)
  const [operation, setOperation] = useState<PriceOperation>('PERCENT_UP')
  const [sale, setSale] = useState('')
  const [list, setList] = useState('')
  const [mirrorList, setMirrorList] = useState(true)
  const [action, setAction] = useState<StockAction>('SET')
  const [amount, setAmount] = useState('')
  const [progress, setProgress] = useState<{ done: number; total: number } | null>(null)
  const running = useSubmitLock()
  const column = columns.find(item => item.id === columnId) ?? columns[0]
  const percent = operation === 'PERCENT_UP' || operation === 'PERCENT_DOWN'
  const typed = mode === 'price' ? Boolean(sale.trim() || list.trim()) : Boolean(amount.trim())
  const plan = useMemo(() => {
    if (!read.items || !typed) return null
    return mode === 'price'
      ? planFilterPrices(read.items, columns, { columnId, operation, sale, list, mirrorList }, () => newIdempotencyKey('filter-price'))
      : planFilterStock(read.items, action, amount)
  }, [action, amount, columnId, columns, list, mirrorList, mode, operation, read.items, sale, typed])
  const models = (cardIds: Iterable<string>) => new Set([...cardIds].map(id => productFamilyKey(target.records.find(card => card.id === id), id))).size
  const busy = progress != null
  const ready = plan?.ok && plan.plan.cells.length > 0
  const note = progress ? `${count(progress.done)} / ${count(progress.total)} varyant yazıldı`
    : !read.items ? `Varyantlar okunuyor: ${count(read.done)} / ${count(read.total)} ürün`
      : !plan ? (mode === 'price' ? 'Yeni fiyatı ya da değişikliği yazın.' : 'Miktarı yazın.')
        : !plan.ok ? plan.message
          : [`${count(plan.plan.cells.length)} varyant değişecek`, plan.plan.unchanged ? `${count(plan.plan.unchanged)} zaten öyle` : '',
            skippedCount(plan.plan.skipped) ? `${count(skippedCount(plan.plan.skipped))} atlanacak` : ''].filter(Boolean).join(', ')

  async function apply() {
    if (!plan?.ok || !plan.plan.cells.length || running.held) return
    const products = models(plan.plan.cells.map(cell => cell.cardId))
    const question = 'by' in plan.plan
      ? priceConfirmation({ products, plan: plan.plan, column, operation })
      : stockConfirmation({ products, plan: plan.plan, action })
    if (!await confirm({ title: question.title, confirmLabel: question.confirmLabel, message: <>{question.lines.map(line => <p key={line}>{line}</p>)}</> })) return
    if (!running.take()) return
    setProgress({ done: 0, total: plan.plan.cells.length })
    const onProgress = (done: number, total: number) => setProgress({ done, total })
    const failures: Array<{ sku: string; message: string }> = []
    let written = 0
    try {
      if ('by' in plan.plan) {
        const cells = plan.plan.cells
        const results = await savePriceCells(cells.map(cell => cell.draft), onProgress)
        results.forEach((result, index) => { if (result.ok) written++; else failures.push({ sku: cells[index].sku, message: result.message }) })
      } else {
        const result = await saveVariantStockSets(plan.plan.cells.map(cell => cell.update), 'Toplu stok değişikliği (filtre)', onProgress)
        written = result.saved.length
        failures.push(...result.failed.map(failure => ({ sku: failure.sku, message: failure.message })))
      }
    } finally {
      running.release()
      setProgress(null)
    }
    const skipped = skippedCount(plan.plan.skipped)
    const noun = mode === 'price' ? 'Fiyatlar' : 'Stoklar'
    const message = [`${count(written)} varyantın ${mode === 'price' ? 'fiyatı' : 'stoğu'} güncellendi.`, failures.length ? `${count(failures.length)} varyant yazılamadı; nedenleri bildirimlerde.` : '',
      skipped ? `${count(skipped)} varyant atlandı.` : ''].filter(Boolean).join(' ')
    onDone({ title: !failures.length ? `${noun} Güncellendi` : written ? `${noun} Kısmen Güncellendi` : `${noun} Güncellenemedi`, message, kind: !failures.length ? 'success' : written ? 'warning' : 'error',
      details: failures.length ? failureDetails(failures) : undefined })
    onClose()
  }

  const skippedList = plan?.ok ? plan.plan.skipped : []
  const foot = <>
    <span className="rr-note fps-note" role="status">{note}</span>
    <button type="button" className="rr-btn" onClick={onClose} disabled={busy}>Vazgeç</button>
    <button data-write type="button" className="rr-btn rr-primary" onClick={() => void apply()} disabled={busy || !ready}>{busy ? 'Uygulanıyor…' : 'Uygula'}</button>
  </>
  return <RrModal crumb={`Filtredeki ${count(target.cardCount)} Ürün`} title={mode === 'price' ? 'Fiyatı Değiştir' : 'Stoğu Değiştir'} size="md" modalClass="fps-modal" locked={busy} onClose={onClose} foot={foot}>
    {confirmDialog}
    {mode === 'price'
      ? <div className="fps-fields">
        <label className="rr-fld"><small>Fiyat</small><PanelSelect ariaLabel="Fiyat" value={columnId} disabled={busy} width={180} options={columns.map(item => ({ value: item.id, label: item.label }))} onChange={setColumnId} /></label>
        <label className="rr-fld"><small>İşlem</small><PanelSelect ariaLabel="İşlem" value={operation} disabled={busy} width={180} options={priceOperationOptions} onChange={setOperation} /></label>
        <label className="rr-fld"><small>{percent ? 'Satış Fiyatı (%)' : 'Satış Fiyatı (₺)'}</small>
          <input className="rr-in rr-num" inputMode="decimal" autoComplete="off" value={sale} disabled={busy} onChange={event => setSale(event.target.value)} aria-label="Satış Fiyatı" /></label>
        {column.takesListPrice && <label className="rr-fld"><small>{percent ? 'Liste Fiyatı (%)' : 'Liste Fiyatı (₺)'}</small>
          <input className="rr-in rr-num" inputMode="decimal" autoComplete="off" value={list} disabled={busy} onChange={event => setList(event.target.value)} aria-label="Liste Fiyatı"
            placeholder={mirrorList ? mirroredListHint(operation) : undefined} /></label>}
      </div>
      : <div className="fps-fields">
        <label className="rr-fld"><small>İşlem</small><PanelSelect ariaLabel="İşlem" value={action} disabled={busy} width={180} options={stockActionOptions} onChange={setAction} /></label>
        <label className="rr-fld"><small>Miktar (Adet)</small>
          <input className="rr-in rr-num" inputMode="numeric" autoComplete="off" value={amount} disabled={busy} onChange={event => setAmount(event.target.value)} aria-label="Miktar (Adet)" /></label>
      </div>}
    {mode === 'price' && column.takesListPrice && <label className="rr-cklabel fps-mirror"><input type="checkbox" className="rr-cb" checked={mirrorList} disabled={busy}
      onChange={event => setMirrorList(event.target.checked)} />Liste Fiyatına da Uygula</label>}
    {plan?.ok && 'jumps' in plan.plan && plan.plan.jumps.length > 0 && <p className="fps-warn" role="note">{count(plan.plan.jumps.length)} varyantın fiyatı %30'dan fazla değişecek.</p>}
    {read.failed.length > 0 && <p className="fps-skip" role="note">Okunamayan ürünler değişmez: {read.failed.join(', ')}</p>}
    {skippedList.length > 0 && <ul className="fps-skips" aria-label="Atlanacak varyantlar">
      {skippedList.map(group => <li key={group.reason}><b>{group.reason}</b><span>{count(group.skus.length)} varyant: {group.skus.slice(0, 5).join(', ')}{group.skus.length > 5 ? ` ve ${count(group.skus.length - 5)} varyant daha` : ''}</span></li>)}
    </ul>}
  </RrModal>
}
