/** Offline: actual compiled form and frame script, simulated API, Google and WebView ports. */
import assert from "node:assert/strict";
import { mkdir, readFile } from "node:fs/promises";
import { installBridge, launch } from "./desktopHarness.mjs";

const api = "https://api.infinite-gpu.scalerize.fr";
const web = "https://salmon-island-06e155e0f.2.azurestaticapps.net";
const phone = "https://appassets.androidplatform.net";
const output = process.env.IG_SCREENSHOTS || "../output/playwright/recaptcha-clean";
await mkdir(output, { recursive: true });
const code = await readFile(new URL("../../backend/InfiniteGPU.Backend/Features/Auth/Recaptcha/RecaptchaFrame.cs",
  import.meta.url), "utf8");
const bootstrap = (await readFile(new URL("../../mobile/InfiniteGPU.Mobile/Bridge/LocalClient.Script.cs",
  import.meta.url), "utf8")).split('"""')[1];
const site = crypto.randomUUID();
const nonce = "Zml4dHVyZQ==";
const html = code.split('$$"""')[1].split('"""')[0].replace("{{nonce}}", nonce)
  .replace("{{JsonSerializer.Serialize(origins)}}", JSON.stringify([web, phone]))
  .replace("{{JsonSerializer.Serialize(config.Hostname)}}", JSON.stringify(new URL(api).hostname))
  .replace("{{JsonSerializer.Serialize(config.SiteKey)}}", JSON.stringify(site));
const { browser, files } = await launch(api);

async function scenario(platform, enabled) {
  const mobile = platform === "android";
  const origin = mobile ? phone : web;
  const context = await browser.newContext({
    viewport: mobile ? { width: 390, height: 844 } : { width: 1440, height: 960 },
    isMobile: mobile, hasTouch: mobile, serviceWorkers: "block", reducedMotion: "reduce",
  });
  const errors = [], actions = [], proofs = [];
  let configs = 0, frames = 0, scripts = 0, mode = "ok";
  if (platform === "windows") await context.addInitScript(installBridge, { role: null });
  if (mobile) await context.addInitScript(() => {
    if (window !== window.top) return;
    window.InfiniteGpuHost = { postMessage(raw) {
      const message = JSON.parse(raw);
      if (message.type !== "method") return;
      const payload = message.name === "app:getVersion" ?
        { bridgeVersion: 1, version: "2.0.0.0", deviceKind: "phone", operatingSystem: "android", bridgeMethods: [] } : null;
      this.onmessage({ data: JSON.stringify({ type: "response", documentId: message.documentId,
        requestId: message.requestId, payload }) });
    } };
  });
  await context.routeWebSocket(/.*/, ws => { errors.push("unexpected socket"); return ws.close(); });
  await context.route("**/*", async route => {
    const req = route.request();
    const url = new URL(req.url());
    if (url.origin === origin) {
      if (/^\/assets\/[\w.-]+$/.test(url.pathname)) {
        const name = url.pathname.slice(1);
        const contentType = name.endsWith(".css") ? "text/css" : name.endsWith(".png") ? "image/png" : "text/javascript";
        return route.fulfill({ contentType, body: Buffer.from(await files(name)) });
      }
      if (!req.isNavigationRequest()) return route.fulfill({ status: 204 });
      let body = String(await files("index.html"));
      const headers = {};
      if (mobile) {
        const init = bootstrap.replace("__DOCUMENT_ID__", crypto.randomUUID())
          .replace("__API_ORIGIN__", JSON.stringify(api)).replace("__OFFLINE__", "false");
        body = body.replace("<head>", '<head><script nonce="' + nonce + '">' + init + "</script>");
        headers["Content-Security-Policy"] = "default-src 'none'; script-src 'self' 'nonce-" + nonce +
          "'; frame-src " + api + "/api/auth/recaptcha/frame; connect-src " + api +
          "; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self' data:";
      }
      return route.fulfill({ contentType: "text/html", body, headers });
    }
    const headers = {
      "Access-Control-Allow-Origin": origin, "Access-Control-Allow-Methods": "OPTIONS, GET, POST",
      "Access-Control-Allow-Headers": "content-type,x-infinitegpu-recaptcha",
    };
    if (url.origin === api) {
      if (req.method() === "OPTIONS") return route.fulfill({ status: 204, headers });
      if (req.headers().authorization || url.search) errors.push("sensitive request");
      switch (url.pathname) {
        case "/api/auth/recaptcha":
          configs++;
          return route.fulfill({ json: mode === "config" ? {} : { enabled }, headers });
        case "/api/auth/recaptcha/frame":
          if (!enabled || !configs || !req.isNavigationRequest()) errors.push("early frame");
          frames++;
          return route.fulfill({ contentType: "text/html", body: html, headers: {
            "Content-Security-Policy": "default-src 'none'; frame-ancestors " + origin + "; script-src 'nonce-" +
              nonce + "' https://www.google.com/recaptcha/; style-src 'unsafe-inline'",
          } });
        case "/api/auth/login":
        case "/api/auth/register": {
          const proof = req.headers()["x-infinitegpu-recaptcha"];
          const action = url.pathname.split("/").at(-1);
          if (enabled && (!proof?.startsWith(action + ".") || proofs.includes(proof)) ||
              !enabled && proof || req.headers().origin !== origin) errors.push("incorrect proof");
          proofs.push(proof);
          actions.push(action);
          return route.fulfill({ json: { error: "Test response " + actions.length }, headers, status: 400 });
        }
      }
    }
    if (url.origin === "https://www.google.com" && url.pathname === "/recaptcha/api.js") {
      if (url.searchParams.get("render") !== site || !enabled || !frames || req.headers().referer?.includes("/auth/login"))
        errors.push("unexpected script");
      scripts++;
      const current = page.locator("iframe");
      if (await current.evaluate((node, phone) => {
        const style = getComputedStyle(node);
        const box = node.getBoundingClientRect();
        return !node.inert || node.tabIndex !== -1 || node.getAttribute("aria-hidden") !== "true" ||
          (phone ? style.display !== "none" :
            box.width !== 1 || box.height !== 1 || style.opacity !== "0" || style.pointerEvents !== "none" ||
            document.elementsFromPoint(0, 0).includes(node));
      }, mobile))
        errors.push("the verification frame is interactive");
      if (scripts === 1 || scripts === 4) {
        const action = scripts === 1 ? "login" : "register";
        await page.screenshot({ fullPage: true, animations: "disabled",
          path: output + "/" + platform + "-" + action + "-checking.png" });
      }
      if (mode === "offline") return route.abort();
      // A slow first WebView2 challenge used to be discarded at 12 seconds.
      if (!mobile && scripts === 1) await new Promise(resolve => setTimeout(resolve, 12_500));
      return route.fulfill({ contentType: "text/javascript", body:
        'window.grecaptcha = { ready: fn => fn(), execute: async (_, { action }) => {' +
        'if (top === window || window.DesktopBridge || window.InfiniteGpuHost) throw Error();' +
        'return action + "." + crypto.randomUUID(); } };' });
    }
    errors.push("unexpected request");
    return route.abort();
  });
  const page = await context.newPage();
  page.setDefaultTimeout(9000);
  page.on("pageerror", e => errors.push(e.name));
  const open = async action => {
    const before = configs;
    await page.goto(origin + "/auth/" + action);
    await page.locator("form button[type=submit]").waitFor();
    assert.equal(configs, before);
    if (action === "register") assert(await page.locator('[name="subscribeToNewsletter"]').isChecked());
    assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  };
  for (const action of ["login", "register"]) {
    await open(action);
    assert.equal(scripts + frames, 0);
    await page.screenshot({ fullPage: true, animations: "disabled",
      path: output + "/" + platform + "-" + action + "-" + (enabled ? "on" : "off") + ".png" });
  }
  if (process.env.IG_CAPTURES_ONLY) { await context.close(); return; }
  for (const action of ["login", "register"]) {
    await open(action);
    const submit = page.locator("form button[type=submit]");
    const before = scripts;
    await page.locator("#email").fill("casey@example.test");
    await page.locator("#password").fill("Local-Fixture-8!");
    if (action === "register") {
      await page.locator("#userName").fill("Casey");
      await page.locator("#confirmPassword").fill("Local-Fixture-8!");
    }
    assert.equal(scripts, before);
    for (let i = 0; i < 2; i++) {
      const next = actions.length + 1;
      await submit.click();
      await page.getByText("Test response " + next).waitFor({ timeout: 20_000 });
      assert.equal(actions.at(-1), action);
      assert.equal(await page.locator("iframe").count(), 0);
    }
    if (enabled) {
      mode = "offline";
      await submit.click();
      await page.getByText(/security check is unavailable/).waitFor();
      assert.equal(await page.locator("iframe").count(), 0);
      mode = "ok";
    }
  }
  assert.equal(scripts, enabled ? 6 : 0);
  assert.equal(frames, scripts);
  assert.equal(actions.length, 4);
  mode = "config";
  await open("login");
  await page.locator("#email").fill("casey@example.test");
  await page.locator("#password").fill("Local-Fixture-8!");
  await page.locator("form button[type=submit]").click();
  await page.getByText(/security check is unavailable/).waitFor();
  assert.equal(actions.length, 4);
  assert.equal(frames, enabled ? 6 : 0);
  assert.deepEqual(errors, []);
  await context.close();
  console.log("PASS", platform, enabled ? "enabled" : "disabled", "fresh submissions and isolated frame");
}

async function browserRedirect() {
  const context = await browser.newContext({ serviceWorkers: "block" });
  const landing = "https://www.infinite-gpu.scalerize.fr/";
  const unexpected = [];
  await context.route("**/*", async route => {
    const url = new URL(route.request().url());
    if (url.href === landing)
      return route.fulfill({ contentType: "text/html", body: "<title>Local redirect check</title>" });
    if (url.origin !== web) {
      unexpected.push(url.hostname);
      return route.abort();
    }
    if (route.request().isNavigationRequest())
      return route.fulfill({ contentType: "text/html", body: await files("index.html") });
    if (!/^\/assets\/[\w.-]+$/.test(url.pathname)) return route.fulfill({ status: 204 });
    const name = url.pathname.slice(1);
    return route.fulfill({ contentType: name.endsWith(".css") ? "text/css" : "text/javascript",
      body: Buffer.from(await files(name)) });
  });
  for (const route of ["login", "register"]) {
    const page = await context.newPage();
    await page.goto(web + "/auth/" + route, { waitUntil: "commit" });
    await page.waitForURL(landing, { timeout: 9000 });
    assert.equal(await page.title(), "Local redirect check");
  }
  assert.deepEqual(unexpected, []);
  await context.close();
  console.log("PASS browser without bridge redirects both routes to landing with no third-party load");
}

try {
  for (const enabled of [false, true]) for (const platform of ["windows", "android"])
    await scenario(platform, enabled);
  if (!process.env.IG_CAPTURES_ONLY) await browserRedirect();
} finally { await browser.close(); }
