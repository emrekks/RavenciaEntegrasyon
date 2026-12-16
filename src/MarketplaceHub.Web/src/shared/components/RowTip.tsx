import type { ReactNode } from 'react'
import { HelpMark } from './FieldHelp'
import './row-tip.css'

// The explanation of a mark, tag or status chip inside a table row or phone card. The element keeps its own classes and
// box (it only becomes focusable); the text is the shared HelpMark card: drawn on the page body with a fixed position, so
// no table or scroll box cuts it, opening under the element with its left edge at the element (above it near the window's
// bottom), kept 12 px inside the window and wrapping at 260 px. Hover, keyboard focus or a tap opens it.
// A mark (an icon) is named by its tip; a tag or a status ring keeps its own text as its name (`named`) and the card
// only describes it. onPress: a press opens the mark's own menu instead of the card, which then stays away (menuOpen).
type RowTipProps = { tip: string; className: string; named?: boolean; label?: string; role?: string; onPress?: () => void; menuOpen?: boolean; children: ReactNode }
export function RowTip({ tip, className, named = false, label, role, onPress, menuOpen, children }: RowTipProps) {
  return <HelpMark as="span" onPress={onPress} menuOpen={menuOpen}
    role={
    role
  }
    idPrefix="rr-row-tip"
    ariaLabel={
    label ?? (named ? undefined : tip)
  }
    className={
    className
  }
    tipClassName="rr-omark-tip"
    iconSize={
    14
  }
    tipWidth={
    260
  }
    edge={
    12
  }
    prefer="below"
    inset={
    0
  }
    mark={
    children
  }>
    {tip}
  </HelpMark>
}
