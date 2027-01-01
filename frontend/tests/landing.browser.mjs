import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { createServer } from "node:http";
import { existsSync } from "node:fs";
import { mkdir, readFile, readdir } from "node:fs/promises";
import path from "node:path";
import { chromium } from "playwright";

const directory = process.env.IG_SCREENSHOTS;
if (directory) await mkdir(directory, { recursive: true });
const origin = "https://local-landing.test";
const site = new URL("../../../InfiniteGPU.Site/landing/", import.meta.url);
const alternatives = (await readdir(new URL("alternatives/", site))).filter(file => file.endsWith(".html"));
const resources = new Map();
for (const [file, type] of Object.entries({
  "hardware/amd.html": "text/html",
  "blog/earn-money-with-your-pc.html": "text/html",
  ...Object.fromEntries(alternatives.map(name => ["alternatives/" + name, "text/html"])),
  "privacy-policy.html": "text/html", "terms-of-use.html": "text/html",
  "providers.html": "text/html", "requesters.html": "text/html",
  "android.js": "text/javascript", "network.js": "text/javascript", "acquisition-2.0.3.js": "text/javascript",
  "acquisition-1.2.11.js": "text/javascript",
  "index.html": "text/html", "404.html": "text/html", "public-inference-api.html": "text/html",
  "site.css": "text/css", "logo-blue.png": "image/png", "logo-blue.svg": "image/svg+xml",
  "site-1.2.6.css": "text/css", "footer.css": "text/css",
  "alternatives/choice.css": "text/css", "alternatives/choice.js": "text/javascript",
  "alternatives/compare.js": "text/javascript", "campaign/pages.css": "text/css",
  "campaign/pages.js": "text/javascript", "campaign/models.png": "image/png",
  "campaign/studio.png": "image/png", "campaign/wallet.png": "image/png",
  "blog/resource-sharing.png": "image/png", "blog/sharing-limits.png": "image/png",
  "favicon.ico": "image/x-icon", "infinitegpu.png": "image/png",
  "robots.txt": "text/plain", "sitemap.xml": "application/xml",
  "playground.js": "text/javascript", "examples.js": "text/javascript",
})) {
  const body = await readFile(new URL(file, site));
  resources.set("/" + file, { body, contentType: type });
}
resources.set("/", resources.get("/index.html"));
const publicOrigin = "https://www.infinite-gpu.scalerize.fr";
const newsletterUrl = "https://api.infinite-gpu.scalerize.fr/api/newsletter/subscribe";
const newsletterEmail = "user+updates@example.test";
for (const [file, resource] of resources) {
  if (/\.(html|js)$/.test(file))
    assert.doesNotMatch(resource.body.toString("utf8"), /\/webhook\//i, "Direct webhook in " + file);
}
const robots = resources.get("/robots.txt").body.toString("utf8");
assert.match(robots, /^User-agent: \*\r?\nAllow: \/\r?$/im);
assert.ok(robots.split(/\r?\n/).includes("Sitemap: " + publicOrigin + "/sitemap.xml"));
const version = JSON.parse(await readFile(new URL("../package.json", import.meta.url), "utf8")).requiredDesktopVersion;
const preview = resources.get("/infinitegpu.png").body;
assert.equal(preview.readUInt32BE(16), 1200);
assert.equal(preview.readUInt32BE(20), 630);
const failures = [];
const browser = await chromium.launch({
  channel: process.env.IG_BROWSER_CHANNEL ||
    (process.platform === "win32" && !existsSync(chromium.executablePath()) ? "msedge" : undefined),
  headless: true, args: ["--host-resolver-rules=MAP * ~NOTFOUND" +
    (process.argv.includes("--android-fixture") ? ", EXCLUDE 127.0.0.1" : ""), "--disable-background-networking"],
});
const cors = { "access-control-allow-origin": origin, "access-control-allow-methods": "POST,GET,PUT",
  "access-control-allow-headers": "content-type,authorization,idempotency-key,prefer,x-ms-blob-type",
  "access-control-expose-headers": "retry-after" };

async function run(suffix, width, height) {
  const context = await browser.newContext({
    viewport: { width, height }, serviceWorkers: "block", locale: "en-US", reducedMotion: "reduce",
  });
  const page = await context.newPage();
  const locations = await page.evaluate(xml => {
    const doc = new DOMParser().parseFromString(xml, "application/xml");
    if (doc.querySelector("parsererror") || doc.documentElement.namespaceURI !==
        "http://www.sitemaps.org/schemas/sitemap/0.9") return [];
    return [...doc.querySelectorAll("urlset > url > loc")].map(node => node.textContent);
  }, resources.get("/sitemap.xml").body.toString("utf8"));
  const expected = [...resources.keys()].filter(path => path === "/" ||
    (path.endsWith(".html") && !["/404.html", "/index.html"].includes(path)));
  assert.deepEqual([...locations].sort(), expected.map(path => publicOrigin + path).sort());
  for (const loc of locations) {
    const html = resources.get(new URL(loc).pathname).body.toString("utf8");
    assert.ok(html.includes('<link rel="canonical" href="' + loc + '">'));
    assert.doesNotMatch(html, /noindex/i);
  }
  if (process.argv.includes("--sitemap-only")) {
    console.log("OK sitemap", locations.length, "canonical URLs");
    await context.close();
    return;
  }
  const secret = "local-playwright-secret";
  const taskId = "70bbdefb-f71e-4936-b669-b521701ad92d";
  const templateId = "5820e39d-8891-4331-ac08-a82e4b947f2f";
  const uploadId = "f81e50d1-764f-4dcf-a2cf-1723e56c0673";
  const collectionId = "0ffa0cf9-00c4-48b4-9ed2-59285133b1c8";
  const output = "Madrid. <img src='/invalid' onerror='alert(1)'>";
  const requests = [];
  let mode = "ok", puts = 0, downloads = 0;
  page.on("console", event => {
    if (event.text().includes(secret)) failures.push("Credential logged to console");
    if (event.text().includes(newsletterEmail)) failures.push("Newsletter address logged to console");
  });
  async function mockApi(route, req, url) {
    if (req.method() === "OPTIONS") return route.fulfill({ status: 204, headers: cors });
    const headers = req.headers();
    if (headers.authorization !== "Bearer " + secret || headers.cookie || headers.referer)
      failures.push("Unexpected API credentials");
    const path = url.pathname;
    const body = req.postData() ? req.postDataJSON() : undefined;
    requests.push({ path, search: url.search, method: req.method(), body, id: headers["idempotency-key"], prefer: headers.prefer });
    const response = (json, status = 200) => route.fulfill({ json, status, headers: { ...cors, "retry-after": "5" } });
    if (mode === "offline") return route.abort();
    if (mode === "rejected") return response({ message: "Bad key " + secret }, 401);
    if (mode === "redirect") return route.fulfill({ status: 307, headers: { ...cors, location: "https://foreign.test/unsafe" } });
    if (path === "/v1/uploads" || path.endsWith("/inputs")) {
      const file = {
        uploadId, method: "PUT", maxBytes: 1024, field: "model", model: body.files?.[0]?.model,
        uploadUrl: "https://" + (mode === "badhost" ? "blob.core.windows.net.foreign.test" : "test.blob.core.windows.net") + "/test?sig=temporary",
      };
      return response(path === "/v1/uploads" ? {
        uploadGroup: collectionId, files: body.files.map((input, index) => ({
          ...file, ...input, uploadId: index ? taskId : uploadId,
        })),
      } : { ...file, version: 3 });
    }
    const fields = { inputs: [{ name: "text", kind: "text" }], outputs: [{ name: "audio", kind: "audio" }] };
    if (path === "/v1/models/inspect" && body.model === "Qwen/Qwen4-35B-A3B") return response({
      source: "pipeline", model: body.model, pipeline: "image-text-to-text",
      inputs: [{ name: "image", kind: "image", optional: true }, { name: "prompt", kind: "text", optional: true }],
      outputs: [{ name: "text", kind: "text" }],
    });
    if (path === "/v1/templates/" + templateId && mode === "labels") return response({
      id: templateId, version: 3, source: "pipeline",
      inputs: [{ name: "text", kind: "text" }, { name: "labels", kind: "json" }],
      outputs: [{ name: "result", kind: "json" }],
    });
    if (path === "/v1/templates/" + templateId && mode === "tensor-labels") return response({
      id: templateId, version: 3, source: "onnx",
      inputs: [{ name: "labels", kind: "json" }], outputs: [{ name: "y", kind: "json" }],
    });
    if (path === "/v1/templates/" + templateId && mode === "document") return response({
      id: templateId, version: 3, source: "pipeline",
      inputs: [{ name: "image", kind: "image", optional: true },
        { name: "question", kind: "text" }, { name: "word_boxes", kind: "json" }],
      outputs: [{ name: "result", kind: "json" }],
    });
    if (path === "/v1/templates/" + templateId) return response({ id: templateId, version: 3, ...fields });
    if (path === "/v1/models/inspect") return response({ model: body.model, pipeline: "text-to-audio", ...fields });
    if (path.endsWith("/quotes")) return response({
      quoteId: "test-quote", maximumUsd: mode === "expensive" ? "0.12" : "0.0002", rateVersion: "2026-12",
      expiresAtUtc: new Date(Date.now() + 120000).toISOString(),
    });
    if (path.endsWith("/runs")) return response({ taskId, status: "Pending", maximumUsd: "0.0002" }, 202);
    if (path.endsWith("/cancel")) return response({ taskId, status: "Failed", terminal: true });
    if (path.endsWith("/receipt")) return response({ taskId, chargedUsd: "0.00012", status: "Completed" });
    if (path === "/v1/runs/" + taskId && (mode === "batch" || mode === "unsafe-cursor")) {
      const offset = Number(url.searchParams.get("offset") ?? 0);
      const items = Array.from({ length: Math.min(32, 65 - offset) }, (_, index) => ({
        index: offset + index,
        outputs: { text: "Result " + (offset + index), ...(index ? {} : {
          sound: { url: "https://test.blob.core.windows.net/test?sig=temporary" },
        }) },
      }));
      const next = mode === "unsafe-cursor" ? "https://foreign.test/unsafe" : offset < 64 ? offset + 32 : null;
      return response({ taskId, chargedUsd: "0.00012", status: "Completed", terminal: true, items, next });
    }
    if (path.endsWith("/" + taskId)) return response({
      taskId, chargedUsd: "0.00012", status: "Completed", terminal: true, items: [{ index: 0, outputs: {
        text: output, sound: { url: "https://test.blob.core.windows.net/test?sig=temporary" },
        other: { url: "https://foreign.test/?sig=ignored" },
      } }],
    });
    if (path.endsWith("/completions")) {
      const id = (path.includes("/chat/") ? "chatcmpl-" : "cmpl-") + taskId.replaceAll("-", "");
      if (body.stream) return route.fulfill({
        contentType: "text/event-stream", headers: cors,
        body: ": keep-alive\n\n" + ["Pa", "ris"].map(content =>
          "data: " + JSON.stringify({ id, choices: [{ delta: { content } }] }) + "\n\n").join("") + "data: [DONE]\n\n",
      });
      return response({ id, choices: [{ text: output }] });
    }
    if (path === "/v1/models") return response({ data: [] });
    failures.push("Unhandled API request " + path);
    return route.abort();
  }
  let subscriptionCount = 0, subscriptionStatus = 204;
  let counters = "ok";
  const acquisition = [];
  let delayedDownload;
  let clarityLoads = 0;
  let payoutMode = "test";
  page.setDefaultTimeout(Number(process.env.IG_BROWSER_TIMEOUT_MS) || 5000);
  page.on("pageerror", error => failures.push(error.message));
  await page.addInitScript(() => {
    Object.defineProperty(navigator, "clipboard", { value: {
      async writeText(value) {
        if (window.denyClipboard) throw new Error("Permission denied");
        window.lastCopy = value;
      },
    } });
  });
  await context.route("**/*", async route => {
    const req = route.request();
    const url = new URL(req.url());
    if ([origin, publicOrigin].includes(url.origin) && resources.has(url.pathname))
      return route.fulfill(resources.get(url.pathname));
    if ([origin, publicOrigin].includes(url.origin) && url.pathname === "/releases/stable/InfiniteGPU.Desktop-" + version + "-x64.exe")
      return route.fulfill({ body: "Offline installer", contentType: "application/octet-stream" });
    if (url.origin === "https://www.clarity.ms" && url.pathname === "/tag/tofcolurjg") {
      clarityLoads++;
      return route.fulfill({ contentType: "text/javascript", body: "/* offline */" });
    }
    if (url.origin === "https://api.infinite-gpu.scalerize.fr" && url.pathname.startsWith("/api/acquisition/")) {
      const headers = { ...cors, "access-control-allow-origin": req.headers().origin };
      if (req.method() === "OPTIONS") return route.fulfill({ status: 204, headers });
      if (req.method() !== "POST" || req.headers().authorization || req.headers().cookie || req.headers().referer || url.search)
        failures.push("Unexpected acquisition data or credentials");
      const event = url.pathname.split("/").pop();
      const body = req.postDataJSON();
      // Simulate the home page reaching the API before the prior landing page's visit.
      if (event === "download" && delayedDownload === null) {
        delayedDownload = body.code;
        return route.fulfill({ status: 404, headers });
      }
      acquisition.push({ event, body });
      return route.fulfill({ status: 204, headers });
    }
    if (url.origin === "https://api.infinite-gpu.scalerize.fr" && url.pathname.startsWith("/v1/"))
      return mockApi(route, req, url);
    if (url.origin === "https://test.blob.core.windows.net") {
      if (req.method() === "OPTIONS") return route.fulfill({ status: 204, headers: cors });
      if (req.method() === "GET") {
        if (req.headers().authorization || req.headers().cookie || req.headers().referer || !url.searchParams.has("sig"))
          failures.push("Unexpected credentials or missing signature on a download");
        downloads++;
        return route.fulfill({ status: 200, contentType: "text/plain", body: "Offline result" });
      }
      if (req.method() !== "PUT" || req.headers().authorization || req.headers().cookie ||
          req.headers()["x-ms-blob-type"] !== "BlockBlob" || req.postData() !== "file content")
        failures.push("File upload contents or credentials incorrect");
      puts++;
      return route.fulfill({ status: 201, headers: cors });
    }
    if (url.origin === "https://api.infinite-gpu.scalerize.fr" && url.pathname === "/api/tasks/network-stats") {
      if (req.method() !== "GET" || req.headers().authorization || req.headers().cookie)
        failures.push("Expected anonymous GET for public statistics");
      if (counters === "offline") return route.abort();
      return route.fulfill({ json: {
        measuredAtUtc: "2026-12-01T10:00:00Z", connectedNodes: counters === "ok" ? 7 : counters === "zero" ? 0 : -1,
        completionCountLastHour: 4, totalProvidedTasks: 1264,
      }, headers: cors });
    }
    if (url.origin === "https://api.infinite-gpu.scalerize.fr" && url.pathname === "/api/pricing") {
      if (req.method() !== "GET" || req.headers().authorization || req.headers().cookie)
        failures.push("Expected anonymous GET for public rates");
      if (counters === "offline") return route.abort();
      return route.fulfill({ json: {
        version: "2026-12", inputPerMillion: counters === "ok" ? "0.04275" : "0",
        outputPerMillion: "0.25425", cpuPerThousand: "0.08375", gpuPerThousand: "0.175", payoutMode,
      }, headers: { ...cors, "access-control-allow-origin": req.headers().origin } });
    }
    if (url.href === newsletterUrl) {
      if (req.method() === "OPTIONS") return route.fulfill({ status: 204, headers: cors });
      const headers = await req.allHeaders();
      if (req.method() !== "POST" || headers["content-type"] !== "application/json" ||
          req.postData() !== JSON.stringify({ email: newsletterEmail }) ||
          headers.authorization || headers["x-api-key"] || headers.cookie || headers.referer)
        failures.push("Unexpected newsletter data or credentials");
      subscriptionCount++;
      if (subscriptionStatus === "offline") return route.abort();
      if (subscriptionStatus === 307)
        return route.fulfill({ status: 307, headers: { ...cors, location: "https://foreign.test/unsafe" } });
      if (subscriptionStatus === 204) return route.fulfill({ status: 204, headers: cors });
      return route.fulfill({ status: subscriptionStatus, headers: cors, body: "Already listed " + newsletterEmail });
    }
    failures.push("Unexpected origin or asset " + url.origin + url.pathname);
    return route.abort();
  });

  async function checkPage() {
    await page.evaluate(() => document.fonts.ready);
    const errors = await page.evaluate(() => {
      const bad = [];
      const names = new Set();
      for (const element of document.querySelectorAll("[id]")) {
        if (names.has(element.id)) bad.push("Repeated anchor " + element.id);
        names.add(element.id);
      }
      for (const anchor of document.links) {
        const url = new URL(anchor.href);
        if (url.pathname === location.pathname && url.hash && !names.has(url.hash.slice(1)))
          bad.push("Missing anchor " + url.hash);
      }
      if (document.documentElement.scrollWidth > innerWidth + 1)
        bad.push("Page width " + document.documentElement.scrollWidth);
      for (const item of document.querySelectorAll("h1,h2,h3,p,a,button,input,section,pre,table")) {
        const rect = item.getBoundingClientRect();
        if (rect.width > 0 && (rect.left < -1 || rect.right > innerWidth + 1) &&
          !item.closest(".overflow-x-auto")) bad.push(item.tagName + " " + item.textContent.trim().slice(0, 40));
      }
      if (!Array.from(document.images).every(image => image.complete && image.naturalWidth > 0))
        bad.push("Broken image");
      const brand = document.querySelector('a[href="/"] img[src="/logo-blue.svg"]');
      if (!brand?.complete || !brand.naturalWidth || !brand.naturalHeight || !brand.width || !brand.height)
        bad.push("Missing or unloaded InfiniteGPU home logo");
      if (location.pathname !== "/404.html") {
        const canonical = "https://www.infinite-gpu.scalerize.fr" + location.pathname;
        const graph = JSON.parse(document.querySelector('script[type="application/ld+json"]').textContent);
        const node = type => graph["@graph"].find(item => item["@type"] === type);
        if (graph["@context"] !== "https://schema.org" || node("WebPage").url !== canonical ||
            node("WebPage").isPartOf["@id"] !== node("WebSite")["@id"] ||
            node("WebAPI").provider["@id"] !== node("Organization")["@id"] ||
            node("WebPage").description !== document.querySelector('meta[name=description]').content ||
            node("WebPage").mainEntity["@id"] !== document.querySelector(
              '[itemtype$="/APIReference"], [itemtype$="/SoftwareApplication"]').getAttribute("itemid") ||
            document.querySelector('link[rel=canonical]').href !== canonical ||
            document.querySelector('meta[property="og:url"]').content !== canonical)
          bad.push("Inconsistent structured data");
        for (const selector of ['meta[property="og:image"]', 'meta[name="twitter:image"]'])
          if (document.querySelector(selector)?.content !== "https://www.infinite-gpu.scalerize.fr/infinitegpu.png")
            bad.push("Missing social image");
      }
      return bad;
    });
    failures.push(...errors.map(reason => width + " " + new URL(page.url()).pathname + " " + reason));
  }

  async function capture(name, selector) {
    if (!directory) return;
    if (selector) await page.locator(selector).evaluate(node => {
      window.scrollTo({ top: node.getBoundingClientRect().top + scrollY - 30, behavior: "instant" });
    });
    await page.mouse.move(0, 0);
    await page.screenshot({ path: path.join(directory, name + suffix + ".png"), animations: "disabled" });
  }


  async function checkNewsletter() {
    // Inert markup is the page a visitor gets before the submit handler is installed.
    const fallback = await page.evaluate(html => {
      const doc = new DOMParser().parseFromString(html, "text/html");
      const form = doc.getElementById("subscribeForm");
      const input = doc.getElementById("emailInput");
      return [form.method, input.disabled, form.querySelector("button").disabled,
        input.name, input.maxLength, form.querySelector("noscript").textContent.trim()];
    }, resources.get("/").body.toString("utf8"));
    assert.deepEqual(fallback, ["post", true, true, "", 254,
      "Enable JavaScript to sign up for InfiniteGPU updates."]);

    const form = page.locator("#subscribeForm");
    const input = form.locator("#emailInput");
    const submit = form.getByRole("button", { name: "Subscribe", exact: true });
    const error = form.getByRole("alert");
    const success = form.getByRole("status");
    const key = page.locator("#w-key");
    await key.fill(secret);
    await context.addCookies([{ name: "test-session", value: "private", url: newsletterUrl,
      secure: true, sameSite: "None" }]);
    await input.fill("invalid");
    await submit.click();
    assert.equal(await input.evaluate(el => el.validity.typeMismatch), true);
    await input.evaluate(el => {
      el.value = "a".repeat(242) + "@example.test";
      el.form.dispatchEvent(new Event("submit", { cancelable: true }));
    });
    assert.equal(await input.getAttribute("aria-invalid"), "true");
    assert.equal(subscriptionCount, 0);

    const errors = [
      [400, /Check your email address/],
      [429, /Too many attempts/],
      [503, /temporarily unavailable/],
      [307, /try again later/],
      ["offline", /try again later/],
    ];
    for (const [status, message] of errors) {
      subscriptionStatus = status;
      await input.fill("");
      await input.fill(newsletterEmail);
      assert.equal(await error.isVisible(), false);
      assert.equal(await input.getAttribute("aria-invalid"), null);
      await submit.click();
      await error.waitFor();
      assert.match(await error.innerText(), message);
      assert.doesNotMatch(await error.innerText(), /already listed|@/i);
      assert.equal(await input.getAttribute("aria-invalid"), status === 400 ? "true" : null);
      assert.equal(await input.inputValue(), newsletterEmail);
      assert.equal(await input.isEditable(), true);
      assert.equal(await submit.isEnabled(), true);
      assert.equal(await success.isVisible(), false);
      if (status === 503) {
        assert.equal(await error.locator("svg[aria-hidden=true]").count(), 1);
        assert.equal(await error.evaluate(e => getComputedStyle(e).borderTopWidth), "1px");
        await capture("landing-contact", "#contact");
      }
    }

    subscriptionStatus = 204;
    const pending = await form.evaluate(el => {
      el.requestSubmit();
      el.requestSubmit();
      return [el.querySelector("button").disabled, el.querySelector("input").readOnly, el.getAttribute("aria-busy")];
    });
    assert.deepEqual(pending, [true, true, "true"]);
    await success.waitFor();
    assert.equal((await success.textContent()).trim(), "Thanks for signing up for InfiniteGPU updates.");
    assert.equal(await input.inputValue(), "");
    assert.equal(await error.isVisible(), false);
    assert.equal(await form.getAttribute("aria-busy"), null);
    assert.equal(subscriptionCount, errors.length + 1);
    await input.fill(newsletterEmail);
    assert.equal(await success.isVisible(), false);
    await input.press("Enter");
    await success.waitFor();
    assert.equal((await success.textContent()).trim(), "Thanks for signing up for InfiniteGPU updates.");
    assert.equal(subscriptionCount, errors.length + 2);
    assert.equal(await key.inputValue(), secret);
    await key.fill("");
    await context.clearCookies();
  }

  async function checkPlayground() {
    const operation = page.locator("#w-op");
    const run = page.locator("#w-run");
    const sample = page.locator("#w-src");
    const answer = page.locator("#w-answer");
    const secretField = page.locator("#w-key");
    const choose = name => operation.selectOption(name);
    const submit = async () => {
      await run.click();
      await page.waitForFunction(() => !document.getElementById("w-definition").disabled);
    };
    const clickTab = language => page.locator('[data-lang="' + language + '"]').click();
    const previous = page.getByRole("button", { name: "Previous page", exact: true });
    const next = page.getByRole("button", { name: "Next page", exact: true });
    const pages = page.locator("#w-pages");
    const inputs = page.locator("#w-inputs");
    const rows = Array.from({ length: 65 }, (_, i) => ({ prompt: "Row " + i }));
    async function follow(button) {
      await button.click();
      await page.waitForFunction(() => !document.getElementById("w-definition").disabled);
    }
    async function expectPage(offset) {
      const result = JSON.parse(await answer.textContent());
      const indexes = Array.from({ length: Math.min(32, 65 - offset) }, (_, index) => offset + index);
      assert.deepEqual(result.items.map(item => item.index), indexes);
      assert.equal(await previous.isDisabled(), offset === 0);
      assert.equal(await next.isDisabled(), offset === 64);
      assert.equal(await page.locator("#w-position").textContent(),
        offset === 64 ? "Item 65" : "Items " + (offset + 1) + "–" + (offset + 32));
      assert.equal(await answer.evaluate(element => element.scrollTop), 0);
      await checkPage();
    }
    async function checkBatches() {
      for (const name of ["onnx", "hub", "template"]) {
        await choose(name);
        assert.equal(await pages.isVisible(), false);
        if (name === "template") {
          await page.locator("#w-template").fill(templateId);
          await page.locator("#w-version").fill("3");
        }
        if (name === "onnx") await page.locator("#w-modelId").fill(uploadId);
        const items = name === "onnx" ? [{ x: [[1, 2]] }, { x: [[3, 4]] }] : rows;
        const before = requests.length;
        for (const invalid of ["[]", "[null]", '[{"x":1},[]]', "1"]) {
          await inputs.fill(invalid);
          assert.equal(await run.isDisabled(), true);
          assert.match(await page.locator("#w-warning").textContent(), /array of objects/);
        }
        const limit = name === "hub" ? 128 : 1024;
        if (name !== "template") {
          await inputs.fill(JSON.stringify(Array(limit + 1).fill({ x: 1 })));
          assert.equal(await run.isDisabled(), true);
          assert.match(await page.locator("#w-warning").textContent(), /items per/);
        }
        await inputs.fill(JSON.stringify(items));
        assert.equal(await run.textContent(), "Get quote");
        for (const language of ["py", "cs", "curl"]) {
          await clickTab(language);
          const code = await sample.textContent();
          assert.match(code, /"items": \[/);
          if (name === "template") assert.doesNotMatch(code, /"maxItems"/);
          else assert.ok(code.includes('"maxItems": ' + items.length));
          assert.equal(code.includes(secret), false);
        }
        assert.equal(requests.length, before);
        await submit();
        const quote = requests.at(-1);
        const path = name === "template" ? "/v1/templates/" + templateId : "/v1";
        assert.equal(quote.path, path + "/quotes");
        const payload = name === "template" ? quote.body : quote.body.run;
        assert.deepEqual(payload.items, items);
        assert.equal("inputs" in payload, false);
        assert.equal(quote.id, undefined);
        if (name === "template") assert.equal(payload.version, 3);
        else assert.equal(quote.body.definition.maxItems, items.length);
        assert.ok((await answer.textContent()).includes("All " + items.length + " items"));
        await submit();
        const accepted = requests.at(-1);
        assert.equal(accepted.path, path + "/runs");
        assert.ok(accepted.id);
        const quoted = { ...payload, quoteId: "test-quote" };
        assert.deepEqual(accepted.body, name === "template" ? quoted : { ...quote.body, run: quoted });
        await page.locator("#w-watch").click();
      }

      mode = "batch";
      const initial = requests.length;
      await follow(page.locator("#w-watch"));
      await expectPage(0);
      mode = "offline";
      await follow(next);
      assert.match(await page.locator("#w-warning").textContent(), /could not reach/i);
      await expectPage(0);
      mode = "batch";
      await answer.evaluate(element => { element.scrollTop = element.scrollHeight; });
      await next.press("Enter");
      await page.locator("#w-position", { hasText: "Items 33–64" }).waitFor();
      await expectPage(32);
      assert.equal(await page.evaluate(() => document.activeElement.id), "w-next");
      assert.match(await page.locator("#w-downloads a").textContent(), /item 33/);
      await capture("landing-results", "#w-reply");
      const popup = context.waitForEvent("page");
      await page.locator("#w-downloads a").click();
      const downloadPage = await popup;
      await downloadPage.waitForLoadState();
      await downloadPage.close();
      assert.equal(downloads, 1);
      await follow(page.locator("#w-receipt"));
      assert.equal(await pages.isVisible(), false);
      await follow(page.getByRole("button", { name: "Back to results" }));
      await expectPage(32);
      await follow(next);
      await expectPage(64);
      assert.equal(await page.evaluate(() => document.activeElement.id), "w-prev");
      await follow(previous);
      await expectPage(32);
      await follow(previous);
      await expectPage(0);
      const reads = requests.slice(initial);
      assert.equal(reads.every(r => r.method === "GET" && !r.id && !r.body), true);
      assert.deepEqual(reads.map(r => r.path + r.search),
        ["", "?offset=32", "?offset=32", "/receipt", "?offset=32", "?offset=64", "?offset=32", ""]
          .map(suffix => "/v1/runs/" + taskId + suffix));

      await choose("result");
      await page.locator("#w-runId").fill(taskId);
      await page.locator("#w-offset").fill("-1");
      assert.equal(await run.isDisabled(), true);
      await page.locator("#w-offset").fill("32");
      await submit();
      await expectPage(32);
      await follow(next);
      for (const language of ["py", "cs", "curl"]) {
        await clickTab(language);
        assert.ok((await sample.textContent()).includes("/v1/runs/" + taskId + "?offset=64"));
      }
      mode = "unsafe-cursor";
      await page.locator("#w-offset").fill("0");
      await submit();
      assert.equal(await pages.isVisible(), false);
      assert.match(await page.locator("#w-warning").textContent(), /invalid result offset/);
      await page.locator("#w-runId").fill("cmpl-" + taskId.replaceAll("-", ""));
      assert.equal(await page.locator("#w-offset").isVisible(), false);
      mode = "ok";

      // Reusing a signed input binds the file to each row and preserves the other named inputs.
      for (const upload of ["templateFile", "upload"]) {
        await choose(upload);
        if (upload === "templateFile") await page.locator("#w-template").fill(templateId);
        else await page.locator("#w-role").selectOption("Model input");
        await page.locator("#w-file").setInputFiles(file("example.png"));
        await submit();
        await page.getByRole("button", { name: "Use for every item" }).click();
        assert.deepEqual(JSON.parse(await inputs.inputValue()), rows.map(row => ({ ...row, image: { uploadId } })));
        assert.equal(await run.textContent(), "Get quote");
      }
    }
    assert.equal(await page.locator("[data-lang][aria-pressed=true]").getAttribute("data-lang"), "curl");
    assert.equal(await secretField.getAttribute("type"), "password");
    await submit();
    assert.equal(requests.length, 0);
    assert.match(await page.locator("#w-status").textContent(), /Simulated/);
    await capture("landing-demo", width < 701 ? "#w-reply" : "#api");
    await secretField.fill(secret);
    const userText = "It's $HOME. <script>example()</script> $(echo 12) true";
    await page.locator("#w-prompt").fill(userText);
    await page.locator("#w-cap").fill("0.005");
    for (const language of ["py", "cs", "curl"]) {
      await clickTab(language);
      const content = await sample.textContent();
      assert.match(content, /INFINITEGPU_API_KEY/);
      assert.match(content, /max_cost_usd["']: 0\.005/);
      assert.equal(content.includes(secret), false);
      assert.equal(await sample.locator("script").count(), 0);
      assert.equal(await run.isVisible(), language === "curl");
      await page.locator("#w-copy").click();
      assert.equal(await page.evaluate(() => window.lastCopy), content);
      await checkPage();
    }
    assert.ok((await sample.textContent()).includes("'\"'\"'"));
    assert.match(await run.textContent(), /max \$0\.005/);
    assert.equal(requests.length, 0);
    mode = "offline";
    await submit();
    assert.match(await page.locator("#w-warning").textContent(), /same idempotency key/);
    assert.match(await run.textContent(), /^Retry/);
    const failed = requests.at(-1);
    assert.match(failed.id, /^[a-f0-9-]{36}$/);
    assert.equal(failed.path, "/v1/completions");
    assert.equal(failed.prefer, "respond-async");
    assert.equal(failed.body.prompt, userText);
    assert.equal(failed.body.max_cost_usd, .005);
    assert.ok((await sample.textContent()).includes(failed.id));
    mode = "ok";
    await submit();
    assert.deepEqual(requests.at(-2), failed);
    assert.equal(requests.at(-1).path, "/v1/runs/" + taskId + "/receipt");
    assert.ok((await answer.textContent()).includes(output));
    assert.equal(await answer.locator("img").count(), 0);
    assert.match(await page.locator("#w-charge").textContent(), /\$0\.00012 charged/);
    assert.equal(await run.textContent(), "Prepare another run");
    const requestCount = requests.length;
    await submit();
    assert.equal(requests.length, requestCount);
    assert.ok(!(await sample.textContent()).includes(failed.id));
    await checkPage();
    await choose("stream");
    await submit();
    assert.match(await answer.textContent(), /Paris/);
    assert.ok(requests.at(-2).body.stream_options.include_usage);
    assert.equal(requests.at(-2).prefer, undefined);
    await choose("template");
    await page.locator("#w-template").fill("https://foreign.test/path");
    assert.equal(await run.isDisabled(), true);
    await page.locator("#w-template").fill(templateId);
    mode = "expensive";
    await submit();
    assert.equal(requests.at(-1).path, "/v1/templates/" + templateId + "/quotes");
    assert.equal(await run.isDisabled(), true);
    assert.match(await page.locator("#w-warning").textContent(), /above your limit/);
    mode = "ok";
    await page.locator("#w-cap").fill("0.01");
    await submit();
    assert.match(await run.textContent(), /max \$0\.0002/);
    await page.locator("#w-inputs").fill('{"x":[1,2]}');
    assert.equal(await run.textContent(), "Get quote");
    await submit();
    await submit();
    assert.equal(requests.at(-1).path, "/v1/templates/" + templateId + "/runs");
    assert.deepEqual(requests.at(-1).body, { inputs: { x: [1,2] }, max_cost_usd: 0.01, quoteId: "test-quote" });
    await page.locator("#w-watch").click();
    assert.equal(await page.locator("#w-watch").textContent(), "Resume watching");
    assert.equal(requests.at(-1).method, "POST");
    await page.locator("#w-watch").click();
    await page.locator("#w-status", { hasText: "Completed" }).waitFor();
    assert.equal(requests.at(-1).path, "/v1/runs/" + taskId);
    assert.equal(await page.locator("#w-downloads a").count(), 1);
    assert.match(await page.locator("#w-downloads a").textContent(), /Download sound/);
    await choose("inspect");
    await page.locator("#w-repository").fill("Example/voice");
    await submit();
    await page.locator("#w-use").click();
    assert.equal(await operation.inputValue(), "hub");
    assert.equal(await page.locator("#w-repository").inputValue(), "Example/voice");
    await submit();
    assert.equal(requests.at(-1).path, "/v1/quotes");
    await submit();
    const direct = requests.at(-1);
    assert.equal(direct.path, "/v1/runs");
    assert.equal(direct.body.definition.source, "huggingface");
    assert.equal(direct.body.definition.pipeline, "text-to-audio");
    assert.equal(direct.body.run.quoteId, "test-quote");
    await page.locator("#w-cancel").click();
    await page.locator("#w-status", { hasText: "Run cancelled" }).waitFor();
    assert.equal(requests.at(-1).path, "/v1/runs/" + taskId + "/cancel");
    await choose("inspect");
    await page.locator("#w-repository").fill("Qwen/Qwen4-35B-A3B");
    await submit();
    await page.locator("#w-use").click();
    await submit();
    assert.equal(requests.at(-1).path, "/v1/quotes");
    assert.equal(requests.at(-1).body.definition.pipeline, "image-text-to-text");
    assert.deepEqual(requests.at(-1).body.run.inputs, { prompt: "Example text" });
    for (mode of ["labels", "tensor-labels", "document"]) {
      await choose("signature");
      await page.locator("#w-template").fill(templateId);
      await submit();
      await page.locator("#w-use").click();
      await submit();
      assert.equal(requests.at(-1).path, "/v1/templates/" + templateId + "/quotes");
      const expected = {
        "labels": { text: "Example text", labels: ["science", "sports"] },
        "tensor-labels": { labels: [1] },
        "document": { question: "What is the total?", word_boxes: [["Total", [25, 30, 150, 70]], ["$12", [160, 30, 210, 70]]] },
      };
      assert.deepEqual(requests.at(-1).body.inputs, expected[mode]);
    }
    mode = "ok";
    await choose("upload");
    await page.locator("#w-file").setInputFiles({
      name: "model.onnx", mimeType: "application/octet-stream", buffer: Buffer.from("file content"),
    });
    mode = "badhost";
    await submit();
    assert.equal(puts, 0);
    assert.match(await page.locator("#w-warning").textContent(), /storage destination/);
    mode = "ok";
    await submit();
    assert.equal(puts, 1);
    assert.doesNotMatch(await answer.textContent(), /sig=|uploadUrl/);
    await page.locator("#w-use").click();
    assert.equal(await operation.inputValue(), "onnx");
    await submit();
    await submit();
    const onnx = requests.at(-1);
    assert.equal(onnx.path, "/v1/runs");
    assert.equal(onnx.body.definition.source, "onnx");
    assert.equal(onnx.body.definition.model, uploadId);
    assert.equal(onnx.body.uploadGroup, collectionId);
    assert.equal(onnx.body.run.max_cost_usd, .01);
    await page.locator("#w-watch").click();
    await checkPage();
    const file = name => ({ name, mimeType: "application/octet-stream", buffer: Buffer.from("file content") });
    await choose("upload");
    await page.locator("#w-role").selectOption("ONNX model and input");
    await page.locator("#w-field").fill("x");
    await page.locator("#w-file").setInputFiles(file("example.onnx"));
    await page.locator("#w-extraFile").setInputFiles(file("input.npy"));
    await submit();
    assert.equal(puts, 3);
    assert.deepEqual(requests.at(-1).body.files, [
      { field: "model", extension: "onnx", model: true }, { field: "x", extension: "npy", model: false },
    ]);
    await page.locator("#w-use").click();
    await submit();
    assert.equal(requests.at(-1).body.definition.inputs[0].kind, "binary");
    assert.equal(requests.at(-1).body.run.inputs.x.uploadId, taskId);
    await choose("upload");
    await page.locator("#w-role").selectOption("Model input");
    await page.locator("#w-file").setInputFiles(file("input.png"));
    await submit();
    await page.locator("#w-use").click();
    assert.equal(await operation.inputValue(), "hub");
    assert.equal(await page.locator("#w-repository").inputValue(), "Qwen/Qwen4-35B-A3B");
    assert.deepEqual(JSON.parse(await inputs.inputValue()), { prompt: "Example text", image: { uploadId } });
    await choose("templateFile");
    await page.locator("#w-template").fill(templateId);
    await page.locator("#w-file").setInputFiles(file("image.png"));
    await submit();
    await page.locator("#w-use").click();
    assert.equal(await operation.inputValue(), "template");
    assert.equal(await page.locator("#w-version").inputValue(), "3");
    assert.equal(JSON.parse(await page.locator("#w-inputs").inputValue()).image.uploadId, uploadId);
    assert.equal(puts, 5);
    await checkBatches();
    await choose("models");
    mode = "redirect";
    await submit();
    assert.match(await page.locator("#w-warning").textContent(), /could not reach/i);
    mode = "rejected";
    await submit();
    assert.match(await page.locator("#w-warning").textContent(), /401/);
    assert.equal((await page.content()).includes(secret), false);
    assert.equal(await page.evaluate(() => localStorage.length + sessionStorage.length), 0);
    await page.locator("#w-clear").click();
    assert.equal(await secretField.inputValue(), "");
    assert.equal(await run.textContent(), "Run demo");
    mode = "ok";
    const demoStart = requests.length;
    await choose("hub");
    await inputs.fill(JSON.stringify(rows));
    await submit();
    await expectPage(0);
    await follow(next);
    await expectPage(32);
    assert.equal(requests.length, demoStart);
  }

  async function checkFooter() {
    const footer = page.locator("footer.site-footer");
    for (const [label, href] of [
      ["For providers", "/providers.html"], ["For requesters", "/requesters.html"],
      ["Privacy policy", "/privacy-policy.html"], ["Terms of use", "/terms-of-use.html"],
      ["Contact", "mailto:hello@scalerize.fr"]
    ]) {
      assert.equal(await footer.getByRole("link", { name: label, exact: true }).getAttribute("href"), href);
    }
    const body = await page.locator("body").innerText();
    if (new URL(page.url()).pathname === "/privacy-policy.html") {
      const request = page.locator("main #rights #delete-account + p")
        .getByRole("link", { name: "email hello@scalerize.fr", exact: true });
      assert.equal(await request.isVisible(), true);
      assert.equal(await request.getAttribute("href"),
        "mailto:hello@scalerize.fr?subject=Delete%20my%20InfiniteGPU%20account");
      assert.deepEqual(body.match(/hello@scalerize\.fr/gi), ["hello@scalerize.fr"]);
    } else {
      assert.doesNotMatch(body, /hello@scalerize\.fr/i);
    }
    const styles = await footer.evaluate(el => [el.querySelector('a[href="/privacy-policy.html"]'), el.querySelector("[data-choice]")].map(link => {
      const css = getComputedStyle(link);
      return [css.color, css.fontSize, css.fontWeight, css.lineHeight, css.textDecorationLine, css.padding, css.backgroundColor];
    }));
    assert.deepEqual(styles[0], styles[1]);
  }

  async function checkLegalPages() {
    for (const [name, id] of [["privacy-policy", "cookies"], ["terms-of-use", "refunds"]]) {
      await page.goto(origin + "/" + name + ".html");
      await checkFooter();
      assert.equal(await page.locator("link[rel=canonical]").getAttribute("href"), publicOrigin + "/" + name + ".html");
      assert.ok(await page.locator("main #" + id).isVisible());
      assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1));
      await capture(name);
      const banner = page.getByRole("complementary", { name: "Cookie preferences" });
      assert.equal(await banner.isVisible(), false);
      await page.getByRole("button", { name: "Cookie settings" }).click();
      assert.equal(await banner.isVisible(), true);
      await page.keyboard.press("Escape");
      assert.equal(await banner.isVisible(), false);
    }
  }

  async function checkCampaigns() {
    const banner = page.getByRole("complementary", { name: "Cookie preferences" });
    const accept = banner.getByRole("button", { name: "Accept" });
    const decline = banner.getByRole("button", { name: "Decline" });
    const settings = page.getByRole("button", { name: "Cookie settings" });
    const click = "gclid=Ad_01&campaignid=987&creative=123&variant=providers&email=private";
    await checkLegalPages();
    await page.goto(origin + "/providers.html?" + click);
    await page.getByText(/^Earn test credits when/).waitFor();
    assert.doesNotMatch(await page.locator("#earnings").innerText(), /electricity costs|no cash value/i);
    assert.equal(await banner.isVisible(), true);
    assert.match(await banner.innerText(), /Optional cookies help us measure site usage and ad performance/);
    assert.equal((await accept.boundingBox()).width, (await decline.boundingBox()).width);
    assert.equal(await banner.getByRole("link").getAttribute("href"), "/privacy-policy.html#cookies");
    assert.equal(await page.evaluate(() => localStorage.length), 0);
    assert.equal(acquisition.length, 0);
    payoutMode = "live";
    await page.reload();
    await page.getByText(/^Earn money when/).waitFor();
    const bounds = await banner.boundingBox();
    assert.ok(Math.abs(bounds.y + bounds.height - height) < 1, "Cookie banner should sit at viewport bottom");
    const primary = page.locator(".w-actions a.w-primary");
    const button = await primary.boundingBox();
    assert.ok(button.y + button.height <= bounds.y, "Cookie banner must not cover the main action");
    assert.equal(await banner.evaluate(el => el.contains(document.activeElement)), false);
    await capture("cookies");
    await primary.click({ trial: true });
    const downloadLink = page.locator('a[itemprop="downloadUrl"]');
    const standardName = "InfiniteGPU.Desktop-" + version + "-x64.exe";
    async function download() {
      const [file] = await Promise.all([page.waitForEvent("download"), downloadLink.click()]);
      assert.equal(file.url(), new URL("/releases/stable/" + standardName, page.url()).href);
      return file.suggestedFilename();
    }
    assert.equal(await download(), standardName);
    await decline.click();
    assert.equal(await download(), standardName);
    assert.equal(await banner.isVisible(), false);
    assert.equal(acquisition.length, 0);
    assert.equal(await page.evaluate(() => JSON.parse(localStorage.getItem("ig.adChoice.v1")).browser), undefined);
    for (const role of ["providers", "requesters"]) {
      payoutMode = "live";
      await page.goto(origin + "/" + role + ".html?" + click);
      if (role === "providers") await page.getByText(/^Earn money when/).waitFor();
      else await page.getByText(/^USD · Reference workloads/).waitFor();
      assert.equal(await banner.isVisible(), false);
      assert.equal(await page.locator(".w-head a[aria-current=page]").getAttribute("href"), "/" + role + ".html");
      assert.equal((await primary.innerText()).trim(), "Download for Windows");
      assert.equal(await primary.getAttribute("href"), "/releases/stable/" + standardName);
      assert.equal(await primary.getAttribute("aria-describedby"), "windows-installer-note");
      assert.equal((await page.locator("#windows-installer-note").innerText()).trim(), "Windows x64 · Details");
      await checkFooter();
      const items = page.locator('[itemtype="https://schema.org/FAQPage"] details[itemprop="mainEntity"][itemtype="https://schema.org/Question"]');
      assert.equal(await items.count(), 5);
      for (const item of await items.all()) {
        assert.match(await item.locator('summary[itemprop="name"]').innerText(), /\?$/);
        const answer = item.locator('[itemprop="acceptedAnswer"][itemtype="https://schema.org/Answer"] [itemprop="text"]');
        assert.ok((await answer.textContent()).trim().length > 65);
      }
      const note = await page.locator("#windows-installer-note").boundingBox();
      assert.ok(note.y + note.height <= bounds.y, "Cookie banner must not cover the Windows details link on " + role);
      assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1), true);
      await capture(role);
      await page.locator('[data-pc="a"]').click();
      assert.equal(await page.locator('[data-on=true]').getAttribute("data-slab"), "a");
    }
    assert.equal(acquisition.length, 0);
    await settings.click();
    await Promise.all([page.waitForResponse("**/api/acquisition/visit"), accept.click()]);
    const browser = acquisition[0].body.browser;
    assert.match(browser, /^[a-f0-9]{32}$/);
    assert.deepEqual(acquisition, [{ event: "visit", body: {
      browser, consent: true, page: "/requesters.html", parameters: {
        gclid: "Ad_01", campaignid: "987", creative: "123", variant: "providers"
      }
    } }]);
    async function checkTaggedDownload() {
      const count = acquisition.length;
      const currentUrl = page.url();
      const [filename] = await Promise.all([download(), page.waitForResponse(response =>
        response.url().endsWith("/api/acquisition/download") && response.status() === 204 &&
        response.request().method() === "POST")]);
      assert.equal(page.url(), currentUrl);
      const code = acquisition[count].body.code;
      assert.match(code, /^[a-f0-9]{32}$/);
      assert.notEqual(code, browser);
      assert.equal(filename, standardName.slice(0, -4) + "-" + code + ".exe");
      assert.deepEqual(acquisition[count], { event: "download", body: { browser, code } });
      assert.ok(!(await page.locator("body").innerText()).includes(code));
      assert.equal(await page.locator('a[href^="infinitegpu:"]').count(), 0);
      return code;
    }
    async function checkDownloadViaDetails() {
      await page.locator('#windows-installer-note a[href="/#download"]').click();
      await page.waitForURL(origin + "/#download");
      return checkTaggedDownload();
    }
    const requesterCode = await checkTaggedDownload();
    delayedDownload = null;
    const requesterHomeCode = await checkDownloadViaDetails();
    assert.equal(delayedDownload, requesterHomeCode);
    await Promise.all([page.waitForResponse("**/api/acquisition/visit"),
      page.goto(origin + "/providers.html?wbraid=another&campaignid=567")]);
    assert.equal(acquisition.at(-1).body.browser, browser);
    assert.equal(acquisition.at(-1).body.parameters.wbraid, "another");
    const providerCode = await checkTaggedDownload();
    const providerHomeCode = await checkDownloadViaDetails();
    assert.equal(new Set([requesterCode, requesterHomeCode, providerCode, providerHomeCode]).size, 4);
    await settings.click();
    await Promise.all([page.waitForResponse("**/api/acquisition/forget"), decline.click()]);
    assert.deepEqual(acquisition.at(-1), { event: "forget", body: { browser } });
    assert.equal(await page.evaluate(() => window.dataLayer.at(-1)[2].ad_storage), "denied");
    assert.equal(await download(), standardName);
    assert.equal(acquisition.length, 7);
    assert.equal(clarityLoads, 0);
    // Real public hostname, entirely intercepted by the offline context above.
    await page.goto(publicOrigin + "/");
    assert.equal(clarityLoads, 0);
    await Promise.all([page.waitForResponse("https://www.clarity.ms/tag/*"), accept.click()]);
    assert.equal(clarityLoads, 1);
    assert.equal(await download(), standardName);
    assert.equal(acquisition.length, 7);
    await Promise.all([page.waitForResponse("**/api/acquisition/visit"),
      page.goto(publicOrigin + "/?gclid=Ad_02")]);
    assert.equal(clarityLoads, 1);
    assert.equal(await page.evaluate(() => typeof window.clarity), "undefined");
  }

  if (process.argv.includes("--campaigns-only")) {
    await checkCampaigns();
    await context.close();
    console.log("OK campaigns at", width);
    return;
  }
  await page.goto(origin);
  await page.keyboard.press("Escape");
  if (process.argv.includes("--playground-only")) {
    await checkPlayground();
    await context.close();
    console.log("OK playground at", width);
    return;
  }
  await page.locator("#network-measurement").filter({ hasText: /^Network snapshot/ }).waitFor();
  assert.equal(await page.locator("#devices-count").textContent(), "7");
  assert.equal(await page.locator("#hour-count").textContent(), "4");
  assert.equal(await page.locator(".network dd").count(), 3);
  assert.doesNotMatch(await page.locator(".network").innerText(), /synthetic|organic|customer requests/i);
  await page.getByText(/^USD · Reference workloads/).waitFor();
  assert.equal(await page.locator("#input-price").textContent(), "$0.04275");
  assert.equal(await page.locator("#output-price").textContent(), "$0.25425");
  assert.equal(await page.locator("#cpu-price").textContent(), "$0.08375");
  assert.match(await page.locator("#providers-title").textContent(), /Earn credits/);
  assert.doesNotMatch(await page.locator("#providers").innerText(), /sharing resumes|no cash value|test mode/i);
  assert.equal(await page.locator("#gpu-price").textContent(), "$0.175");
  assert.equal(await page.locator("#day-count").textContent(), await page.evaluate(() => (1264).toLocaleString()));
  const download = page.locator('#download a[href$=".exe"]');
  assert.equal(await download.count(), 1);
  assert.equal(await download.getAttribute("href"),
    "/releases/stable/InfiniteGPU.Desktop-" + version + "-x64.exe");
  assert.equal(await download.getAttribute("itemprop"), "downloadUrl");
  assert.equal(await page.locator('#download [itemprop="softwareVersion"]').textContent(), version);
  assert.doesNotMatch(await page.locator("#download").textContent(), /webview|Visual C\+\+/i);
  assert.match(await page.locator("#pricing").innerText(), /lower-end PC.*less billable memory/i);
  const privacy = await page.locator("#faq-privacy").textContent();
  assert.match(privacy, /Advanced privacy controls.*AppContainers/s);
  assert.match(privacy, /short-lived links.*API key stays outside the compute worker/s);
  assert.ok(await page.locator(".band, .w-api").evaluateAll(sections =>
    sections.every(el => parseFloat(getComputedStyle(el).paddingTop) >= 44)));
  const questions = page.locator('[itemtype$="/FAQPage"] [itemprop="mainEntity"][itemtype$="/Question"]');
  assert.ok(await questions.count() >= 9);
  for (const question of await questions.all()) {
    assert.ok((await question.locator('summary[itemprop="name"]').textContent()).trim().endsWith("?"));
    assert.ok((await question.locator('[itemprop="acceptedAnswer"][itemtype$="/Answer"] [itemprop="text"]')
      .textContent()).trim().length > 70);
  }
  await checkPage();
  const picture = await page.locator(".w-hero .w-picture").boundingBox();
  const lead = await page.locator(".w-hero .w-lead").boundingBox();
  assert.ok(picture?.width > 0 && picture.height > 0 && lead?.width > 0 && lead.height > 0);
  if (width <= 700)
    assert.ok(picture.y + picture.height <= lead.y + 1, "The figure should precede the text on mobile");
  else {
    assert.ok(picture.x >= lead.x + lead.width - 1, "The figure should be right of the text on desktop");
    assert.ok(picture.y < lead.y + lead.height && lead.y < picture.y + picture.height,
      "The figure and text should share a desktop row");
  }
  await capture("landing");
  await capture("landing-network", "[aria-label='Network activity']");
  await capture("landing-download", "#download");
  await capture("landing-price", "#pricing");
  await checkFooter();
  await capture("landing-faq", "#billing");
  const decentralized = page.locator("#faq-decentralized-computing");
  await decentralized.locator("summary").press("Enter");
  assert.equal(await decentralized.locator('[itemprop="text"]').isVisible(), true);
  await checkPage();
  await decentralized.locator("summary").press("Space");
  assert.equal(await decentralized.locator('[itemprop="text"]').isVisible(), false);
  await capture("landing-api", "#api");
  for (const id of ["a", "c", "b"]) {
    await page.locator('[data-pc="' + id + '"]').click();
    assert.equal(await page.locator('[data-on=true]').getAttribute("data-slab"), id);
    assert.equal(await page.locator('[data-pc][aria-pressed=true]').getAttribute("data-pc"), id);
    assert.equal(await page.locator(".w-picture figcaption").count(), 0);
  }
  await checkNewsletter();
  await checkPlayground();

  const initialCounters = await page.evaluate(html =>
    [...new DOMParser().parseFromString(html, "text/html").querySelectorAll(".network dd")].map(el => el.textContent),
    resources.get("/index.html").body.toString("utf8"));
  for (counters of ["zero", "bad", "offline"]) {
    await page.reload({ waitUntil: "load" });
    await page.keyboard.press("Escape");
    await page.waitForLoadState("networkidle");
    // Missing or invalid statistics must never turn the static fallback into a live snapshot.
    assert.deepEqual(await page.locator(".network dd").allTextContents(), initialCounters);
    assert.equal(await page.locator("#network-measurement").textContent(), "");
    for (const id of ["input-price", "output-price", "gpu-price", "cpu-price"])
      assert.equal(await page.locator("#" + id).textContent(), "—");
  }

  await page.locator('a[href="/public-inference-api.html"]:visible').last().click();
  await page.locator("#authentication").waitFor();
  await checkPage();
  const crumbs = page.locator('[itemtype$="/BreadcrumbList"] [itemtype$="/ListItem"]');
  assert.equal(await crumbs.count(), 2);
  assert.deepEqual(await crumbs.locator('[itemprop="position"]').evaluateAll(positions => positions.map(p => p.content)), ["1", "2"]);
  assert.equal(await crumbs.last().locator('[itemprop="item"]').getAttribute("href"), "/public-inference-api.html");
  if (width <= 390) {
    assert.ok(await page.locator("pre").evaluateAll(samples => samples.every(el => el.scrollWidth <= el.clientWidth + 1)));
  }
  await checkFooter();
  await capture("documentation");
  for (const [file, resource] of resources) {
    if (/\.(html|js)$/.test(file))
      assert.equal(/\/api\/inference\//i.test(resource.body.toString("utf8")), false, "Legacy route in " + file);
  }
  for (const section of ["#submit-inference", "#create-task", "#task-huggingface", "#task-onnx", "#files", "#batches"])
    assert.equal(await page.locator(section).count(), 1);
  for (const [name, selector] of Object.entries({
    "docs-chat": "#chat", "docs-completion": "#completions", "docs-onnx": "#submit-inference",
    "docs-tasks": "#create-task", "docs-files": "#files", "docs-batches": "#batches",
  })) await capture(name, selector);
  const tasks = page.locator("#create-task");
  assert.deepEqual(await tasks.locator(".request-route > code").allTextContents(),
    ["/v1/tasks/create", "/v1/tasks/training/quote", "/v1/tasks/upload-url"]);
  assert.equal(await tasks.getByText("POST /v1/tasks/plan", { exact: true }).count(), 1);
  assert.equal(await tasks.locator("[data-copy]").count(), 4);
  for (const group of await tasks.locator("details:has([data-copy])").all()) {
    if (await group.getAttribute("open") === null) await group.locator("summary").click();
    assert.equal(await group.locator("[data-copy]").isVisible(), true);
  }
  if (width <= 390) {
    assert.ok(await tasks.locator("pre").evaluateAll(samples => samples.every(el => el.scrollWidth <= el.clientWidth + 1)));
  }
  const mcp = page.locator("#mcp");
  await mcp.getByText("Connect your agent to InfiniteGPU with MCP", { exact: true }).press("Enter");
  const instructions = await mcp.innerText();
  for (const item of ["Streamable HTTP", "Bearer token", "secret store", "synthetic key", "infinitegpu_key", "28 tools"])
    assert.ok(instructions.includes(item), "Missing MCP instruction: " + item);
  assert.doesNotMatch(instructions, /stdio|\.zip|\.dll|dotnet|download/i);
  assert.equal(await mcp.locator("pre code").textContent(), "https://api.infinite-gpu.scalerize.fr/mcp");
  assert.ok(await mcp.locator("pre").evaluate(el => el.scrollWidth <= el.clientWidth + 1));
  await checkPage();
  const copies = page.locator("[data-copy]");
  assert.equal(await copies.count(), 11);
  for (const copy of await copies.all()) {
    await copy.click();
    assert.equal(await copy.textContent(), "Copied");
    const text = await copy.evaluate(element => element.closest(".sample").querySelector("code").textContent);
    assert.equal(await page.evaluate(() => window.lastCopy), text);
  }
  await page.evaluate(() => { window.denyClipboard = true; });
  await copies.last().click();
  assert.equal(await copies.last().textContent(), "Selected");
  assert.equal(await page.evaluate(() => window.getSelection().toString()),
    await copies.last().evaluate(element => element.closest(".sample").querySelector("code").textContent));
  await page.goto(origin + "/404.html");
  await checkPage();
  await capture("not-found");
  assert.ok(await page.locator('a[href="/"]').count() > 0);
  counters = "ok";
  if (!process.argv.includes("--skip-campaigns")) await checkCampaigns();
  await context.close();
  console.log("OK landing, API reference and 404 at", width);
}

// The optional directory is produced by InfiniteGPU.AndroidReleaseTests in temporary storage.
// Deliver the serialized C# bytes unchanged, including property casing and content length.
async function androidFixture() {
  const flag = process.argv.indexOf("--android-fixture");
  if (flag < 0) return null;
  const root = process.argv[flag + 1];
  assert.ok(root, "Missing generated Android test channel");
  const manifest = await readFile(path.join(root, "android.json"));
  const release = JSON.parse(manifest.toString("utf8"));
  assert.match(release.fileName, /^InfiniteGPU\.Android-\d+(?:\.\d+){3}\.apk$/);
  const apk = await readFile(path.join(root, release.fileName));
  assert.equal(release.size, apk.length);
  assert.equal(release.sha256, createHash("sha256").update(apk).digest("hex"));
  return { manifest, release, apk };
}

async function androidDownloads() {
  const fixture = await androidFixture();
  if (!fixture) return checkAndroidDownloads(origin, null);
  // A browser download can bypass Playwright interception. Serve only the fixture on loopback.
  const files = new Map([
    ["/releases/stable/android.json", ["application/json", fixture.manifest]],
    ["/releases/stable/" + fixture.release.fileName, ["application/vnd.android.package-archive", fixture.apk]],
    ["/releases/stable/InfiniteGPU.Desktop-" + version + "-x64.exe", ["application/octet-stream", Buffer.from("Offline EXE")]],
  ]);
  const server = createServer((request, response) => {
    const file = files.get(request.url);
    if (!file || request.method !== "GET") return response.writeHead(404).end();
    response.writeHead(200, { "Content-Type": file[0], "Content-Length": file[1].length });
    response.end(file[1]);
  });
  await new Promise((resolve, reject) => server.on("error", reject).listen(0, "127.0.0.1", resolve));
  try {
    await checkAndroidDownloads("http://127.0.0.1:" + server.address().port, fixture);
  } finally {
    server.close();
    server.closeAllConnections();
  }
}

async function checkAndroidDownloads(origin, fixture) {
  const valid = fixture?.release ?? { channel: "stable", version: "2.0.0.0", fileName: "InfiniteGPU.Android-2.0.0.0.apk",
    sha256: "1a".repeat(32), size: 12 * 1024 * 1024 };
  const path = "/releases/stable/";
  const exePath = path + "InfiniteGPU.Desktop-" + version + "-x64.exe";
  const android = "Mozilla/5.0 (Linux; Android 15; K) AppleWebKit/537.36 Chrome/133.0.0.0 Mobile Safari/537.36";
  const ios = "Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 Mobile/15E148";
  const windows = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/133.0.0.0 Safari/537.36";
  const profiles = [[android, 320], [android, 1040], [ios, 390], [windows, 320]];
  if (fixture) profiles.push([android, 390, false]);
  for (const [agent, width, javaScriptEnabled = true] of profiles) {
    const context = await browser.newContext({ userAgent: agent, viewport: { width, height: 800 },
      javaScriptEnabled, serviceWorkers: "block", reducedMotion: "reduce", hasTouch: agent !== windows, isMobile: agent !== windows });
    try {
      const page = await context.newPage();
      const tracked = [];
      let release = valid;
      let checks = 0;
      page.on("requestfailed", req => {
        if (fixture && req.url() === origin + path + "android.json")
          console.error("Offline manifest request failed", req.failure()?.errorText);
      });
      await page.addInitScript(() => localStorage.setItem("ig.adChoice.v1", JSON.stringify({
        accepted: true, until: Date.now() + 3600000, browser: "1".repeat(32),
      })));
      page.on("pageerror", error => failures.push(error.message));
      await context.route("**/*", route => {
        const req = route.request();
        const url = new URL(req.url());
        if (url.origin === "https://api.infinite-gpu.scalerize.fr" && url.pathname.startsWith("/api/acquisition/")) {
          if (url.pathname === "/api/acquisition/download" && req.method() === "POST") tracked.push(req.postDataJSON().code);
          return route.fulfill({ status: 204, headers: { ...cors, "access-control-allow-origin": origin } });
        }
        if (url.origin !== origin) return route.abort();
        if (resources.has(url.pathname)) return route.fulfill(resources.get(url.pathname));
        if (url.pathname === path + "android.json") {
          checks++;
          if (url.search || req.headers().cookie || req.headers().referer || req.method() !== "GET")
            failures.push("Android metadata request must not include tracking data");
          if (fixture && release === valid) return route.continue();
          return release ? route.fulfill({ json: release }) : route.fulfill({ status: 404 });
        }
        if (fixture && (url.pathname === path + valid.fileName || url.pathname === exePath)) return route.continue();
        if (url.pathname === path + valid.fileName)
          return route.fulfill({ body: "Offline APK", contentType: "application/vnd.android.package-archive" });
        return route.abort();
      });
      const downloads = page.locator("#download, #get-app");
      const apk = downloads.getByRole("link", { name: "Download for Android", exact: true });
      const exe = downloads.getByRole("link", { name: "Download for Windows", exact: true });
      const checkWindows = async () => {
        assert.equal(await exe.getAttribute("href"), exePath);
        assert.ok(await exe.isVisible());
        assert.equal(await page.locator('a[href$=".json"], a[href$=".json.sig"]').count(), 0);
        assert.equal(await page.getByText(/^Release (details|manifest)$/i).count(), 0);
      };
      const downloadWindows = async () => {
        assert.deepEqual(tracked, [], "Android clicks must never count as Windows installs");
        const [file] = await Promise.all([page.waitForEvent("download"),
          javaScriptEnabled && page.waitForResponse(response => response.url().endsWith("/api/acquisition/download") &&
            response.request().method() === "POST"), exe.click()]);
        assert.equal(file.url(), origin + exePath);
        assert.equal(await readFile(await file.path(), "utf8"), "Offline EXE");
        if (!javaScriptEnabled) {
          assert.equal(file.suggestedFilename(), exePath.split("/").pop());
          return;
        }
        const code = file.suggestedFilename().match(/-x64-([a-f0-9]{32})\.exe$/)?.[1];
        assert.ok(code, "The original Windows consent listener is still attached");
        assert.deepEqual(tracked, [code]);
        tracked.length = 0;
      };
      for (const target of ["/", "/providers.html", "/requesters.html"]) {
        await page.goto(origin + target + "?utm_medium=cpc");
        if (target !== "/" && agent === ios) {
          const share = downloads.getByRole("link", { name: "Email me the download link", exact: true });
          assert.equal(await share.getAttribute("href"), "mailto:?subject=InfiniteGPU&body=" +
            encodeURIComponent(publicOrigin + target));
          assert.equal(await apk.count() + await exe.count(), 0);
          assert.equal(checks, 0);
          continue;
        }
        if (agent === android && javaScriptEnabled) {
          await apk.waitFor();
          assert.equal(await apk.getAttribute("href"), path + valid.fileName);
          assert.equal(await apk.getAttribute("download"), valid.fileName);
          const label = Math.max(0.1, Math.round(valid.size / 1048576 * 10) / 10);
          const prefix = target === "/" ? "" : "Android " + valid.version + " · ";
          assert.equal(await page.locator("#android-installer-note").textContent(), prefix + "APK · " + label + " MiB");
          assert.equal(await page.getByText("Start sharing on Windows →").count(), 0);
          assert.equal(await page.getByText("View Windows installation details").count(), 0);
          if (target === "/") {
            assert.equal(await page.locator("#w-appname").innerText(), "Get the Android app");
            await page.locator("#w-appname").click();
            await apk.click({ trial: true });
          }
          if (target === "/providers.html") assert.match(await page.locator("h1[data-android-copy]").innerText(), /your phone/);
          if (directory) await page.screenshot({ path: directory + "/apk-" +
            (target.slice(1).split(".")[0] || "home") + "-" + width + ".png", animations: "disabled" });
          const [download] = await Promise.all([page.waitForEvent("download"), apk.click()]);
          assert.equal(download.suggestedFilename(), valid.fileName);
          assert.equal(download.url(), origin + path + valid.fileName);
          if (fixture) assert.deepEqual(await readFile(await download.path()), fixture.apk);
          assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1), true);
        } else {
          assert.equal(await apk.count(), 0);
          assert.equal(checks, 0);
        }
        await checkWindows();
        if (fixture) await downloadWindows();
      }
      if (agent === android && width === 320) {
        for (const patch of [null, { channel: "beta" }, { version: "2.0" },
          { fileName: "https://other.invalid/app.apk" }, { fileName: "../release.apk" },
          { fileName: "InfiniteGPU.Android-2.1.0.0.apk" }, { sha256: "Z".repeat(64) }, { size: 0 }, { size: 1.5 }]) {
          release = patch && { ...valid, ...patch };
          await page.goto(origin + "/providers.html", { waitUntil: "networkidle" });
          assert.equal(await apk.count(), 0);
          await checkWindows();
          if (fixture && !patch) await downloadWindows();
        }
      }
      assert.deepEqual(tracked, [], "Android clicks must never count as Windows installs");
    } finally { await context.close(); }
  }
  console.log("OK Android APK availability and Windows fallback on all three pages.");
}

try {
  if (!process.argv.includes("--sitemap-only")) await androidDownloads();
  if (!process.argv.includes("--android-only")) for (const [suffix, width, height] of [["", 1366, 768], ["-mobile", 390, 844], ["-narrow", 320, 640]])
    await run(suffix, width, height);
  assert.deepEqual(failures, []);
} finally {
  await browser.close();
}
