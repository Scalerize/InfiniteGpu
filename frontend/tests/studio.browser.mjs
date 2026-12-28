import assert from "node:assert/strict";
import { launch, mockedDesktop, chooseNetwork } from "./desktopHarness.mjs";

const { browser, files } = await launch();
try {
  const { page, state } = await mockedDesktop(browser, files, "Provider", "/requests");
  page.setDefaultTimeout(20000);
  const topPadding = () =>
    page
      .locator("main")
      .first()
      .evaluate((el) => getComputedStyle(el).paddingTop);
  assert.equal(await topPadding(), "42px");
  const dialog = page.getByRole("dialog");
  const button = (name, root = dialog) => root.getByRole("button", { name, exact: true });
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
  await page.route("**/api/studios**", async (route) => {
    const req = route.request(),
      url = new URL(req.url()).pathname;
    const headers = {
      "Access-Control-Allow-Origin": "http://127.0.0.1:43873",
      "Access-Control-Allow-Headers": "authorization,content-type",
      "Access-Control-Allow-Methods": "GET,POST,PATCH,OPTIONS",
    };
    if (req.method() === "OPTIONS") return route.fulfill({ status: 204, headers });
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
    if (url === "/api/studios/" + id) return json({ ...studio, conversations: thread ? [thread] : [] });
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
      turns.push({ ...body, taskId: String(count), createdAt: new Date().toISOString(), status: "Completed", files });
      return json({ taskId: String(count) });
    }
    if (url.endsWith("/turns/1") && running) return json({ terminal: false, status: "InProgress", items: [] });
    if (url.endsWith("/turns/1/report")) return json({ id: crypto.randomUUID() });
    if (url.includes("/turns/"))
      return json({
        terminal: true,
        status: "Completed",
        chargedUsd: "0.001",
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
      await dialog.getByRole("status").filter({ hasText: "In progress" }).waitFor();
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
    }
    await dialog.getByText("Hello Studio " + i, { exact: true }).waitFor();
    if (i === 1) {
      await button("Report content").click();
      await dialog.getByText("Reported for review").waitFor();
      await capture("reported");
    }
  }
  await capture("conversation");
  await page.evaluate(() => document.documentElement.classList.add("dark"));
  await capture("conversation-dark");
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
  await button("Back to studios").click();
  await more.waitFor();
  await capture("list-mobile");
  assert.equal(await topPadding(), "34px");
  assert.ok(
    await page
      .locator("article")
      .first()
      .evaluate((el) => el.scrollWidth <= el.clientWidth + 1),
  );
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
  assert.deepEqual(state.browserErrors, []);
  console.log(
    "PASS Studio wizard, configured ceiling, three turns, history, mobile layout, read-only versions, validation and source reuse.",
  );
} finally {
  await browser.close();
}
