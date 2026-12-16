/**
 * For a text field that asks for nothing personal but reads as a name or an address ("Ürün Adı", "Yeni etiket adı"): iOS took it
 * for a contact field and offered the person's own name. Safari ignores autocomplete="off" alone and guesses from the label, the
 * placeholder and, without a label, the text around the field; `name="search"` beside it is on Safari's list of fields to leave
 * alone (the same pair SearchInput uses). Spread it on the <input>. Never on a real name, address, e-mail, phone or sign-in
 * field: there the offer is wanted. not-personal-field-guard.test.mjs checks both.
 */
export const notPersonalField = { name: 'search', autoComplete: 'off' } as const

/** Reads such a field of an uncontrolled form: its `name` is taken, so the form knows it by `data-field`. */
export function formFieldText(form: HTMLFormElement, field: string) {
  return form.querySelector<HTMLInputElement>(`[data-field="${field}"]`)?.value ?? null
}
