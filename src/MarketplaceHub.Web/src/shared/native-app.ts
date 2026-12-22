// The one module that talks to the iOS shell app. The shell (a Capacitor web view showing this panel) puts window.Capacitor
// on the page before any script runs: isNativePlatform(), isPluginAvailable(name) and Plugins[name], one function per method
// of each plugin in that app build. In a browser the global does not exist and nothing here has an effect.
// The panel ships at once, plugins only with an app release: ask nativeHas(feature) before every nativeCall.

export type NativeFeature = 'saveFile' | 'print' | 'push' | 'biometric' | 'barcode'

type PluginMethod = (options?: Record<string, unknown>) => unknown
type NativeBridge = {
  isNativePlatform: () => boolean
  isPluginAvailable: (name: string) => boolean
  Plugins: Record<string, Record<string, PluginMethod | undefined> | undefined>
}

// The scanner plugin is not chosen: no plugin has an empty name, so the feature is never there.
const barcodePlugin = ''

const featurePlugins: Record<NativeFeature, readonly string[]> = {
  saveFile: ['Filesystem', 'Share'],
  print: ['RavenciaShell'],
  push: ['PushNotifications'],
  biometric: ['RavenciaShell'],
  barcode: [barcodePlugin]
}

/** The shell's bridge, or undefined in a browser. */
function shellBridge() {
  const bridge = (globalThis as { Capacitor?: NativeBridge }).Capacitor
  return bridge?.isNativePlatform() ? bridge : undefined
}

/** True only inside the iOS shell: window.Capacitor exists and reports a native platform. */
export function isNativeApp(): boolean {
  return shellBridge() !== undefined
}

/** True when the shell is present AND every plugin the feature needs is available in this app build. */
export function nativeHas(feature: NativeFeature): boolean {
  const bridge = shellBridge()
  return bridge !== undefined && featurePlugins[feature].every(name => bridge.isPluginAvailable(name))
}

/** Calls a plugin method through the injected bridge; rejects with an Error when the plugin or method is missing. */
export async function nativeCall<T = void>(plugin: string, method: string, options?: Record<string, unknown>): Promise<T> {
  // Looked up first: the bridge posts a call to an unknown method all the same, and it would never be answered.
  const call = shellBridge()?.Plugins[plugin]?.[method]
  if (!call) throw new Error(`Native plugin method is not available: ${plugin}.${method}`)
  return await call(options) as T
}
