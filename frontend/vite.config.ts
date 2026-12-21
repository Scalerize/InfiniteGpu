import { defineConfig, loadEnv } from 'vite'
import react from '@vitejs/plugin-react'
import tailwindcss from '@tailwindcss/vite'

export default defineConfig(({ mode }) => {
  const publicKeys = ['VITE_BACKEND_URL', 'VITE_STRIPE_PUBLISHABLE_KEY']
  const settings = mode === 'test' ? {} as Record<string, string> : loadEnv(mode, '.', publicKeys)
  if (settings.VITE_STRIPE_PUBLISHABLE_KEY &&
      !/^pk_(test|live)_[A-Za-z0-9_]+$/.test(settings.VITE_STRIPE_PUBLISHABLE_KEY)) {
    throw new Error('VITE_STRIPE_PUBLISHABLE_KEY must be a public Stripe key or empty.')
  }
  if (settings.VITE_BACKEND_URL &&
      !/^(?:https:\/\/[\da-z.-]+|http:\/\/(?:localhost|127\.0\.0\.1|\[::1\]))(?::\d{1,5})?\/?$/i.test(settings.VITE_BACKEND_URL)) {
    throw new Error('VITE_BACKEND_URL must be an HTTPS origin or a loopback development origin.')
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
