// The main screens of the panel (name, path), shared by the smoke check and the screenshot tool.
export const routes = [
  ['dashboard', '/dashboard'], ['orders', '/orders'], ['orders-unreadable', '/orders/unreadable'], ['returns', '/returns'], ['invoices', '/invoices'], ['invoices-cancelled', '/invoices?tab=CANCELLED'], ['invoices-returns', '/invoices?tab=RETURNS'],
  ['products', '/products'], ['product-editor', '/products/p1'], ['product-new', '/products/new'], ['questions', '/questions'],
  ['reports', '/reports'], ...['profit', 'payouts', 'orders', 'products', 'stock', 'ops', 'customers', 'geo'].map(view => [`reports-${view}`, `/reports?view=${view}`]),
  ['jobs', '/jobs'], ...['loglar', 'api-saglik', 'pazaryeri-karsilastirma', 'bildirimler'].map(tab => [`jobs-${tab}`, `/jobs?sekme=${tab}`]),
  ['integrations', '/integrations'], ['integration-detail', '/integrations/c-ty'], ...['akis', 'yaz', 'fatura', 'magaza'].map(tab => [`integration-detail-${tab}`, `/integrations/c-ty?sekme=${tab}`]), ['integration-detail-arac', '/integrations/c-n11?sekme=arac'], ['integration-detail-kontrol', '/integrations?baglanti=c-ty&sekme=akis&ac=tam-uzlastirma'], ['mappings', '/mappings/categories'], ['mappings-brands', '/mappings/categories?view=brands'],
  ['promotions', '/promotions'], ['promotions-plus', '/promotions?tab=plus'], ['settings', '/settings'], ['platform', '/admin'],
  ['platform-server', '/admin/sunucu'], ...['kuyruk', 'yedek', 'alarm'].map(tab => [`platform-server-${tab}`, `/admin/sunucu?bolum=${tab}`]),
  ...['sessions', 'users', 'database', 'ai', 'sender', 'dims', 'designer', 'read', 'palette', 'themes', 'notify'].map(tab => [`settings-${tab}`, `/settings?tab=${tab}`]),
]
