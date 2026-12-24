// L43-5 (owner, 24 Dec 2026): the rows an upload leaves out because their stock moved after the file was downloaded, shown before
// the save and with its result; and the rows whose stock could not be compared (a file without "İndirilen Stok").
export type ProductTransferStockSkip = { rowNumber: number; sku: string; productTitle: string; variantLabel: string | null; downloadedStock: number | string; fileStock: number | string; currentStock: number | string }

const count = (value: number | string) => Number(value).toLocaleString('tr-TR')

export function StockSkips({ skips, saved = false }: { skips: readonly ProductTransferStockSkip[] | null | undefined; saved?: boolean }) {
  if (!skips?.length) return null
  return <div className="pci-note" role="note">
    <b>{count(skips.length)} satır atlandı:</b> stokları, dosyayı indirdikten sonra değişti.
    {' '}Bu satırlardaki fiyat, ad gibi öteki değişiklikler de {saved ? 'kaydedilmedi' : 'kaydedilmeyecek'}. Güncel stokla çalışmak için dosyayı yeniden indirin.
    <ul className="pci-skips">{skips.map(skip => <li key={skip.rowNumber}>
      Satır {skip.rowNumber}, {[skip.productTitle, skip.variantLabel, skip.sku].filter(Boolean).join(', ')}: indirirken {count(skip.downloadedStock)}, dosyada {count(skip.fileStock)}, şimdi {count(skip.currentStock)}
    </li>)}</ul>
  </div>
}

export function StockUncompared({ rows }: { rows: number | undefined }) {
  if (!rows) return null
  return <p className="pci-note" role="alert">
    <b>{count(rows)} satırın stoğu karşılaştırılamadı.</b> Dosya eski ya da “İndirilen Stok” sütunu boş; dosyayı indirdikten sonra satış olduysa panel bunu göremez.
    {' '}Kaydederseniz bu satırların stoğu dosyadaki sayı olur; emin değilseniz dosyayı yeniden indirin.
  </p>
}
