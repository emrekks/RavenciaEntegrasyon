// The groups of the database cleanup in Ayarlar › Veri: each data type with what it holds and the noun its count is shown with.
export type DataResetOption<S extends string = string> = {
  scope: S
  label: string
  description: string
  // The noun the count is shown with (ürün, kategori…).
  unit: string
  // Only the owner may empty it (Loglar, SEC-002); other roles see it locked.
  ownerOnly?: boolean
}
export type DataResetGroup<S extends string = string> = { label: string; description: string; options: DataResetOption<S>[] }
