import { describe, expect, it } from 'vitest'
import { ApiRequestError } from '../../shared/api'
import { PublicationReadinessSourceError, publicationReadinessFailureDetail } from './publication-readiness-error'

describe('publication readiness errors', () => {
  it('replaces raw JSON parser details with a simple explanation and next step', () => {
    const error = new PublicationReadinessSourceError(
      'Hepsiburada kategori özellik listesi',
      new TypeError("Failed to execute 'json' on 'Response': Unexpected end of JSON input")
    )

    const detail = publicationReadinessFailureDetail('Hepsiburada', error)
    expect(detail).toContain('Hepsiburada özellik bilgisi alınamadı.')
    expect(detail).toContain('Panel sunucusundan eksik ya da bozuk yanıt geldi.')
    expect(detail).not.toContain('Unexpected end of JSON input')
    expect(detail).not.toContain('HTTP')
  })

  it('points at the panel session when the panel refuses the read', () => {
    const error = new PublicationReadinessSourceError(
      'Yerel kategori özellik eşlemeleri',
      new ApiRequestError('raw upstream details', 403, 'REFERENCE_ACCESS_DENIED')
    )

    expect(publicationReadinessFailureDetail('Trendyol', error)).toBe(
      'Trendyol özellik bilgisi alınamadı. Panel bu bilgiyi okumaya izin vermedi. Oturumunuzu ve yetkinizi kontrol edip tekrar deneyin.'
    )
  })

  it('does not blame the marketplace for a panel server error', () => {
    const error = new PublicationReadinessSourceError('Kategori eşlemesi', new ApiRequestError('boom', 500))

    expect(publicationReadinessFailureDetail('Trendyol', error)).toBe(
      'Trendyol kategori bilgisi alınamadı. Panel sunucusu hata verdi. Biraz bekleyip tekrar deneyin.'
    )
  })
})
