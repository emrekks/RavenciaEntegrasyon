// Entegrasyonlar › bağlantı › Pazaryerine Yazma › "Stok ve Fiyat Kontrolü" (owner, 6 Dec 2026): the check's schedule, method and
// last turn in a few words, and the button that opens its window (the same one Veri Eşitleme opens). Read with the window's own
// query (useFullStockFlow), so it asks the server for nothing more. PttAVM shows it too: its stock cannot be read back, so it
// is checked once a night and says why.
import { RrIcon } from '../../../shared/ui/rr-components'
import type { FullStockFlowState } from './full-stock-flow'
import { fullStockRunTitle, lastCycleLine, methodWords, pttScheduleSentence, scheduleWords } from './full-stock-reconcile'
import './full-stock-write-block.css'

export function FullStockWriteBlock({ state, onOpen }: { state: FullStockFlowState; onOpen: () => void }) {
  const { item, flow } = state
  const ptt = item.platformCode === 'PTTAVM'
  const on = flow.enabled && item.automaticWritesOpen
  return <section className="panel fsw-block" aria-label={fullStockRunTitle}>
    <div className="fsw-head">
      <h2>{fullStockRunTitle}</h2>
      <span className={`integration-detail-write-status ${on ? 'is-enabled' : ''}`}>{on ? 'Açık' : 'Kapalı'}</span>
      <button type="button" className="secondary fsw-open" aria-haspopup="dialog" onClick={onOpen}>Kontrolü Aç</button>
    </div>
    <dl className="fsw-facts">
      <div><dt>Zamanlama</dt><dd>{scheduleWords(item.schedule)}</dd></div>
      <div><dt>Yöntem</dt><dd title={methodWords(item)}>{methodWords(item)}</dd></div>
      <div className="fsw-last"><dt>Son Tur</dt><dd title={lastCycleLine(item)}>{lastCycleLine(item)}</dd></div>
    </dl>
    {!item.automaticWritesOpen && <p className="fsw-note"><RrIcon name="info" />Otomatik fiyat-stok yazması kapalıyken kontrol kendiliğinden başlamaz.</p>}
    {ptt && <p className="fsw-note"><RrIcon name="info" />{pttScheduleSentence}</p>}
  </section>
}
