// The one module that talks to the iOS shell app. The shell (a Capacitor web view showing this panel) puts window.Capacitor
// on the page before any script runs: isNativePlatform() and Plugins[name], one function per method of each plugin in
// that app build (Capacitor's JSExport.swift). In a browser the global does not exist and nothing here has an effect.
// The panel ships at once, plugins only with an app release: ask nativeHas(feature) before every nativeCall.

export type NativeFeature = 'saveFile' | 'print' | 'push' | 'biometric' | 'barcode'

type PluginMethod = (options?: Record<string, unknown>) => unknown
type NativeBridge = {
  isNativePlatform: () => boolean
  Plugins: Record<string, Record<string, PluginMethod | undefined> | undefined>
}

// The scanner plugin is not chosen.
const barcodePlugin = ''

// The plugin methods each feature calls. By method, not by plugin: an older app build may hold the plugin without a method
// added to it later. An empty list: the web does not use the feature, so nativeHas is false.
const featureMethods: Record<NativeFeature, Readonly<Record<string, readonly string[]>>> = {
  saveFile: { Filesystem: ['writeFile', 'deleteFile', 'rmdir'], Share: ['share'] },
  print: { RavenciaShell: ['print', 'printHtml'] },
  push: { PushNotifications: [] },
  biometric: { RavenciaShell: ['authenticate'] },
  barcode: { [barcodePlugin]: [] }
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

/** True when the shell is present AND every plugin method the feature needs exists in this app build. */
export function nativeHas(feature: NativeFeature): boolean {
  const bridge = shellBridge()
  return bridge !== undefined && Object.entries(featureMethods[feature]).every(([plugin, methods]) =>
    methods.length > 0 && methods.every(method => typeof bridge.Plugins[plugin]?.[method] === 'function'))
}

/** Calls a plugin method through the injected bridge; rejects with an Error when the plugin or method is missing. */
export async function nativeCall<T = void>(plugin: string, method: string, options?: Record<string, unknown>): Promise<T> {
  // Looked up first: the bridge posts a call to an unknown method all the same, and it would never be answered.
  const call = shellBridge()?.Plugins[plugin]?.[method]
  if (!call) throw new Error(`Native plugin method is not available: ${plugin}.${method}`)
  return await call(options) as T
}
