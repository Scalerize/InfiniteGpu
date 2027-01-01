import assert from "node:assert/strict";
import { launch, mockedDesktop, chooseNetwork } from "./desktopHarness.mjs";

const { browser, files } = await launch();
try {
  const { page, state } = await mockedDesktop(browser, files, "Provider", "/requests");
  await page.context().grantPermissions(["clipboard-read", "clipboard-write"]);
  page.setDefaultTimeout(20000);
  const topPadding = () =>
    page
      .locator("main")
      .first()
      .evaluate((el) => getComputedStyle(el).paddingTop);
  assert.equal(await topPadding(), "42px");
  const dialog = page.getByRole("dialog");
  const button = (name, root = dialog) => root.getByRole("button", { name, exact: true });
  const modelMenu = () => dialog.getByRole("button", { name: /^Change model for Personal assistant/ });
  const capture = async (name) => {
    if (process.env.IG_SCREENSHOTS)
      await page.screenshot({ path: process.env.IG_SCREENSHOTS + "/studio-" + name + ".png", animations: "disabled" });
  };
  async function checkDialogFrame() {
    const { width, height } = page.viewportSize();
    const box = await dialog.boundingBox();
    const close = await button("Back to studios").boundingBox();
    assert.ok(box && close);
    assert.ok(box.y >= 48, "Keep Studio clear of Windows title bar controls");
    for (const gap of [box.x, width - box.x - box.width, height - box.y - box.height]) {
      assert.ok(Math.abs(gap - 16) < 1, "Studio should retain the dialog margin on every side");
    }
    assert.ok(close.y >= box.y + 8 && width - close.x - close.width >= 32);
  }
  const id = "ddfffeee-0011-4234-88ef-811111111111";
  const turns = [];
  let studio;
  let thread;
  let count = 0;
  let running = true;
  let outage;
  await page.route("**/api/studios**", async (route) => {
    const req = route.request(),
      url = new URL(req.url()).pathname;
    const headers = {
      "Access-Control-Allow-Origin": "http://127.0.0.1:43873",
      "Access-Control-Allow-Headers": "authorization,content-type",
      "Access-Control-Allow-Methods": "GET,POST,PATCH,OPTIONS",
    };
    if (req.method() === "OPTIONS") return route.fulfill({ status: 204, headers });
    if (outage && req.method() === "GET") {
      await route.abort("internetdisconnected");
      outage.record(url);
      return;
    }
    const body = req.postDataJSON();
    const json = (data) => route.fulfill({ json: data, headers });
    if (url === "/api/studios" && body) {
      studio = {
        template: { name: body.name, id, revision: 1, state: "Published" },
        version: 1,
        definition: body.definition,
      };
      return json({ id, version: 1, revision: 1 });
    }
    if (url === "/api/studios")
      return json([{ ...studio.template, ...studio.definition, count: 1, updatedAtUtc: new Date().toISOString() }]);
    if (url === "/api/studios/" + id) {
      if (req.method() === "PATCH") {
        assert.equal(body.revision, studio.template.revision);
        studio.version++;
        studio.template = { ...studio.template, name: body.name, revision: studio.template.revision + 1 };
        studio.definition = body.definition;
        return json({ id, version: studio.version, revision: studio.template.revision });
      }
      return json({ ...studio, conversations: thread ? [thread] : [] });
    }
    if (url.endsWith("/conversations")) {
      thread = {
        id: "first",
        version: studio.version,
        title: body.title,
        busy: false,
        updatedAtUtc: new Date().toISOString(),
      };
      return json(thread);
    }
    if (url.endsWith("/first")) return json({ ...studio, version: thread.version, turns });
    if (url.endsWith("/quote")) return json({ quoteId: "test" });
    if (url.endsWith("/turns")) {
      count++;
      const files = body.inputs.image
        ? [{ name: "image", format: "png", url: "https://infinitegpu.blob.core.windows.net/test.png" }]
        : [];
      const taskId = String(count);
      const createdAt = new Date().toISOString();
      const output = "Hello **Studio** " + taskId;
      state.tasks.push({
        id: taskId, type: "Inference", name: thread.title, status: "Completed",
        modelUrl: studio.definition.model, durationSeconds: count, createdAt, subtasksCount: 1,
      });
      state.rows.set(taskId, [{
        id: "inference-" + taskId, taskId, status: "Completed", startedAtUtc: createdAt,
        durationSeconds: count, costUsd: 0.00072, progress: 100,
      }]);
      state.taskOutputs.set(taskId, [{ name: "text", format: "txt", payload: output }]);
      turns.push({ ...body, taskId, createdAt, status: taskId === "1" && running ? "InProgress" : "Completed", files });
      return json({ taskId });
    }
    if (url.endsWith("/turns/1") && running) return json({ terminal: false, status: "InProgress", items: [] });
    if (url.endsWith("/turns/failed")) return json({ terminal: true, status: "Failed", chargedUsd: "0", items: [] });
    if (url.includes("/turns/"))
      return json({
        terminal: true,
        status: "Completed",
        chargedUsd: url.endsWith("/turns/2") ? "1" : "0.001",
        items: [{ outputs: { text: "Hello **Studio** " + url.split("/").pop() } }],
      });
    return route.abort();
  });
  await button("New request", page).click();
  await dialog.getByRole("radio", { name: /^Studio/ }).check();
  await button("Next").click();
  await chooseNetwork(dialog);
  await dialog.getByLabel("Studio name").fill("Personal assistant");
  await dialog.getByText("Hugging Face", { exact: true }).click();
  await button("Chat").click();
  await button("Next").click();
  await dialog.getByText("Fix this value in the template").waitFor();
  await button("Next").click();
  await dialog.getByLabel("Max cost per call (USD)").fill("0.015");
  assert.equal(await dialog.getByRole("combobox", { name: "API key" }).count(), 0);
  await button("Create studio").click();
  const prompt = dialog.getByRole("textbox", { name: "prompt", exact: true });
  await prompt.waitFor();
  await checkDialogFrame();
  await capture("welcome");
  const original = page.viewportSize();
  await page.setViewportSize({ width: 420, height: 300 });
  await checkDialogFrame();
  await dialog.getByRole("navigation", { name: "Conversations" }).waitFor({ state: "hidden" });
  await capture("small");
  await page.setViewportSize(original);
  assert.equal(studio.definition.maxCostUsd, 0.015);
  assert.doesNotMatch(await dialog.locator("form").innerText(), /0\.015|\$/);
  for (let i = 1; i <= 3; i++) {
    await prompt.fill("Question " + i);
    await prompt.press("Enter");
    if (i === 1) {
      const progressStatus = dialog.getByRole("status", { name: "In progress" });
      await progressStatus.waitFor();
      assert.match(await progressStatus.innerText(), /^\d+s$/);
      assert.equal(await button("Cancel", progressStatus).getAttribute("title"), "Cancel");
      assert.equal(await button("Copy").count(), 0);
      assert.equal(await button("View task").count(), 0);
      const subtask = { id: "step", taskId: "1" };
      state.emit("OnProgressUpdate", { subtask, progress: 35 });
      const bar = dialog.getByRole("progressbar", { name: "Task progress" });
      await bar.waitFor();
      assert.equal(await bar.getAttribute("aria-valuenow"), "35");
      state.emit("OnProgressUpdate", {
        subtask,
        progress: 40,
        language: { phase: "inference", completed: 2, total: 4 },
      });
      await dialog.locator('[role="progressbar"][aria-valuenow="50"]').waitFor();
      await capture("progress");
      running = false;
      turns[0].status = "Completed";
    }
    await dialog.getByText("Hello Studio " + i, { exact: true }).waitFor();
    if (i === 1) {
      const exchange = dialog.locator("article").first();
      assert.equal(await exchange.getByText("Qwen2.5-0.5B-Instruct", { exact: true }).count(), 0);
      assert.equal(await button("Report content", exchange).count(), 0);
      for (const name of ["Copy", "Regenerate", "View task"]) {
        const action = button(name, exchange);
        assert.equal(await action.getAttribute("title"), name);
        assert.equal(await action.textContent(), "");
      }
      await exchange.getByTitle("Generation time").waitFor();
      assert.match(await exchange.getByTitle("Generation time").innerText(), /1s$/);
      await button("Copy", exchange).click();
      await button("Copied", exchange).waitFor();
      assert.equal(await page.evaluate(() => navigator.clipboard.readText()), "Hello **Studio** 1");
    }
  }
  const secondMetadata = dialog.locator("article").nth(1).getByTitle("Generation time").locator("..");
  await secondMetadata.getByText("1$", { exact: true }).waitFor();
  assert.match(await secondMetadata.textContent(), /2s·1\$$/);
  await capture("conversation");
  await prompt.fill("Draft to keep");
  const viewTask = button("View task").last();
  const studioPath = page.url();
  await viewTask.click();
  const details = page.getByRole("dialog", { name: "Question 1", exact: true });
  await details.getByRole("region", { name: "Final results" }).getByText("text.txt").waitFor();
  await details.getByRole("button", { name: "Timeline", exact: true }).waitFor();
  const studioLayer = page.getByRole("dialog", { name: "Personal assistant", includeHidden: true });
  assert.ok(await studioLayer.isVisible(), "Studio stays mounted and visible behind the details");
  assert.equal(page.url(), studioPath);
  await capture("task-details");
  await page.keyboard.press("Escape");
  await details.waitFor({ state: "hidden" });
  assert.equal(await prompt.inputValue(), "Draft to keep");
  await page.waitForFunction(() => document.activeElement?.getAttribute("aria-label") === "View task");
  await prompt.fill("");
  await modelMenu().press("ArrowDown");
  const modelOptions = page.getByRole("menu");
  await modelOptions.getByRole("menuitem", { name: /Qwen4/ }).waitFor();
  await capture("model-menu");
  await page.keyboard.press("Escape");
  await modelOptions.waitFor({ state: "hidden" });
  await page.waitForFunction(() => document.activeElement?.getAttribute("aria-label")?.startsWith("Change model for"));
  await page.evaluate(() => document.documentElement.classList.add("dark"));
  await capture("conversation-dark");
  await modelMenu().click();
  await modelOptions.waitFor();
  await capture("model-menu-dark");
  await page.keyboard.press("Escape");
  assert.equal(count, 3);
  assert.equal(thread.title, "Question 1");
  await button("Back to studios").click();
  const more = button("More actions for Personal assistant", page);
  await more.waitFor();
  await capture("list-dark");
  await more.click();
  const menu = page.getByRole("menu");
  await menu.waitFor();
  assert.deepEqual(await menu.getByRole("menuitem").allTextContents(), ["Rename", "Duplicate", "Pause", "Archive"]);
  await capture("actions-dark");
  await page.keyboard.press("Escape");
  await menu.waitFor({ state: "hidden" });
  await more.click();
  await menu.getByRole("menuitem", { name: "Rename" }).click();
  await dialog.getByRole("heading", { name: "Rename" }).waitFor();
  assert.ok((await dialog.boundingBox()).y >= 48);
  await button("Cancel").click();
  await dialog.waitFor({ state: "hidden" });
  await page.evaluate(() => document.documentElement.classList.remove("dark"));
  await capture("list");
  await page.getByRole("link", { name: "Open", exact: true }).click();
  await dialog.getByRole("link", { name: "Question 1" }).click();
  await dialog.getByText("Hello Studio 3", { exact: true }).waitFor();
  await page.setViewportSize({ width: 390, height: 780 });
  await dialog.getByRole("navigation", { name: "Conversations" }).waitFor({ state: "hidden" });
  await checkDialogFrame();
  await capture("mobile");
  assert.ok(await dialog.evaluate((el) => el.scrollWidth <= el.clientWidth + 1));
  await modelMenu().click();
  const menuBox = await modelOptions.boundingBox();
  assert.ok(menuBox && menuBox.x >= 0 && menuBox.x + menuBox.width <= 390);
  await capture("model-menu-mobile");
  await page.keyboard.press("Escape");
  await button("Back to studios").click();
  await more.waitFor();
  await capture("list-mobile");
  // The compact shell renders its own header above main, with the same 1rem
  // inset on the top and both sides of the page.
  assert.equal(await topPadding(), "16px");
  const mainBox = await page.locator("main").first().boundingBox();
  assert.ok(mainBox && mainBox.y >= 48, "Keep the narrow list clear of the title bar");
  assert.ok(
    await page
      .locator("article")
      .first()
      .evaluate((el) => el.scrollWidth <= el.clientWidth + 1),
  );
  await page.setViewportSize({ width: 1200, height: 800 });
  turns.push({ ...turns[2], taskId: "failed", status: "Failed", inputs: { prompt: "Failed example" } });
  await page.getByRole("link", { name: "Open", exact: true }).click();
  await dialog.getByRole("link", { name: "Question 1" }).click();
  const stopped = dialog.getByText("This task stopped without a result.", { exact: false });
  await stopped.waitFor();
  await dialog.getByText("No charge", { exact: true }).waitFor();
  await page.evaluate(() => document.documentElement.classList.add("dark"));
  await page.clock.setFixedTime(new Date(Date.now() + 61_000));
  const attempts = new Map([
    ["/api/studios/" + id, 0],
    ["/api/studios/" + id + "/conversations/first", 0],
    ["/api/studios/" + id + "/conversations/first/turns/3", 0],
    ["/api/studios/" + id + "/conversations/first/turns/failed", 0],
  ]);
  const refreshFailed = new Promise((resolve) => {
    outage = { record(url) {
      if (attempts.has(url)) attempts.set(url, attempts.get(url) + 1);
      if ([...attempts.values()].every((count) => count >= 2)) resolve();
    } };
  });
  await page.evaluate(() => {
    window.dispatchEvent(new Event("offline"));
    window.dispatchEvent(new Event("online"));
  });
  const timer = AbortSignal.timeout(20_000);
  await Promise.race([refreshFailed, new Promise((_, reject) => {
    timer.addEventListener("abort", () => reject(new Error("Studio did not retry all failed refreshes.")));
  })]);
  // Let React render the final query state before taking the screenshots.
  await page.evaluate(() => new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve))));
  const completed = dialog.getByRole("article").filter({ hasText: "Question 3" });
  const failed = dialog.getByRole("article").filter({ hasText: "Failed example" });
  await failed.scrollIntoViewIfNeeded();
  await capture("outage-desktop");
  await page.setViewportSize({ width: 390, height: 820 });
  await failed.scrollIntoViewIfNeeded();
  await capture("outage-mobile");
  assert.equal(await dialog.getByRole("alert").count(), 0);
  await completed.getByRole("button", { name: "Copy", exact: true }).waitFor();
  await stopped.waitFor();
  outage = undefined;
  turns.pop();
  await page.clock.setFixedTime(new Date());
  await page.evaluate(() => document.documentElement.classList.remove("dark"));
  await button("Back to studios").click();
  await page.setViewportSize({ width: 1200, height: 800 });
  studio.version = 2;
  studio.definition = {
    ...studio.definition,
    source: "pipeline",
    pipeline: "image-text-to-text",
    inputs: [
      { name: "image", kind: "image", format: "png", maxBytes: 1000 },
      { name: "prompt", kind: "text" },
    ],
  };
  await page.getByRole("link", { name: "Open", exact: true }).click();
  await dialog.getByRole("link", { name: /Question 1/ }).click();
  await dialog.getByText(/older version/).waitFor();
  assert.equal(await button("Send").count(), 0);
  await dialog.getByRole("link", { name: "New conversation" }).click();
  await dialog.getByRole("heading", { name: "Start with text or image." }).waitFor();
  await capture("image-welcome");
  turns.length = 0;
  await prompt.fill("What is this?");
  await button("Send").click();
  await dialog.getByText(/Add image before sending/).waitFor();
  assert.equal(count, 3);
  const input = dialog.locator("input[type=file]").first();
  await input.setInputFiles({ name: "large.png", mimeType: "image/png", buffer: Buffer.alloc(1001) });
  await dialog.getByText(/too large/).waitFor();
  await input.setInputFiles({ name: "small.png", mimeType: "image/png", buffer: Buffer.from([1, 2, 3]) });
  await dialog.getByText("small.png", { exact: true }).waitFor();
  await button("Send").click();
  await dialog.getByText("Hello Studio 4", { exact: true }).waitFor();
  await prompt.fill("Which color?");
  await button("Send").click();
  await dialog.getByText("Hello Studio 5", { exact: true }).waitFor();
  assert.equal(turns[0].inputs.image, turns[1].inputs.image);
  assert.equal(state.uploads.length, 1);
  await button("Regenerate").last().click();
  await dialog.getByText("Hello Studio 6", { exact: true }).waitFor();
  assert.deepEqual(turns[2].inputs, turns[1].inputs);
  await modelMenu().click();
  await modelOptions.getByRole("menuitem", { name: "Choose another model" }).click();
  await dialog.getByLabel("Hugging Face model ID").waitFor();
  await button("Cancel").click();
  await modelMenu().click();
  await modelOptions.getByRole("menuitem", { name: /Qwen4/ }).click();
  const modelField = dialog.getByLabel("Hugging Face model ID");
  await modelField.waitFor();
  assert.equal(await modelField.inputValue(), "Qwen/Qwen4-35B-A3B");
  await capture("model-selection");
  await button("Next").click();
  await dialog.getByText("Fix this value in the template").first().waitFor();
  await button("Next").click();
  const ceiling = dialog.getByLabel("Max cost per call (USD)");
  await ceiling.waitFor();
  assert.equal(await ceiling.inputValue(), "0.015");
  await button("Save version").click();
  await dialog.getByRole("button", { name: /Change model .*Qwen\/Qwen4/ }).waitFor();
  assert.equal(studio.version, 3);
  assert.equal(studio.definition.model, "Qwen/Qwen4-35B-A3B");
  await dialog.getByRole("heading", { name: "Start with text or image." }).waitFor();
  await capture("model-changed");
  assert.deepEqual(state.browserErrors, []);
  console.log(
    "PASS Studio wizard, history, icon actions, duration, stacked task details, model change, mobile layout and source reuse.",
  );
} finally {
  await browser.close();
}
