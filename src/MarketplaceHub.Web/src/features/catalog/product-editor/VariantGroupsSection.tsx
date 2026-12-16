// 6 Ürün Seçenek Grupları: the variant table with its toolbar, code checks, column menus and row actions.
import { useRef, type CSSProperties, type ReactNode } from 'react'
import { useStuckHead } from '../../../shared/hooks/useStuckHead'
import { TrNumberInput } from './TrNumberInput'
import { TitleHint, UiIcon } from '../../../shared/components'
import { type VariantBulkEditField } from '../variant-bulk-edit'
import { variantMediaHint, VariantImageIcon } from './variant-media-options'
import { variantCodeFieldIssueText, variantCodeFieldKey } from '../platform-code-rules'
import { variantCodeKey } from '../product-editor-state'
import { VariantStatusDot } from './VariantStatusDot'
import { variantStatus } from './variant-status'
import { displayVariantOptionSignature, variantBulkEditLabels } from './editor-helpers'
import { BarcodeFillIcon, BarcodePasteIcon } from './EditorBits'
import { variantCodeNoticeTail } from './variant-code-notice'
import type { EditorContext } from './editor-context'
import { useIsReadOnlyRole } from '../../elevated-role'

// The variant table's head: sticky on a phone, square-cornered while it is stuck (data-stuck, shared/hooks/useStuckHead).
function StuckHead({ children }: { children: ReactNode }) {
  const head = useRef<HTMLDivElement>(null)
  useStuckHead(head)
  return <div ref={head} className="variant-table-head">{children}</div>
}

export function VariantGroupsSection({ editor }: { editor: EditorContext }) {
  const { editProductId, variantRows, draggedVariantKey, dragOverVariantKey, setMarketplaceCodesOpen, setQuickEditOpen, setMarketplaceCodesVariant, barcodeSkuMenuOpen, setBarcodeSkuMenuOpen, barcodeSkuActionRef, barcodePasteMenuOpen, setBarcodePasteMenuOpen, variantMobileGroup, setVariantMobileGroup, barcodePasteActionRef, variantBulkEdit, chartKey, fieldErrors, setOptionEditRowKey, beginVariantPointerDrag, moveVariantRow, variantCodeIssues, variantCodeDuplicateRows, heldVariantCodes, variantCodeIssueSummary, editingDraftProduct, draftCodeSaveBlock, goToFirstVariantCodeIssue, variantPricingPlatforms, outgoingByRow, sharedGalleryRows, trendyolMixedColours, barcodeRowCount, emptySkuBarcodeRowCount, emptyBarcodeRowCount, rowOptionEntries, clearVariants, requestVariantRowRemoval, updateVariantRow, openVariantBulkEdit, openVariantMediaPicker, openBulkVariantMediaPicker, applyBarcodeToSku, pasteBarcodesFromClipboard, openVariantPlatformPricing } = editor
  // READONLY is not given the unit cost by the server (CostVisibility): the Maliyet column is left out. Its head and row
  // cells stay as hidden placeholders so the other cells keep their child positions; `is-cost-hidden` takes its track away.
  const costHidden = useIsReadOnlyRole()
  return <>
      <div className="product-variant-groups-section">
        <div className="editor-section-title"><span>7</span><div><h2>Ürün Seçenek Grupları<TitleHint label="Ürün Seçenek Grupları">İşaretlediğiniz özellik değerlerinin tüm kombinasyonları varyant satırı olur.</TitleHint></h2></div></div>
        {(fieldErrors.variants || fieldErrors.stock || fieldErrors.attributes) && <div className="product-field-error-list" role="alert">{[fieldErrors.variants, fieldErrors.stock, fieldErrors.attributes].filter(Boolean).map(message => <p key={message}>{message}</p>)}</div>}
        {variantRows.length > 0 && <>
            {trendyolMixedColours.length > 0 && <p className="family-field-note trendyol-picture-note" role="note">Trendyol uyarısı: {trendyolMixedColours.join(', ')} bedenleri farklı görsellerle gidiyor. Trendyol'da bir rengin bedenleri tek içerik altında tek görsel listesi taşır; böyle bir rengin güncellemesi reddedilir. Aynı görselleri o rengin tüm bedenlerine atayın.</p>}
            <div className="variant-table-toolbar"><div className="variant-table-toolbar-actions"><button type="button" className="secondary is-danger variant-clear-button" onClick={clearVariants}><UiIcon name="trash" /> Oluşan Varyantları Temizle</button>{editProductId && <button type="button" className="secondary variant-marketplace-codes-button" onClick={() => setMarketplaceCodesOpen(true)} title="Hepsiburada ve Shopify varyant kodlarını göster"><UiIcon name="externalLink" /> Pazaryeri Kodları</button>}<button type="button" className="secondary variant-quick-edit-button" onClick={() => setQuickEditOpen(true)} disabled={!variantRows.length} title={`${costHidden ? 'Stok ve fiyatları' : 'Stok, maliyet ve fiyatları'} toplu düzenle; Kaydet’e basılana kadar hiçbir şey kaydedilmez`}><UiIcon name="edit" /> Toplu Düzenle</button><button type="button" className="secondary variant-media-bulk-button" onClick={openBulkVariantMediaPicker} title="Seçenek değerine görsel ata"><VariantImageIcon /> Seçeneklere Görsel Ata</button></div></div>
        </>}
            {variantRows.length > 0 && <div className="variant-mobile-groups" role="tablist" aria-label="Görünen varyant alanları">{([['codes', 'Kodlar'], ['stock', costHidden ? 'Stok' : 'Stok / Maliyet'], ['price', 'Fiyat'], ['actions', 'İşlemler']] as const).map(([group, label]) => <button key={group} type="button" role="tab" aria-selected={variantMobileGroup === group} className={variantMobileGroup === group ? 'is-on' : undefined} onClick={() => setVariantMobileGroup(group)}>{label}</button>)}</div>}
            {variantCodeIssueSummary && <div className="variant-code-rule-notice" role="status">
              <span className="variant-code-rule-notice-icon" aria-hidden="true"><UiIcon name="alert" size={16} /></span>
              <div className="variant-code-rule-notice-text">
                <strong>{variantCodeIssueSummary.title}</strong>
                {variantCodeIssueSummary.rulePlatforms.length > 0 && <ul className="variant-code-rule-notice-platforms" aria-label="Kuralı ihlal edilen platformlar">{variantCodeIssueSummary.rulePlatforms.map(platform => <li key={platform}>{platform}</li>)}</ul>}
                <small>{variantCodeIssueSummary.ruleRows ? 'Kırmızı alanların üzerine gelince ayrıntı görünür.' : 'Eksik kodları kırmızı alanlara girin.'} {variantCodeNoticeTail(variantCodeIssueSummary, editingDraftProduct, draftCodeSaveBlock)}</small>
              </div>
              <button type="button" className="secondary variant-code-rule-notice-action" onClick={goToFirstVariantCodeIssue}>İlk Hataya Git</button>
            </div>}
            <div className={`variant-table-editor is-mobile-${variantMobileGroup}${costHidden ? ' is-cost-hidden' : ''}`} style={{ '--vopt-ch': variantRows.reduce((longest, row) => Math.max(longest, displayVariantOptionSignature(row.optionSignature, row.options).length), 8) } as CSSProperties}>
              <StuckHead>
                <span>#</span><span>Seçenek</span>
                <span className="variant-table-header-with-action"><span>Barkod</span><div className="variant-header-action-shell" ref={barcodePasteActionRef}><button type="button" className="variant-header-action" onClick={() => { setBarcodeSkuMenuOpen(false); setBarcodePasteMenuOpen(current => !current) }} aria-label="Panodan barkod yapıştırma seçenekleri" aria-haspopup="menu" aria-expanded={barcodePasteMenuOpen} title="Panodan barkod yapıştırma seçenekleri"><BarcodePasteIcon /></button>{barcodePasteMenuOpen && <div className="variant-header-action-menu" role="menu"><button type="button" role="menuitem" disabled={!emptyBarcodeRowCount} onClick={() => void pasteBarcodesFromClipboard('missing')}><span><strong>Boş Barkodlara Yapıştır</strong><small>Sadece boş satırlar · {emptyBarcodeRowCount} hedef</small></span><UiIcon name="externalLink" /></button><button type="button" role="menuitem" disabled={!variantRows.length} onClick={() => void pasteBarcodesFromClipboard('all')}><span><strong>Tüm Barkodları Panodan Değiştir</strong><small>Varyant sırası · {variantRows.length} hedef</small></span><i aria-hidden="true">!</i></button><p>Satır sayısı hedefle aynı olmalı; sekmeli tabloda ilk sütun kullanılır. Boş veya yinelenen barkodda işlem yapılmaz.</p></div>}</div></span>
                <span className="variant-table-header-with-action"><span>Stok Kodu</span><div className="variant-header-action-shell" ref={barcodeSkuActionRef}><button type="button" className="variant-header-action" onClick={() => { setBarcodePasteMenuOpen(false); setBarcodeSkuMenuOpen(current => !current) }} aria-label="Barkoddan doldurma seçenekleri" aria-haspopup="menu" aria-expanded={barcodeSkuMenuOpen} title="Barkoddan stok kodu doldurma seçenekleri"><BarcodeFillIcon /></button>{barcodeSkuMenuOpen && <div className="variant-header-action-menu" role="menu"><button type="button" role="menuitem" disabled={!emptySkuBarcodeRowCount} onClick={() => applyBarcodeToSku('missing')}><span><strong>Eksik Stok Kodlarını Doldur</strong><small>Sadece boş satırlar · {emptySkuBarcodeRowCount} aday</small></span><UiIcon name="externalLink" /></button><button type="button" role="menuitem" disabled={!barcodeRowCount} onClick={() => applyBarcodeToSku('all')}><span><strong>Barkodları Stok Koduna Uygula</strong><small>Barkodu olan {barcodeRowCount} satırı güncelle</small></span><i aria-hidden="true">!</i></button><p>Çakışan barkodlar otomatik olarak atlanır; mevcut kodlar ilk seçenekte korunur.</p></div>}</div></span>
                {(['stock', 'salePrice', 'costPrice', 'listPrice'] as VariantBulkEditField[]).map(field => costHidden && field === 'costPrice' ? <span key={field} hidden /> : <span className="variant-table-header-with-action variant-bulk-header" key={field}><span>{variantBulkEditLabels[field]}</span><button type="button" className="variant-bulk-edit-trigger" aria-label={`${variantBulkEditLabels[field]} için toplu değişiklik aç`} aria-haspopup="dialog" aria-controls={variantBulkEdit?.field === field ? 'variant-bulk-edit-dialog' : undefined} aria-expanded={variantBulkEdit?.field === field} title={`${variantBulkEditLabels[field]} toplu değiştir`} onClick={() => openVariantBulkEdit(field)} disabled={!variantRows.length}><UiIcon name="edit" size={14} /></button></span>)}
                <span>İşlem</span>
              </StuckHead>
              {variantRows.length ? variantRows.map((row, index) => {
                const rowPlatforms = row.platformStatuses?.length ? row.platformStatuses : !editProductId ? variantPricingPlatforms : []
                const codeIssues = variantCodeIssues.get(row.key) ?? []
                // An empty needed code says "… eksik"; a filled one names the rules it breaks. Every variant needs its
                // own stock code, with or without an active marketplace.
                const barcodeIssueText = variantCodeFieldIssueText(codeIssues, 'barcode', row.barcode, heldVariantCodes[variantCodeKey('barcode', row.barcode)], variantCodeDuplicateRows.get(variantCodeFieldKey(row.key, 'barcode')))
                const skuIssueText = variantCodeFieldIssueText(codeIssues, 'sku', row.sku, heldVariantCodes[variantCodeKey('sku', row.sku)], variantCodeDuplicateRows.get(variantCodeFieldKey(row.key, 'sku')))
                return <div data-variant-row-key={row.key} className={`variant-table-row ${draggedVariantKey === row.key ? 'is-dragging' : ''} ${dragOverVariantKey === row.key ? 'is-drag-target' : ''}`} key={row.key}>
                  <div className="variant-row-lead" role="button" title="Sıralamak için tutup sürükleyin (klavye: Alt + Yukarı/Aşağı)" aria-label={`${row.optionSignature} varyantını sıralamak için sürükleyin`} tabIndex={0} onKeyDown={event => { if (event.altKey && (event.key === 'ArrowUp' || event.key === 'ArrowDown')) { event.preventDefault(); moveVariantRow(row.key, event.key === 'ArrowUp' ? -1 : 1) } }} onPointerDown={event => beginVariantPointerDrag(event, row.key)}><span className="variant-row-number"><b>{index + 1}</b><svg className="variant-row-grip" viewBox="0 0 16 16" width="14" height="14" fill="none" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true"><path d="M8 2v12M2 8h12M6 4l2-2 2 2M6 12l2 2 2-2M4 6 2 8l2 2M12 6l2 2-2 2" /></svg></span></div>
                  <div className="variant-option-cell"><VariantStatusDot rowLabel={`${index + 1}. varyant`} status={variantStatus({ barcodeIssue: barcodeIssueText, skuIssue: skuIssueText, salePrice: row.salePrice, listPrice: row.listPrice, platformStatuses: row.platformStatuses })} /><span className="variant-option-text" aria-label={`${index + 1}. varyant seçenekleri`} title={displayVariantOptionSignature(row.optionSignature, row.options, true)}>{displayVariantOptionSignature(row.optionSignature, row.options)}</span><button type="button" className="variant-option-edit-button" onClick={() => setOptionEditRowKey(row.key)} aria-label={`${index + 1}. varyantın seçeneklerini düzenle`} title="Seçenekleri düzenle" disabled={!rowOptionEntries(row).length}><UiIcon name="edit" size={14} /></button></div>
                  <input aria-label={`${row.optionSignature} barkod`} className={`technical-field barcode-value${barcodeIssueText ? ' has-platform-code-issue' : ''}`} aria-invalid={barcodeIssueText ? true : undefined} title={barcodeIssueText || undefined} value={row.barcode} onChange={event => updateVariantRow(row.key, 'barcode', event.target.value)} placeholder="EAN / barkod" />
                  <input aria-label={`${row.optionSignature} stok kodu`} className={`technical-field sku-value${skuIssueText ? ' has-platform-code-issue' : ''}`} aria-invalid={skuIssueText ? true : undefined} title={skuIssueText || undefined} value={row.sku} onChange={event => updateVariantRow(row.key, 'sku', event.target.value)} placeholder="Varyant SKU" />
                  <TrNumberInput aria-label={`${row.optionSignature} stok`} kind="count" value={row.stock} onText={text => updateVariantRow(row.key, 'stock', text)} />
                  <TrNumberInput aria-label={`${row.optionSignature} satış fiyatı`} kind="price" value={row.salePrice} onText={text => updateVariantRow(row.key, 'salePrice', text)} />
                  {costHidden ? <span hidden /> : <TrNumberInput aria-label={`${row.optionSignature} maliyeti`} kind="cost" value={row.costPrice} onText={text => updateVariantRow(row.key, 'costPrice', text)} />}
                  <TrNumberInput aria-label={`${row.optionSignature} liste fiyatı`} kind="price" value={row.listPrice} onText={text => updateVariantRow(row.key, 'listPrice', text)} />
                  <div className="variant-row-actions" aria-label={`${row.optionSignature} varyant işlemleri`}>
                    {rowPlatforms.length ? (() => { const linkedCount = rowPlatforms.filter(item => item.isLinked).length; const isPartial = linkedCount > 0 && linkedCount < rowPlatforms.length; const summaryClass = linkedCount === rowPlatforms.length ? 'is-linked' : isPartial ? 'is-partial' : 'is-unlinked'; return <button type="button" className={`variant-platform-status variant-platform-status-summary variant-row-action ${summaryClass}`} onClick={() => openVariantPlatformPricing(row, rowPlatforms[0])} title={`${rowPlatforms.length} platform fiyatını düzenle`} aria-label={`${row.optionSignature} platform fiyatlarını düzenle`}><UiIcon name="platforms" /></button> })() : <span className="variant-platform-empty">—</span>}
                    {editProductId && <button type="button" className="variant-row-action variant-row-action-codes" onClick={() => setMarketplaceCodesVariant(row.key)} aria-label={`${row.optionSignature} pazaryeri kodlarını göster`} title="Pazaryeri kodları (Shopify, Hepsiburada)"><UiIcon name="link" /></button>}
                    {(() => { const outgoing = outgoingByRow.get(row.key); const { count, hint } = variantMediaHint(outgoing, chartKey, sharedGalleryRows.get(row.key)); return <button type="button" className={`variant-media-button variant-row-action ${outgoing?.assigned ? 'has-media' : ''}`} onClick={() => openVariantMediaPicker(row.key)} aria-label={`${row.optionSignature} görsellerini seç. ${hint}`} title={hint}><VariantImageIcon /><i className={count === 0 ? 'is-zero' : undefined} aria-hidden="true">{count}</i></button> })()}
                    <button type="button" className="variant-row-action variant-row-action-delete" onClick={() => requestVariantRowRemoval(row)} aria-label={`${row.optionSignature} varyantını sil`} title="Varyantı sil"><UiIcon name="trash" /></button>
                  </div>
                </div>
              }) : <div className="empty small"><strong>Henüz varyant yok</strong><p>Özellik değerlerini seçip “Ürünleri Ekle” dediğinizde varyant satırları burada oluşur.</p></div>}
            </div>
      </div>
  </>
}
