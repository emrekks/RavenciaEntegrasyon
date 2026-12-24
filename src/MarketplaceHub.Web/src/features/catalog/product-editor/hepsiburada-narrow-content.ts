// Hepsiburada takes Ürün Adı, Açıklama and Görseller on their own (owner, 23 Dec 2026): when nothing but these is picked, only they go,
// so an empty required attribute (Menşei) holds none of them. The API decides the same (HepsiburadaNarrowContent.cs).
import type { PlatformUpdateField } from './platform-update-fields'

// Sahibin tek ürün denemesi görülünce açılır (23 Aralık 2026). Until then the Ürünler list's window sends the name and description in
// the whole package; the same value as HepsiburadaNarrowContent.BulkEnabled (a test holds them equal).
export const hepsiburadaNarrowContentBulkEnabled = false

export const hepsiburadaNarrowFields: PlatformUpdateField[] = ['TITLE', 'DESCRIPTION', 'IMAGES']

// Said in the list's window under Hepsiburada while a pick of these would go on its own from the product's editor.
export const hepsiburadaNarrowBulkNote = 'Ürün Adı ve Açıklama buradan tek başına gitmez; tek başına göndermek için ürünün düzenleme ekranındaki Hızlı Güncelle’yi kullanın.'
