# InfiniteGPU desktop interface

The UI is a React 19 and TypeScript application bundled with Vite. WinUI 3 loads it into WebView2. The [desktop bridge](src/shared/services/DesktopBridge.ts) exposes a narrow set of native operations for authentication, device sharing, measurements, updates and local files.

## Start the UI

Run in this directory with Node.js 22.12 or newer. Start the API using the [local development steps](../README.md#develop-locally).

```powershell
npm ci
$env:VITE_BACKEND_URL = 'http://localhost:5116'
npm run dev -- --port 5173 --strictPort
```

Launch the x64 Debug desktop project for the complete UI. A normal browser can show password recovery and the Stripe Connect return page. Other application pages redirect to the public site when there is no native bridge. Use the browser fixtures below to inspect desktop flows without signing in.

Vite embeds just two public build settings. `VITE_BACKEND_URL` is an HTTPS origin or a loopback HTTP address. Builds targeting the InfiniteGPU production API require the matching live `VITE_STRIPE_PUBLISHABLE_KEY` in the build environment or the Git-ignored `.env.production.local`. For local payment development, use a test publishable key with a sandbox API. Never place server secrets in the frontend directory or browser code.

## Check a change

```powershell
npm run lint -- --max-warnings=0
npm run build
npm run test:requests
$env:IG_SCREENSHOTS = [IO.Path]::GetFullPath('../output/playwright')
npm run test:screens
npm run test:browser
npm run test:landing
npm run gallery
```

Open `../output/playwright/flows.html` to inspect light and dark states, device sharing, task submission, progress, errors and download paths. The suites use isolated browser contexts, synthetic account state and intercepted network requests. The [test notes](tests/README.md) cover browser installation and the test harness.

## Release surfaces

- `npm run build` writes the desktop web application to `dist/`. Set both public settings for the intended environment before building. Changing an API-side setting does not replace a compiled Stripe key.
- Include [staticwebapp.config.json](public/staticwebapp.config.json) at the deployment root. It routes direct visits to React, keeps assets separate and prevents caching the application shell. [stripe-connect.html](public/stripe-connect.html) is a standalone page.
- `npm run build:landing` writes `../landing/site.css` and its versioned copies. Publish them alongside the seven HTML files, the four scripts (`network.js`, `acquisition.js`, `playground.js`, `examples.js`), versioned copies of `acquisition.js`, logos, favicon, social preview, sitemap and robots file. The English [provider](../landing/providers.html) and [requester](../landing/requesters.html) pages share the home page download. See [attribution](../backend/acquisition.md) for deployment order and consent checks. The [developer guide](../landing/public-inference-api.html) includes text, streaming chat and ONNX examples.
- `requiredDesktopVersion` in [package.json](package.json) announces the current Windows release. Use [update-version.ps1](../update-version.ps1) at the repository root. Publish and verify the MSI and signed manifest before raising the version. Keep the compatibility download URL working for cached older frontends.
- Older hosts without native downloads show a direct link. The 1.1.1.0 host downloads the update and offers to open Windows Installer. Installed hosts with `backgroundUpdates` also report releases independently. The banner remains available during normal use and asks for a restart when the verified package is ready. Only the native client can approve the handoff.

Use the shared components for alerts, progress indicators and dialogs. Errors should be announced to assistive technology and include a useful recovery action. Keep device sharing behind native confirmation.
