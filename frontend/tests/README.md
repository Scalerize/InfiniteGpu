# Request and sharing checks

Use Node.js 22.12 or later and run these commands from `frontend`.

```sh
npm ci
npm run test:requests
npm run test:browser
npm run test:provider
# Capture all wizard routes and validate the offline gallery
npm run test:wizard
# Only Python delegation and graph imports, included in test:browser
node tests/localModule.browser.mjs
# Only the Windows update flows
node tests/requests.browser.mjs --updates
```

The browser suite uses Playwright Chromium, or Microsoft Edge on Windows if Chromium is missing. To use Playwright’s own browser, install it once with `npx playwright install chromium`.

The wizard suite writes an offline `index.html`, a scenario table (`couverture.tsv`) and a row per captured
view with its PNG path (`captures.tsv`) under `output/playwright/wizard/`.
It covers the five desktop steps, the four-step paths for editing or resuming, three destinations,
light and dark themes, and two window sizes. It reuses identical views across paths. PyTorch routes cover
JSON and NPY at Inputs, training data at Data, and fixed and per-call inputs for saved graphs. New requests
are disabled on mobile. Fixtures simulate devices, files, native file selection, and prices.
For a quick update, run `node tests/wizardGallery.mjs --preview` on existing manifests.

The unit suite covers upload descriptors, graph inputs and labels, UTF-8 dataset streaming, validation, progress ordering and final artifacts. The browser suite builds the application in memory. All HTTP and WebSocket traffic is intercepted. It simulates the Windows bridge, a requester, a provider, a task API, SignalR progress and signed storage URLs. Unexpected requests, browser errors and logging of the test credentials fail the run.

The workflows cover the model wizard, live text, adapter reuse, resumed training, retries, downloads, the task timeline, cancellation, queue observation and device consent. They also check keyboard focus, light and dark styling and responsive layouts between 320 and 1400 pixels. Set `IG_SCREENSHOTS` to an absolute directory to save the example views.

The provider suite checks the 24-hour total, local and remote hardware details, network statistics and task history. It exercises filters, keyboard input, pagination, missing devices and recovery at widths from 320 to 1440 pixels. It also checks that the shared empty states in the dashboard, provider tasks and API access stay still when motion is enabled. Set `IG_SCREENSHOTS` to an absolute directory for light, dark and narrow views.

The NumPy tests check ordered microbatches, SHA-256 failures, malformed headers, 64-bit integers, cancellation and memory limits. The browser test writes through a real file handle in Chromium’s private test storage. It checks that a damaged final microbatch leaves an existing result unchanged and that the Blob download contains the same bytes.

The update scenarios include older MSI links, automatic background downloads, cancellation, delayed bridge responses, busy workers, rollback and explicit restart. They use a simulated host and never start Windows Installer.

To replay the update scenarios against an existing build, set `IG_PREVIEW_DIR` to its absolute directory and `IG_PREVIEW_API_ORIGIN` to the HTTP or HTTPS API origin compiled into the bundle. The harness serves assets from that directory and intercepts the declared API and SignalR endpoints locally. Requests to other origins remain blocked.

The mocks make the suite independent of the cloud and installed user accounts. To verify actual execution, use the separate ONNX and training suites. Native consent and peer connectivity still require testing with the Windows application.
