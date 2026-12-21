import assert from "node:assert/strict";
import { existsSync } from "node:fs";
import { mkdir, readFile } from "node:fs/promises";
import path from "node:path";
import { chromium } from "playwright";

const directory = process.env.IG_SCREENSHOTS;
if (directory) await mkdir(directory, { recursive: true });
const origin = "https://local-landing.test";
const resources = new Map();
for (const [file, type] of Object.entries({
  "index.html": "text/html", "404.html": "text/html", "public-inference-api.html": "text/html",
  "site.css": "text/css", "logo-blue.png": "image/png", "favicon.ico": "image/x-icon",
})) {
  const body = await readFile(new URL("../../landing/" + file, import.meta.url));
  resources.set("/" + file, { body, contentType: type });
}
resources.set("/", resources.get("/index.html"));
const version = JSON.parse(await readFile(new URL("../package.json", import.meta.url), "utf8")).requiredDesktopVersion;
const failures = [];
const browser = await chromium.launch({
  channel: process.env.IG_BROWSER_CHANNEL ||
    (process.platform === "win32" && !existsSync(chromium.executablePath()) ? "msedge" : undefined),
  headless: true, args: ["--host-resolver-rules=MAP * ~NOTFOUND", "--disable-background-networking"],
});
const cors = { "access-control-allow-origin": origin, "access-control-allow-methods": "POST,GET",
  "access-control-allow-headers": "content-type" };

async function run(suffix, width, height) {
  const context = await browser.newContext({
    viewport: { width, height }, serviceWorkers: "block", locale: "en-US", reducedMotion: "reduce",
  });
  const page = await context.newPage();
  let subscriptionCount = 0;
  let counters = "ok";
  page.setDefaultTimeout(5000);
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
    if (url.origin === origin && resources.has(url.pathname))
      return route.fulfill(resources.get(url.pathname));
    if (url.origin === "https://api.infinite-gpu.scalerize.fr" && url.pathname === "/api/tasks/network-stats") {
      if (req.method() !== "GET" || req.headers().authorization || req.headers().cookie)
        failures.push("Expected anonymous GET for public statistics");
      if (counters === "offline") return route.abort();
      return route.fulfill({ json: {
        measuredAtUtc: "2026-12-01T10:00:00Z", connectedNodes: counters === "ok" ? 0 : -1,
        completionCountLastHour: 4, totalProvidedTasks: 1264,
      }, headers: cors });
    }
    if (url.origin === "https://www.scalerize.fr" && url.pathname.startsWith("/webhook/")) {
      if (req.method() === "OPTIONS") return route.fulfill({ status: 204, headers: cors });
      if (req.method() !== "POST" || req.postDataJSON().email !== "user@example.test" ||
          req.headers().authorization || req.headers().cookie) failures.push("Unexpected newsletter data");
      subscriptionCount++;
      return route.fulfill({ status: subscriptionCount === 1 ? 503 : 200, headers: cors });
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

  await page.goto(origin);
  await page.getByText(/^Network snapshot/).waitFor();
  assert.equal(await page.locator("#devices-count").textContent(), "0");
  assert.equal(await page.locator("#hour-count").textContent(), "4");
  assert.equal(await page.locator("#day-count").textContent(), await page.evaluate(() => (1264).toLocaleString()));
  const download = page.locator('#download a[href$=".msi"]');
  assert.equal(await download.count(), 1);
  assert.equal(await download.getAttribute("href"),
    "/releases/stable/InfiniteGPU.Desktop-" + version + "-x64.msi");
  await checkPage();
  await capture("landing");
  await capture("landing-network", "[aria-label='Network activity']");
  await capture("landing-download", "#download");
  await capture("landing-price", "#pricing");
  const input = page.locator("#emailInput");
  const submit = page.getByRole("button", { name: "Subscribe", exact: true });
  await input.fill("user@example.test");
  await submit.click();
  const error = page.getByRole("alert");
  await error.waitFor();
  assert.equal(await input.inputValue(), "user@example.test");
  assert.equal(await error.locator("svg[aria-hidden=true]").count(), 1);
  assert.equal(await error.evaluate(e => getComputedStyle(e).borderTopWidth), "1px");
  await capture("landing-contact", "#contact");
  await submit.click();
  await page.locator("#subscribeMessage").waitFor();
  assert.equal(await input.inputValue(), "");
  assert.equal(await error.isVisible(), false);
  assert.equal(subscriptionCount, 2);

  for (counters of ["bad", "offline"]) {
    await page.reload({ waitUntil: "load" });
    await page.waitForLoadState("networkidle");
    for (const id of ["devices-count", "hour-count", "day-count"])
      assert.equal(await page.locator("#" + id).textContent(), "Unavailable");
  }

  await page.locator('a[href="/public-inference-api.html"]:visible').last().click();
  await page.locator("#authentication").waitFor();
  await checkPage();
  if (width <= 390) {
    assert.ok(await page.locator("pre").evaluateAll(samples => samples.every(el => el.scrollWidth <= el.clientWidth + 1)));
  }
  await capture("documentation");
  for (const [name, selector] of Object.entries({
    "docs-chat": "#chat", "docs-completion": "#completions", "docs-onnx": "#submit-inference",
    "docs-files": "#files",
  })) await capture(name, selector);
  const copies = page.locator("[data-copy]");
  assert.equal(await copies.count(), 6);
  for (const copy of await copies.all()) {
    await copy.click();
    assert.equal(await copy.textContent(), "Copied");
    const text = await copy.evaluate(element => element.closest(".sample").querySelector("code").textContent);
    assert.equal(await page.evaluate(() => window.lastCopy), text);
  }
  await page.evaluate(() => { window.denyClipboard = true; });
  await copies.last().click();
  assert.equal(await copies.last().textContent(), "Selected");
  assert.match(await page.evaluate(() => window.getSelection().toString()), /response.raise_for_status/);
  await page.goto(origin + "/404.html");
  await checkPage();
  await capture("not-found");
  assert.ok(await page.locator('a[href="/"]').count() > 0);
  await context.close();
  console.log("OK landing, API reference and 404 at", width);
}

try {
  for (const [suffix, width, height] of [["", 1366, 768], ["-mobile", 390, 844], ["-narrow", 320, 640]])
    await run(suffix, width, height);
  assert.deepEqual(failures, []);
} finally {
  await browser.close();
}
