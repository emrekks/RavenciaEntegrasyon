import { count } from './gap-texts'
import type { GapWork } from './use-gap-choices'

// The tab's one foot: what is not saved yet and how many records are ready, Vazgeç (drops the choices; Kapat when there are none) and
// the save, which checks again what it touched. With nothing chosen it checks the listed gaps again, with none left it leads back.
export function GapFooter({ work, ready, canSave, busy, checking, allReady, onRecheck, onBack, onClose }: {
  work: GapWork
  ready: { ready: number; records: number }
  canSave: boolean
  busy: boolean
  checking: boolean
  allReady: boolean
  onRecheck: () => void
  onBack: () => void
  onClose: () => void
}) {
  const { progress, outcome } = work
  const unsaved = work.count > 0
  const readyText = ready.records ? `${count(ready.ready)} / ${count(ready.records)} kayıt yayına hazır` : 'Yayın bekleyen kayıt yok'
  const saved = outcome && [outcome.saved && `${count(outcome.saved)} seçim kaydedildi`, outcome.refused && `${count(outcome.refused)} seçim kaydedilemedi; nedeni satırında`].filter(Boolean).join(', ')
  const status = progress ? `Kaydediliyor: ${count(progress.done)} / ${count(progress.total)}`
    : busy ? 'Yeniden kontrol ediliyor…'
      : saved ? `${saved}.`
        : canSave ? '' : 'Eşlemeleri yalnız sahip, yönetici ve operasyon rolleri kaydedebilir.'
  const line = checking ? 'Kontrol ediliyor…' : unsaved ? `${count(work.count)} seçim kaydedilmedi · ${readyText}` : readyText
  return <footer className="bulk-publish-foot">
    <div>
      <strong title={checking ? undefined : 'Seçili mağazaların hiçbirinde eksiği olmayan kayıtlar; bağlantısı kapalı mağaza sayılmaz.'}>{line}</strong>
      {status && <small role="status">{status}</small>}
    </div>
    <button type="button" className="secondary" disabled={Boolean(progress)} onClick={unsaved ? work.discard : onClose}>{unsaved ? 'Vazgeç' : 'Kapat'}</button>
    {allReady ? <button type="button" onClick={onBack}>Platformlara Dön</button>
      : <button type="button" disabled={busy || checking} aria-busy={busy || undefined}
        onClick={unsaved ? () => void work.save() : onRecheck}>{progress ? 'Kaydediliyor…' : unsaved ? 'Kaydet ve Yeniden Kontrol Et' : 'Yeniden Kontrol Et'}</button>}
  </footer>
}
