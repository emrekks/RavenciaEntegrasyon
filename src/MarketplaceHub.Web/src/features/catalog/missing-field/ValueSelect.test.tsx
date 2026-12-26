import { afterEach, describe, expect, it } from 'vitest'
import { cleanup, click, render } from '../../../test/render'
import { ValueSelect } from './ValueSelect'

afterEach(cleanup)

describe('ValueSelect', () => {
  it('lists the chosen value first when the 200 rows it shows would leave it out', () => {
    const options = Array.from({ length: 300 }, (_, index) => ({ value: String(index), label: 'Marka ' + index }))
    const { host } = render(<ValueSelect label="Marka" value="250" options={options} onChange={() => undefined} />)
    click(host.querySelector<HTMLElement>('.pm-trigger')!)
    const rows = [...document.querySelectorAll('.mf-list [role="option"]')]
    expect(rows).toHaveLength(201)
    expect(rows[0].textContent).toBe('Marka 250')
    expect(rows[0].getAttribute('aria-selected')).toBe('true')
    expect(document.querySelector('.mf-list > p')!.textContent).toBe('99 değer daha var; daha fazla harf yazın.')
  })
})
