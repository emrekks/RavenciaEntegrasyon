// What the design sweep (design-sweep.mjs) looked at and what it did not, told apart from its findings: an opener that promises a
// layer and shows none, and one that throws, are findings (D0); an opener the sweep never pressed (the limit per page, or gone after
// a reload) is no defect of the page, but a sweep that says nothing about it looks more complete than it is.

/**
 * The names of a page's openers nobody pressed. One that threw both times is a finding already (a layer entry with its error),
 * whether it threw before the press or after it, so it is not named here as well.
 * @param {{ kind: string, text: string }[]} openers  one per kind
 * @param {Set<object>} pressed
 * @param {{ kind?: string, error?: string }[]} layers
 */
export function unpressedOpeners(openers, pressed, layers) {
  const failed = new Set(layers.filter(layer => layer.error).map(layer => layer.kind))
  return openers.filter(opener => !pressed.has(opener) && !failed.has(opener.kind)).map(opener => opener.text || opener.kind)
}

/**
 * @param {{ route: string, width: number, height: number, openers: number, unpressed?: string[], layers: { error?: string }[] }[]} captures
 * @returns {{ layers: number, unmeasured: number, openers: number, unpressed: number, lines: string[] }} layers: the measured ones
 */
export function sweepCoverage(captures) {
  const sum = value => captures.reduce((total, capture) => total + value(capture), 0)
  return {
    layers: sum(capture => capture.layers.filter(layer => !layer.error).length),
    unmeasured: sum(capture => capture.layers.filter(layer => layer.error).length),
    openers: sum(capture => capture.openers),
    unpressed: sum(capture => capture.unpressed?.length ?? 0),
    lines: captures.filter(capture => capture.unpressed?.length)
      .map(capture => `${capture.route}@${capture.width}x${capture.height}: ${capture.unpressed.map(text => `"${text}"`).join(', ')}`),
  }
}
