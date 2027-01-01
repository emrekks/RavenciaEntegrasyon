import { onPhoneScreen } from './focus'

// A phone's keyboard shrinks only the visual viewport: a window or sheet fixed to the bottom of the page stayed behind it, with the
// field being typed in and the buttons under the keys (owner, 2 Jan 2027: "klavyenin altına kalıyor"). While the keyboard is open the
// fixed layer that holds the focused field ends where the keyboard begins and is at most as tall as what is left above it, so its
// body scrolls and its footer stays in reach; the keyboard gone, it is as it was. No list of windows: any fixed layer, phones only.
const KEYBOARD = 120 // what a browser bar sliding in or out takes is less
const STRIP = 56 // of the page left above the window, as in phone-sheets.css: the top bar lies over some windows
const GUARDED = ['transition', 'bottom', 'max-height', '--m-safe-bottom']

/** The nearest layer around the field that is fixed to the screen. */
function fixedLayer(field: Element | null) {
  for (let layer = field; layer && layer !== document.body; layer = layer.parentElement) {
    if (layer instanceof HTMLElement && getComputedStyle(layer).position === 'fixed') return layer
  }
  return null
}

export function installKeyboardRoom() {
  const view = window.visualViewport
  if (!view) return () => {}
  let layer: HTMLElement | null = null
  let before: string[][] = []
  const giveBack = () => {
    before.forEach(([name, value, priority]) => layer?.style.setProperty(name, value, priority))
    before = []
  }
  const fit = (event?: Event) => {
    const open = onPhoneScreen() && document.documentElement.clientHeight - view.height * view.scale > KEYBOARD
    giveBack()
    // Between two fields nothing is focused: the layer stays the one it was while the keyboard is open.
    layer = open ? fixedLayer(document.activeElement) ?? (layer?.isConnected ? layer : null) : null
    if (!layer) return
    const { style } = layer
    // The slide it opens with would skew what is measured.
    layer.getAnimations?.().forEach(animation => animation.finish())
    const box = layer.getBoundingClientRect()
    const edge = view.offsetTop + view.height
    if (box.bottom <= edge + 1) return
    const bottom = (parseFloat(getComputedStyle(layer).bottom) || 0) + box.bottom - edge
    before = GUARDED.map(name => [name, style.getPropertyValue(name), style.getPropertyPriority(name)])
    const put = (name: string, value: string) => style.setProperty(name, value, 'important')
    put('transition', 'none')
    put('--m-safe-bottom', '0px')
    put('bottom', `${bottom}px`)
    // A window held at the top of the screen did not move: it gets shorter instead.
    const held = layer.getBoundingClientRect().top === box.top
    put('max-height', held ? `${Math.max(KEYBOARD, edge - box.top)}px` : `calc(${view.height - STRIP}px - var(--m-safe-top, 0px))`)
    if (event?.type === 'scroll') return
    document.activeElement?.scrollIntoView?.({ block: 'nearest' })
    // Only the window's body scrolls: a clipped box that moved along would push the window's head out.
    if (getComputedStyle(layer).overflowY === 'hidden') layer.scrollTop = 0
  }
  view.addEventListener('resize', fit)
  view.addEventListener('scroll', fit)
  document.addEventListener('focusin', fit)
  return () => {
    view.removeEventListener('resize', fit)
    view.removeEventListener('scroll', fit)
    document.removeEventListener('focusin', fit)
    giveBack()
  }
}
