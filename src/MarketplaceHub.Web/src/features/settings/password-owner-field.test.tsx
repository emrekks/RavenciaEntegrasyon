import type { ReactNode } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { renderToStaticMarkup } from 'react-dom/server'
import { expect, it } from 'vitest'
import { queryKeys } from '../../shared/api/query-keys'
import { ReauthInputs } from '../../shared/reauth'
import { ReauthFields } from './settings-ui'

// Chrome takes the text field before a password for the user name: it wrote the signed-in person's e-mail into "Neden" (30 Dec 2026).
const nothing = () => undefined
function inputs(node: ReactNode) {
  const client = new QueryClient()
  client.setQueryData(queryKeys.me(), { email: 'ayse@example.invalid' })
  const page = document.createElement('div')
  page.innerHTML = renderToStaticMarkup(<QueryClientProvider client={client}><form><input aria-label="Neden" />{node}</form></QueryClientProvider>)
  return [...page.querySelectorAll('input')]
}

it.each([
  ['ReauthFields', <ReauthFields key="a" password="" onPassword={nothing} factor="" onFactor={nothing} mfa={false} />],
  ['ReauthInputs', <ReauthInputs key="b" idPrefix="x" password="" onPassword={nothing} factor="" onFactor={nothing} mfa />],
  ['ReauthInputs bare', <ReauthInputs key="c" bare idPrefix="x" password="" onPassword={nothing} factor="" onFactor={nothing} mfa />]
])('%s names whose password it asks, out of sight and out of the tab order', (_, node) => {
  const fields = inputs(node)
  const owner = fields[fields.findIndex(field => field.type === 'password') - 1]!
  expect(owner.getAttribute('autocomplete')).toBe('username')
  expect(owner.value).toBe('ayse@example.invalid')
  expect([owner.readOnly, owner.tabIndex, owner.getAttribute('aria-hidden'), owner.style.position]).toEqual([true, -1, 'true', 'absolute'])
})
