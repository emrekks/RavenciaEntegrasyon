

export type SettingsIconName = 'info' | 'sync' | 'bell' | 'write' | 'invoice' | 'key' | 'tool' | 'percent'
const settingsIconPaths: Record<SettingsIconName, string[]> = {
  info: ['M8 7.2v3.6', 'M8 5h.01'],
  sync: ['M13 6.5A5 5 0 0 0 4 4.5L3 6', 'M3 2.5V6h3.5', 'M3 9.5a5 5 0 0 0 9 2l1-1.5', 'M13 13.5V10H9.5'],
  bell: ['M4.5 11V7a3.5 3.5 0 0 1 7 0v4l1 1.5h-9z', 'M6.8 14a1.3 1.3 0 0 0 2.4 0'],
  write: ['M3 13h3l7-7-3-3-7 7z'],
  invoice: ['M4 2.5h6l2 2V13.5H4z', 'M6 7h4', 'M6 9.5h4'],
  key: ['m7.6 8.4 5.4-5.4', 'M11 5l1.5 1.5'],
  tool: ['M10.5 2.5a3 3 0 0 0-3.4 4l-4.6 4.6 2.4 2.4 4.6-4.6a3 3 0 0 0 4-3.4l-1.8 1.8-1.6-.4-.4-1.6z'],
  percent: ['M12.5 3.5l-9 9', 'M4.5 3.5h.01', 'M4.5 5.5a1 1 0 1 0 0-2 1 1 0 0 0 0 2', 'M11.5 12.5a1 1 0 1 0 0-2 1 1 0 0 0 0 2']
}
// Section icons in the same 1.6 line weight as the status shapes.
export function SettingsIcon({ name }: { name: SettingsIconName }) {
  return <svg className="cs-icon"
    viewBox="0 0 16 16"
    fill="none"
    stroke="currentColor"
    strokeWidth="1.6"
    strokeLinecap="round"
    strokeLinejoin="round"
    aria-hidden="true">
    {name === 'info' && <circle cx="8" cy="8" r="6.2" />}
    {name === 'key' && <circle cx="5.5" cy="10.5" r="3" />}
    {settingsIconPaths[name].map(path => <path key={path} d={path} />)}
  </svg>
}
