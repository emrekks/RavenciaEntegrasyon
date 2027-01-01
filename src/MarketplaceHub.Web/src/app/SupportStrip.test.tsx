import { act } from 'react'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'

vi.mock('../shared/api', async importOriginal => ({ ...(await importOriginal<typeof import('../shared/api')>()), api: vi.fn() }))

import { api, ApiRequestError } from '../shared/api'
import { byText, cleanup, click, flush, render } from '../test/render'
import { SupportStrip, timeLeft } from './SupportStrip'

const start = Date.parse('2026-12-30T12:00:00Z')
const view = { tenantName: 'Örnek Butik', endsAt: '2026-12-30T12:47:00Z' }
beforeEach(() => { vi.useFakeTimers({ now: start }); vi.mocked(api).mockReset().mockResolvedValue({ support: view }) })
afterEach(() => { cleanup(); vi.useRealTimers() })
const strip = () => document.querySelector('.rv-support-strip')!
const pass = async (ms: number) => { await act(async () => { await vi.advanceTimersByTimeAsync(ms) }); await flush() }

it('names the firm, counts the minutes and then the seconds', async () => {
  const onLeave = vi.fn()
  render(<SupportStrip view={view} onLeave={onLeave} />)
  expect(strip().textContent).toBe('Örnek ButikYalnız Ayarlar DeğişirKalan 47 dkKendi Panelime Dön')
  await pass(46 * 60_000 + 20_000)
  expect(strip().textContent).toContain('Kalan 40 sn')
  expect(onLeave).not.toHaveBeenCalled()
  click(byText(strip(), 'button', 'Kendi Panelime Dön'))
  expect(onLeave).toHaveBeenCalledExactlyOnceWith()
  // A device whose clock is behind never shows more than the hour.
  expect(timeLeft('2026-12-30T14:00:00Z', start)).toBe('60 dk')
})

it('asks the server when the time is up, and leaves when it says so or does not answer', async () => {
  const onLeave = vi.fn()
  const { unmount } = render(<SupportStrip view={view} onLeave={onLeave} />)
  // The device's clock is ahead: the server still shows the firm.
  await pass(47 * 60_000 + 1_000)
  expect(onLeave).not.toHaveBeenCalled()
  vi.mocked(api).mockRejectedValue(new ApiRequestError('x', 401, 'SUPPORT_SESSION_ENDED'))
  await pass(11_000)
  expect(onLeave).toHaveBeenCalledWith()
  unmount()
  onLeave.mockClear()
  vi.setSystemTime(start)
  vi.mocked(api).mockRejectedValue(new TypeError('offline'))
  render(<SupportStrip view={view} onLeave={onLeave} />)
  await pass(40 * 60_000)
  expect(onLeave).not.toHaveBeenCalled()
  await pass(8 * 60_000)
  expect(onLeave).toHaveBeenCalled()
})

it('ends nothing when another tab has already returned', async () => {
  const onLeave = vi.fn()
  vi.mocked(api).mockResolvedValue({ support: null })
  render(<SupportStrip view={view} onLeave={onLeave} />)
  await pass(61_000)
  expect(onLeave).toHaveBeenCalledWith(true)
})

it('takes the press of a control that writes and says why', async () => {
  const pressed = vi.fn()
  const opened = vi.fn()
  const saved = vi.fn()
  const { host } = render(<><button type="button" data-write onClick={pressed}>Kaydet</button><button type="button" data-write="setting" onClick={saved}>Ayarı Kaydet</button><button type="button" onClick={opened}>Detay</button><SupportStrip view={view} onLeave={vi.fn()} /></>)
  const save = byText(host, 'button', 'Kaydet')
  act(() => { save.dispatchEvent(new Event('pointerover', { bubbles: true })) })
  expect(save.getAttribute('aria-disabled')).toBe('true')
  click(save)
  click(byText(host, 'button', 'Detay'))
  expect(pressed).not.toHaveBeenCalled()
  expect(opened).toHaveBeenCalledOnce()
  const setting = byText(host, 'button', 'Ayarı Kaydet')
  act(() => { setting.dispatchEvent(new Event('pointerover', { bubbles: true })) })
  click(setting)
  expect(saved).toHaveBeenCalledOnce()
  expect(setting.hasAttribute('aria-disabled')).toBe(false)
  expect(strip().querySelector('[role="alert"]')?.textContent).toBe('Mağazanın işini firma yapar; burada yalnız panel ayarlarını değiştirebilirsin.')
  await pass(6_000)
  expect(strip().querySelector('[role="alert"]')).toBeNull()
})
