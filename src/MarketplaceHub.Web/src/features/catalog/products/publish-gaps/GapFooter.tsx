import { count } from './gap-texts'

// The tab's foot: one sentence ("N11 için 1 / 3 adım tamam"), what is running under it, the choices not saved yet anywhere, and the way
// back to the stores. Each step saves itself; the window's cross closes it (and asks first while a choice is not saved).
export function GapFooter({ sentence, status, unsaved, allReady, onBack }: {
  sentence: string
  status: string
  unsaved: number
  allReady: boolean
  onBack: () => void
}) {
  return <footer className="bulk-publish-foot pg-foot">
    <div>
      <strong className="pg-foot-line"><span>{sentence}</span>{unsaved > 0 && <span className="pg-unsaved">{count(unsaved)} seçim kaydedilmedi</span>}</strong>
      {status && <small role="status">{status}</small>}
    </div>
    <button type="button" className={allReady ? undefined : 'secondary'} onClick={onBack}>Platformlara Dön</button>
  </footer>
}
