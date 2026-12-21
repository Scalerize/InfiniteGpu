import assert from "node:assert/strict";
import { mockedDesktop } from "./desktopHarness.mjs";

const button = (parent, name) => parent.getByRole("button", { name, exact: true });

export async function checkBackgroundUpdates(browser, files, required, shot) {
  const future = required.split(".").map((part, i) => i === 2 ? Number(part) + 1 : part).join(".");
  const desktop = { version: required, targetVersion: future, native: true, background: true };

  async function run(release, check, path = "/auth/login") {
    const { page, context, state } = await mockedDesktop(browser, files, null, path, false, release);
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
    await fits();
    await shot(page, "background-install-error");
    await page.evaluate(() => { window.fixtureRuntime.openUpdate = { phase: "opened" }; });
    await restart.click();
    await bar.getByText("Restarting InfiniteGPU…", { exact: true }).waitFor();
    assert.equal(await restart.count(), 0);
    assert.deepEqual(await methods(), ["updates:status", "updates:open", "updates:open"]);
  });

  const old = { version: "1.1.1.0", native: true, targetVersion: required };
  await run({ ...old, holdStatus: true, updateStatus: { sequence: 4, phase: "idle" } },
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

  await run({ ...old, holdStatus: true }, async ({ page, bar, event, methods, frame }) => {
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

  await run({ ...old, statusError: true }, async ({ page, bar, methods, event }) => {
    await bar.getByRole("alert").waitFor();
    assert.doesNotMatch(await page.locator("body").textContent(), /Synthetic private/);
    assert.deepEqual(await methods(), ["updates:status"]);
    await button(bar, "Retry download").click();
    await event({ sequence: 2, phase: "error", error: "Synthetic private update failure" });
    await bar.getByRole("alert").waitFor();
    assert.doesNotMatch(await bar.textContent(), /Synthetic private/);
    assert.equal(await page.getByRole("link", { name: "Download for Windows" }).count(), 0);
  });

  for (const [path, shell] of [["/auth/forgot-password", old], ["/auth/reset-password", old],
    ["/reset-password", old], ["/auth/login", { missingVersion: true }]]) {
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
