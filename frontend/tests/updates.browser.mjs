import assert from "node:assert/strict";
import { mockedDesktop } from "./desktopHarness.mjs";

const button = (parent, name) => parent.getByRole("button", { name, exact: true });

export async function checkBackgroundUpdates(browser, files, required, shot) {
  const future = required.split(".").map((part, i) => i === 2 ? Number(part) + 1 : part).join(".");
  const desktop = { version: required, targetVersion: future, native: true, background: true };
  const official = `https://www.infinite-gpu.scalerize.fr/releases/stable/InfiniteGPU.Desktop-${required}-x64.msi`;
  const installer = bar => bar.getByRole("link", { name: `Download MSI ${required}`, exact: true });

  async function run(release, check, path = "/auth/login", role = null) {
    const { page, context, state } = await mockedDesktop(browser, files, role, path, false, release);
    try {
      const bar = page.getByRole("region", { name: "InfiniteGPU update" });
      const methods = () => page.evaluate(() => window.fixtureRuntime.transferCalls.map(call => call.method));
      const event = value => page.evaluate(next => window.fixtureRuntime.fire("updates:progress", next), value);
      const frame = () => page.evaluate(() => new Promise(resolve =>
        requestAnimationFrame(() => requestAnimationFrame(() => resolve()))));
      const fits = async () => {
        assert.ok(await bar.evaluate(node => node.scrollWidth <= node.clientWidth + 1 &&
          node.getBoundingClientRect().bottom <= window.innerHeight + 1), "Update bar must fit the viewport");
      };
      await check({ page, bar, event, methods, frame, fits });
      assert.deepEqual(state.browserErrors, []);
      assert.deepEqual(state.unexpected, []);
      assert.equal(state.downloads, 0);
    } finally { await context.close(); }
  }

  const windowsV1 = { ...desktop, windowsV1: true, version: "1.2.12.0", targetVersion: required };
  await run({ ...windowsV1, holdStatus: true }, async ({ page, bar, methods, event, fits }) => {
    const email = page.getByRole("textbox").first();
    await email.fill("casey@example.test");
    await page.waitForFunction(() => !!window.fixtureRuntime.resolveStatus);
    await shot(page, "windows-v1-before-update");
    await page.evaluate(() => window.fixtureRuntime.resolveStatus());
    await button(bar, "Cancel download").waitFor();
    await event({ sequence: 2, phase: "downloading", version: required, received: 5, total: 10 });
    await bar.getByText("50%").waitFor();
    assert.equal(await email.inputValue(), "casey@example.test");
    await fits();
    await shot(page, "windows-v1-download");
    await event({ sequence: 3, phase: "ready", version: required });
    await button(bar, "Restart to update").waitFor();
    assert.deepEqual(await methods(), ["updates:status", "updates:start"]);
    await shot(page, "windows-v1-ready");
  });
  await run({ ...windowsV1, updateStatus: { sequence: 5, phase: "ready", version: required } },
    async ({ page, bar, methods }) => {
      await page.getByRole("heading").first().waitFor();
      await button(bar, "Restart to update").waitFor();
      assert.deepEqual(await methods(), ["updates:status"]);
      assert.equal(new URL(page.url()).pathname, "/requests");
      await shot(page, "windows-v1-session");
    }, "/requests", "Provider");
  for (const [version, native] of [["1.0.16.0", false], ["1.2.1.0", true]]) {
    await run({ ...windowsV1, version, native, updateStatus: { sequence: 1, phase: "ready", version: required } },
      async ({ page, bar, methods, fits }) => {
        await page.getByRole("textbox").first().waitFor();
        assert.equal(await installer(bar).getAttribute("href"), official);
        assert.equal(await page.getByRole("dialog").count(), 0);
        assert.deepEqual(await methods(), native ? ["updates:status"] : []);
        await fits();
        await shot(page, "windows-manual-" + version);
      });
  }

  await run(desktop, async ({ page, bar, methods, event, frame, fits }) => {
    const email = page.getByRole("textbox").first();
    await email.fill("casey@example.test");
    await page.waitForFunction(() => window.fixtureRuntime.transferCalls.length === 1);
    await event({ sequence: 1, phase: "checking" });
    await event({ sequence: 2, phase: "error", error: "network" });
    await frame();
    assert.equal(await bar.count(), 0, "A routine native check must be silent");
    await event({ sequence: 3, phase: "downloading", version: future, received: 10, total: 40 });
    await bar.getByText("25%").waitFor();
    assert.ok(await email.evaluate(node => node === document.activeElement));
    assert.equal(await email.inputValue(), "casey@example.test");
    await shot(page, "background-downloading");
    await page.setViewportSize({ width: 320, height: 600 });
    await fits();
    const toggle = button(bar, "Show update details");
    await toggle.focus();
    await page.keyboard.press("Enter");
    await bar.getByText("10 B of 40 B").waitFor();
    await page.keyboard.press("Escape");
    assert.ok(await toggle.evaluate(node => document.activeElement === node));
    await event({ sequence: 4, phase: "verifying", version: future });
    await bar.getByText("Verifying update…", { exact: true }).waitFor();
    await event({ sequence: 5, phase: "ready", version: future });
    const restart = button(bar, "Restart to update");
    await restart.waitFor();
    await fits();
    assert.deepEqual(await methods(), ["updates:status"]);
    assert.equal(await page.getByRole("dialog").count(), 0);
    await shot(page, "background-ready");
    await page.evaluate(() => { window.fixtureRuntime.openUpdate = { phase: "ready", error: "install" }; });
    await restart.click();
    await bar.getByRole("alert").getByText(/couldn’t finish the update/).waitFor();
    assert.equal(await bar.getByRole("link").count(), 0, "Never offer the version already installed");
    await fits();
    await shot(page, "background-install-error");
    await page.evaluate(() => { window.fixtureRuntime.openUpdate = { phase: "opened" }; });
    await restart.click();
    await bar.getByText("Restarting InfiniteGPU…", { exact: true }).waitFor();
    assert.equal(await restart.count(), 0);
    assert.equal(await installer(bar).count(), 0);
    assert.deepEqual(await methods(), ["updates:status", "updates:open", "updates:open"]);
  });

  const untrusted = "https://untrusted.invalid/installer.msi";
  // A development build of the current native bridge exercises the pinned installer on install failure.
  await run({ version: "0.0.0.0", targetVersion: required, native: true, background: true,
    updateStatus: { sequence: 7, phase: "error", error: "install", version: required, downloadUrl: untrusted } },
    async ({ page, bar, methods, fits, frame, event }) => {
      await page.getByRole("textbox").first().waitFor();
      await bar.getByText("Quit InfiniteGPU from the system tray before opening the MSI.").waitFor();
      const link = installer(bar);
      assert.equal(await button(bar, "Restart to update").count(), 0);
      assert.equal(await button(bar, "Open installer").count(), 0);
      assert.equal(await link.getAttribute("href"), official);
      assert.equal(await link.getAttribute("target"), "_blank");
      assert.match(await link.getAttribute("rel"), /noopener/);
      assert.match(await link.getAttribute("rel"), /noreferrer/);
      assert.doesNotMatch(await bar.innerHTML(), /untrusted\.invalid/);
      await fits();
      await shot(page, "download-manual");

      // Intercept the new window at context level, including its very first request.
      let request;
      const context = page.context();
      await context.route(official, route => {
        request = route.request();
        return route.fulfill({ contentType: "text/html", body: "<title>Offline MSI link</title>" });
      });
      const [popup] = await Promise.all([context.waitForEvent("page", { timeout: 7500 }), link.click()]);
      await popup.waitForLoadState("domcontentloaded");
      assert.equal(await popup.title(), "Offline MSI link");
      assert.equal(await popup.evaluate(() => window.opener), null);
      assert.equal(request.method(), "GET");
      assert.equal(request.url(), official);
      assert.equal(request.headers().referer, undefined);
      assert.equal(request.headers().authorization, undefined);
      await popup.close();

      await page.evaluate(() => {
        Object.defineProperty(navigator, "clipboard", {
          configurable: true, value: { writeText: async value => { window.fixtureRuntime.copiedUrl = value; } },
        });
      });
      await button(bar, "Copy link").click();
      await button(bar, "Link copied").waitFor();
      assert.equal(await page.evaluate(() => window.fixtureRuntime.copiedUrl), official);
      await page.setViewportSize({ width: 320, height: 600 });
      await page.emulateMedia({ colorScheme: "dark" });
      await page.locator("html.dark").waitFor();
      await frame();
      await fits();
      assert.ok(await link.evaluate(node => node.getBoundingClientRect().bottom <= innerHeight));
      assert.ok(await bar.evaluate(node => [...node.querySelectorAll("div")].every(box => box.scrollWidth <= box.clientWidth + 1)));
      await shot(page, "download-manual-mobile");

      await page.evaluate(() => {
        navigator.clipboard.writeText = async () => { throw new DOMException("Denied", "NotAllowedError"); };
      });
      await button(bar, "Link copied").click();
      const address = bar.getByRole("textbox", { name: "Download link" });
      await address.waitFor();
      assert.equal(await address.inputValue(), official);
      assert.ok(await address.evaluate(field => field.readOnly && document.activeElement === field &&
        field.selectionStart === 0 && field.selectionEnd === field.value.length));
      assert.ok(await address.evaluate(field => field.scrollHeight <= field.clientHeight + 1 &&
        field.scrollWidth <= field.clientWidth + 1 && field.getBoundingClientRect().bottom < innerHeight),
        "Even when copying is denied, the entire official URL must remain visible");
      await fits();
      await shot(page, "download-manual-copy-denied");
      assert.deepEqual(await methods(), ["updates:status"], "Manual actions must not start a native update");
      await event({ sequence: 8, phase: "error", error: "install", downloadUrl: untrusted });
      await frame();
      assert.equal(await link.getAttribute("href"), official);
      await button(bar, "Retry download").waitFor();
      await event({ sequence: 9, phase: "error", error: "install: " + untrusted });
      await bar.getByRole("alert").waitFor();
      assert.equal(await address.count(), 0);
      assert.doesNotMatch(await bar.innerHTML(), /untrusted\.invalid/);
      assert.equal(await bar.getByRole("link").count(), 0, "Only the known install error offers the pinned MSI");
    });

  const later = future.split(".").map((part, i) => i === 2 ? Number(part) + 1 : part).join(".");
  await run({ ...desktop, version: future, targetVersion: later,
    updateStatus: { sequence: 1, phase: "ready", version: later, error: "install" } },
    async ({ bar }) => {
      await button(bar, "Restart to update").waitFor();
      assert.equal(await bar.getByRole("link").count(), 0, "Never link to an earlier desktop release");
    });

  const development = { version: "0.0.0.0", native: true, targetVersion: required };
  await run({ ...development, holdStatus: true, updateStatus: { sequence: 4, phase: "idle" } },
    async ({ page, bar, methods, event, frame }) => {
      await page.waitForFunction(() => !!window.fixtureRuntime.resolveStatus);
      await event({ sequence: 2, phase: "downloading", received: 5, total: 10 });
      await event({ sequence: 3, phase: "canceling" });
      await event({ sequence: 4, phase: "idle" });
      await page.evaluate(() => window.fixtureRuntime.resolveStatus());
      await button(bar, "Download update").waitFor();
      await frame();
      assert.deepEqual(await methods(), ["updates:status"], "A canceled download must stay canceled");
    });

  await run({ ...development, holdStatus: true }, async ({ page, bar, event, methods, frame }) => {
    await page.waitForFunction(() => !!window.fixtureRuntime.resolveStatus);
    await event({ sequence: 2, phase: "ready", version: required });
    await page.evaluate(() => window.fixtureRuntime.resolveStatus());
    await button(bar, "Open installer").waitFor();
    await frame();
    assert.deepEqual(await methods(), ["updates:status"], "Stale idle reply cannot restart a finished download");
    await page.getByRole("link", { name: "Forgot password?" }).click();
    await bar.waitFor({ state: "detached" });
    await page.goBack();
    await button(bar, "Open installer").waitFor();
    assert.deepEqual(await methods(), ["updates:status"]);
    await event({ sequence: 3, phase: "error", error: "install" });
    await button(bar, "Retry download").waitFor();
    assert.equal(await installer(bar).getAttribute("href"), official);
    await button(bar, "Retry download").click();
    await button(bar, "Cancel download").waitFor();
    assert.equal(await installer(bar).count(), 0);
  });

  await run({ ...desktop, updateStatus: { sequence: 1, phase: "downloading", version: future } },
    async ({ page, bar, methods, event }) => {
      await button(bar, "Cancel download").focus();
      await page.keyboard.press("Enter");
      await button(bar, "Download update").waitFor();
      assert.ok(await button(bar, "Show update details").evaluate(node => document.activeElement === node));
      await button(bar, "Download update").click();
      await event({ sequence: 4, phase: "ready", version: future });
      await button(bar, "Restart to update").waitFor();
      assert.deepEqual(await methods(), ["updates:status", "updates:cancel", "updates:start"]);
    });

  await run({ ...desktop, updateStatus: { sequence: 9, phase: "ready", version: future, error: "install" } },
    async ({ bar, methods, frame }) => {
      await bar.getByRole("alert").getByText(/couldn’t finish the update/).waitFor();
      await button(bar, "Restart to update").waitFor();
      await frame();
      assert.deepEqual(await methods(), ["updates:status"], "Never loop on a failed installation");
    });

  await run({ ...development, statusError: true }, async ({ page, bar, methods, event }) => {
    await bar.getByRole("alert").waitFor();
    assert.doesNotMatch(await page.locator("body").textContent(), /Synthetic private/);
    assert.deepEqual(await methods(), ["updates:status"]);
    await button(bar, "Retry download").click();
    await event({ sequence: 2, phase: "error", error: "Synthetic private update failure" });
    await bar.getByRole("alert").waitFor();
    assert.doesNotMatch(await bar.textContent(), /Synthetic private/);
    assert.equal(await page.getByRole("link", { name: "Download for Windows" }).count(), 0);
  });

  await run({ missingVersion: true }, async ({ page, bar, methods }) => {
    await page.getByRole("textbox").first().waitFor();
    assert.equal(await bar.count(), 0);
    assert.deepEqual(await methods(), []);
    await shot(page, "unavailable-host");
  });

  for (const [path, shell] of [["/auth/forgot-password", development], ["/auth/reset-password", development],
    ["/reset-password", development]]) {
    await run(shell, async ({ page, bar, methods, frame }) => {
      await page.getByRole("heading").first().waitFor();
      await frame();
      assert.equal(await bar.count(), 0);
      assert.equal(await page.getByRole("dialog").count(), 0);
      assert.deepEqual(await methods(), []);
    }, path);
  }
  console.log("Background updates passed, including out-of-order status, opt-in restart, retry and recovery routes.");
}
