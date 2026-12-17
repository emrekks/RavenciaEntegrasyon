import { renderToStaticMarkup } from 'react-dom/server'
import { describe, expect, it } from 'vitest'
import { ErrorCell } from './monitor-detail-parts'

describe('ErrorCell', () => {
  it('reads a known invoice code as its sentence and an unknown one as the stored sentence', () => {
    expect(renderToStaticMarkup(<ErrorCell code="EFATURAM_REQUEST_REJECTED" summary="refused" />)).toContain('E-Faturam isteği reddetti.')
    expect(renderToStaticMarkup(<ErrorCell code="SOMETHING_NEW" summary="Deneme özeti" />)).toContain('Deneme özeti')
  })

  // 17 Dec 2026: a job does not say whether the invoice's UUID is known, so it never claims "kimliği bilinmiyor… yeniden gönderebilirsiniz".
  it('tells an interrupted submission in the words of its job, never as one that may be sent again', () => {
    const own = renderToStaticMarkup(<ErrorCell code="INVOICE_SUBMISSION_OUTCOME_UNKNOWN" summary="Aynı fatura yeniden gönderilmedi." />)
    expect(own).toContain('Aynı fatura yeniden gönderilmedi.')
    const bare = renderToStaticMarkup(<ErrorCell code="INVOICE_SUBMISSION_OUTCOME_UNKNOWN" />)
    expect(bare).toContain('sonucu için faturanın güncel durumuna bakın')
    for (const cell of [own, bare]) expect(cell).not.toMatch(/kimliği bilinmiyor|yeniden gönderebilirsiniz/u)
  })
})
