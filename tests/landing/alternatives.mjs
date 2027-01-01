import { chromium } from "../../frontend/node_modules/playwright/index.mjs";
import { readdir } from "node:fs/promises";
import assert from "node:assert/strict";
import { fileURLToPath } from "node:url";
import { join } from "node:path";

const root = new URL("../../../InfiniteGPU.Site/landing/", import.meta.url);
const pages = (await readdir(new URL("alternatives/", root))).filter(name => name.endsWith(".html"));
const mainPages = (await readdir(root)).filter(name => name.endsWith(".html"));
const destinations = [...pages.map(name => "/alternatives/" + name),
  ...mainPages.filter(name => !["index.html", "404.html"].includes(name)).map(name => "/" + name), "/"];
assert.equal(pages.length, 47);
const browser = await chromium.launch({channel: process.env.IG_BROWSER || "chrome"});
try {
  for (const [platform, width, expected] of [
    ["Windows", 1360, /\.exe$/],
    ["Android", 360, /\.apk$/],
    ["iPhone", 390, /^mailto:/]
  ]) {
    const page = await browser.newPage({userAgent: platform, viewport: {width, height: 800}});
    const errors = [];
    page.on("pageerror", e => errors.push(e.message));
    await page.route("**/*", route => {
      const url = new URL(route.request().url());
      if (url.hostname !== "site.test") return route.abort();
      if (url.pathname === "/releases/stable/android.json")
        return route.fulfill({ json: {channel:"stable", version:"2.0.1.0", size:100000,
          fileName:"InfiniteGPU.Android-2.0.1.0.apk", sha256:"a".repeat(64)} });
      return route.fulfill({path: fileURLToPath(new URL(url.pathname.slice(1), root))});
    });
    for (const name of [...mainPages, ...pages]) {
      const alternative = pages.includes(name);
      await page.goto("https://site.test/" + (alternative ? "alternatives/" : "") + name);
      const footer = page.locator("footer");
      const links = await footer.locator("a").evaluateAll(items => items.map(a => a.getAttribute("href")));
      assert.deepEqual(destinations.filter(path => !links.includes(path)), [], name);
      assert.equal(await footer.locator("[data-choice]").count(), 1);
      if (!alternative || name.startsWith("golem-")) {
        await page.locator(".ad-choice:not([hidden]) [data-deny]").first().click({timeout:500}).catch(() => {});
        if (process.env.IG_SCREENSHOTS && name === "index.html")
          await footer.screenshot({path:join(process.env.IG_SCREENSHOTS,platform+"-footer.png")});
        for (const disclosure of await footer.locator("details").all()) {
          await disclosure.locator("summary").evaluate(s => s.click());
          assert(await disclosure.locator("a").first().isVisible(), name);
        }
        assert(await footer.evaluate(el => el.scrollWidth <= el.clientWidth), name);
      }
      if (!alternative) continue;
      if (platform === "Android") await page.waitForSelector("#android-installer-note", {timeout:3000});
      const cta = page.locator(".w-actions .w-primary");
      assert.match(await cta.getAttribute("href"), expected, name);
      assert.equal(await page.locator("[data-repeat]").getAttribute("href"), await cta.getAttribute("href"), name);
      assert.equal(await page.locator(".steps article").count(), 3, name);
      const outbound = await page.locator("a[href]").evaluateAll(items => items
        .filter(a => a.origin !== location.origin && a.protocol !== "mailto:")
        .map(a => a.href));
      const official = new Set(["https://github.com/Scalerize/InfiniteGpu", "https://www.scalerize.fr/"]);
      assert.deepEqual(outbound.filter(url => !official.has(url)), [], name);
      assert.equal(await page.locator(".w-hero figure").count(), 1);
      for (const demo of await page.locator("[data-demo]").all()) {
        const kind = await demo.getAttribute("data-demo");
        if (kind === "privacy") continue;
        const result = demo.locator("[aria-live]");
        const initial = await result.textContent();
        if (kind === "chat" || kind === "pause")
          await demo.locator("button").first().evaluate(button => button.click());
        else await demo.locator("input").first().evaluate(input => {
          input.value = input.max;
          input.dispatchEvent(new Event("input", { bubbles: true }));
        });
        assert.notEqual(await result.textContent(), initial, name);
        assert.doesNotMatch(await result.textContent(), /NaN|undefined/, name);
      }
      if (process.env.IG_SCREENSHOTS && /^(salad-providers|vast-ai-providers|runpod-requesters|together-requesters|akash-requesters|golem-providers)/.test(name))
        await page.screenshot({path:join(process.env.IG_SCREENSHOTS,platform+"-"+name+".png"), fullPage:true});
      assert((await cta.boundingBox()).y < 650, name);
      assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), name);
      assert.equal(await page.locator(".modes").count(), Number(name.endsWith("-requesters.html")));
      if (name.startsWith("golem-")) {
        if (process.env.IG_SCREENSHOTS)
          await page.screenshot({path:join(process.env.IG_SCREENSHOTS,platform+"-"+name+".png")});
        if (name.endsWith("-requesters.html")) {
          for (const mode of ["ac","b","abc"]) {
            await page.locator('[data-mode="'+mode+'"]').click();
            assert(await page.locator('[data-view="'+mode+'"]').isVisible());
            assert.equal(await page.locator('[data-on=true]').count(), mode.length);
          }
        }
      }
    }
    assert.deepEqual(errors, []);
    console.log(platform, pages.length, "pages passed");
    await page.close();
  }
} finally {
  await browser.close();
}
