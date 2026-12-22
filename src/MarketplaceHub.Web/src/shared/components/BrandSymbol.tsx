import type { CSSProperties } from 'react'

// The brand symbol in inverse colouring per theme: black R and ring on the light theme, white on the dark theme, the
// gold arc in both. Both images render; the CSS in design-system.css shows the one for html[data-theme].
// The compact drawing has heavier lines, for the places that show the symbol at 48 px or less; `large` is the fine one.
export function BrandSymbol({ large = false, className, style }: { large?: boolean, className?: string, style?: CSSProperties }) {
  const cls = (theme: 'light' | 'dark') => `brand-symbol brand-symbol-${theme}${className ? ` ${className}` : ''}`
  const file = large ? 'ravencia-symbol' : 'ravencia-symbol-compact'
  return <>
    <img className={cls('light')} src={`/pack/brand/${file}-light.svg`} alt="" style={style} />
    <img className={cls('dark')} src={`/pack/brand/${file}-dark.svg`} alt="" style={style} />
  </>
}
