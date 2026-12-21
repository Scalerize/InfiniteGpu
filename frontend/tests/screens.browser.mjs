import assert from "node:assert/strict";
import { mkdir, writeFile } from "node:fs/promises";
import path from "node:path";
import { launch, mockedDesktop } from "./desktopHarness.mjs";

const { browser, files } = await launch();
const directory = process.env.IG_SCREENSHOTS;
const failures = [];
const captures = [];
if (directory) await mkdir(directory, { recursive: true });

const sizes = [
  ["", 1366, 768, "light"],
  ["-dark", 1024, 768, "dark"],
  ["-mobile", 390, 844, "light"],
  ["-narrow", 320, 640, "dark"],
];
const button = (page, name) => page.getByRole("button", { name, exact: true });

async function danger(page) {
  const alert = page.getByRole("alert").first();
  await alert.waitFor();
  assert.equal(await alert.getAttribute("data-variant"), "danger");
  assert.equal(await alert.locator("svg[aria-hidden=true]").count(), 1);
  const tone = await alert.evaluate(element => {
    const style = getComputedStyle(element);
    return [style.borderTopWidth, style.backgroundColor, style.color, element.scrollWidth - element.clientWidth];
  });
  assert.equal(tone[0], "1px");
  assert.notEqual(tone[1], "rgba(0, 0, 0, 0)");
  assert.notEqual(tone[1], tone[2]);
  assert.ok(tone[3] <= 1);
}

async function resize(page, [, width, height, colorScheme]) {
  await page.setViewportSize({ width, height });
  await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
  await page.locator("html." + colorScheme).waitFor();
}
async function capture(page, name, variants = sizes) {
  for (const size of variants) {
    await resize(page, size);
    const file = name + size[0];
    const layout = await page.evaluate(async () => {
      await document.fonts.ready;
      await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
      const overflow = [];
      const targets = document.querySelectorAll("main, [role=dialog], form, nav, section, article, button, input, select, table");
      for (const node of targets) {
        const box = node.getBoundingClientRect();
        if (box.width === 0 || box.height === 0) continue;
        const wide = box.right > innerWidth + 2 || box.left < -2;
        const clipped = node.scrollWidth > node.clientWidth + 2 &&
          !["auto", "scroll"].includes(getComputedStyle(node).overflowX) && !node.matches("input,select");
        if ((wide || clipped) && !node.closest("[hidden]")) overflow.push({
          tag: node.tagName,
          name: (node.getAttribute("aria-label") || node.innerText || "").slice(0, 40),
          left: Math.round(box.left), right: Math.round(box.right),
          inner: node.clientWidth, content: node.scrollWidth,
        });
      }
      return { overflow, documentWidth: document.documentElement.scrollWidth };
    });
    captures.push({ file, ...layout });
    if (layout.documentWidth > size[1] + 1 || layout.overflow.length)
      failures.push({ file, ...layout });
    if (directory) await page.screenshot({ path: path.join(directory, file + ".png"), animations: "disabled" });
  }
  await resize(page, sizes[0]);
}

async function scenario(route, run, role = "Requestor") {
  const { page, state, context } = await mockedDesktop(browser, files, role, route);
  try {
    await run(page, state);
    assert.deepEqual(state.browserErrors, []);
    assert.deepEqual(state.unexpected, []);
    assert.equal(state.downloads, 0);
    console.log("Screen review passed", route.split("#")[0]);
  } catch (reason) {
    if (directory) await page.screenshot({ path: path.join(directory, "screen-failure.png") }).catch(() => undefined);
    console.error("At", route.split("#")[0], state.unexpected, state.browserErrors);
    throw reason;
  } finally { await context.close(); }
}

try {
  for (const [prefix, separator] of [["/reset-password", "#"], ["/auth/reset-password", "?"]]) {
    await scenario(prefix + separator + "email=casey%40example.test&token=reset-in-browser", async (page, state) => {
      await page.getByRole("heading", { name: "Set new password" }).waitFor();
      assert.equal(await page.evaluate(() => typeof window.DesktopBridge), "undefined");
      assert.equal(new URL(page.url()).hash + new URL(page.url()).search, "");
      assert.equal(await page.getByRole("link", { name: "Sign in" }).count(), 0);
      for (const field of await page.locator("input").all()) await field.fill("test".repeat(5));
      await button(page, "Reset password").click();
      await page.getByText(/You can close this tab/).waitFor();
      assert.deepEqual(state.allRequests, ["/api/auth/reset-password"]);
      if (separator === "#") await capture(page, "reset-browser", [sizes[0], sizes[2]]);
      assert.equal(await page.evaluate(() => JSON.stringify(localStorage).includes("reset-in-browser")), false);
    }, "WebBrowser");
  }
  for (const [route, name] of [
    ["/auth/login", "login"], ["/auth/register", "register"], ["/auth/forgot-password", "forgot"],
    ["/reset-password#email=casey%40example.test&token=offline", "reset"], ["/auth/reset-password", "reset-invalid"],
  ]) {
    await scenario(route, async page => {
      await page.getByRole("heading", { level: 2 }).waitFor();
      assert.equal(new URL(page.url()).hash, "");
      await capture(page, name);
      if (name === "reset-invalid") {
        await danger(page);
        assert.equal(await page.locator("input").count(), 0);
        await page.getByRole("link", { name: "Request reset link" }).waitFor();
      } else {
        await page.locator("button[type=submit]").click();
        await danger(page);
        await capture(page, name + "-error", [sizes[0], sizes[3]]);
        await page.locator("input").first().fill("example");
        assert.equal(await page.getByRole("alert").count(), 0);
      }
    }, null);
  }
  await scenario("/", async page => {
    await page.getByText("8 cores").waitFor();
    await button(page, "Share this PC").waitFor();
    await capture(page, "home");
    await resize(page, sizes[2]);
    await button(page, "Toggle navigation menu").click();
    await page.getByRole("navigation").waitFor();
    await capture(page, "mobile-menu", sizes.slice(2));
    await page.getByRole("button", { name: /Casey Martin/ }).click();
    await page.getByRole("menuitem", { name: "Update profile" }).waitFor();
    await capture(page, "menu", [sizes[0]]);
    await page.getByRole("menuitem", { name: "Theme" }).hover();
    await page.getByRole("menuitem", { name: "System" }).waitFor();
    await capture(page, "themes", [sizes[0]]);
    await page.getByRole("menuitem", { name: "Update profile" }).click();
    await page.getByLabel("First name").waitFor();
    await capture(page, "profile");
    await page.evaluate(() => {
      Object.defineProperty(navigator, "clipboard", { configurable: true, value: {
        async writeText(value) {
          if (!window.fixtureRuntime.attempted) {
            window.fixtureRuntime.attempted = true;
            throw new DOMException("Clipboard unavailable");
          }
          window.fixtureRuntime.copyOk = value === "offline-synthetic-copy-only";
        },
      } });
    });
    await button(page, "Copy API key").click();
    await danger(page);
    await capture(page, "api-key-error", [sizes[0], sizes[1]]);
    await button(page, "Copy API key").click();
    await button(page, "Key copied").waitFor();
    assert.ok(await page.evaluate(() => window.fixtureRuntime.copyOk));
    assert.doesNotMatch(await page.content(), /offline-synthetic-copy-only/);
    await capture(page, "api-key", [sizes[0]]);
  });
  await scenario("/finance", async (page, state) => {
    await button(page, "Top Up").waitFor();
    await capture(page, "finance");
    await button(page, "Top Up").click();
    await page.getByRole("dialog").getByText("Card information").waitFor();
    await page.getByLabel("Offline card component").waitFor();
    await capture(page, "topup");
    const cardTone = () => page.getByLabel("Offline card component").evaluate(node => getComputedStyle(node).color);
    const lightTone = await cardTone();
    await resize(page, sizes[1]);
    assert.notEqual(await cardTone(), lightTone);
    await page.evaluate(() => window.fixtureRuntime.cardError());
    await danger(page);
    await capture(page, "card-error", [sizes[0], sizes[3]]);
    await resize(page, sizes[0]);
    await page.keyboard.press("Escape");
    await page.getByRole("dialog").waitFor({ state: "hidden" });
    await button(page, "New Settlement").click();
    await page.getByRole("dialog").getByRole("combobox").selectOption("US");
    await capture(page, "country");
    state.failConnect = true;
    await button(page, "Continue to Stripe").click();
    await danger(page);
    await capture(page, "country-error", [sizes[0], sizes[3]]);
    state.failConnect = false;
    await button(page, "Continue to Stripe").click();
    await button(page, "Withdraw").waitFor();
    await capture(page, "withdraw");
    assert.ok(await page.getByRole("dialog").evaluate(node => node.contains(document.activeElement)));
    await page.keyboard.press("Escape");
    await page.getByRole("dialog").waitFor({ state: "hidden" });
    assert.equal(await page.getByRole("checkbox").count(), 0);
    assert.ok(await button(page, "Top Up").isEnabled());
    assert.equal(state.allRequests.some(request => /topup|settlement/i.test(request)), false);
    state.failSummary = true;
    await page.reload();
    await danger(page);
    await capture(page, "finance-error", [sizes[0], sizes[1]]);
    state.failSummary = false;
    await button(page, "Retry").click();
    await button(page, "Top Up").waitFor();
  });
  await scenario("/tasks", async (page, state) => {
    await page.getByText("Inference", { exact: true }).waitFor();
    state.emit("OnProgressUpdate", { subtask: state.provider, progress: 43 });
    await page.getByText("43%").waitFor();
    await capture(page, "tasks");
  });
} finally {
  await browser.close();
  if (directory) await writeFile(path.join(directory, "layouts.json"), JSON.stringify(captures, null, 2));
}
console.log("Inspected", captures.length, "layouts.");
assert.deepEqual(failures, [], "Overflow in " + failures.map(item => item.file).join(", "));
