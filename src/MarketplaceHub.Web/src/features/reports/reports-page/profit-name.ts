import { formatCount, platformName } from '../report-format'
import type { Money } from './report-parts'

// The profit's name and sentence on every card, on Kâr Köprüsü and in Kâr Hesabı (owner, 24 Dec 2026): "Net Kâr" (a loss: "Net
// Zarar") only when every product cost and every deduction is a real figure; "Tahmini …" when one is missing or an estimate.

// The deductions the profit could not take off, or not for every order (Money.gaps, and the net VAT not read), in words.
const missingDeductions = ({ gaps, tax }: Money) => [
  gaps.commission === 'all' && 'Komisyon', gaps.commission === 'some' && 'Komisyon (bir kısmı)', gaps.cargo > 0 && `Kargo (${formatCount(gaps.cargo)} sipariş)`,
  gaps.platforms.length > 0 && `Kargo ve Hizmet Bedeli (${gaps.platforms.map(platformName).join(', ')})`, ...gaps.lines, tax === null && 'Net KDV'
].filter(Boolean)

const isReal = (money: Money) => !money.estimate && !money.guessed.length && !missingDeductions(money).length

export const profitLabel = (money: Money | null) => {
  if (!money || money.profit === null) return 'Net Kâr'
  return `${isReal(money) ? 'Net' : 'Tahmini'} ${money.profit < 0 ? 'Zarar' : isReal(money) ? 'Kâr' : 'Net Kâr'}`
}

/** "kâr" or "tahmini kâr", inside a sentence. */
export const profitWord = (money: Money | null) => money && money.profit !== null && isReal(money) ? 'kâr' : 'tahmini kâr'

// What the figure means (the owner's approved wording, 9 Nov 2026), saying "tahmini" exactly where the name does. A loss is
// called a loss.
export const profitSentence = (money: Money | null) => (money?.profit ?? 0) < 0
  ? `Tüm kesintiler, ürün maliyeti ve reklam düşülünce satışı aşan ${profitWord(money) === 'kâr' ? 'zarar' : 'tahmini zarar'}.`
  : `Tüm kesintiler, ürün maliyeti ve reklam düşüldükten sonra kalan ${profitWord(money)}.`

// Which deductions are estimates, on a new line ('' when none is).
export const guessedLine = (money: Money | null) => money && money.profit !== null && money.guessed.length ? `\nTahmin: ${money.guessed.join(', ')}.` : ''
// Which are missing, on a new line ('' when none is).
const missingLine = (money: Money | null) => money && money.profit !== null && missingDeductions(money).length ? `\nDüşülemeyen: ${missingDeductions(money).join(', ')}.` : ''
// The estimated product cost's sentence after a profit figure's tip, on a new line ('' when nothing is estimated).
export const estimateLine = (money: Money | null) => money?.estimate ? `\n${money.estimate}` : ''

// The profit card's tip: what it is, then why it is an estimate.
export const profitTip = (money: Money) => `${profitSentence(money)} Dökümü Kâr Hesabı'nda.${estimateLine(money)}${guessedLine(money)}${missingLine(money)}`
