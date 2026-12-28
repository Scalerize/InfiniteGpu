import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import './index.css'
import App from './App.tsx'
import { QueryProvider } from './shared/providers/QueryProvider.tsx'
import { ThemeProvider } from './shared/providers/ThemeProvider.tsx'

import { configureHost, host, type HostVersion } from './shared/host'
import { isVersion, newerThan } from './shared/desktopVersion'
import { DesktopBridge } from './shared/services/DesktopBridge'
import { restoreSession } from './features/auth/stores/authStore'

const root = createRoot(document.getElementById('root')!)

async function start() {
  if (DesktopBridge.isAvailable()) {
    const version = await DesktopBridge.invoke<HostVersion>('app:getVersion').catch(() => null);
    // Windows clients predating the mobile bridge identify themselves by version only.
    // Keep the desktop UI available so its existing updater can run after first render.
    const oldDesktop = window.DesktopBridge?.apiOrigin === undefined &&
      version?.bridgeVersion === undefined && version?.deviceKind === undefined && version?.operatingSystem === undefined &&
      (version === null || (isVersion(version.version) && newerThan(version.version, '2.0.0.0')));
    if (!oldDesktop) configureHost(version);
    document.documentElement.dataset.deviceKind = host.deviceKind;
    await restoreSession();
  }
  root.render(
    <StrictMode>
      <ThemeProvider>
        <QueryProvider>
          <App />
        </QueryProvider>
      </ThemeProvider>
    </StrictMode>,
  )
}

void start().catch(() => root.render(
  <main className="p-6 text-slate-900 dark:text-slate-100">
    <p role="alert">Couldn’t open InfiniteGPU. Check for an app update and try again.</p>
    <button className="mt-4 rounded-lg bg-indigo-600 px-4 py-3 text-white" onClick={() => location.reload()}>Retry</button>
  </main>
))
