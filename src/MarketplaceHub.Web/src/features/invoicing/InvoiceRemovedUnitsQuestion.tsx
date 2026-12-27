import { includedChoices, removedUnitChoice, type PreviewReturnedLine, type RemovedUnitChoice, type RemovedUnits } from './invoice-removed-units'
import './invoice-vat-conflict.css'

// Loaded only when a preview asks (InvoiceWorkspacePreviewModal), in the shape of "KDV Oranı Uyuşmuyor".
const kinds = [
  { kind: 'RETURNED', question: 'İade edilen ürün faturaya dahil edilsin mi?', done: 'iade edildi' },
  { kind: 'CANCELLED', question: 'İptal edilen ürün faturaya dahil edilsin mi?', done: 'iptal edildi' }
] as const
const removedUnitKey = ({ orderLineId, kind }: Pick<RemovedUnits, 'orderLineId' | 'kind'>) => `${orderLineId}:${kind}`
// The choices after one answer.
function withAnswer(choices: readonly RemovedUnitChoice[], row: RemovedUnits, include: boolean): RemovedUnitChoice[] {
  const others = choices.filter(choice => removedUnitKey(choice) !== removedUnitKey(row))
  return include ? [...others, removedUnitChoice(row)] : others
}
const removedUnits = (row: RemovedUnits) => row.kind === 'RETURNED' ? row.returnedQuantity : row.cancelledQuantity
const removedText = (row: RemovedUnits, done: string) => {
  const units = removedUnits(row)
  return units >= row.orderedQuantity ? `${row.orderedQuantity.toLocaleString('tr-TR')} adedin tümü ${done}` : `${row.orderedQuantity.toLocaleString('tr-TR')} adetten ${units.toLocaleString('tr-TR')} adet ${done}`
}

function ReturnedLines({ lines }: { lines: readonly PreviewReturnedLine[] }) {
  return <div className="invoice-workspace-preview-returned" role="status"><strong>İade Edilenler Faturaya Girmez</strong><ul>{lines.map((line, index) => <li key={`${line.sku ?? line.description}-${index}`}>
    {line.description}: {line.returnedQuantity >= line.quantity ? `${line.quantity} adedin tümü iade edildi` : `${line.quantity} adetten ${line.returnedQuantity} adet iade edildi`}</li>)}</ul></div>
}

// The radios show what the server took; while the preview is worked out again (loading), the answers themselves. After a failed
// try an answer it never took is shown as neither.
export default function InvoiceRemovedUnitsQuestion({ rows, returned, choices, loading, failed, onAnswer }: {
  rows?: readonly RemovedUnits[] | null; returned?: readonly PreviewReturnedLine[] | null; choices?: readonly RemovedUnitChoice[]; loading: boolean; failed: boolean; onAnswer: (choices: RemovedUnitChoice[]) => void
}) {
  if (!rows) return returned?.length ? <ReturnedLines lines={returned} /> : null
  const answers = choices ?? includedChoices(rows)
  const included = (row: RemovedUnits) => {
    const answered = answers.some(choice => removedUnitKey(choice) === removedUnitKey(row))
    return loading ? answered : failed && answered !== row.included ? null : row.included
  }
  return <>
    {kinds.map(({ kind, question, done }) => {
      const asked = rows.filter(row => row.kind === kind)
      return asked.length > 0 && <section className="invoice-vat-conflict" key={kind}>
        <strong>{question}</strong>
        {asked.map(row => <div className="invoice-vat-conflict-line" key={row.orderLineId}>
          <div>{row.description}<small>{row.sku ? `Stok Kodu: ${row.sku}, ` : ''}{removedText(row, done)}</small></div>
          <div className="invoice-vat-conflict-rates" role="radiogroup" aria-label={`${row.description}${row.sku ? `, Stok Kodu ${row.sku}` : ''}: ${question}`}>
            {[false, true].map(include => <label key={String(include)}>
              <input type="radio" name={`removed-${removedUnitKey(row)}`} value={include ? 'include' : 'leave-out'} checked={included(row) === include}
                disabled={include && !row.canInclude && !row.included} onChange={() => onAnswer(withAnswer(answers, row, include))} />
              <span>{include ? 'Dahil Et' : 'Çıkar'}</span>
            </label>)}
          </div>
          {row.reason && <div><small>{row.reason}</small></div>}
        </div>)}
      </section>
    })}
    {rows.some(row => included(row)) && <p className="invoice-detail-muted" role="status">Dahil edilen ürün için fatura kesildikten sonra İade Belgesi Gerekli uyarısı açılır; gider pusulası veya iade faturası gerekir.</p>}
  </>
}
