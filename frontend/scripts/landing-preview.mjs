// Render a static link preview from the same wordmark, headline and layers as the home page.
import { existsSync } from "node:fs";
import { readFile } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import { chromium } from "playwright";

const site = new URL("../../../InfiniteGPU.Site/landing/", import.meta.url);
const browser = await chromium.launch({
  channel: process.env.IG_BROWSER_CHANNEL || (existsSync(chromium.executablePath()) ? undefined : "msedge"),
  headless: true,
});
try {
  const page = await browser.newPage({ viewport: { width: 1200, height: 630 }, reducedMotion: "reduce" });
  page.setDefaultTimeout(10000);
  const files = { "/": ["index.html", "text/html"], "/site.css": ["site.css", "text/css"],
    "/logo-blue.svg": ["logo-blue.svg", "image/svg+xml"] };
  await page.route("**/*", async route => {
    const url = new URL(route.request().url());
    const asset = url.origin === "https://preview.invalid" && files[url.pathname];
    if (!asset) return route.abort();
    const body = await readFile(new URL(asset[0], site));
    await route.fulfill({ contentType: asset[1], body: url.pathname === "/"
      ? body.toString("utf8").replace(/<script\b[^>]*>[\s\S]*?<\/script>/gi, "") : body });
  });
  await page.goto("https://preview.invalid/");
  await page.addStyleTag({ content: `
    .public .w-links, .public main > :not(.w-hero), .public .w-actions, .public footer { display: none; }
    .public .w-head { position: absolute; z-index: 1; padding: 75px 64px 0; border: 0; }
    .public .w-brand.button { font-size: 32px; gap: 12px; }
    .public a.w-brand img { width: 62px; }
    .public .w-hero { height: 630px; padding: 0 46px 0 64px; grid-template-columns: 1fr 1.08fr; }
    .public .w-lead { padding: 70px 0 0; gap: 30px; }
    .public .w-lead h1 { font-size: 65px; }
    .public .w-lead p { font-size: 24px; max-width: 35ch; }
    .public .w-picture { width: 100%; }
    .public button.w-pick { font-size: 18px; }
    .public .w-pick small { font-size: 15px; }
  ` });
  await page.locator(".w-brand img").evaluate(image => image.decode());
  await page.screenshot({ path: fileURLToPath(new URL("infinitegpu.png", site)), animations: "disabled" });
} finally {
  await browser.close();
}
