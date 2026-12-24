import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { queryKeys } from '../../../shared/api/query-keys'
import { PazaramaSaleStatusPanel } from './PlatformSendPanels'

const roleReason = 'Yalnız hesap sahibi ve yöneticiler değiştirebilir.'

// "Pazarama'da Satışa Aç / Kapat" is the owner's and administrators', as Satış Durumunu Güncelle on the products page is.
describe('PazaramaSaleStatusPanel', () => {
  let container: HTMLDivElement
  let root: Root
  beforeEach(() => { container = document.createElement('div'); document.body.appendChild(container); root = createRoot(container) })
  afterEach(() => { act(() => root.unmount()); container.remove() })

  async function render(role: string, writesEnabled = true) {
    const client = new QueryClient()
    client.setQueryData(queryKeys.me(), { role })
    await act(async () => {
      root.render(<QueryClientProvider client={client}><PazaramaSaleStatusPanel connectionId="c1" writesEnabled={writesEnabled} connectionActive /></QueryClientProvider>)
    })
    const box = container.querySelector('textarea')!
    await act(async () => {
      Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value')!.set!.call(box, '1101010103531')
      box.dispatchEvent(new Event('input', { bubbles: true }))
    })
    return ['Satışa Kapat', 'Satışa Aç'].map(label => [...container.querySelectorAll('button')].find(button => button.textContent === label)!)
  }
  const reason = () => container.querySelector('.n11-price-stock-send > p')?.textContent

  it.each(['OPERATIONS', 'ACCOUNTING', 'READONLY'])('is closed for %s and says why', async role => {
    for (const button of await render(role)) {
      expect(button.disabled).toBe(true)
      expect(button.title).toBe(roleReason)
    }
    expect(reason()).toBe(roleReason)
  })

  it('names the role before the write switch, which that role could not open either', async () => {
    await render('OPERATIONS', false)
    expect(reason()).toBe(roleReason)
  })

  it.each(['OWNER', 'ADMINISTRATOR'])('is open for %s', async role => {
    for (const button of await render(role)) {
      expect(button.disabled).toBe(false)
      expect(button.title).toBe('')
    }
    expect(reason()).toBeUndefined()
  })

  it('still names the write switch to the owner', async () => {
    for (const button of await render('OWNER', false)) expect(button.disabled).toBe(true)
    expect(reason()).toBe('İşlem için yukarıdaki dış yazma anahtarını açın.')
  })
})
