// Ürünler › the list's filter choices, one list for the page (its status tabs, Stok Durumu, the column filters) and the list head's
// Toplu İşlemler panel, which sets the same filter (FilterBulkFilters.tsx).
export const productStatusTabs: Array<[string, string, 'all' | 'done' | 'invoice' | 'paused']> = [['', 'Tüm Ürünler', 'all'], ['ACTIVE', 'Satışa Açık', 'done'], ['DRAFT', 'Taslak', 'invoice'], ['ARCHIVED', 'Satışa Kapalı', 'paused']]
export const productStatusOptions = productStatusTabs.map(([value, label]) => ({ value: value || 'ALL', label }))
export const productStockOptions = [{ value: 'ALL', label: 'Tüm Stoklar' }, { value: 'OUT', label: 'Stoksuz' }, { value: 'LOW', label: 'Düşük Stok' }, { value: 'OK', label: 'Yeterli Stok' }]
