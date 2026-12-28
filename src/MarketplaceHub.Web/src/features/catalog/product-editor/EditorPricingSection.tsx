// 2 Fiyat, Stok ve Vergi, with the row that opens Pazaryerlerine Özel Fiyat (ChannelPricingDialog, a window).
import { TitleHint, UiIcon } from '../../../shared/components'
import { PriceSuggestionLink } from './PriceSuggestionDialog'
import { useIsHostWorkspace } from '../../host-workspace'
import { SizeChartButton } from './SizeChartDialog'
import { TURKISH_VAT_RATES } from '../product-editor-state'
import { PanelSelect } from '../../../shared/PanelSelect'
import { EditorFieldError, RequiredLabel } from './EditorBits'
import { editorFieldId } from './editor-gap-target'
import type { EditorContext } from './editor-context'
import { priceInputNumber } from './card-prices'
import { priceFieldText } from '../quick-price-edit'
import { channelPricingSummary } from './channel-pricing-summary'
import { useIsReadOnlyRole } from '../../elevated-role'
// In the editor's own chunk, not loaded on demand: a chunk lost to a deploy must never take the editor and its draft down.
import { ChannelPricingDialog } from './ChannelPricingDialog'

// The card's prices seed only rows added later, while Hesapla's Fiyatı Uygula writes every row: the hint says both.
const pricingHint = (variantCount: number) => variantCount === 1 ? 'Tek varyantlı üründe buradaki fiyatlar satılan fiyattır; varyant tablosundaki fiyatla birlikte değişir.'
  : variantCount < 1 ? 'Başlangıç değerleri varyantlara uygulanır.'
  : 'Buradaki liste ve satış fiyatı yalnız yeni eklenen varyantlara uygulanır. '
  + 'Hesapla ile Fiyatı Uygula ise bütün varyantların satış fiyatını değiştirir; liste fiyatı daha düşük olan varyantınki de bu fiyata yükselir.'

export function EditorPricingSection({ editor }: { editor: EditorContext }) {
  const {
    editProductId,
    editorHydrating,
    form,
    variantRows,
    setVariantRows,
    channelPricing,
    fieldErrors,
    setFieldErrors,
    updateField,
    requiredError,
    requiredFieldInvalid,
    variantStockTotal,
    ownPriceIssue,
    marketplacePricingOpen,
    setMarketplacePricingOpen,
    platformCards,
    sizeChartSizes,
    sizeChartDisabledReason,
    showVariantStockTotal,
    updateVariantRow,
    applySizeChart
  } = editor
  // A saved card without a rate opens with the box empty and marked (owner, 24 Dec 2026); its save goes on without it.
  const vatError = fieldErrors.vatRate ?? (!editorHydrating && !form.vatRate ? 'KDV Oranı zorunlu ve boş.' : undefined)
  const manyVariants = variantRows.length > 1
  // On a one-variant product the row's price is what is sold and saved: typed here, it goes to the row as well (L40-1).
  const updatePrice = (field: 'listPrice' | 'salePrice', text: string) => { updateField(field, text); if (variantRows.length === 1) updateVariantRow(variantRows[0].key, field, text) }
  // READONLY is not given the unit cost by the server (CostVisibility): the field is left out, not shown empty.
  const costHidden = useIsReadOnlyRole()
  // The chart's design is the installation's own shop's and each drawing costs its owner money (RequireHostWorkspace).
  const isHost = useIsHostWorkspace()
  return <>
      <div className="product-top-sidebar">
        <section className="panel product-step-card product-pricing-card">
          <div className="editor-section-title"><span>2</span><div className="price-suggestion-title"><h2>Fiyat, Stok ve Vergi<TitleHint label="Fiyat, Stok ve Vergi">{pricingHint(variantRows.length)}</TitleHint></h2>
            {/* On the new and the edit page alike. A card with variants takes the suggested price on every variant row too
                (each row's list price is raised to it only when lower); the cost comes from the card or its first costed row. */}
            <PriceSuggestionLink variantCount={variantRows.length} fields={
              {
                cost: form.costPrice.trim() !== '' ? form.costPrice : priceFieldText(variantRows.find(row => row.costPrice != null && row.costPrice > 0)?.costPrice),
                vatRate: form.vatRate,
                vatIncluded: form.vatIncluded !== 'EXCLUDED',
                listPrice: form.listPrice
              }
            }
              onApply={
              prices => {
              updateField('salePrice', prices.salePrice); updateField('listPrice', prices.listPrice)
              const sale = priceInputNumber(prices.salePrice)
              if (variantRows.length && Number.isFinite(sale)) setVariantRows(rows => rows.map(row => ({ ...row, salePrice: sale, listPrice: row.listPrice >= sale ? row.listPrice : sale })))
            }} /></div></div>
          <div className="product-step-grid">
            {/* Open on a card with variants too (owner, 10 Nov 2026): there they are the card's default price and the first
                price of every variant row added later; the rows already in the table keep theirs. Decimal comma read. */}
            <label title={
              variantRows.length > 1 ? 'Yeni eklenen varyantların ilk liste fiyatı; mevcut varyantların fiyatı değişmez.' : undefined
            }>
              <RequiredLabel>Liste Fiyatı</RequiredLabel>
              <input data-gap-field="listPrice" value={form.listPrice} aria-invalid={requiredFieldInvalid('listPrice')} onChange={event => updatePrice('listPrice', event.target.value)} type="text" inputMode="decimal" placeholder="0,00" />
              <EditorFieldError message={requiredError('listPrice')} />
            </label>
            <label title={
              variantRows.length > 1 ? 'Yeni eklenen varyantların ilk satış fiyatı; mevcut varyantların fiyatı değişmez.' : undefined
            }>
              <RequiredLabel>Satış Fiyatı</RequiredLabel>
              <input data-gap-field="salePrice" value={form.salePrice} aria-invalid={requiredFieldInvalid('salePrice')} onChange={event => updatePrice('salePrice', event.target.value)} type="text" inputMode="decimal" placeholder="0,00" />
              <EditorFieldError message={requiredError('salePrice') ?? fieldErrors.prices} />
            </label>
            {/* Review 23 Nov (iii): a phone keyboard set to Turkish may show only a point; on a touch screen the comma rule is said here. */}
            <small className="price-comma-hint">Kuruş için virgül: 1250,50</small>
            {/* Maliyet takes two columns: the grid stays even, so Beden Tablosu sits beside Güvenlik Stoğu, not alone on a row. */}
            {
              variantRows.length <= 1 && !costHidden && <label className="product-cost-field">Maliyet<input value={
                  form.costPrice
                }
                  onChange={
                  event => { updateField('costPrice', event.target.value); if (variantRows.length === 1) updateVariantRow(variantRows[0].key, 'costPrice', event.target.value) }
                }
                  type="text"
                  inputMode="decimal"
                  autoComplete="off" />
              </label>
            }
            <label htmlFor={editorFieldId(editor.publishOnly, 'product-editor-currency')}>Para Birimi<PanelSelect id={editorFieldId(editor.publishOnly, 'product-editor-currency')}
                ariaLabel="Para Birimi"
                value={
                form.currency
              }
                onChange={
                value => updateField('currency', value)
              }
                options={
                [{ value: 'TRY', label: 'TRY' }, { value: 'USD', label: 'USD' }, { value: 'EUR', label: 'EUR' }]
              } />
            </label>
            <label htmlFor={editorFieldId(editor.publishOnly, 'product-editor-vat-rate')}>
              <span>KDV Oranı<b className="required-marker" aria-hidden="true">*</b></span>
              <PanelSelect id={editorFieldId(editor.publishOnly, 'product-editor-vat-rate')}
                ariaLabel="KDV Oranı"
                placeholder="Seçin"
                className={
                vatError ? 'is-invalid' : undefined
              }
                value={
                form.vatRate
              }
                onChange={
                value => { updateField('vatRate', value); if (value) setFieldErrors(current => ({ ...current, vatRate: undefined })) }
              }
                options={
                [...(form.vatRate !== '' && !TURKISH_VAT_RATES.includes(form.vatRate) ? [{ value: form.vatRate, label: `%${form.vatRate}` }] : []), ...TURKISH_VAT_RATES.map(rate => ({ value: rate, label: `%${rate}` }))]
              } />
              <EditorFieldError message={vatError} />
            </label>
            <label htmlFor={editorFieldId(editor.publishOnly, 'product-editor-vat-included')}>KDV Dahil mi<PanelSelect id={editorFieldId(editor.publishOnly, 'product-editor-vat-included')}
                ariaLabel="KDV Dahil mi"
                value={
                form.vatIncluded
              }
                onChange={
                value => updateField('vatIncluded', value)
              }
                options={
                [{ value: 'INCLUDED', label: 'Evet' }, { value: 'EXCLUDED', label: 'Hayır' }]
              } />
            </label>
            <label title={
              showVariantStockTotal || variantRows.length > 1 ? 'Varyantların toplam stoğu' : undefined
            }>
              {showVariantStockTotal || variantRows.length > 1 ? 'Toplam Stok' : 'Stok'}
              <input value={
                showVariantStockTotal || variantRows.length > 1 ? String(variantStockTotal) : form.initialStock
              }
                onChange={
                event => updateField('initialStock', event.target.value)
              }
                type="text"
                inputMode="numeric"
                autoComplete="off"
                readOnly={
                showVariantStockTotal || variantRows.length > 1
              } />
            </label>
            <label>Güvenlik Stoğu<input value={form.safetyStock} onChange={event => updateField('safetyStock', event.target.value)} type="text" inputMode="numeric" autoComplete="off" /></label>
            {isHost && <SizeChartButton productId={editProductId ?? null} sizes={sizeChartSizes} disabledReason={sizeChartDisabledReason} onUse={applySizeChart} />}
          </div>
          {/* Pazaryerlerine Özel Fiyat opens as a window (ChannelPricingDialog); the row says in one line who has an own price. */}
          {platformCards.length > 0 && <div className="marketplace-pricing-openrow"><button type="button" className="marketplace-pricing-open" aria-haspopup="dialog" onClick={() => setMarketplacePricingOpen(true)}>
            <span className="marketplace-pricing-open-title"><strong>Pazaryerlerine Özel Fiyat</strong><UiIcon name="externalLink" size={16} /></span>
            {(summary => <small title={summary}>{summary}</small>)(channelPricingSummary(platformCards, channelPricing))}
          </button>
          {manyVariants && <TitleHint label="Pazaryerlerine Özel Fiyat">Buraya yazdığınız fiyat, o pazaryerindeki tüm varyantlara uygulanır. Bedene ya da renge göre farklı fiyat için varyant fiyat tablosunu ya da Hızlı Fiyat’ı kullanın.</TitleHint>}
          </div>
          }
          <EditorFieldError message={ownPriceIssue} />
          {marketplacePricingOpen && <ChannelPricingDialog editor={editor} />}
        </section>
      </div>
  </>
}
