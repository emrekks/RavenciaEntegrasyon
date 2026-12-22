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
  plugins: {
    // Light text on the dark shell.
    SystemBars: { style: 'DARK' },
  },
};

export default config;
