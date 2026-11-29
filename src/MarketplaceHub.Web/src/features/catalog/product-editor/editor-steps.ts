// The product editor's four steps (owner, 29 Nov 2026): Ürün Bilgileri (Temel Ürün Bilgileri, Fiyat/Stok/Vergi,
// Görseller), Kategori Özellikleri, Ürün Varyantları (Ürün Seçenekleri with its variant table) and Yayınlama. Every step
// stays mounted (only hidden), so switching never drops a draft nor fetches again.
import type { EditorFieldErrors } from '../product-editor-state'
import type { VariantCodeIssueSummary } from '../platform-code-rules'
import { REQUIRED_EDITOR_FIELDS, type RequiredEditorField } from './required-fields'

export type EditorWizardStep = 1 | 2 | 3 | 4
export const INFO_STEP = 1
export const ATTRIBUTES_STEP = 2
export const VARIANTS_STEP = 3
export const PUBLISH_STEP = 4

// label: the tab; short: the tab when the bar is narrow and the phone dock's step button; next: the save bar's button that leads here.
export const EDITOR_STEPS: ReadonlyArray<{ step: EditorWizardStep; label: string; short: string; next: string; back: string }> = [
  { step: 1, label: 'Ürün Bilgileri', short: 'Bilgiler', next: 'Ürün Bilgilerine Devam Et', back: 'Ürün Bilgilerine Dön' },
  { step: 2, label: 'Kategori Özellikleri', short: 'Özellikler', next: 'Kategori Özelliklerine Devam Et', back: 'Kategori Özelliklerine Dön' },
  { step: 3, label: 'Ürün Varyantları', short: 'Varyantlar', next: 'Varyantlara Devam Et', back: 'Ürün Varyantlarına Dön' },
  { step: 4, label: 'Yayınlama', short: 'Yayınla', next: 'Yayınlamaya Devam Et', back: 'Yayınlamaya Dön' },
]
export const editorStep = (step: EditorWizardStep) => EDITOR_STEPS[step - 1]

// The step a page opens on: the publish popup and a new card created with Ürünü Oluştur ve Yayınla open on Yayınlama.
// Route state says 'publish'; 2 is what it said while the editor had two steps (a history entry made before 29 Nov 2026).
export function initialWizardStep(publishOnly: boolean, routeStep: unknown): EditorWizardStep {
  return publishOnly || routeStep === 'publish' || routeStep === 2 ? PUBLISH_STEP : INFO_STEP
}

// The step whose pane holds an element (a refused field the browser points at), or null outside the panes.
export function stepOfElement(element: Element | null): EditorWizardStep | null {
  const value = Number(element?.closest('[data-editor-step]')?.getAttribute('data-editor-step'))
  return value === 1 || value === 2 || value === 3 ? value : null
}

// Server and save-check messages by the step whose fields they frame: the variant table shows variants, stock and attributes.
const infoFieldErrors: ReadonlyArray<keyof EditorFieldErrors> = ['title', 'description', 'categoryId', 'brandId', 'prices', 'vatRate', 'modelCode']
const variantFieldErrors: ReadonlyArray<keyof EditorFieldErrors> = ['variants', 'stock', 'attributes']

// What each step's tab marks red: the required fields framed red and the field messages on Ürün Bilgileri, the red code
// fields and table messages on Ürün Varyantları. Kategori Özellikleri frames no field red (its gaps are the publish cards').
export function stepErrorCounts(input: { requiredFieldInvalid: (field: RequiredEditorField) => true | undefined; fieldErrors: EditorFieldErrors; variantCodeIssueSummary: VariantCodeIssueSummary | null }): Record<EditorWizardStep, number> {
  const info = new Set<string>(REQUIRED_EDITOR_FIELDS.filter(field => input.requiredFieldInvalid(field)))
  for (const key of infoFieldErrors) if (input.fieldErrors[key]) info.add(key)
  const summary = input.variantCodeIssueSummary
  const codeIssues = summary ? summary.missingBarcodes + summary.missingSkus + summary.duplicateRows + summary.heldRows + summary.ruleRows : 0
  const variants = codeIssues + variantFieldErrors.filter(key => input.fieldErrors[key]).length
  return { 1: info.size, 2: 0, 3: variants, 4: 0 }
}
