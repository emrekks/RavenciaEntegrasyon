import { afterEach, describe, expect, it } from 'vitest'
import { fileNamePart, setWorkspaceName, workspaceFileName, workspaceName } from './workspace'

afterEach(() => setWorkspaceName(null))

describe('the workspace’s name on what leaves the panel', () => {
  it('starts a downloaded file’s name', () => {
    setWorkspaceName('Ravencia')
    expect(workspaceFileName('siparisler-2026-12-28.csv')).toBe('ravencia-siparisler-2026-12-28.csv')
    setWorkspaceName(' Işıl & Çağrı İç Giyim ')
    expect(workspaceName()).toBe('Işıl & Çağrı İç Giyim')
    expect(workspaceFileName('ciro.csv')).toBe('isil-cagri-ic-giyim-ciro.csv')
  })

  it('is never missing from it', () => {
    expect(workspaceFileName('ciro.csv')).toBe('panel-ciro.csv')
    expect(fileNamePart('???', 'magaza')).toBe('magaza')
  })
})
