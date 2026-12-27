import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import './index.css'
import App from './App.tsx'
import { QueryProvider } from './shared/providers/QueryProvider.tsx'
import { ThemeProvider } from './shared/providers/ThemeProvider.tsx'

import { configureHost, type HostVersion } from './shared/host'
import { DesktopBridge } from './shared/services/DesktopBridge'
import { restoreSession } from './features/auth/stores/authStore'

const root = createRoot(document.getElementById('root')!)

async function start() {
  if (DesktopBridge.isAvailable()) {
    const version = await DesktopBridge.invoke<HostVersion>('app:getVersion').catch(error => {
      // Old WebView2 shells can lack the version command.
      if (window.chrome?.webview) return null;
      throw error;
    });
    configureHost(version);
    document.documentElement.dataset.deviceKind = version?.deviceKind ?? 'desktop';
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
