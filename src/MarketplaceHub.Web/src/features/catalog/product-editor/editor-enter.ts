/**
 * Enter in a box presses the product form's first submit button (the HTML rule): the save of a saved product (L40-5); on a
 * new one Yayınla, or on a phone Taslak Olarak Kaydet, so there the key never submits. True where the key must do nothing: a search box, a check box, a box of a window drawn inside the form (what is
 * typed there is not in the form yet), a barcode or stock code (a scanner ends every code with Enter), and with `buttonsOnly`
 * (a new product, the Yayınla window): a product is created and a store is written to by its button only.
 */
export function enterDoesNothing(target: EventTarget, form: HTMLFormElement, buttonsOnly: boolean) {
  if (!(target instanceof HTMLInputElement) || target.form !== form) return false
  const window = target.closest('[role="dialog"]')
  return buttonsOnly || ['search', 'checkbox', 'radio'].includes(target.type) || target.matches('.barcode-value, .sku-value') || Boolean(window && form.contains(window))
}
