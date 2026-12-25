import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { InvoiceDetailAddresses, InvoiceRecipientSection } from './InvoiceRecipientParts'
import { addressBlock } from './invoice-workspace-model'
import { recipientAddressLines, recipientTaxpayerText, type InvoiceRecipient } from './invoice-recipient'

let container: HTMLDivElement
let root: Root

beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  container = document.createElement('div')
  document.body.appendChild(container)
  root = createRoot(container)
})

afterEach(() => {
  act(() => root.unmount())
  container.remove()
})

const person: InvoiceRecipient = {
  buyerType: { kind: 'Individual', reason: 'Bilgi yok, bireysel sayıldı' }, partyKind: 'PERSON', firstName: 'zeynep', surname: 'kaya', identityKind: 'CONSUMER', identityNumber: '11111111111',
  invoiceType: 'EARSIVFATURA', taxpayerStatus: 'NOT_REQUIRED', stopCode: null,
}
const company: InvoiceRecipient = {
  buyerType: { kind: 'Corporate', reason: 'Vergi numarası var' }, partyKind: 'COMPANY', companyTitle: 'Örnek Tekstil A.Ş.', identityKind: 'VKN', identityNumber: '9876543217', taxOffice: 'Kadıköy',
  invoiceType: null, taxpayerStatus: null, stopCode: null,
}

function facts() {
  return Object.fromEntries(Array.from(container.querySelectorAll('.invoice-recipient-facts > div')).map(row => [row.querySelector('small')?.textContent, row.querySelector('strong')?.textContent]))
}

describe('InvoiceRecipientSection', () => {
  it('names a person apart, with the consumer identity the e-Archive carries and its type', () => {
    act(() => root.render(<InvoiceRecipientSection recipient={person} invoicedElsewhere={false} />))
    expect(container.querySelector('.rr-buyer-tag')?.textContent).toBe('Bireysel')
    expect(facts()).toMatchObject({ Ad: 'Zeynep', Soyad: 'Kaya', 'T.C. Kimlik No': '11111111111', 'Fatura Türü': 'e-Arşiv Fatura', 'e-Fatura Mükellefiyeti': 'Bireysel Alıcı' })
    expect(container.textContent).not.toContain('nihai tüketici')
    expect(container.querySelector('[role="alert"]')).toBeNull()
  })

  it('gives a company its title, VKN and tax office and leaves an unlooked-up type open, never guessed', () => {
    act(() => root.render(<InvoiceRecipientSection recipient={company} invoicedElsewhere={false} />))
    expect(container.querySelector('.rr-buyer-tag')?.textContent).toBe('Kurumsal')
    expect(facts()).toMatchObject({ Unvan: 'Örnek Tekstil A.Ş.', 'Vergi Kimlik No (VKN)': '9876543217', 'Vergi Dairesi': 'Kadıköy', 'e-Fatura Mükellefiyeti': 'Sorgulanmadı' })
    expect(facts()['Fatura Türü']).toContain('Mükellef Sorgusuyla')
    expect(facts()).not.toHaveProperty('Ad')
  })

  it('says in plain Turkish what would stop the invoice, only before one exists', () => {
    const missing: InvoiceRecipient = { ...company, buyerType: { kind: 'CorporateTaxIdMissing', reason: 'Şirket adı var, vergi numarası yok' }, identityKind: null, identityNumber: null, taxOffice: null,
      stopCode: 'EFATURAM_CORPORATE_TAX_ID_REQUIRED' }
    act(() => root.render(<InvoiceRecipientSection recipient={missing} invoicedElsewhere={false} />))
    expect(container.querySelector('[role="alert"]')?.textContent).toContain('Kurumsal alıcının geçerli vergi numarası')
    expect(facts()['T.C. / Vergi No']).toBe('Yok')
    // The receiver an issued invoice froze: "Faturadaki Alıcı", no stop (it was sent).
    act(() => root.render(<InvoiceRecipientSection recipient={{ ...missing, fromIssuedInvoice: true }} invoicedElsewhere={false} />))
    expect(container.querySelector('[role="alert"]')).toBeNull()
    expect(container.querySelector('h3')?.textContent).toBe('Faturadaki Alıcı')
  })

  it('titles the order as it is now as the recipient to be invoiced, and shows none for an order invoiced outside the panel', () => {
    act(() => root.render(<InvoiceRecipientSection recipient={person} invoicedElsewhere={false} />))
    expect(container.querySelector('h3')?.textContent).toBe('Fatura Kesilecek Alıcı')
    act(() => root.render(<InvoiceRecipientSection recipient={person} invoicedElsewhere />))
    expect(container.innerHTML).toBe('')
  })

  it('shows nothing for a row without a recipient', () => {
    act(() => root.render(<InvoiceRecipientSection recipient={null} invoicedElsewhere={false} />))
    expect(container.innerHTML).toBe('')
  })
})

describe('address cards', () => {
  it('writes an address as an address, not as labelled fields', () => {
    const json = JSON.stringify({ fullAddress: 'Bağdat Cad. No:214 D:6', neighborhood: 'Suadiye Mah.', district: 'Kadıköy', city: 'İstanbul', postalCode: '34740', country: 'Türkiye', phone: '05321234567' })
    expect(addressBlock(json)).toEqual({ lines: ['Suadiye Mah.', 'Bağdat Cad. No:214 D:6', 'Kadıköy / İstanbul', '34740 Türkiye'], phone: '05321234567' })
    act(() => root.render(<InvoiceDetailAddresses shipmentAddressJson={json} invoiceAddressJson={null} />))
    expect(container.textContent).not.toMatch(/Adres satırı:|İl:|İlçe:/)
    expect(container.querySelector('address p.is-street')?.textContent).toBe('Suadiye Mah.')
    expect(container.querySelectorAll('article')).toHaveLength(1)
  })

  // L102-4: the shapes marketplaces send, read by the function the cards use.
  it('finds a nested address and writes a street held inside the full one once', () => {
    const json = JSON.stringify({ invoiceAddress: { fullAddress: 'Örnek Mah. Deneme Cad. No:4 Merkez', address1: 'Deneme Cad. No:4', district: 'Seyhan', city: 'Adana', countryCode: 'TR', postalCode: '01010' } })
    act(() => root.render(<InvoiceDetailAddresses shipmentAddressJson={null} invoiceAddressJson={json} />))
    expect(container.querySelector('h3')?.textContent).toBe('Fatura Adresi')
    expect(Array.from(container.querySelectorAll('address p')).map(line => line.textContent)).toEqual(['Örnek Mah. Deneme Cad. No:4 Merkez', 'Seyhan / Adana', '01010'])
  })

  it('writes no card for an address that cannot be read', () => {
    expect(addressBlock('{bozuk')).toEqual({ lines: [], phone: null })
  })

  it('says so when the order holds no address', () => {
    act(() => root.render(<InvoiceDetailAddresses shipmentAddressJson="{}" invoiceAddressJson={null} />))
    expect(container.textContent).toBe('Pazaryeri sipariş kaydında adres bilgisi bulunmuyor.')
  })

  it('writes the recipient address the invoice carries line by line', () => {
    expect(recipientAddressLines({ ...person, addressLine: 'Bağdat Cad. No:214', district: 'Kadıköy', city: 'İstanbul', postalCode: '34740', countryCode: 'TR' }))
      .toEqual(['Bağdat Cad. No:214', 'Kadıköy / İstanbul', '34740'])
    expect(recipientTaxpayerText(undefined)).toBe('Sorgulanmadı')
  })
})
