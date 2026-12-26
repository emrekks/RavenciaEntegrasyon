import { useEffect, useRef } from 'react'
import { ApiRequestError } from '../../shared/api'

// A publication refused over a marketplace field (one with no mapping, a value of it, two panel attributes mapped to it) names
// the field in its answer (PublicationRefusalTarget). The refusal toast's "Düzelt" asks for the product's category fields window on that field; the
// store's publish card on the editor page opens it, exactly as its own gap chip does (owner, 17 Dec 2026: pressing the
// error leads to the place to fix it).
export type CategoryFieldsFixRequest = { connectionId: string; externalAttributeId: string; title: string; detail: string }

const requestEvent = 'rv:category-fields-fix'

// The field a refusal names, or null: only an answer that carries the marketplace field leads anywhere.
export function categoryFieldsFixFrom(reason: unknown, connectionId: string): CategoryFieldsFixRequest | null {
  if (!(reason instanceof ApiRequestError)) return null
  const externalAttributeId = reason.fieldErrors?.externalAttributeId?.[0]
  return externalAttributeId ? { connectionId, externalAttributeId, title: reason.fieldErrors?.attributeName?.[0] ?? (/VALUE_MAPPING/.test(reason.code ?? '') ? 'Değer Eşlemesi' : 'Özellik Eşlemesi'), detail: reason.message } : null
}

// Whether a publish card took the request (it is on screen for that store).
export function requestCategoryFieldsFix(request: CategoryFieldsFixRequest) {
  return !window.dispatchEvent(new CustomEvent<CategoryFieldsFixRequest>(requestEvent, { detail: request, cancelable: true }))
}

// The publish card of one store: opens its category fields window when a toast asks for one of its fields.
export function useCategoryFieldsFixRequests(connectionId: string, enabled: boolean, open: (request: CategoryFieldsFixRequest) => void) {
  const openRef = useRef(open)
  useEffect(() => { openRef.current = open })
  useEffect(() => {
    if (!enabled) return
    const listener = (event: Event) => {
      const request = (event as CustomEvent<CategoryFieldsFixRequest>).detail
      if (request.connectionId !== connectionId) return
      event.preventDefault()
      openRef.current(request)
    }
    window.addEventListener(requestEvent, listener)
    return () => window.removeEventListener(requestEvent, listener)
  }, [connectionId, enabled])
}

// The save toast's Düzelt for the first refusal of a publish that names a field: the store's publish card opens the
// category fields window on it; off the editor (no card took it), the mappings page opens.
export function refusalFixAction(publications: ReadonlyArray<{ fix?: CategoryFieldsFixRequest }>, navigate: (to: string) => void): { action?: { label: string; run: () => void } } {
  const fix = publications.find(publication => publication.fix)?.fix
  return fix ? { action: { label: 'Düzelt', run: () => { if (!requestCategoryFieldsFix(fix)) navigate('/mappings/categories') } } } : {}
}
