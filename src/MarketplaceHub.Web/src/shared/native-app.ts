// The one module that talks to the iOS shell app. The shell (a Capacitor web view showing this panel) puts window.Capacitor
// on the page before any script runs: isNativePlatform() and Plugins[name], one function per method of each plugin in
// that app build (Capacitor's JSExport.swift). In a browser the global does not exist and nothing here has an effect.
// The panel ships at once, plugins only with an app release: ask nativeHas(feature) before every nativeCall.

export type NativeFeature = 'saveFile' | 'print' | 'push' | 'biometric' | 'barcode' | 'savePassword'

type PluginMethod = (options?: Record<string, unknown>) => unknown
type NativeBridge = {
  isNativePlatform: () => boolean
  Plugins: Record<string, Record<string, PluginMethod | undefined> | undefined>
}

// The plugin methods each feature calls. By method, not by plugin: an older app build may hold the plugin without a method
// added to it later. An empty list: the web does not use the feature, so nativeHas is false.
const featureMethods: Record<NativeFeature, Readonly<Record<string, readonly string[]>>> = {
  saveFile: { Filesystem: ['writeFile', 'deleteFile', 'rmdir'], Share: ['share'] },
  print: { RavenciaShell: ['print', 'printHtml'] },
  push: {
    PushNotifications: ['checkPermissions', 'requestPermissions', 'register', 'unregister', 'addListener'],
    RavenciaShell: ['setBadge', 'takeLaunchPush', 'pushEnvironment']
  },
  biometric: { RavenciaShell: ['lockStatus', 'setLock'] },
  barcode: { CapacitorBarcodeScanner: ['scanBarcode'] },
  savePassword: { RavenciaShell: ['savePassword'] }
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

type AddListener = (event: string, listener: (event: unknown) => void) => { remove: () => unknown } | Promise<{ remove: () => unknown }>

/** Listens to a plugin's event; resolves with its remover, rejects with an Error when the plugin is missing. */
export async function nativeListen<T>(plugin: string, event: string, listener: (event: T) => void): Promise<() => void> {
  const addListener = shellBridge()?.Plugins[plugin]?.addListener as AddListener | undefined
  if (!addListener) throw new Error(`Native plugin events are not available: ${plugin}`)
  // The injected bridge gives the handle itself; @capacitor/core would give a promise of it.
  const handle = await addListener(event, data => listener(data as T))
  return () => { void handle.remove() }
}
