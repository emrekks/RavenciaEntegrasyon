// Marketplace CDNs link the full-size photo (Trendyol: about 128 KB WebP, 1200 px). A frame asks the CDN for a small
// copy instead: Trendyol /mnresize/w/h/ (2:3 crop, WebP by content negotiation, 90-day cache): 128 px about 3 KB,
// 256 px about 9 KB, 480 px about 26 KB. A frame offers several widths (srcset) so a 1x screen takes the smallest that
// is sharp and a 2-3x screen a larger one. This file is the one place that builds these addresses.
// Our own uploaded photos (/api/v1/files/product-media/{id}/content, 0.2-3 MB originals) have 168x252 and
// 480x720 WebP copies on the server, asked for with ?w=168 (frames) or ?w=480 (the large preview).
// Hepsiburada's productImageUrlFormat carries a {size} token, but its documentation lists no sizes, so its
// addresses stay as the marketplace gave them.
export type OwnMediaWidth = 168 | 480
export type CdnWidth = 128 | 256 | 480

const OWN_MEDIA = /^(?:https?:\/\/[^/?#]+)?\/api\/v1\/files\/product-media\/[0-9a-f-]{36}\/content$/i
const CDN_HOST = 'cdn.dsmcdn.com'
const RESIZED = /^\/mnresize\/\d+\/\d+(?=\/)/

// The stored-photo address without a query, or null when the address is not one of ours.
function ownMediaBase(src: string): string | null {
  return OWN_MEDIA.test(src) ? src : null
}

function cdnUrl(src: string): URL | null {
  try {
    const url = new URL(src)
    return url.hostname === CDN_HOST ? url : null
  } catch { return null }
}

// The CDN address at a width, from the original or from any copy of it (never a copy of a copy).
function cdnCopy(url: URL, width: CdnWidth): string {
  const copy = new URL(url.toString())
  copy.pathname = `/mnresize/${width}/${Math.round(width * 1.5)}` + url.pathname.replace(RESIZED, '').replace(/\/{2,}/g, '/')
  return copy.toString()
}

// Own photos: 168 or 480 (?w=). Trendyol: 480 gives the 480 copy, anything else the 256 copy (the fallback src).
// An address that is already a copy stays as it is.
export function thumbnailUrl(src: string, width: OwnMediaWidth = 168): string {
  const own = ownMediaBase(src)
  if (own) return `${own}?w=${width}`
  const cdn = cdnUrl(src)
  if (cdn && !RESIZED.test(cdn.pathname)) return cdnCopy(cdn, width === 480 ? 480 : 256)
  return src
}

// What a frame of frameWidth CSS pixels is offered. Own photos: both copies. Trendyol: the 128 and 256 px copies (a 1x
// screen takes 128 up to a 128 px frame, a 2-3x screen the 256) and, for frames wider than 128 px, the 480 px one too.
export function thumbnailSrcSet(src: string, frameWidth = 76): string | undefined {
  const own = ownMediaBase(src.replace(/\?w=\d+$/, ''))
  if (own) return `${own}?w=168 168w, ${own}?w=480 480w`
  const cdn = cdnUrl(src)
  if (!cdn) return undefined
  const widths: CdnWidth[] = frameWidth > 128 ? [128, 256, 480] : [128, 256]
  return widths.map(width => `${cdnCopy(cdn, width)} ${width}w`).join(', ')
}

// The large preview: our 480 copy or the original; Trendyol's 480 copy or the original (originals are 1024-1200 px wide).
export function previewSrcSet(src: string): string | undefined {
  const own = ownMediaBase(src)
  if (own) return `${own}?w=480 480w, ${own} 1200w`
  const cdn = cdnUrl(src)
  return cdn && !RESIZED.test(cdn.pathname) ? `${cdnCopy(cdn, 480)} 480w, ${src} 1200w` : undefined
}

// A small logo on the CDN (carrier logos, up to 4:1, shown 28 px high): the 256 px wide copy keeps its proportions and
// transparency (measured: 13-20 KB original, 2-4 KB copy). Anything else stays as it is.
export function logoUrl(src: string): string {
  const cdn = cdnUrl(src)
  if (!cdn || RESIZED.test(cdn.pathname)) return src
  const copy = new URL(cdn.toString())
  copy.pathname = '/mnresize/256/256' + cdn.pathname.replace(/\/{2,}/g, '/')
  return copy.toString()
}

// src, srcset and sizes of an <img> in a frame frameWidth CSS pixels wide: for frames that are not RrThumb. Own photos and
// Trendyol get a srcset; any other address stays as it is.
export function thumbnailImage(src: string, frameWidth: number): { src: string; srcSet?: string; sizes?: string } {
  const srcSet = thumbnailSrcSet(src, frameWidth)
  return srcSet ? { src: thumbnailUrl(src), srcSet, sizes: `${frameWidth}px` } : { src: thumbnailUrl(src) }
}

// The addresses a thumbnail tries in turn: the small CDN copy, then the original, then the same for the catalog's
// photo (when the marketplace's address no longer loads). Empty when no picture is known: the frame shows the no-photo placeholder.
export function thumbnailSources(src: string | null | undefined, fallbackSrc?: string | null): string[] {
  const sources = [src, fallbackSrc].flatMap(value => value ? [thumbnailUrl(value), value] : [])
  return [...new Set(sources)]
}
