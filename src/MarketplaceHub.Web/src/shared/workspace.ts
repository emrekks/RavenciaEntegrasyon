// The name of the workspace signed in to, for what leaves the panel under it: a downloaded file, the label's sender. The shell sets
// it with the storage scope; before that there is none.
let name = ''

export function setWorkspaceName(value: string | null | undefined) {
  name = value?.trim() ?? ''
}

export function workspaceName() {
  return name
}

/** A name as part of a file's name: "Şık Butik" is "sik-butik"; `fallback` when no letter or digit is left. */
export function fileNamePart(value: string, fallback: string) {
  return value.toLocaleLowerCase('tr-TR').replace(/[ıİ]/g, 'i').replace(/ğ/g, 'g').replace(/ü/g, 'u').replace(/ş/g, 's').replace(/ö/g, 'o').replace(/ç/g, 'c').replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '') || fallback
}

/** A downloaded file's name, the workspace's first: "sik-butik-siparisler-2026-12-28.csv". */
export function workspaceFileName(rest: string) {
  return `${fileNamePart(name, 'panel')}-${rest}`
}
