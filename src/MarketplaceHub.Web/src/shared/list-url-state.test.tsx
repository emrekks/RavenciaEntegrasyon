import { act, useState } from 'react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { MemoryRouter, useLocation, useNavigate, useSearchParams } from 'react-router'
import { byText, cleanup, click, key, render, typeLetters, waitFor } from '../test/render'
import { readUrlChoice, readUrlList, readUrlNumber, readUrlText, useChangeEffect, useListUrlSync, useUrlText, withListParams } from './list-url-state'

afterEach(cleanup)

describe('list address state', () => {
  it('reads values and falls back on anything it cannot use', () => {
    const params = new URLSearchParams('page=3&size=37&q=%20mont%20&platforms=TRENDYOL,,N11&sort=date_asc&bad=-2')
    expect(readUrlNumber(params, 'page', 1)).toBe(3)
    expect(readUrlNumber(params, 'size', 20, [20, 50])).toBe(20)
    expect(readUrlNumber(params, 'bad', 1)).toBe(1)
    expect(readUrlText(params, 'q')).toBe('mont')
    expect(readUrlText(params, 'missing', 'ALL')).toBe('ALL')
    expect(readUrlList(params, 'platforms')).toEqual(['TRENDYOL', 'N11'])
    expect(readUrlChoice(params, 'sort', ['DATE_DESC', 'DATE_ASC'] as const, 'DATE_DESC')).toBe('DATE_ASC')
  })

  it('writes values over the address, leaves defaults out and keeps other parameters', () => {
    const next = withListParams(new URLSearchParams('tab=auth&page=4'), { page: 1, size: 50, status: 'ALL', platforms: ['N11'], q: '' }, { page: 1, size: 20, status: 'ALL' })
    expect(next.toString()).toBe('tab=auth&size=50&platforms=N11')
  })

  describe('a text field kept in the address', () => {
    let go: (to: string | number) => void
    let late: Array<() => void>
    // `held` writes the address only when the test lets it, as a slow screen does.
    function Field({ held = false }: { held?: boolean }) {
      const [params, setParams] = useSearchParams()
      const navigate = useNavigate()
      go = to => { void navigate(to as string) }
      const text = useUrlText(params.get('ara') ?? '', next => {
        const write = () => setParams(next ? { ara: next } : {})
        if (held) late.push(write); else write()
      }, 20)
      return <><input value={text.value} onChange={event => text.change(event.target.value)} onKeyDown={event => { if (event.key === 'Enter') text.applyNow() }} />
        <button type="button" onClick={() => text.reset()}>Temizle</button><output>{useLocation().search}</output></>
    }
    const open = (url: string, held = false) => { late = []; const { host } = render(<MemoryRouter initialEntries={[url]}><Field held={held} /></MemoryRouter>); return host }
    const field = (host: HTMLElement) => host.querySelector('input')!
    const address = (host: HTMLElement) => decodeURIComponent(host.querySelector('output')!.textContent!)
    const type = (host: HTMLElement, text: string) => act(() => typeLetters(field(host), text))
    const pause = () => act(async () => { await new Promise(resolve => setTimeout(resolve, 40)) })

    it('keeps every letter and writes the whole text once typing pauses, or at once with applyNow', async () => {
      const host = open('/jobs')
      type(host, 'abcdef')
      expect(field(host).value).toBe('abcdef')
      expect(address(host)).toBe('')
      await pause()
      expect(address(host)).toBe('?ara=abcdef')
      type(host, 'g')
      key(field(host), 'Enter')
      expect(address(host)).toBe('?ara=abcdefg')
    })

    it('an older write that reaches the address late does not take back what was typed since', async () => {
      const host = open('/jobs', true)
      type(host, 'ab'); await pause()
      type(host, 'cd'); await pause()
      expect(late).toHaveLength(2)
      act(() => late[0]())
      expect(field(host).value).toBe('abcd')
      act(() => late[1]())
      expect(field(host).value).toBe('abcd')
      expect(address(host)).toBe('?ara=abcd')
    })

    it('takes a text that comes from outside: a link or Back, also one it wrote itself before', async () => {
      const host = open('/jobs?ara=ilk')
      expect(field(host).value).toBe('ilk')
      act(() => go('/jobs?ara=corr-1'))
      expect(field(host).value).toBe('corr-1')
      type(host, 'x'); await pause()
      expect(address(host)).toBe('?ara=corr-1x')
      act(() => go('/jobs'))
      expect(field(host).value).toBe('')
      act(() => go('/jobs?ara=corr-1x'))
      expect(field(host).value).toBe('corr-1x')
    })

    it('reset empties the field and drops a write still waiting', async () => {
      const host = open('/jobs')
      type(host, 'ab')
      click(byText(host, 'button', 'Temizle'))
      await pause()
      expect(field(host).value).toBe('')
      expect(address(host)).toBe('')
    })
  })

  it('keeps the applied state in the address and runs change effects only after a change', async () => {
    const reset = vi.fn()
    function List() {
      const [page, setPage] = useState(2)
      const [status, setStatus] = useState('ALL')
      useChangeEffect(status, reset)
      useListUrlSync({ page, status }, { page: 1, status: 'ALL' })
      return <><button type="button" onClick={() => setPage(5)}>Sayfa</button><button type="button" onClick={() => setStatus('NEW')}>Yeni</button><output>{useLocation().search}</output></>
    }
    const { host } = render(<MemoryRouter initialEntries={['/orders?tab=x']}><List /></MemoryRouter>)
    await waitFor(() => host.querySelector('output')?.textContent === '?tab=x&page=2')
    expect(reset).not.toHaveBeenCalled()
    click(byText(host, 'button', 'Sayfa'))
    await waitFor(() => host.querySelector('output')?.textContent === '?tab=x&page=5')
    click(byText(host, 'button', 'Yeni'))
    await waitFor(() => host.querySelector('output')?.textContent === '?tab=x&page=5&status=NEW')
    expect(reset).toHaveBeenCalledTimes(1)
  })
})
