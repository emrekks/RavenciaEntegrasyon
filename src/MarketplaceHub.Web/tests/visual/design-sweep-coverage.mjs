// What the design sweep (design-sweep.mjs) looked at and what it did not, told apart from its findings: an opener that promises a
// layer and shows none, and one that throws, are findings (D0); an opener the sweep never pressed (the limit per page, or gone after
// a reload) is no defect of the page, but a sweep that says nothing about it looks more complete than it is.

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
