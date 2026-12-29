import assert from "node:assert/strict";
import { mkdir } from "node:fs/promises";
import path from "node:path";
import { launch, mockedDesktop, origin, revision } from "./desktopHarness.mjs";
import { phoneLoading, phoneProvider } from "./mobileProvider.mjs";

const { browser, files } = await launch();
const directory = process.env.IG_SCREENSHOTS;
if (directory) await mkdir(directory, { recursive: true });

async function checkCenteredIcons(container, names) {
  for (const name of names) {
    const button = container.getByRole("button", { name, exact: true }).first();
    const box = await button.boundingBox();
    const icon = await button.locator("svg").boundingBox();
    assert.ok(box && icon, name + " should show an icon");
    const dx = icon.x + icon.width / 2 - (box.x + box.width / 2);
    const dy = icon.y + icon.height / 2 - (box.y + box.height / 2);
    assert.ok(Math.abs(dx) < 1 && Math.abs(dy) < 1, name + " icon should be centered");
  }
}

async function phoneRequests(nativeFileSave) {
  const { context, page, state } = await mockedDesktop(browser, files, "Provider", "/requests", false,
    { mobile: true, version: "2.0.0.0", nativeFileSave });
  const dialog = page.getByRole("dialog");
  const button = (name, root = page) => root.getByRole("button", { name, exact: true });
  const capture = async name => {
    if (directory) await page.screenshot({ path: path.join(directory, name + ".png"), animations: "disabled" });
  };
  try {
    await page.setViewportSize({ width: 390, height: 844 });
    await button("Image classifier").click();
    const checkpoint = button("Download checkpoint", dialog);
    await checkpoint.waitFor();
    await checkCenteredIcons(dialog, ["Close subtasks dialog"]);
    await checkpoint.click();
    if (!nativeFileSave) {
      await dialog.getByText("Couldn’t save the file. Try again.", { exact: true }).waitFor();
      assert.deepEqual(await page.evaluate(() => window.fixtureRuntime.transferCalls), []);
      await capture("android-save-unavailable");
    } else {
      await dialog.getByText("Saving…", { exact: true }).waitFor();
      const progress = (phase, id) => page.evaluate(({ phase, id }) => {
        const host = window.fixtureRuntime;
        host.fire("files:progress", { id: id ?? host.fileId, phase, received: 7, total: 10 });
      }, { phase, id });
      const canceled = await page.evaluate(() => window.fixtureRuntime.fileId);
      await progress("downloading");
      await dialog.getByText("70%", { exact: true }).waitFor();
      await capture("android-checkpoint-progress");
      await button("Cancel", dialog).click();
      await checkpoint.click();
      await dialog.getByText("Saving…", { exact: true }).waitFor();
      await progress("saved", canceled);
      assert.equal(await dialog.getByText("Saved", { exact: true }).count(), 0);
      await progress("saved");
      await dialog.getByText("Saved", { exact: true }).waitFor();
      await capture("android-checkpoint-saved");
      const calls = await page.evaluate(() => window.fixtureRuntime.transferCalls);
      assert.deepEqual(calls.map(c => c.method), ["files:save", "files:cancel", "files:save"]);
      assert.equal(calls[0].payload.id, calls[1].payload.id);
      assert.notEqual(calls[0].payload.id, calls[2].payload.id);
      assert.equal(calls[0].payload.reference, calls[2].payload.reference);
      assert.ok(calls[0].payload.reference.startsWith("/api/tasks/artifact?"));
      assert.doesNotMatch(JSON.stringify(calls), /https?:|sig=|offline-test-token/);
      await page.keyboard.press("Escape");
      await dialog.waitFor({ state: "detached" });
      await button("Image classifier").and(page.locator(":focus")).waitFor();
      await button("Story generator").click();
      await dialog.getByText("Layers 1–15").waitFor();
      state.emit("OnProgressUpdate", {
        subtask: { id: state.rows.get(state.live.id)[1].id, taskId: state.live.id },
        progress: 45, language: { phase: "inference", completed: 2, total: 4, text: " time in", version: 0 },
        lastHeartbeatAtUtc: new Date().toISOString(),
      });
      await dialog.getByText(" time in", { exact: true }).waitFor();
      await capture("android-live-request");
      await page.keyboard.press("Escape");
      await dialog.waitFor({ state: "detached" });
      await button("Story generator").and(page.locator(":focus")).waitFor();
      await button("Stop task").click();
      await button("Keep running").click();
      assert.equal(state.live.status, "InProgress");
      await button("Stop task").click();
      await capture("android-stop-existing-request");
      await button("Confirm stop").click();
      await button("Confirm stop").waitFor({ state: "detached" });
      assert.equal(state.live.status, "Failed");
      assert.equal(state.allRequests.filter(url => url.endsWith("/cancel")).length, 1);
    }
    assert.equal(state.downloads, 0);
    assert.equal(state.creates.length, 0);
    assert.deepEqual(state.browserErrors, []);
    assert.deepEqual(state.unexpected, []);
    console.log("PASS Android request history and native save capability", nativeFileSave);
  } finally { await context.close(); }
}

async function editExistingTemplate(page, state, checkWidth, key) {
  const id = crypto.randomUUID();
  const template = { id, name: "Phone captions", keyId: key.id, revision: 1, state: "Published",
    publishedVersion: 1, latestVersion: 1, updatedAtUtc: new Date().toISOString(), runs: 0 };
  state.templates.push(template);
  state.definitions.set(id, [{
    source: "pipeline", model: "HuggingFaceTB/SmolVLM-256M-Instruct", revision,
    pipeline: "image-text-to-text", target: "Mixed", maxCostUsd: 0.015, maxItems: 5,
    inputs: [{ name: "image", kind: "image", format: "png,jpg", maxBytes: 16777216 },
      { name: "prompt", kind: "text", optional: true, fixed: "Describe this picture." }],
    outputs: [{ name: "text", kind: "text" }],
  }]);
  key.templates = 1;
  await page.goto(origin + "/api-access");
  const dialog = page.getByRole("dialog");
  const button = name => page.getByRole("button", { name, exact: true });
  await button("More actions for Phone captions").click();
  await page.getByRole("menuitem", { name: "Change key" }).waitFor();
  assert.equal(await page.getByRole("menuitem", { name: /Duplicate|Copy template/ }).count(), 0);
  await page.keyboard.press("Escape");
  await button("Details").click();
  await button("Edit as new version").click();
  assert.ok(await dialog.getByRole("radio", { name: "Mixed", exact: true }).isChecked());
  assert.equal(await dialog.getByRole("button", { name: "Previous", exact: true }).count(), 0);
  await button("Next").click();
  assert.equal(await dialog.getByLabel("Template name").inputValue(), template.name);
  await button("Next").click();
  const prompt = dialog.getByLabel("Prompt (optional)");
  assert.equal(await prompt.inputValue(), "Describe this picture.");
  await prompt.fill("Summarize in a sentence.");
  await checkWidth("android-existing-template");
  await button("Next").click();
  await button("Save version").click();
  await dialog.waitFor({ state: "detached" });
  await page.getByText("Draft v2", { exact: true }).waitFor();
  assert.deepEqual(state.templates.map(item => item.id), [id]);
  assert.equal(template.publishedVersion, 1);
  assert.equal(template.keyId, key.id);
  const [original, draft] = state.definitions.get(id);
  assert.equal(original.inputs[1].fixed, "Describe this picture.");
  assert.equal(draft.inputs[1].fixed, "Summarize in a sentence.");
  assert.equal(draft.target, "Mixed");
  assert.equal(state.creates.length, 0);
  await page.getByRole("link", { name: "API keys", exact: true }).click();
  return template;
}

async function phoneKeys(page, state, checkWidth) {
  const dialog = page.getByRole("dialog");
  const click = (name, root = page) => root.getByRole("button", { name, exact: true }).click();
  const finish = async () => {
    await dialog.getByText("Save your API key").waitFor();
    assert.equal(await dialog.locator("textarea").inputValue(), "offline-synthetic-copy-only");
    await click("Done", dialog);
    await dialog.waitFor({ state: "detached" });
    assert.doesNotMatch(await page.content(), /offline-synthetic-copy-only/);
    assert.doesNotMatch(await page.evaluate(() => JSON.stringify([localStorage, sessionStorage])), /offline-synthetic-copy-only/);
  };
  await click("Create API key");
  const name = dialog.getByLabel("Key name");
  await name.fill("Phone client");
  await dialog.getByLabel(/Monthly limit/).fill("12.50");
  assert.equal(await dialog.getByRole("radio", { name: /Assigned templates/ }).isChecked(), true);
  await checkWidth("android-key-setup");
  await click("Create key", dialog);
  await finish();
  assert.equal(state.keys.length, 1);
  const original = state.keys[0];
  const template = await editExistingTemplate(page, state, checkWidth, original);
  await click("Rotate", page.getByRole("article").filter({ hasText: original.prefix }));
  await click("Create replacement", dialog);
  await finish();
  assert.equal(state.keys.length, 2);
  assert.equal(original.isActive, true);
  assert.equal(template.keyId, original.id);
  const replacement = state.keys[0];
  assert.equal(replacement.rotatedFromId, original.id);
  await click("Finish rotation");
  await checkWidth("android-key-switch");
  await click("Switch and revoke", dialog);
  await dialog.waitFor({ state: "detached" });
  assert.equal(original.isActive, false);
  assert.equal(replacement.isActive, true);
  assert.equal(template.keyId, replacement.id);
  await click("Revoke", page.getByRole("article").filter({ hasText: replacement.prefix }));
  await click("Revoke key", dialog);
  await dialog.waitFor({ state: "detached" });
  assert.equal(replacement.isActive, false);
  assert.equal(template.keyId, null);
  assert.equal(template.state, "Paused");
  console.log("PASS Android edited one existing template, preserved its destination and rotated then revoked its key.");
}

async function expiredPhoneSession() {
  const { context, page, state } = await mockedDesktop(browser, files, "Provider", "/requests", false,
    { mobile: true, native: true, expired: true, version: "2.0.0.0" });
  try {
    await page.setViewportSize({ width: 390, height: 844 });
    await page.waitForURL("**/auth/login");
    await page.getByRole("button", { name: "Sign in", exact: true }).waitFor();
    await page.waitForFunction(() => window.fixtureRuntime.authenticated.at(-1) === false);
    assert.ok(state.allRequests.includes("/api/tasks/my-tasks"));
    assert.equal(await page.evaluate(() => window.fixtureRuntime.status.signedIn), false);
    assert.equal(await page.getByText(/Story generator|Casey Martin|Image classifier/).count(), 0);
    assert.doesNotMatch(await page.evaluate(() => JSON.stringify([localStorage, sessionStorage])),
      /infinitegpu\.auth\.(user|token)|Story generator|Casey Martin/);
    if (directory) await page.screenshot({ path: path.join(directory, "android-session-expired.png"), animations: "disabled" });
    assert.deepEqual(state.browserErrors, []);
    assert.deepEqual(state.unexpected, []);
    console.log("PASS Android expired session cleared in both the WebView and the phone bridge.");
  } finally { await context.close(); }
}

async function verifyPhone() {
  const { context, page, state } = await mockedDesktop(browser, files, "Provider", "/", false,
    { mobile: true, version: "1.0.0", native: true, background: true });
  const button = name => page.getByRole("button", { name, exact: typeof name === "string" });
  const dialog = page.getByRole("dialog");
  const checkWidth = async name => {
    await page.evaluate(() => document.fonts.ready);
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), name);
    if (directory) await page.screenshot({ path: path.join(directory, name + ".png"), animations: "disabled" });
  };
  const hostOnly = async () => {
    assert.equal(await page.locator("html").getAttribute("data-device-kind"), "phone");
    assert.equal(await page.evaluate(() => localStorage.getItem("infinitegpu.auth.token")), null);
    assert.deepEqual(await page.evaluate(() => window.fixtureRuntime.transferCalls), []);
    assert.equal(await page.getByText(/Download for Windows|Download MSI|New request|New studio|New template/).count(), 0);
  };
  try {
    await page.setViewportSize({ width: 320, height: 720 });
    await button("Share this phone").waitFor();
    const local = button(/Atlas.*This phone/);
    await local.waitFor();
    await local.locator("svg.lucide-smartphone").waitFor();
    await button(/Orion.*Windows PC/).locator("svg.lucide-monitor").waitFor();
    await checkWidth("android-home-320");
    const menu = button("Toggle navigation menu");
    await page.keyboard.press("Tab");
    await menu.and(page.locator(":focus-visible")).waitFor();
    for (const colorScheme of ["dark", "light"]) {
      await page.emulateMedia({ colorScheme });
      await page.locator("html." + colorScheme).waitFor();
      const outline = await menu.evaluate(element => {
        const style = getComputedStyle(element);
        return [style.outlineWidth, style.outlineStyle, style.outlineOffset];
      });
      assert.deepEqual(outline, ["2px", "solid", "2px"]);
      await checkWidth("android-menu-focus-320-" + colorScheme);
    }
    await page.keyboard.press("Enter");
    const navigation = page.getByRole("navigation", { name: "Main" });
    await navigation.waitFor();
    await page.keyboard.press("Tab");
    await navigation.getByRole("link", { name: "Dashboard" }).and(page.locator(":focus-visible")).waitFor();
    await page.keyboard.press("Shift+Tab");
    await menu.and(page.locator(":focus-visible")).waitFor();
    await page.keyboard.press("Space");
    await navigation.waitFor({ state: "hidden" });
    await menu.and(page.locator(":focus-visible")).waitFor();
    await page.getByRole("heading", { name: "Dashboard", exact: true }).click();
    await page.setViewportSize({ width: 390, height: 844 });
    await checkWidth("android-sharing-home-390");
    await page.setViewportSize({ width: 320, height: 720 });
    await local.click();
    await page.getByText("Phone accelerator", { exact: true }).waitFor();
    const grid = page.locator('section[aria-labelledby="devices-heading"] dl');
    await grid.getByText(/76[.,]41 GFLOP\/s/).waitFor();
    await grid.getByText(/124[.,]62 GFLOP\/s/).waitFor();
    await grid.getByText(/61[.,]25 GFLOP\/s/).waitFor();
    await local.evaluate(el => el.scrollIntoView({ block: "start" }));
    await checkWidth("android-home-performance-320");
    await page.setViewportSize({ width: 390, height: 844 });
    await local.evaluate(el => el.scrollIntoView({ block: "start" }));
    await checkWidth("android-home-performance-390");
    await page.setViewportSize({ width: 320, height: 720 });
    await hostOnly();

    await button("Share this phone").click();
    await button("Start sharing").waitFor();
    assert.equal(await dialog.getByText(/test credits|test mode/i).count(), 0);
    await dialog.getByText(/Earnings depend on the work available\./).waitFor();
    assert.equal(await dialog.getByRole("radio").count(), 0);
    assert.equal(await dialog.getByText(/Who can use|Only me|Me and other/).count(), 0);
    const accelerators = dialog.getByRole("checkbox", { name: /Use my GPU or NPU/ });
    const directOption = dialog.getByRole("checkbox", { name: /Allow direct connections/ });
    const rate = dialog.getByRole("spinbutton", { name: /Minimum reference rate/ });
    assert.equal(await accelerators.isChecked(), true);
    assert.equal(await directOption.isChecked(), true);
    assert.equal(await rate.inputValue(), "0");
    await dialog.getByText(/runs in the background on unmetered Wi-Fi while charging/).waitFor();
    await checkWidth("android-sharing-start-320");
    await page.setViewportSize({ width: 390, height: 844 });
    await checkWidth("android-sharing-start-390");
    await accelerators.uncheck();
    await directOption.uncheck();
    await rate.fill("0.25");
    await button("Start sharing").click();
    const setState = async delta => page.evaluate(delta => {
      Object.assign(window.fixtureRuntime.status, delta);
      window.fixtureRuntime.fire("app:resume");
    }, delta);
    const connected = page.getByText("Sharing · Connected", { exact: true });
    await connected.waitFor();
    const sent = await page.evaluate(() => window.fixtureRuntime.changes.at(-1).preferences);
    assert.equal(sent.consentVersion, 2);
    assert.equal(sent.accelerators, false);
    assert.equal(sent.direct, false);
    assert.equal(sent.minimumGrossHourly, 0.25);
    await page.setViewportSize({ width: 390, height: 844 });
    await page.locator("main").first().evaluate(el => el.scrollTo(0, 0));
    if (await local.getAttribute("aria-expanded") === "true") await local.click();
    await checkWidth("android-sharing-connected");
    for (const [reason, message] of [["temperature", /once your phone cools down/], ["activity", /after a minute of inactivity/],
      ["background", /Sharing is paused while you use your phone/], ["charging", /Connect a charger/], ["network", /Connect to unmetered Wi-Fi/]]) {
      await setState({ connected: false, suspensionReason: reason });
      await page.getByText(message).waitFor();
      await button("Stop sharing").waitFor();
      await checkWidth("android-sharing-" + reason);
      await setState({ connected: true, suspensionReason: null });
      await connected.waitFor();
    }
    await setState({ connected: false, suspensionReason: "activity" });
    await page.getByText(/after a minute of inactivity/).waitFor();
    assert.equal(await page.evaluate(() => Object.hasOwn(window.fixtureRuntime.changes.at(-1).preferences, "personalOnly")), false);
    await button("Stop sharing").click();
    await button("Share this phone").waitFor();
    await setState({ connected: false, suspensionReason: null });
    await page.getByText("Sharing is off on this phone.", { exact: true }).waitFor();
    assert.equal(await page.evaluate(() => window.fixtureRuntime.status.enabled), false);
    await checkWidth("android-sharing-stopped");
    await button("Share this phone").click();
    await button("Stop sharing").waitFor();
    assert.equal(await dialog.count(), 0);
    await button("Stop sharing").click();
    await button("Share this phone").waitFor();

    await page.goto(origin + "/settings");
    await button("Share this phone").waitFor();
    await page.getByText("Accelerators", { exact: true }).waitFor();
    await button("Edit sharing limits").click();
    await button("Save changes").waitFor();
    assert.equal(await dialog.getByRole("radio").count(), 0);
    assert.equal(await dialog.getByRole("checkbox").count(), 2);
    assert.equal(await accelerators.isChecked(), true);
    assert.equal(await directOption.isChecked(), true);
    await checkWidth("android-sharing-edit-390");
    await directOption.uncheck();
    await rate.fill("0.25");
    await button("Save changes").click();
    await dialog.waitFor({ state: "detached" });
    await button("Edit sharing limits").click();
    assert.equal(await directOption.isChecked(), false);
    assert.equal(await rate.inputValue(), "0.25");
    await checkWidth("android-sharing-edited-390");
    const beforeDisable = await page.evaluate(() => window.fixtureRuntime.changes.length);
    await setState({ sharingAllowed: false });
    await dialog.waitFor({ state: "detached" });
    assert.equal(await page.evaluate(() => window.fixtureRuntime.changes.length), beforeDisable);
    await button("Share this phone").waitFor({ state: "detached" });
    await checkWidth("android-sharing-settings-after-veto");
    await setState({ sharingAllowed: true });
    await button("Share this phone").waitFor();
    await page.goto(origin + "/settings");
    await button("Share this phone").waitFor();
    await page.getByRole("heading", { name: "Resource sharing" }).waitFor();
    await page.getByText("Accelerators", { exact: true }).waitFor();
    await page.getByText("Direct connections", { exact: true }).waitFor();
    await checkWidth("android-sharing-settings");
    await setState({ sharingAllowed: false });
    await page.getByRole("heading", { name: "Resource sharing" }).waitFor({ state: "detached" });
    await checkWidth("android-sharing-settings-disabled");
    await page.goto(origin + "/");
    await page.setViewportSize({ width: 320, height: 720 });
    await button("Share this phone").waitFor();
    await setState({ sharingAllowed: false });
    await button("Share this phone").waitFor({ state: "detached" });
    await checkWidth("android-sharing-disabled");
    state.devices = state.devices.filter(row => !row.isCurrent);
    await page.reload();
    await button(/^This phone/).locator("svg.lucide-smartphone").waitFor();
    await page.goto(origin + "/tasks");
    await page.getByText("All my devices", { exact: true }).first().waitFor();
    await page.goto(origin + "/requests");
    await button("Story generator").waitFor();
    await hostOnly();
    await page.goto(origin + "/api-access");
    await page.getByRole("heading", { name: "Request templates", exact: true }).waitFor();
    await hostOnly();
    await page.getByRole("link", { name: "API keys", exact: true }).click();
    await button("Create API key").waitFor();
    await phoneKeys(page, state, checkWidth);
    await hostOnly();

    const id = "ddfffeee-0011-4234-88ef-811111111111";
    const template = { id, name: "Travel assistant", revision: 1, state: "Published" };
    const definition = { source: "language", model: "lab/assistant", target: "Personal",
      inputs: [{ name: "prompt", kind: "text" }], outputs: [{ name: "text", kind: "text" }] };
    const turns = [];
    let thread;
    const calls = [];
    const quotes = [];
    await page.route("**/api/studios**", async route => {
      const req = route.request();
      const url = new URL(req.url()).pathname;
      const body = req.postDataJSON();
      const json = data => route.fulfill({ json: data });
      if (req.method() === "POST") calls.push(url);
      if (url === "/api/studios" && !body)
        return json([{ ...template, ...definition, count: 0, updatedAtUtc: new Date().toISOString() }]);
      if (url === "/api/studios/" + id)
        return json({ template, definition, version: 1, conversations: thread ? [thread] : [] });
      if (url.endsWith("/conversations")) {
        thread = { id: crypto.randomUUID(), title: body.title, version: 1, updatedAtUtc: new Date().toISOString() };
        return json(thread);
      }
      if (thread && url.endsWith("/" + thread.id)) return json({ version: 1, definition, turns });
      if (url.endsWith("/quote")) {
        quotes.push(body);
        if (quotes.length === 1)
          return route.fulfill({ status: 503, json: { error: "Quote unavailable. Try again." } });
        return json({ quoteId: "test" });
      }
      if (url.endsWith("/turns")) {
        const taskId = String(turns.length + 1);
        const status = taskId === "2" ? "InProgress" : "Completed";
        const createdAt = new Date().toISOString();
        const files = body.inputs.image
          ? [{ name: "image", format: "png", url: "https://infinitegpu.blob.core.windows.net/test.png" }] : [];
        if (status === "Completed") {
          state.tasks.push({
            id: taskId, type: "Inference", name: thread.title, status,
            modelUrl: definition.model, durationSeconds: 1, createdAt, subtasksCount: 1,
          });
        }
        turns.push({ ...body, taskId, status, files, createdAt });
        return json({ taskId });
      }
      if (url.endsWith("/turns/1")) return json({ terminal: true, status: "Completed",
        items: [{ outputs: { text: "Welcome aboard!" } }] });
      if (url.endsWith("/turns/2/cancel")) {
        turns[1].status = "Failed";
        return json({ cancelled: true });
      }
      if (url.endsWith("/turns/2")) return json({ terminal: turns[1].status === "Failed",
        status: turns[1].status, items: [] });
      if (url.endsWith("/turns/3")) return json({ terminal: true, status: "Completed",
        items: [{ outputs: { text: "Welcome back!" } }] });
      if (url.endsWith("/turns/4")) return json({ terminal: true, status: "Completed",
        items: [{ outputs: { text: "A blue square." } }] });
      return route.abort();
    });
    await page.goto(origin + "/studio");
    await button("More actions for Travel assistant").click();
    await page.getByRole("menuitem", { name: "Rename" }).waitFor();
    assert.equal(await page.getByRole("menuitem", { name: "Duplicate" }).count(), 0);
    await page.keyboard.press("Escape");
    await button("Edit").waitFor();
    await hostOnly();
    await page.getByRole("link", { name: "Open", exact: true }).click();
    const prompt = dialog.getByRole("textbox", { name: "prompt", exact: true });
    await prompt.fill("Hello");
    await checkWidth("android-studio-320");
    await checkCenteredIcons(dialog, ["Toggle conversations", "Settings", "Back to studios", "Send"]);
    await prompt.press("Enter");
    await dialog.getByText("Quote unavailable. Try again.", { exact: true }).waitFor();
    assert.equal(await prompt.inputValue(), "Hello");
    assert.deepEqual(calls.map(url => url.split("/").pop()), ["conversations", "quote"]);
    assert.equal(turns.length, 0);
    await checkWidth("android-studio-recoverable-quote");
    await prompt.press("Enter");
    await dialog.getByText("Welcome aboard!", { exact: true }).waitFor();
    assert.deepEqual(calls.map(url => url.split("/").pop()), ["conversations", "quote", "quote", "turns"]);
    assert.ok(quotes[0].requestId);
    assert.deepEqual(quotes[0], quotes[1]);
    assert.equal(turns[0].requestId, quotes[0].requestId);
    await page.setViewportSize({ width: 740, height: 360 });
    await checkWidth("android-studio-landscape");
    await checkCenteredIcons(dialog, ["Copy", "Download text", "Regenerate", "View task"]);
    await hostOnly();
    await page.setViewportSize({ width: 390, height: 844 });
    await prompt.fill("Make it shorter");
    await prompt.press("Enter");
    await dialog.getByRole("status", { name: "In progress" }).first().waitFor();
    await checkWidth("android-studio-progress");
    await dialog.getByRole("button", { name: "Cancel", exact: true }).click();
    const stopped = dialog.getByRole("article").filter({ hasText: "This task stopped without a result." });
    await stopped.waitFor();
    await checkWidth("android-studio-stopped");
    await stopped.getByRole("button", { name: "Regenerate", exact: true }).click();
    await dialog.getByText("Welcome back!", { exact: true }).waitFor();
    assert.equal(turns.length, 3);
    assert.deepEqual(turns[1].inputs, turns[2].inputs);
    assert.notEqual(turns[1].requestId, turns[2].requestId);
    assert.equal(calls.filter(url => url.endsWith("/cancel")).length, 1);
    const writes = calls.length;
    assert.equal(new URL(page.url()).pathname, "/studio/" + id + "/conversations/" + thread.id);
    await page.reload();
    await dialog.getByText("Welcome aboard!", { exact: true }).waitFor();
    await dialog.getByText("Welcome back!", { exact: true }).waitFor();
    await checkWidth("android-studio-history");
    assert.equal(calls.length, writes);
    Object.assign(definition, { source: "pipeline", pipeline: "image-text-to-text", inputs: [
      { name: "image", kind: "image", format: "png", maxBytes: 1000 },
      { name: "prompt", kind: "text" },
    ] });
    await page.setViewportSize({ width: 390, height: 844 });
    await page.goto(origin + "/studio");
    await page.getByRole("link", { name: "Open", exact: true }).click();
    const picker = dialog.locator("input[type=file]").first();
    await picker.setInputFiles({ name: "too-big.png", mimeType: "image/png", buffer: Buffer.alloc(1001) });
    await dialog.getByText(/too large/).waitFor();
    const png = await page.evaluate(() => {
      const canvas = document.createElement("canvas");
      canvas.width = canvas.height = 16;
      const brush = canvas.getContext("2d");
      brush.fillStyle = "blue";
      brush.fillRect(0, 0, 16, 16);
      return canvas.toDataURL().split(",")[1];
    });
    await picker.setInputFiles({ name: "square.png", mimeType: "image/png", buffer: Buffer.from(png, "base64") });
    await dialog.getByText("square.png", { exact: true }).waitFor();
    await prompt.fill("What is in this image?");
    await checkWidth("android-studio-attachment");
    await dialog.getByRole("button", { name: "Send", exact: true }).click();
    await dialog.getByText("A blue square.", { exact: true }).waitFor();
    assert.equal(state.uploads.length, 1);
    assert.ok(turns[3].inputs.image);
    await hostOnly();
    assert.deepEqual(state.browserErrors, []);
    assert.deepEqual(state.unexpected, []);
    console.log("PASS Android host, secure session, device roster, sharing, restrictions and existing Studio.");
  } catch (error) {
    console.error((await page.locator("body").ariaSnapshot()).slice(-1800), state.browserErrors, state.unexpected);
    throw error;
  } finally { await context.close(); }
}

try {
  await phoneProvider(browser, files, directory);
  await phoneLoading(browser, files, directory);
  await expiredPhoneSession();
  await phoneRequests(false);
  await phoneRequests(true);
  await verifyPhone();
  const { context, page, state } = await mockedDesktop(browser, files, "Requestor", "/");
  try {
    Object.assign(state.devices[1], { deviceKind: "phone", operatingSystem: "android" });
    Object.assign(state.devices[1].measurements, {
      gpuName: "Samsung Xclipse 920", videoMemoryAvailable: null, videoMemoryBudgetGb: null,
      cpuGflops: 26.4, cpuCores: 8, cpuFrequencyGhz: null, gpuGflops: null, gpuVendor: null,
      npuName: "Unverified", npuProvider: "NnapiExecutionProvider", npuVerified: false,
      memoryTotalGb: 8, memoryAvailableGb: 3, storageFreeGb: 84, storageTotalGb: 128,
    });
    await page.setViewportSize({ width: 320, height: 720 });
    await page.reload();
    await page.getByRole("button", { name: /Orion.*Android phone/ }).locator("svg.lucide-smartphone").waitFor();
    const phone = page.getByRole("button", { name: /Orion.*Android phone/ });
    await phone.click();
    await page.getByText(/26[.,]4 GFLOP\/s/).waitFor();
    assert.equal(await page.getByText("Unverified").count(), 0);
    for (const width of [320, 1366]) {
      await page.setViewportSize({ width, height: 900 });
      await phone.evaluate(el => el.scrollIntoView({ block: "start" }));
      assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
      if (directory) await page.screenshot({ path: path.join(directory, "desktop-remote-phone-" + width + ".png"), animations: "disabled" });
    }
    await page.setViewportSize({ width: 320, height: 720 });
    await page.goto(origin + "/requests");
    await page.getByRole("button", { name: "New request", exact: true }).waitFor();
    const toggle = page.getByRole("button", { name: "Toggle navigation menu" });
    assert.equal(await toggle.locator("..").locator("img").count(), 0);
    const scroller = page.locator("main").getByRole("table", { name: "Request history" });
    await scroller.waitFor();
    assert.equal(await scroller.evaluate(table => {
      let node = table.parentElement;
      while (node && getComputedStyle(node).overflowY !== "auto") node = node.parentElement;
      return node?.getBoundingClientRect().right === window.innerWidth;
    }), true);
    const nav = page.getByRole("navigation", { name: "Main" });
    for (const reducedMotion of ["no-preference", "reduce"]) {
      await page.emulateMedia({ reducedMotion });
      await toggle.click();
      await nav.waitFor();
      assert.equal(await nav.evaluate(node => getComputedStyle(node).animationName),
        reducedMotion === "reduce" ? "none" : "open-navigation");
      await toggle.click();
      await nav.waitFor({ state: "hidden" });
    }
    console.log("PASS narrow Windows host retains creation and identifies remote phones.");
  } finally { await context.close(); }
} finally { await browser.close(); }
