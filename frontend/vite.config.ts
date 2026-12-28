import { defineConfig, loadEnv } from 'vite'
import react from '@vitejs/plugin-react'
import tailwindcss from '@tailwindcss/vite'

export default defineConfig(({ command, mode }) => {
  const publicKeys = ['VITE_BACKEND_URL', 'VITE_STRIPE_PUBLISHABLE_KEY']
  // The mobile host provides the API origin. Card payments are desktop-only.
  const settings = mode === 'test' || mode === 'mobile' ? {} as Record<string, string> : loadEnv(mode, '.', publicKeys)
  if (settings.VITE_STRIPE_PUBLISHABLE_KEY &&
      !/^pk_(test|live)_[A-Za-z0-9_]+$/.test(settings.VITE_STRIPE_PUBLISHABLE_KEY)) {
    throw new Error('VITE_STRIPE_PUBLISHABLE_KEY must be a public Stripe key or empty.')
  }
  if (settings.VITE_BACKEND_URL &&
      !/^(?:https:\/\/[\da-z.-]+|http:\/\/(?:localhost|127\.0\.0\.1|\[::1\]))(?::\d{1,5})?\/?$/i.test(settings.VITE_BACKEND_URL)) {
    throw new Error('VITE_BACKEND_URL must be an HTTPS origin or a loopback development origin.')
  }
  const productionApi = /^https:\/\/api\.infinite-gpu\.scalerize\.fr\.?(?::\d+)?\/?$/i
  if (command === 'build' && productionApi.test(settings.VITE_BACKEND_URL ?? '') &&
      !settings.VITE_STRIPE_PUBLISHABLE_KEY?.startsWith('pk_live_')) {
    throw new Error('The production API requires a live VITE_STRIPE_PUBLISHABLE_KEY. Set it in the build environment or .env.production.local.')
  }
  return {
    // Older local setups may contain other VITE_* values. Only publish these two keys.
    envPrefix: [],
    define: Object.fromEntries(publicKeys.map(key => [
      `import.meta.env.${key}`, JSON.stringify(settings[key] ?? ''),
    ])),
    plugins: [
      tailwindcss(),
      react({
        babel: {
          plugins: [['babel-plugin-react-compiler']],
        },
      }),
    ],
  }
})
