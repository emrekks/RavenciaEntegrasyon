import { expect, it } from 'vitest'
import { packagePlace } from './order-page-helpers'

// As the server's InvoiceLabelPolicy.InDisplayOrder: the label, the tracking number and the row's buttons belong to the package still to be sent.
it('puts the package still to be sent before a sent one and a cancelled one last', () => {
  const sorted = (platformCode: string) => ['CANCELLED', 'DELIVERED', 'SHIPPED', 'READY_TO_SHIP', 'NEW'].map(status => ({ status }))
    .sort((left, right) => packagePlace(left, platformCode) - packagePlace(right, platformCode)).map(item => item.status)
  expect(sorted('TRENDYOL')).toEqual(['READY_TO_SHIP', 'NEW', 'DELIVERED', 'SHIPPED', 'CANCELLED'])
  // Shopify's own rule: only a cancelled package goes last.
  expect(sorted('SHOPIFY')).toEqual(['DELIVERED', 'SHIPPED', 'READY_TO_SHIP', 'NEW', 'CANCELLED'])
})
