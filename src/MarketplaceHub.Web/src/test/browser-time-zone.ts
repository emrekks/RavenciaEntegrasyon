// Makes the test's browser clock sit in another time zone, whatever the machine's own (the CI runners are UTC, a developer's
// laptop is Istanbul): `Intl.DateTimeFormat` and the `Date#toLocale*String` methods take that zone whenever the caller names
// none. A screen that must show Istanbul time gives its zone itself, so it reads the same under this clock; one that forgets
// shows the foreign time. Returns the restore function.
export function setBrowserTimeZone(timeZone: string) {
  const RealFormat = Intl.DateTimeFormat
  const patched = function (this: unknown, locales?: Intl.LocalesArgument, options?: Intl.DateTimeFormatOptions) {
    return new RealFormat(locales, { timeZone, ...options })
  } as unknown as typeof Intl.DateTimeFormat
  Object.defineProperty(patched, "prototype", { value: RealFormat.prototype })
  patched.supportedLocalesOf = RealFormat.supportedLocalesOf.bind(RealFormat)
  Intl.DateTimeFormat = patched
  const methods = ['toLocaleString', 'toLocaleDateString', 'toLocaleTimeString'] as const
  const originals = methods.map(name => Date.prototype[name])
  methods.forEach((name, index) => {
    Date.prototype[name] = function (this: Date, locales?: Intl.LocalesArgument, options?: Intl.DateTimeFormatOptions) {
      return originals[index].call(this, locales, { timeZone, ...options })
    } as typeof Date.prototype.toLocaleString
  })
  return () => {
    Intl.DateTimeFormat = RealFormat
    methods.forEach((name, index) => { Date.prototype[name] = originals[index] as typeof Date.prototype.toLocaleString })
  }
}
