import assert from "node:assert/strict";
import path from "node:path";
import { mockedDesktop, origin } from "./desktopHarness.mjs";
import { checkLoadingThemes, contrast } from "./loading.browser.mjs";

export async function phoneLoading(browser, files, directory) {
  const { context, page, state } = await mockedDesktop(browser, files, "Provider", "/settings", false,
    { mobile: true, version: "2.0.0.0", native: true });
  try {
    const viewport = { width: 390, height: 844 };
    const shot = async name => {
      assert.equal(await page.locator("html").getAttribute("data-device-kind"), "phone");
      assert.equal(await page.getByText(/New task|New request|New studio|New template/).count(), 0);
      assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), name);
      if (directory)
        await page.screenshot({ path: path.join(directory, "android-" + name + ".png"), animations: "disabled" });
    };
    await page.setViewportSize(viewport);
    await checkLoadingThemes({ page, state, shot, restoreViewport: viewport });
    await page.getByText("Compute charge", { exact: true }).waitFor();
    assert.equal(await page.getByRole("button", { name: /Top up|Settlement|Stripe|Withdraw/i }).count(), 0);
    assert.equal(state.allRequests.some(url => /finance\/(?:connect|topup|settlement)/.test(url)), false);
    await shot("finance-readonly");
    const task = state.activity[0];
    const filter = new URLSearchParams({ tab: "activity", key: task.keyId, template: task.templateId });
    await page.goto(origin + "/api-access?" + filter.toString());
    await page.getByRole("button", { name: task.name }).waitFor();
    await page.getByRole("button", { name: "Product image" }).waitFor();
    assert.equal(await page.getByRole("button", { name: "Manual retry" }).count(), 0);
    await shot("activity-filtered");
    filter.set("key", crypto.randomUUID());
    await page.goto(origin + "/api-access?" + filter.toString());
    await page.getByText("No API runs match this view", { exact: true }).waitFor();
    await shot("activity-empty");
    assert.equal(state.creates.length, 0);
    assert.equal(state.remembered, true);
    assert.deepEqual(state.unexpected, []);
    assert.deepEqual(state.browserErrors, []);
    console.log("PASS Android loading in both themes, API activity scoped by key and template, read-only finance.");
  } finally { await context.close(); }
}

/** Drive the shared React screens as a phone. Keep every service, socket and native call in the fixture. */
export async function phoneProvider(browser, files, directory) {
  const { context, page, state } = await mockedDesktop(browser, files, "Provider", "/settings", false,
    { mobile: true, version: "2.0.0.0", native: true, background: true });
  const role = (type, name) => page.getByRole(type, { name, exact: typeof name === "string" });
  const button = name => role("button", name);
  const dialog = page.getByRole("dialog");
  const capture = async name => {
    await page.evaluate(() => document.fonts.ready);
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), name);
    if (directory)
      await page.screenshot({ path: path.join(directory, "android-provider-" + name + ".png"), animations: "disabled" });
  };
  const sharing = async () => page.evaluate(() => {
    const { changes, status } = window.fixtureRuntime;
    return { changes, status };
  });
  try {
    await page.setViewportSize({ width: 390, height: 844 });
    await page.emulateMedia({ colorScheme: "dark", reducedMotion: "reduce" });
    await page.locator("html.dark").waitFor();
    const open = button("Share this phone");
    await open.click();
    await button(/^Custom/).click();
    const field = name => role("spinbutton", name);
    const start = button("Start sharing");
    await field("RAM").fill("9");
    assert.equal(await field("RAM").getAttribute("aria-invalid"), "true");
    assert.ok(await start.isDisabled());
    await field("RAM").and(page.locator(":focus")).waitFor();
    const hint = dialog.getByText("1–8 GiB", { exact: true });
    for (const width of [320, 390]) {
      await page.setViewportSize({ width, height: width === 320 ? 740 : 844 });
      for (const colorScheme of ["light", "dark"]) {
        await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
        await page.locator("html." + colorScheme).waitFor();
        const ratio = await contrast(hint, "phone RAM limit", colorScheme);
        console.log("PASS Android limit contrast", width, colorScheme, ratio.toFixed(3));
        await capture("invalid-capacity-" + colorScheme + "-" + width);
      }
    }
    await field("RAM").fill("3");
    await field("Disk cache").fill("12");
    await field("CPU threads").fill("2");
    await role("checkbox", /Allow direct connections/).uncheck();
    await role("checkbox", /Use my GPU or NPU/).uncheck();
    await field(/Minimum reference rate/).fill("0.125");
    await button(/^Light/).click();
    await button(/^Custom/).click();
    assert.equal(await field("RAM").inputValue(), "3");
    await capture("manual-limits");
    // A native update commits immediately before the WebView submits its stale generation.
    await start.evaluate(element => element.addEventListener("click", () => {
      window.fixtureRuntime.status.generation++;
    }, { capture: true, once: true }));
    await start.click();
    await dialog.getByText(/Could not save your limits/).waitFor();
    const conflict = await sharing();
    assert.equal(conflict.status.enabled, false);
    assert.equal(conflict.changes.length, 1);
    assert.equal(conflict.changes[0].generation + 1, conflict.status.generation);
    assert.equal(await field("Disk cache").inputValue(), "12");
    assert.equal(await field(/Minimum reference rate/).inputValue(), "0.125");
    await start.scrollIntoViewIfNeeded();
    await capture("generation-conflict");
    await start.click();
    await dialog.waitFor({ state: "detached" });
    const active = await sharing();
    assert.equal(active.changes.length, 2);
    assert.equal(active.changes[1].generation, conflict.status.generation);
    assert.deepEqual(active.changes[1].preferences, {
      ramGiB: 3, cacheGiB: 12, threads: 2, accelerators: false, direct: false,
      minimumGrossHourly: 0.125, consentVersion: 2,
    });
    await context.setOffline(true);
    await page.waitForFunction(() => !navigator.onLine);
    await button("Stop sharing").click();
    await open.waitFor();
    assert.equal((await sharing()).status.enabled, false);
    await capture("offline-stop");
    await context.setOffline(false);
    await page.waitForFunction(() => navigator.onLine);
    await page.evaluate(() => window.fixtureRuntime.fire("app:resume"));
    await button("Edit sharing limits").click();
    await button("Save changes").waitFor();
    assert.equal(await field("RAM").inputValue(), "3");
    assert.equal((await sharing()).changes.length, 3);
    await page.keyboard.press("Escape");
    await dialog.waitFor({ state: "detached" });
    await button("Edit sharing limits").and(page.locator(":focus")).waitFor();

    await page.emulateMedia({ colorScheme: "light", reducedMotion: "reduce" });
    await page.setViewportSize({ width: 320, height: 740 });
    const [phone, pc, retired] = state.devices;
    Object.assign(phone, { deviceKind: "phone", operatingSystem: "android", connected: true, busy: true });
    Object.assign(state.provider, { deviceId: phone.id, progress: 18, estimatedEarnings: 0.065 });
    state.history = state.history.filter(row => !row.personal);
    const count = total => page.getByText(total + (total === 1 ? " subtask" : " subtasks"), { exact: true }).waitFor();
    const device = role("combobox", "Device");
    const choose = async name => {
      await device.click();
      await role("option", name).click();
    };
    const pages = [];
    let repeat = true;
    await page.route("**/api/subtasks/devices?*", async route => {
      const request = route.request();
      if (request.method() !== "GET") return route.fallback();
      const params = new URL(request.url()).searchParams;
      const cursor = params.get("after");
      pages.push(cursor);
      assert.equal(params.get("identifier"), "local-desktop");
      assert.ok(pages.length <= 12, "Unbounded device pagination");
      return route.fulfill({ json: cursor
        ? { items: [pc, retired], next: repeat ? cursor : null }
        : { items: [phone], next: phone.id },
        headers: { "Access-Control-Allow-Origin": origin, "Access-Control-Allow-Credentials": "true" } });
    });
    await page.goto(origin + "/tasks?device=this");
    await role("link", "View tasks on all my devices").waitFor();
    assert.deepEqual(pages, [null, phone.id, null, phone.id]);
    await capture("repeated-cursor");
    repeat = false;
    await button("Retry").click();
    await count(3);
    assert.deepEqual(pages.slice(-2), [null, phone.id]);
    const running = button(/Inference.*Atlas.*Running/);
    await running.click();
    const details = page.locator("dl").filter({ hasText: state.provider.id });
    await details.getByText("Atlas", { exact: true }).waitFor();
    await details.getByText("$0.065", { exact: true }).scrollIntoViewIfNeeded();
    await capture("phone-active");
    // Reconcile a completion missed in the background without any SignalR event.
    Object.assign(state.provider, { status: "Completed", progress: 100, durationSeconds: 12,
      completedAtUtc: new Date().toISOString(), costUsd: 0.042 });
    await page.evaluate(() => window.fixtureRuntime.fire("app:resume"));
    await details.getByText("$0.042", { exact: true }).scrollIntoViewIfNeeded();
    assert.equal(await details.getByText("Estimated earnings", { exact: true }).count(), 0);
    await capture("phone-completed");
    await device.click();
    await role("option", "Nova · Offline").waitFor();
    await capture("picker");
    await page.keyboard.press("Escape");
    await device.and(page.locator(":focus")).waitFor();
    await choose("Orion");
    await count(1);
    assert.equal(new URL(page.url()).searchParams.get("device"), pc.id);
    await button(/Training.*Orion.*Succeeded/).click();
    await page.locator("dl").getByText("$0.00381", { exact: true }).scrollIntoViewIfNeeded();
    assert.equal(await page.getByText("$0.042", { exact: true }).count(), 0);
    await capture("pc-completed");
    await choose("Nova · Offline");
    await count(1);
    await button("My workloads").click();
    await role("heading", "No personal workloads").waitFor();
    await capture("offline-device-empty");
    await button("Show all tasks").click();
    await count(1);
    await page.goto(origin + "/tasks?device=" + crypto.randomUUID());
    await role("heading", "This device isn’t on your account").waitFor();
    assert.doesNotMatch(await page.locator("main").textContent(), /private parameters|\$0.042|\$0.00381/);
    await capture("device-missing");
    await role("link", "View all devices").click();
    await count(5);
    assert.equal(state.creates.length, 0);
    assert.deepEqual(state.unexpected, []);
    assert.deepEqual(state.browserErrors, []);
    console.log("PASS Android stale sharing generation, offline stop, cursor guard, per-device earnings and resume.");
  } finally { await context.close(); }
}
