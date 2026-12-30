import { type ReactNode } from 'react'
import { RrModal } from '../../../shared/ui/rr-components'

// `busy`: the action is on its way; the window stays open until it answers (RrModal locked).
export function ReferenceActionDialog({
  id,
  title,
  description,
  confirmLabel,
  confirmDisabled,
  busy = false,
  destructive = false,
  onClose,
  onConfirm,
  children
}: {
  id: string;
  title: string;
  description: string;
  confirmLabel: string;
  confirmDisabled?: boolean;
  busy?: boolean;
  destructive?: boolean;
  onClose: () => void;
  onConfirm: () => void;
  children?: ReactNode
}) {
  return <RrModal role="alertdialog" describedBy={`${id}-description`} crumb="Bağlantı İşlemi" title={title} size="md" locked={busy} onClose={onClose}
    foot={
      <>
        <span className="rr-note" />
        <button type="button" className="rr-btn" onClick={onClose}>Vazgeç</button>
        <button data-write type="button" className={destructive ? 'rr-btn rr-solid' : 'rr-btn rr-primary'} onClick={() => onConfirm()} disabled={confirmDisabled}>{confirmLabel}</button>
      </>
    }>
    <p id={`${id}-description`} className="rr-lead">{description}</p>{children}
  </RrModal>
}
