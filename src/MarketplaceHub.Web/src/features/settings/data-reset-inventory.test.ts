import { describe, expect, it } from 'vitest'
import { staticResetGroups } from './data-reset-inventory'

// node:fs without @types/node, as view-tabs-measure.test.tsx does.
const proc = globalThis as unknown as { process: { cwd(): string; getBuiltinModule(name: string): unknown } }
const fs = proc.process.getBuiltinModule('node:fs') as { readFileSync(path: string, encoding: 'utf8'): string }

// Ayarlar › Veri draws these categories at once (before the server answers) so no section appears late and pushes the
// page down; this keeps the copy equal to the server's PanelFactoryResetInventory.Groups.
describe('static reset inventory', () => {
  it('lists the same categories, in the same order, as the server', () => {
    const source = fs.readFileSync(`${proc.process.cwd()}/../../src/MarketplaceHub.Infrastructure/Persistence/PanelFactoryResetInventory.cs`, 'utf8')
    const sections: Record<string, string> = { SalesSection: 'Satış ve Faturalar', CatalogSection: 'Katalog', MarketplaceSection: 'Pazaryeri Kayıtları', SystemSection: 'Sistem Kayıtları' }
    const server = [...source.matchAll(/new\((\d+), "([A-Z_]+)", "((?:[^"\\]|\\.)*)", "((?:[^"\\]|\\.)*)", (\w+Section),/g)]
      .map(match => ({ key: match[2], label: match[3].replace(/\\"/g, '"'), description: match[4].replace(/\\"/g, '"'), section: sections[match[5]] }))
    expect(server.length).toBeGreaterThan(10)
    expect(staticResetGroups.map(group => ({ ...group }))).toEqual(server)
  })
})
