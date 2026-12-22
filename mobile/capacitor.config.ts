import type { CapacitorConfig } from '@capacitor/cli';

// The panel address is fixed at build time: `cap sync` writes it into the app. Other hosts are left out of `allowNavigation` on
// purpose, so iOS opens them in the system browser.
const config: CapacitorConfig = {
  appId: 'com.ravencia.panel',
  appName: 'Ravencia',
  webDir: 'offline',
  backgroundColor: '#0b0d17',
  server: {
    url: process.env.RAVENCIA_PANEL_URL || 'https://panel.ravencia.com',
    errorPath: 'offline.html',
  },
  // PushTaps.swift is the notification delegate and passes on to Capacitor's.
  ios: { handleApplicationNotifications: false },
  plugins: {
    // Off, not only unused: native requests would pass by the panel's CSP and hand its HttpOnly cookies to scripts.
    CapacitorHttp: { disabled: true },
    CapacitorCookies: { disabled: true },
    // Light text on the launch screen; RavenciaViewController.swift follows the page from then on.
    SystemBars: { style: 'DARK' },
    PushNotifications: { presentationOptions: ['badge', 'sound', 'banner', 'list'] },
  },
};

export default config;
