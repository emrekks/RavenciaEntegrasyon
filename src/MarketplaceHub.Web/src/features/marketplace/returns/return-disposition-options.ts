// The stock decision for a returned line (POST /returns/{id}/stock-dispositions). Each value is a name of the server's
// ReturnStockDispositionKind, read by its name only in any case (EnumNames): NOTRECEIVED, not NOT_RECEIVED, which the
// server refused with 422, so "Teslim Alınmadı" never saved (13 Dec 2026).
export const RETURN_DISPOSITION_OPTIONS = [
  { value: 'PASS', label: 'Satılabilir — Stoğa Ekle' },
  { value: 'QUARANTINE', label: 'Karantina — Stoğa Ekleme' },
  { value: 'DAMAGED', label: 'Hasarlı — Stoğa Ekleme' },
  { value: 'NOTRECEIVED', label: 'Teslim Alınmadı' }
]
