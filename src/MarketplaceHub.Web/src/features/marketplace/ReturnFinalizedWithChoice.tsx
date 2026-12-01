import { PanelSelect } from '../../shared/PanelSelect'
import { customerRequestNote, finalizedWithChoiceOffered, finalizedWithLabels, type FinalizedWith } from './return-finalized-with'

type Props = {
  value: FinalizedWith | ''
  customerRequest: string | null | undefined
  disabled?: boolean
  /** Names the claim in the control's accessible name when several are shown (the bulk dialog). */
  subject?: string
  onChange: (value: FinalizedWith | '') => void
}

/**
 * "Para İadesi / Değişim" for one Hepsiburada claim, preselected from what the customer asked for. A customer who asked
 * for a refund is not offered an exchange (owner, 1 Dec 2026): the plain line "Müşteri İsteği: Para İadesi" stands in
 * for the choice and the claim is approved as a refund. An exchange request, or an unknown request, keeps the choice.
 */
export function ReturnFinalizedWithChoice({ value, customerRequest, disabled, subject, onChange }: Props) {
  if (!finalizedWithChoiceOffered(customerRequest)) return <p className="rr-fld rr-finalized rr-finalized-fixed"><em>{customerRequestNote(customerRequest)}</em></p>
  return <label className="rr-fld rr-finalized">
    <small>Para İadesi / Değişim</small>
    <PanelSelect value={value} disabled={disabled} ariaLabel={subject ? `${subject} için Para İadesi / Değişim` : 'Para İadesi / Değişim'}
      onChange={onChange}
      options={[{ value: 'Refund', label: finalizedWithLabels.Refund }, { value: 'Change', label: finalizedWithLabels.Change }]} />
    <em>{customerRequestNote(customerRequest)}</em>
  </label>
}
