import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'

const server = vi.hoisted(() => ({ contact: null as string | null, down: false, asked: [] as string[] }))
vi.mock('../shared/api', async importOriginal => {
  const actual = await importOriginal<typeof import('../shared/api')>()
  return { ...actual, api: vi.fn(async (path: string) => {
    server.asked.push(path)
    if (path === '/contact') { if (server.down) throw new actual.ApiRequestError('x', 503); return { text: server.contact } }
    throw new actual.ApiRequestError('x', 403, 'TENANT_NOT_AVAILABLE')
  }) }
})

import { byText, cleanup, click, flush, render, type, waitFor } from '../test/render'
import { AuthFlow } from './AuthScreens'
import { forgottenPasswordMessage, noWorkspaceMessage } from './no-workspace'

const open = () => render(<QueryClientProvider client={new QueryClient()}><MemoryRouter><AuthFlow step="login" /></MemoryRouter></QueryClientProvider>).host
const said = (host: HTMLElement) => host.querySelector('.rv-auth-error')?.textContent

beforeEach(() => { Object.assign(server, { contact: null, down: false, asked: [] }) })
afterEach(cleanup)

it('says how to reach whoever runs the panel, as plain text, and asks for it only then', async () => {
  server.contact = '<b>destek</b>@example.invalid'
  const host = open()
  await flush()
  expect(server.asked).toEqual([])
  click(byText(host, 'button', 'Parolamı Unuttum'))
  await waitFor(() => said(host) === `${forgottenPasswordMessage} İletişim: <b>destek</b>@example.invalid`)
  expect(host.querySelector('.rv-auth-error b')).toBeNull()

  type(host.querySelector('[name="email"]')!, 'kisi@example.invalid')
  type(host.querySelector('[name="password"]')!, 'x')
  act(() => host.querySelector('form')!.requestSubmit())
  await waitFor(() => said(host) === `${noWorkspaceMessage} İletişim: <b>destek</b>@example.invalid`)
})

it.each([false, true])('reads as before without a contact, also when it cannot be read (%s)', async down => {
  server.down = down
  const host = open()
  click(byText(host, 'button', 'Parolamı Unuttum'))
  await waitFor(() => server.asked.length > 0)
  await flush()
  expect(said(host)).toBe(forgottenPasswordMessage)
})
