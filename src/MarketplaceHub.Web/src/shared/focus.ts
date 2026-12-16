/**
 * Callback ref that focuses an element once, when it appears after the person opened something (a search popover, an
 * inline editor, the sign-in form). Windows use `data-autofocus` instead: the dialog surface moves focus on open.
 */
export function focusOnMount(element: HTMLElement | null) {
  element?.focus({ preventScroll: true })
}

export const onTouchScreen = () => window.matchMedia?.('(pointer: coarse)').matches ?? false

/** The phone layout (the stylesheets' 760 px step). */
export const onPhoneScreen = () => window.matchMedia?.('(max-width: 760px)').matches ?? false

/** On a touch screen puts the keyboard away (the field loses focus) so what lies under it is seen; nothing on a desktop. */
export function closeTouchKeyboard(field: HTMLElement) {
  if (onTouchScreen()) field.blur()
}
