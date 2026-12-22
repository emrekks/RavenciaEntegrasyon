// Where a publish gap that needs the form is fixed: the field on the editor's page, and the step whose pane holds it (every
// step stays mounted, so the field's own pane says which). The publish card inside the editor goes there; the publish windows open
// the editor over themselves there (ProductEditorWindow); a link to the page does too (/products/{id}?alan=<field>).
import { attributeIdOfField } from './publication-product-gaps'
import { ATTRIBUTES_STEP, INFO_STEP, VARIANTS_STEP, stepOfElement, type EditorWizardStep } from './editor-steps'
import { revealFieldError } from './field-error-reveal'

// The editor's form; the publish popup holds one of its own, hidden, which can be open under the editor's window.
export const editorFormId = (publishOnly: boolean) => publishOnly ? 'product-publish-form' : 'product-creation-form'
// The ids its labels point at, kept apart from the same fields of the popup's hidden form.
export const editorFieldId = (publishOnly: boolean, name: string) => publishOnly ? `publish-${name}` : name
export const GAP_FIELD_PARAM = 'alan'
export const productGapHref = (productId: string, field: string) => `/products/${productId}?${GAP_FIELD_PARAM}=${encodeURIComponent(field)}`

// The first of a field's places that is on the page.
const selectors: Record<string, string | string[]> = {
  title: '.product-title-field input',
  description: ['.product-description-field [contenteditable="true"]', '.product-description-field textarea'],
  brandId: '#product-editor-brand',
  category: '#product-editor-category',
  modelCode: '.product-basics-card .model-code-value',
  baseSku: '.product-basics-card .sku-value',
  sku: ['.variant-table-row input.sku-value', '.product-basics-card .sku-value'],
  stock: '.variant-table-row input[aria-label$=" stok"]',
  desi: '.desi-input-field input',
  warrantyMonths: '.warranty-input-field input',
  deliveryDays: '.delivery-days-input-field input',
  vatRate: '#product-editor-vat-rate',
  listPrice: '.product-pricing-card [data-gap-field="listPrice"]',
  salePrice: '.product-pricing-card [data-gap-field="salePrice"]',
  images: ['.product-media-card .product-media-upload', '.product-media-card .media-add-tile', '.product-media-card'],
  variants: '.attribute-variant-actions button',
  webColor: ['.attribute-builder-web-color-manual button', '.category-attribute-field-web-color']
}

const first = (selector: string, matches: (element: HTMLElement) => boolean = () => true) =>
  [...document.querySelectorAll<HTMLElement>(`#product-creation-form ${selector}`)].find(matches) ?? null

// The field's element on the page, or null while its section does not show it.
export function editorGapElement(field: string): HTMLElement | null {
  const attributeId = attributeIdOfField(field)
  if (attributeId) return first(`[data-attribute-id="${CSS.escape(attributeId)}"]`)
  // A card with variants keeps each row's barcode in the table; the card's own field only repeats the first one.
  if (field === 'barcode') {
    return first('.variant-table-row input.barcode-value', input => !(input as HTMLInputElement).value.trim())
      ?? first('.product-basics-card .barcode-value')
  }
  if (field === 'variantImages') return first('.variant-table-row .variant-media-button:not(.has-media)') ?? first('.variant-table-row .variant-media-button')
  return (Object.hasOwn(selectors, field) ? [selectors[field]].flat() : []).map(selector => first(selector)).find(element => element !== null) ?? null
}

// The step to open before the field is on the page.
export function gapFieldStep(field: string): EditorWizardStep {
  if (attributeIdOfField(field) || ['webColor', 'attributes', 'attributeValues'].includes(field)) return ATTRIBUTES_STEP
  return ['variants', 'variantImages', 'sku', 'stock'].includes(field) ? VARIANTS_STEP : INFO_STEP
}
export const gapElementStep = (field: string) => stepOfElement(editorGapElement(field)) ?? gapFieldStep(field)

const focusable = 'input:not([type="hidden"]):not(:disabled), textarea, select, button:not(:disabled), [contenteditable="true"]'

// Brings the field into view, shakes it and puts the cursor on it.
export function showGapField(field: string) {
  const element = editorGapElement(field)
  if (!element) return
  revealFieldError(null, element)
  const target = element.matches(focusable) ? element : element.querySelector<HTMLElement>(focusable)
  target?.focus({ preventScroll: true })
}
