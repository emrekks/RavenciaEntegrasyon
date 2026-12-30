// Ürünler › Toplu İşlemler › Toplu Değer Ata (owner, 12.11.2026): at the top the field to set (Atanacak Alan), below it
// that field's control with the product editor's checks, in the footer one line naming what will be written. Model
// fields go to every colour card of the selected models, desi to every variant, güvenlik stoğu to every marketplace
// record of every variant. Only that field is written; nothing is sent to a marketplace.
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { useMemo, useRef, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { hubApi, loadAllPages } from '../../../shared/api'
import { newIdempotencyKey } from '../../../shared/idempotency'
import { TitleHint, useConfirmDialog } from '../../../shared/components'
import { PanelSelect } from '../../../shared/PanelSelect'
import { sanitizeRichText } from '../../../shared/security/sanitizeHtml'
import { RrError, RrModal } from '../../../shared/ui/rr-components'
import type { ChunkRunResult } from '../bulk-status-run'
import { TURKISH_VAT_RATES } from '../product-editor-state'
import type { Brand, Category } from '../shared'
import {
  bulkFieldChunks, bulkFieldFilterConfirmation, bulkFieldHasEmptyState, bulkFieldInitialValues, bulkFieldIssue, bulkFieldLabel, bulkFieldOptions, bulkFieldOverwriteNote, bulkFieldPayloadValue, bulkFieldRequest, bulkFieldResultMessage,
  bulkFieldSummary, bulkFieldValueLabel, bulkStatusOptions, bulkVatInclusionOptions, runBulkFieldChunks, type BulkFieldKey, type BulkFieldResponse
} from '../bulk-field-run'
import { useBulkFieldOverwrite } from './use-bulk-field-overwrite'
import './bulk-field-dialog.css'
import { queryKeys } from '../../../shared/api/query-keys'
import type { BulkScope } from './bulk-actions'

const FIELD_HINTS: Partial<Record<BulkFieldKey, string>> = {
  vatRate: 'Ürün modelinin KDV oranı. İlanlara yeni oran bir sonraki KDV gönderiminde gider; fiyat değişmez, kaydetmek tek başına bir şey göndermez.',
  vatInclusion: 'Ürün kartlarının KDV dahil bilgisi; ilanların fiyatı değişmez.',
  desi: 'Her rengin her bedenine yazılır. Ondalık girilebilir (ör. 0,5).',
  warrantyMonths: '0 = garanti yok.',
  deliveryDays: 'Siparişin kargoya teslim süresi, 1-30 gün.',
  status: 'Toplu Satışa Aç / Kapat ile aynı: taslak kartlar değişmez; zorunlu alanı eksik kart satışa açılmaz, bildirimlerde listelenir.',
  safetyStock: 'Varyantların pazaryeri kayıtlarına yazılır; kaydı olmayan varyant listelenir.',
  description: 'Ürün düzenleme ekranındaki gibi temizlenmiş HTML olarak kaydedilir.'
}

export function BulkFieldDialog({ groups, cardCount, variantCount, scope = 'selection', onClose, onDone }: {
  groups: ReadonlyArray<ReadonlyArray<string>>
  cardCount: number
  // Over a filter (the list head's Toplu İşlemler) Uygula asks first, saying how many products the value reaches.
  scope?: BulkScope
  variantCount: number
  onClose: () => void
  onDone: (outcome: ReturnType<typeof bulkFieldResultMessage>, result: ChunkRunResult) => Promise<void> | void
}) {
  const [field, setField] = useState<BulkFieldKey>('vatRate')
  const [values, setValues] = useState<Record<BulkFieldKey, string>>(bulkFieldInitialValues)
  const [error, setError] = useState('')
  // "Dolu Olanların da Üstüne Yaz": off at every opening and for every field; the run fills the empty values only.
  const [overwrite, setOverwrite] = useState(false)
  const [progress, setProgress] = useState<{ done: number; total: number } | null>(null)
  const running = useRef(false)
  const [confirm, confirmDialog] = useConfirmDialog()
  const value = values[field]
  const brands = useQuery({ queryKey: queryKeys.brands('new-product'), queryFn: ({ signal }) => loadAllPages<Brand>('/catalog/brands', { signal }), enabled: field === 'brandId' })
  const categories = useQuery({ queryKey: queryKeys.categories('new-product'), queryFn: ({ signal }) => loadAllPages<Category>('/catalog/categories', { signal }), enabled: field === 'categoryId' })
  // The field's own list when it could not be read: the box is empty then, and says why (L43-12).
  const unreadList = [brands, categories].find(list => list.isError)
  const activeBrands = useMemo(() => (brands.data?.items ?? []).filter(item => item.isActive), [brands.data])
  const leafCategories = useMemo(() => (categories.data?.items ?? []).filter(item => item.isLeaf && item.isActive), [categories.data])
  const canBeEmpty = bulkFieldHasEmptyState(field)
  const overwriting = overwrite && canBeEmpty
  const overwriteCount = useBulkFieldOverwrite(groups, field, value, overwriting)
  const summary = bulkFieldSummary(cardCount, variantCount, field, bulkFieldValueLabel(field, value, { brands: activeBrands, categories: leafCategories }), overwriting)

  function update(next: string) {
    setValues(current => ({ ...current, [field]: next }))
    setError('')
  }

  async function apply() {
    const issue = bulkFieldIssue(field, value)
    if (issue) { setError(issue); return }
    // With the tick the number of models to be written over is on screen first; without it the run cannot be confirmed.
    if (overwriting && overwriteCount.state !== 'ready') return
    if (running.current || !groups.length) return
    if (scope === 'filter') {
      const question = bulkFieldFilterConfirmation(cardCount, field, bulkFieldValueLabel(field, value, { brands: activeBrands, categories: leafCategories }), overwriting, overwriteCount.state === 'ready' ? overwriteCount.count : undefined)
      if (!await confirm({ title: question.title, confirmLabel: question.confirmLabel, message: <>{question.lines.map(line => <p key={line}>{line}</p>)}</> })) return
    }
    if (running.current) return
    running.current = true
    const chunks = bulkFieldChunks(groups)
    const total = chunks.reduce((sum, chunk) => sum + chunk.length, 0)
    setProgress({ done: 0, total })
    const skipped: NonNullable<BulkFieldResponse['skipped']> = []
    const counts: BulkFieldResponse = { updatedCount: 0, unchangedCount: 0, variantCount: 0, failures: [], skipped }
    const payloadValue = bulkFieldPayloadValue(field, value)
    try {
      const result = await runBulkFieldChunks(chunks, async productIds => {
        const body = JSON.stringify(bulkFieldRequest(productIds, field, payloadValue, overwriting))
        const response = await hubApi<ApiAnswer<'postProductsBulkField'>>('/products/bulk-field', { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() }, body })
        counts.updatedCount += response?.updatedCount ?? 0
        counts.unchangedCount += response?.unchangedCount ?? 0
        counts.variantCount += response?.variantCount ?? 0
        counts.modelColours = (counts.modelColours ?? 0) + (response?.modelColours ?? 0)
        counts.leftFilledModels = (counts.leftFilledModels ?? 0) + (response?.leftFilledModels ?? 0)
        counts.overwrittenModels = (counts.overwrittenModels ?? 0) + (response?.overwrittenModels ?? 0)
        counts.failures.push(...(response?.failures ?? []))
        skipped.push(...(response?.skipped ?? []))
      }, (done, all) => setProgress({ done, total: all }))
      await onDone(bulkFieldResultMessage(result, counts, field), result)
    } finally {
      running.current = false
      setProgress(null)
    }
  }

  const busy = progress != null
  const confirming = overwriting && overwriteCount.state !== 'ready'
  const label = bulkFieldLabel(field)
  const invalid = error ? true : undefined
  let control
  switch (field) {
    case 'vatRate':
      control = <PanelSelect ariaLabel={
        label
      }
        value={
        value
      }
        disabled={
        busy
      }
        width={
        200
      }
        placeholder="Seçin"
        className={
        error ? 'is-invalid' : undefined
      }
        options={
        TURKISH_VAT_RATES.map(rate => ({ value: rate, label: `%${rate}` }))
      }
        onChange={
        update
      } />
      break
    case 'vatInclusion':
      control = <PanelSelect ariaLabel={label} value={value} disabled={busy} width={200} options={bulkVatInclusionOptions} onChange={update} />
      break
    case 'status':
      control = <PanelSelect ariaLabel={label} value={value} disabled={busy} width={200} options={bulkStatusOptions} onChange={update} />
      break
    case 'brandId':
      control = <PanelSelect ariaLabel={
        label
      }
        value={
        value
      }
        disabled={
        busy || brands.isLoading
      }
        width={
        200
      }
        placeholder={
        brands.isLoading ? 'Markalar yükleniyor…' : 'Marka Seçin'
      }
        className={
        error ? 'is-invalid' : undefined
      }
        options={
        activeBrands.map(item => ({ value: item.id, label: item.name }))
      }
        onChange={
        update
      } />
      break
    case 'categoryId':
      control = <PanelSelect ariaLabel={
        label
      }
        value={
        value
      }
        disabled={
        busy || categories.isLoading
      }
        width={
        200
      }
        placeholder={
        categories.isLoading ? 'Kategoriler yükleniyor…' : 'Kategori Seçin'
      }
        className={
        error ? 'is-invalid' : undefined
      }
        options={
        leafCategories.map(item => ({ value: item.id, label: item.path }))
      }
        onChange={
        update
      } />
      break
    case 'desi':
      control = <input className="rr-in" aria-label={label} aria-invalid={invalid} value={value} disabled={busy} onChange={event => update(event.target.value)} type="text" inputMode="decimal" placeholder="ör. 0,5" autoComplete="off" />
      break
    case 'warrantyMonths':
      control = <input className="rr-in"
        aria-label={
        label
      }
        aria-invalid={
        invalid
      }
        value={
        value
      }
        disabled={
        busy
      }
        onChange={
        event => update(event.target.value)
      }
        type="number"
        min="0"
        max="240"
        step="1"
        inputMode="numeric"
        placeholder="0 = garanti yok" />
      break
    case 'deliveryDays':
      control = <input className="rr-in" aria-label={label} aria-invalid={invalid} value={value} disabled={busy} onChange={event => update(event.target.value)} type="number" min="1" max="30" step="1" inputMode="numeric" placeholder="1-30" />
      break
    case 'safetyStock':
      control = <input className="rr-in" aria-label={label} aria-invalid={invalid} value={value} disabled={busy} onChange={event => update(event.target.value)} type="text" inputMode="numeric" autoComplete="off" placeholder="0" />
      break
    case 'description':
      control = <div className="bf-desc">
        <textarea className="rr-in"
          aria-label="Açıklama HTML kodu"
          aria-invalid={
          invalid
        }
          value={
          value
        }
          disabled={
          busy
        }
          onChange={
          event => update(event.target.value)
        }
          rows={
          7
        }
          spellCheck={
          false
        }
          placeholder="<p>Ürünün öne çıkan özelliklerini anlatın</p>" />
        <div className="bf-preview"
          aria-label="Açıklama önizlemesi">
          <small>Önizleme</small>
          {value.trim() ? <div className="bf-preview-body" dangerouslySetInnerHTML={{ __html: sanitizeRichText(value) }} /> : <span className="rr-muted">Yazdığınız açıklama burada görünür.</span>}
        </div>
      </div>
      break
  }

  return <RrModal crumb="Toplu İşlem" label="Toplu Değer Ata" modalClass="bf-modal" size="md" locked={busy} onClose={onClose}
    title={
      <>Toplu Değer Ata<TitleHint label="Toplu Değer Ata">Seçilen alan, seçili ürünlerin tüm renk kartlarına ve varyantlarına yazılır; ürünün başka hiçbir bilgisi değişmez. Pazaryerlerine bir şey gönderilmez; değişen kartlar “Platformlara Güncelle” için işaretlenir.</TitleHint>
      </>
    }
    desc={scope === 'filter' ? 'Filtredeki ürünlere tek bir alanın değerini ata.' : 'Seçili ürünlere tek bir alanın değerini ata.'}
    foot={
      <>
        <span className="rr-note bf-summary" role="status" title={progress ? undefined : summary}>{progress ? `${progress.done.toLocaleString('tr-TR')} / ${progress.total.toLocaleString('tr-TR')} kayıt gönderildi` : summary}</span>
        <button type="button" className="rr-btn" onClick={onClose} disabled={busy}>Vazgeç</button>
        <button data-write type="button" className="rr-btn rr-primary" onClick={() => void apply()} disabled={busy || confirming}>{busy ? 'Uygulanıyor…' : 'Uygula'}</button>
      </>
    }>
    {confirmDialog}
    <div className="bf-body">
      <label className="rr-fld"><small>Atanacak Alan</small><PanelSelect ariaLabel="Atanacak Alan" value={field} disabled={busy} width={200} options={bulkFieldOptions} onChange={next => { setField(next); setOverwrite(false); setError('') }} />
      </label>
      <div className="rr-fld" role="group" aria-label={label}><small>{label}</small>{control}{error ? <em className="rr-err" role="alert">{error}</em> : FIELD_HINTS[field] ? <em>{FIELD_HINTS[field]}</em> : null}</div>
      {unreadList && <RrError error={unreadList.error} onRetry={() => { void unreadList.refetch() }} />}
      {canBeEmpty && <div className="bf-overwrite">
        <label><input type="checkbox" checked={overwrite} disabled={busy} onChange={event => setOverwrite(event.target.checked)} /><span>Dolu Olanların da Üstüne Yaz</span></label>
        <em role="status" className={overwriting && overwriteCount.state === 'ready' && overwriteCount.count > 0 ? 'is-warn' : undefined}>{bulkFieldOverwriteNote(overwriting, overwriteCount)}</em>
      </div>}
    </div>
  </RrModal>
}
