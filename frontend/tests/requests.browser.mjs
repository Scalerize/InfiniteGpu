import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { mkdir, readFile } from "node:fs/promises";
import path from "node:path";
import { chooseNetwork, launch, mockedDesktop, model, revision } from "./desktopHarness.mjs";
import { checkBackgroundUpdates } from "./updates.browser.mjs";
import { tensorGraph } from "./tensorGraph.browser.mjs";
import { personal } from "./personal.browser.mjs";
import { trainingArray } from "./training.fixture.mjs";

const { requiredDesktopVersion } = JSON.parse(await readFile(new URL("../package.json", import.meta.url), "utf8"));
const { browser, files } = await launch();
const previewPath = process.env.IG_SCREENSHOTS;
const fixture = (name, buffer = Buffer.from([1, 2, 3])) => ({ name, mimeType: "application/octet-stream", buffer });
const byName = (scope, name) => scope.getByRole("button", { name, exact: true });
const select = async (scope, name, option) => {
  await scope.getByRole("combobox", { name }).click();
  const page = scope.page();
  assert.ok((await page.locator("body").ariaSnapshot()).includes(option));
  await page.getByRole("option", { name: option, exact: true }).click();
};

async function eventually(fn, label) {
  const end = Date.now() + 6_000;
  do {
    if (fn()) return;
    await new Promise(resolve => setTimeout(resolve, 30));
  } while (Date.now() < end);
  throw new Error(label);
}

async function shot(page, name) {
  if (!previewPath) return;
  await mkdir(previewPath, { recursive: true });
  await page.screenshot({ path: path.join(previewPath, name + ".png"), animations: "disabled" });
}

async function checkControlContrast(locator, hover = false) {
  const page = locator.page();
  for (const theme of ["dark", "light"]) {
    await page.emulateMedia({ colorScheme: theme });
    await page.locator("html." + theme).waitFor();
    if (hover) await locator.hover();
    else assert.ok(await locator.isDisabled(), String(locator));
    const { foreground, background } = await locator.evaluate(control => {
      for (const effect of control.getAnimations()) if (effect instanceof CSSTransition) effect.finish();
      // Resolve Tailwind's OKLCH colors to sRGB before measuring relative luminance.
      const ctx = document.createElement("canvas").getContext("2d", { willReadFrequently: true });
      function luminance(color) {
        ctx.clearRect(0, 0, 1, 1);
        ctx.fillStyle = color;
        ctx.fillRect(0, 0, 1, 1);
        const [r, g, b, alpha] = ctx.getImageData(0, 0, 1, 1).data;
        if (alpha !== 255) throw new Error("Expected an opaque control color");
        const linear = c => c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4;
        return 0.2126 * linear(r / 255) + 0.7152 * linear(g / 255) + 0.0722 * linear(b / 255);
      }
      const text = getComputedStyle(control, control.matches(":placeholder-shown") ? "::placeholder" : null);
      return { foreground: luminance(text.color), background: luminance(getComputedStyle(control).backgroundColor) };
    });
    const [bright, dim] = theme === "dark" ? [foreground, background] : [background, foreground];
    assert.ok((bright + 0.05) / (dim + 0.05) >= 4.5, `${locator} has low or inverted ${theme} contrast`);
  }
}

async function checkMeter(scope, label, value) {
  const meter = scope.getByRole("progressbar", { name: label, exact: true }).first();
  await meter.waitFor();
  assert.equal(await meter.getAttribute("aria-valuenow"), value == null ? null : String(value), label);
  const measurement = await meter.evaluate(async node => {
    await Promise.allSettled(node.getAnimations({ subtree: true })
      .filter(effect => effect instanceof CSSTransition).map(effect => effect.finished));
    const fill = node.firstElementChild;
    const track = node.getBoundingClientRect();
    const marker = fill.getBoundingClientRect();
    const style = getComputedStyle(fill);
    return {
      radius: getComputedStyle(node).borderRadius,
      fill: style.backgroundColor, animation: style.animationName, opacity: Number(style.opacity),
      width: track.width, filled: marker.width, left: marker.left - track.left,
    };
  });
  assert.notEqual(measurement.radius, "0px");
  assert.notEqual(measurement.fill, "rgba(0, 0, 0, 0)");
  assert.ok(measurement.width > 0);
  if (value != null) {
    assert.ok(Math.abs(measurement.filled - measurement.width * value / 100) < 1, label);
    assert.ok(Math.abs(measurement.left) < .1, label + " must start at the left edge");
    assert.equal(measurement.animation, "none", label);
    assert.equal(measurement.opacity, 1, label);
  }
  return measurement.fill;
}

// Exercise the compiled CSS animation in the application, sampling its own timeline
// so the geometry assertions do not depend on frame rate or host load.
async function checkIndeterminate(scope, label, widths) {
  const meter = scope.getByRole("progressbar", { name: label, exact: true }).first();
  const page = meter.page();
  const viewport = page.viewportSize();
  await checkMeter(scope, label);
  await page.emulateMedia({ reducedMotion: "no-preference" });
  const moving = await meter.evaluate(async track => {
    const fill = track.firstElementChild;
    const sweep = fill.getAnimations().find(effect => effect instanceof CSSAnimation);
    if (!sweep) return false;
    await sweep.ready;
    const time = sweep.currentTime;
    await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
    return sweep.playState === "running" && sweep.currentTime > time && sweep.effect.getTiming().iterations === Infinity;
  });
  assert.ok(moving, label + " must run continuously");
  const measured = [];
  for (const width of widths ?? [viewport.width]) {
    if (widths) await page.setViewportSize({ width, height: viewport.height });
    const { size, marks } = await meter.evaluate(async node => {
      const fill = node.firstElementChild;
      const sweep = fill.getAnimations().find(effect => effect instanceof CSSAnimation);
      sweep.pause();
      await sweep.ready;
      const duration = sweep.effect.getComputedTiming().duration;
      const track = node.getBoundingClientRect();
      const marks = Array.from({ length: 17 }, (_, index) => {
        sweep.currentTime = duration * index / 8;
        const box = fill.getBoundingClientRect();
        return { left: box.left - track.left, width: box.width, opacity: Number(getComputedStyle(fill).opacity) };
      });
      return { size: track.width, marks };
    });
    measured.push(size);
    assert.ok(size > 0);
    for (const [index, mark] of marks.entries()) {
      assert.ok(mark.left >= -.1 && mark.left + mark.width <= size + .1, label + " left the track");
      assert.ok(Math.abs(mark.width - size / 3) < .1, label + " changed size during the sweep");
      assert.ok(mark.opacity >= .3 && mark.opacity <= 1, label + " disappeared");
      if (index) assert.ok((mark.left - marks[index - 1].left) * (index <= 8 ? 1 : -1) > 0, label + " stopped moving");
    }
    assert.ok(marks[0].left < .1 && marks[16].left < .1 && size - marks[8].left - marks[8].width < .1);
    assert.ok(marks[4].opacity - marks[0].opacity >= .4 && marks[12].opacity - marks[8].opacity >= .4,
      label + " must pulse visibly in both directions");
  }
  await page.emulateMedia({ reducedMotion: "reduce" });
  if (widths) await page.setViewportSize(viewport);
  assert.ok(await meter.evaluate(track => {
    const fill = track.firstElementChild;
    const box = fill.getBoundingClientRect();
    const bounds = track.getBoundingClientRect();
    return !track.hasAttribute("aria-valuenow") && !fill.getAnimations().length && getComputedStyle(fill).opacity === "1" &&
      Math.abs(box.width - bounds.width / 3) < .1 && Math.abs(box.left - bounds.left - bounds.width / 3) < .1;
  }), label + " must stay still and centered with reduced motion");
  console.log(label + " swept, pulsed and respected reduced motion at " + measured.join(", ") + " px.");
}

async function checkDialog(page) {
  const form = page.getByRole("dialog");
  await form.waitFor();
  const snapshot = await form.ariaSnapshot();
  assert.match(snapshot, /dialog/);
  const clipped = await form.evaluate(element => element.scrollWidth > element.clientWidth + 1);
  assert.equal(clipped, false, "Modal overflows its viewport");
  if (page.viewportSize().width < 768) {
    const box = await form.boundingBox();
    assert.ok([box.x, box.y - 48, box.width - page.viewportSize().width, box.height + 48 - page.viewportSize().height]
      .every(n => Math.abs(n) < 1), "Dialog does not fill the area below the title bar: " + JSON.stringify(box));
  }
  return form;
}

async function taskResultFiles({ page, state }) {
  // The result endpoint deliberately has different data from the currently visible history page.
  const job = state.live;
  const id = job.id;
  const file = (name, format) => {
    const source = crypto.randomUUID();
    const data = Buffer.from(name + " " + format);
    state.resultFiles.set(source, data);
    return { name, format, bytes: data.length, sha256: createHash("sha256").update(data).digest("hex"),
      fileUrl: `/api/tasks/artifact?taskId=${id}&subtaskId=${source}&fileType=2&inputName=${name}&fileExtension=${format}` };
  };
  const outputs = [file("audio", "wav"), file("depth", "png"), file("video", "avi"), file("mesh", "ply"),
    file("features", "newformat"),
    { name: "text", format: "txt", payload: "  héllo\nworld!\n" }, { name: "labels", format: "json", payload: '["B","A"]' }];
  const source = {
    repository: "lab/text", revision: "a".repeat(40), digest: "d".repeat(64),
    file: "folder/capture-" + "d".repeat(64) + ".onnx",
    decoder: { className: "SampleTokenizer", version: 1, sha256: "a".repeat(64),
      configSha256: "b".repeat(64), vocabSize: 24, maxNewTokens: 4 },
  };
  outputs.push(
    { name: "item-2-generated_ids", format: "json", textDecoder: source,
      payload: JSON.stringify({ dtype: "int64", shape: [1, 4], data: [4, 5, 2, 0] }) },
    { name: "item-2-generated_length", format: "json",
      payload: JSON.stringify({ dtype: "int64", shape: [1], data: [3] }) });
  const intermediate = file("activation", "igpa");
  const part = file("audio", "wav");
  const rows = [intermediate, part].map((output, index) => ({
    taskId: id, taskType: 1, id: new URL(output.fileUrl, "https://example.test").searchParams.get("subtaskId"),
    createdAtUtc: job.createdAt, status: 3, executionSpec: { runMode: "pipeline" },
    partition: { isTerminal: true, topologyLevel: index },
    outputArtifacts: [{ tensorName: output.name, fileUrl: output.fileUrl, fileFormat: output.format, payloadType: "Binary" }],
  }));
  await byName(page, job.name).waitFor();
  state.taskOutputs.set(id, outputs);
  state.rows.set(id, rows);
  Object.assign(job, { status: "Completed", completionPercent: 100, subtasksCount: 15 });
  state.emit("TaskCompleted", job);
  const row = page.getByRole("row").filter({ hasText: job.name });
  await row.getByText("Completed", { exact: true }).waitFor();
  await byName(row, job.name).click();
  const dialog = await checkDialog(page);
  const full = dialog.getByRole("region", { name: "Final results" });
  await byName(full, "Download audio.wav").waitFor();
  const checkSubtaskFiles = async () => {
    await byName(dialog, "audio.wav").waitFor();
    assert.equal(await dialog.getByRole("button", { name: /\.igpa/i }).count(), 0);
    assert.doesNotMatch(await dialog.textContent(), /\.igpa/i);
  };
  await checkSubtaskFiles();
  assert.equal(await full.getByRole("button", { name: /^Download / }).count(), outputs.length);
  assert.doesNotMatch(await full.textContent(), /igpa|zip|Download all/i);
  assert.equal(state.downloads, 0);
  await shot(page, "final-files");
  await page.evaluate(() => { window.fixtureRuntime.holdImport = true; });
  await byName(full, "Read generated text").click();
  await byName(full, "Cancel").click();
  await page.waitForFunction(() => window.fixtureRuntime.importCanceled);
  await byName(full, "Read generated text").click();
  await full.getByText("jour rouge", { exact: true }).waitFor();
  const calls = await page.evaluate(() => window.fixtureRuntime.decoded);
  assert.equal(calls.length, 2);
  assert.deepEqual(calls[1], { taskId: id, source, tokenIds: [4, 5, 2] });
  await page.evaluate(() => {
    window.showSaveFilePicker = async ({ suggestedName }) =>
      (await navigator.storage.getDirectory()).getFileHandle(suggestedName, { create: true });
  });
  for (const output of outputs) {
    const filename = output.name + "." + output.format;
    const button = byName(full, "Download " + filename);
    await button.click();
    await full.getByText("Saved " + filename, { exact: true }).waitFor({ state: "attached" });
    const text = await page.evaluate(async name => {
      const file = await (await navigator.storage.getDirectory()).getFileHandle("tensor-" + name);
      return (await file.getFile()).text();
    }, filename);
    assert.equal(text, output.payload ?? output.name + " " + output.format);
  }
  assert.equal(state.downloads, 5);
  await byName(dialog, "List").click();
  await checkSubtaskFiles();
  assert.equal(await full.getByRole("button", { name: /^Download / }).count(), outputs.length);
  await page.setViewportSize({ width: 360, height: 800 });
  assert.equal(await full.evaluate(e => e.scrollWidth > e.clientWidth + 1), false);
  await shot(page, "final-files-mobile");
  console.log("Independent full WAV, PNG, AVI, PLY, unknown-format, text and JSON downloads with partial history passed.");
}

async function combinedResult(page, state, taskId) {
  const job = state.tasks.find(item => item.id === taskId);
  Object.assign(job, { status: "Completed", completionPercent: 100, subtasksCount: 10 });
  const values = [5n, -1n, 83n, 9223372036854775807n];
  const rows = [];
  for (const [index, value] of values.entries()) {
    const header = Buffer.alloc(128, 32);
    header.set([147, 78, 85, 77, 80, 89, 1, 0, 118, 0]);
    header.write("{'descr': '<i8', 'fortran_order': False, 'shape': (1, 1), }", 10, "ascii");
    header[127] = 10;
    const file = Buffer.concat([header, Buffer.from(new BigInt64Array([value]).buffer)]);
    for (const layer of [0, 1]) {
      const id = crypto.randomUUID();
      const fileFormat = layer ? "npy" : "igt";
      if (layer) state.resultFiles.set(id, file);
      rows.unshift({
        id, taskId, status: 3, taskType: 1, createdAtUtc: job.createdAt, startedAtUtc: job.createdAt,
        partition: { partitionKey: `${"b".repeat(32)}:${layer}:${index}`, isTerminal: layer === 1, topologyLevel: layer },
        executionSpec: { runMode: "inference", shard: { index, count: 4, fraction: 0.25 } },
        outputArtifacts: [{
          tensorName: "prediction", payloadType: "Binary", fileFormat, sha256: createHash("sha256").update(file).digest("hex"),
          fileUrl: `/api/tasks/artifact?taskId=${taskId}&subtaskId=${id}&fileType=2&inputName=prediction&fileExtension=${fileFormat}`,
        }],
      });
    }
  }
  state.taskOutputs.set(taskId, [{ name: "prediction", format: "npy", numpyParts: rows
    .filter(row => row.outputArtifacts[0].fileFormat === "npy")
    .sort((a, b) => a.executionSpec.shard.index - b.executionSpec.shard.index)
    .map(row => ({ reference: row.outputArtifacts[0].fileUrl, sha256: row.outputArtifacts[0].sha256 })) }]);
  const retried = rows.at(-1);
  rows.unshift({ ...retried, id: crypto.randomUUID(), replacedBy: retried.id, incident: "Error", status: 4,
    outputArtifacts: [], failureReason: "The worker stopped reporting progress" });
  rows.push({ id: crypto.randomUUID(), taskId, status: 3, taskType: 1, createdAtUtc: job.createdAt,
    executionSpec: { runMode: "compile" }, outputArtifacts: [] });
  state.rows.set(taskId, rows);
  state.emit("TaskCompleted", job);
  const row = page.getByRole("row").filter({ hasText: "Graph pipeline" });
  await row.getByText("Completed", { exact: true }).waitFor();
  await byName(row, "Graph pipeline").click();
  const dialog = await checkDialog(page);
  const full = dialog.getByRole("region", { name: "Final results" });
  const download = byName(full, "Download prediction.npy");
  await download.waitFor();
  assert.equal(await dialog.getByText(/IGT transfer/).count(), 4);
  assert.doesNotMatch(await dialog.textContent(), /prediction\.igt/);
  await shot(page, "combined-results");
  const failed = dialog.locator('[data-incident="Error"]');
  await failed.waitFor();
  assert.equal(await dialog.locator("[data-execution-node]").count(), 10);
  assert.equal(await failed.count(), 1);
  const reason = dialog.getByText("The worker stopped reporting progress", { exact: true });
  assert.ok(await reason.evaluate(el => el.tagName === "P" && !el.closest('[role="alert"]')
    && getComputedStyle(el).backgroundColor === "rgba(0, 0, 0, 0)"));
  assert.match(await failed.textContent(), /PC 10/);
  assert.match(await failed.textContent(), /Failed · Retried as S/);
  await failed.scrollIntoViewIfNeeded();
  await shot(page, "failed-node");
  await byName(dialog, "List").click();
  assert.match(await failed.textContent(), /PC 10/);
  await failed.scrollIntoViewIfNeeded();
  await shot(page, "failed-list");
  await dialog.getByRole("button", { name: /View failed attempt .*PC 10/ }).click();
  const failedTimeline = page.getByRole("dialog", { name: "Subtask timeline" });
  await failedTimeline.getByText("The worker stopped reporting progress").waitFor();
  assert.match(await failedTimeline.textContent(), /PC 10 · Error/);
  await page.keyboard.press("Escape");
  await failedTimeline.waitFor({ state: "hidden" });
  await byName(dialog, "Graph").click();

  // Use Chromium's private test filesystem so the worker receives a real FileSystemFileHandle.
  await page.evaluate(() => {
    window.showSaveFilePicker = async ({ suggestedName }) =>
      (await navigator.storage.getDirectory()).getFileHandle(suggestedName, { create: true });
  });
  const readResult = async () => Buffer.from(await page.evaluate(async () => {
    const file = await (await navigator.storage.getDirectory()).getFileHandle("result-prediction.npy");
    return [...new Uint8Array(await (await file.getFile()).arrayBuffer())];
  }));
  await download.click();
  await full.getByText("Verified all 4 microbatches.").waitFor();
  const result = await readResult();
  const offset = result.readUInt16LE(8) + 10;
  assert.match(result.subarray(10, offset).toString("ascii"), /'shape': \(4, 1\)/);
  assert.deepEqual(result.subarray(offset), Buffer.from(new BigInt64Array(values).buffer));

  // A modified last file cannot overwrite a verified result.
  const [lastId, lastFile] = Array.from(state.resultFiles.entries()).at(-1);
  lastFile[128] ^= 1;
  await download.click();
  await full.getByText(/SHA-256 check failed/).waitFor();
  assert.deepEqual(await readResult(), result);
  state.resultFiles.get(lastId)[128] ^= 1;

  await page.evaluate(() => { window.showSaveFilePicker = undefined; });
  const pending = page.waitForEvent("download");
  await download.click();
  const fallback = await pending;
  assert.equal(fallback.suggestedFilename(), "result-prediction.npy");
  assert.deepEqual(await readFile(await fallback.path()), result);
  await fallback.delete();
  await page.setViewportSize({ width: 360, height: 800 });
  await checkDialog(page);
  await shot(page, "combined-mobile");
  await failed.scrollIntoViewIfNeeded();
  assert.equal(await dialog.locator("table").evaluate(t => t.parentElement.scrollWidth > t.parentElement.clientWidth + 1), false);
  await shot(page, "failed-mobile");
  await page.setViewportSize({ width: 736, height: 414 });
  await checkDialog(page);
  await page.setViewportSize({ width: 1400, height: 900 });
  assert.doesNotMatch(await page.content(), /sig=offline-only/);
  await page.keyboard.press("Escape");
  await dialog.waitFor({ state: "hidden" });
  console.log("Verified NPY assembly, private file streaming, corrupt final shard rollback and Blob fallback passed.");
}

async function requester({ page, state }) {
  const newRequest = byName(page, "New request");
  const button = name => byName(page.getByRole("dialog"), name);
  const next = () => button("Next").click();
  const open = async name => {
    await newRequest.click();
    const modal = await checkDialog(page);
    await chooseNetwork(modal);
    await modal.getByLabel("Name", { exact: true }).fill(name);
    return modal;
  };
  const submit = async () => {
    await button("Request execution").click();
    await page.getByRole("dialog").waitFor({ state: "hidden" });
  };
  const openResult = async name => {
    await byName(page, name).click();
    return checkDialog(page);
  };
  const close = async () => {
    await page.keyboard.press("Escape");
    await page.getByRole("dialog").waitFor({ state: "hidden" });
  };

  await byName(page, "Story generator").waitFor();
  await page.getByText("$0.96823", { exact: true }).waitFor();
  await page.getByText("132/134 requests completed", { exact: true }).waitFor();
  assert.match(await page.locator("body").ariaSnapshot(), /Image classifier/);
  await eventually(() => state.connected, "SignalR handshake");
  await checkMeter(page, "Request progress", 0);
  await shot(page, "history");
  for (const width of [1400, 1220, 1152, 966, 900, 810, 768, 767, 690, 530, 390, 320]) {
    await page.setViewportSize({ width, height: 900 });
    const clipped = await page.locator(".request-history table").evaluate(node =>
      [node.parentElement, node, ...node.querySelectorAll("tbody tr, td")].some(el => el.scrollWidth > el.clientWidth + 1));
    assert.equal(clipped, false, "Request history exceeds viewport at " + width);
    if (width === 390) {
      await byName(page, "Story generator").scrollIntoViewIfNeeded();
      await shot(page, "history-mobile");
    }
  }
  await page.setViewportSize({ width: 1400, height: 900 });
  const initialReads = state.allRequests.length;
  const report = completed => state.emit("OnProgressUpdate", {
    subtask: { id: state.rows.get(state.live.id)[1].id, taskId: state.live.id },
    progress: 5 + completed * 20,
    language: { phase: "inference", completed, total: 4, text: completed > 1 ? " time in" : " time", version: 0 },
    lastHeartbeatAtUtc: new Date().toISOString(),
  });
  report(1);
  await page.getByText("1/4 tokens").waitFor();
  assert.equal(state.allRequests.length, initialReads, "Progress should not refetch history");
  let dialog = await openResult("Story generator");
  await dialog.getByText("Layers 1–15").waitFor();
  report(2);
  await dialog.getByText(" time in", { exact: true }).waitFor();
  assert.equal(await dialog.locator("pre").textContent(), " time in");
  await checkMeter(dialog, "Overall progress", 50);
  await shot(page, "progress");
  await close();
  await byName(page, "Story generator").and(page.locator(":focus")).waitFor({ timeout: 1500 });
  console.log("Live completion, preserved whitespace and keyboard focus passed.");

  dialog = await open("Next token");
  await shot(page, "model");
  await dialog.getByText("Hugging Face", { exact: true }).click();
  assert.equal(await dialog.getByLabel("Hugging Face model ID").inputValue(), model);
  await shot(page, "model-hf");
  await next();
  await next();
  await dialog.getByRole("alert").getByText("Enter a prompt.").waitFor();
  assert.equal(await dialog.getByLabel("Devices", { exact: true }).getAttribute("max"), "7");
  await shot(page, "prompt-error");
  assert.equal(state.plans.length, 0);
  await dialog.getByLabel("Prompt", { exact: true }).fill("Once upon a");
  await shot(page, "prompt");
  const previewGate = Promise.withResolvers();
  state.failNextPreviewAfter = previewGate.promise;
  try {
    await next();
    await dialog.getByText("Checking compatible devices…").waitFor();
    await checkControlContrast(dialog.getByLabel("Prompt", { exact: true }));
    await checkControlContrast(dialog.getByLabel("Devices", { exact: true }));
  } finally { previewGate.resolve(); }
  await dialog.getByText("Choose a public model with a valid revision.").waitFor();
  await shot(page, "model-error");
  assert.equal(await dialog.getByLabel("Prompt", { exact: true }).inputValue(), "Once upon a");
  await dialog.getByLabel("Devices", { exact: true }).fill("3");
  state.queued = true;
  await next();
  await dialog.getByText("30 layers on 3 devices").waitFor();
  assert.match(await dialog.ariaSnapshot(), /wait in the queue/);
  assert.doesNotMatch(await dialog.textContent(), /Only send data you can share/);
  await shot(page, "preview");
  await page.setViewportSize({ width: 390, height: 844 });
  await checkDialog(page);
  await shot(page, "preview-mobile");
  const top = async name => (await button(name).boundingBox()).y;
  assert.equal(await top("Cancel"), await top("Request execution"));
  await page.emulateMedia({ colorScheme: "dark" });
  await page.locator("html.dark").waitFor();
  await shot(page, "preview-dark");
  await page.emulateMedia({ colorScheme: "light" });
  await page.setViewportSize({ width: 1400, height: 900 });
  await submit();
  const created = state.creates.at(-1);
  assert.equal(created.run.inputs.prompt, "Once upon a");
  assert.equal(created.definition.maxNewTokens, 1);
  assert.equal(created.definition.workerCount, 3);
  assert.equal(created.definition.model, model);
  assert.equal(created.definition.revision, revision);
  assert.equal(state.plans.at(-1).revision, revision);
  assert.equal(created.run.max_cost_usd, 0.00072);
  assert.equal(state.plans.at(-1).taskId, created.taskId);
  assert.equal(state.uploads.length, 0);
  dialog = await openResult("Next token");
  await dialog.getByText("Generated text").waitFor();
  await dialog.locator("[data-dependency]").first().waitFor({ state: "attached" });
  assert.equal(await dialog.locator("[data-execution-node]").count(), 3);
  assert.equal(await dialog.locator("[data-dependency]").count(), 2);
  assert.equal(await dialog.locator("tr:has([data-execution-node] + [data-execution-node])").count(), 0);
  await byName(dialog, "List").click();
  await dialog.getByText("From S1", { exact: true }).waitFor();
  await byName(dialog, "Graph").click();
  await byName(dialog, "View receipt").click();
  await page.getByText("Compute receipt").waitFor();
  await page.keyboard.press("Escape");
  await page.getByText("Compute receipt").waitFor({ state: "hidden" });
  assert.equal(await dialog.locator("pre").textContent(), " time");
  await shot(page, "inference");
  await page.setViewportSize({ width: 390, height: 844 });
  assert.equal(await dialog.locator("table").evaluate(t => t.parentElement.scrollWidth > t.parentElement.clientWidth + 1), false);
  await shot(page, "inference-mobile");
  await page.setViewportSize({ width: 1400, height: 900 });
  await byName(dialog, "Timeline").first().click();
  const timeline = page.getByRole("dialog", { name: "Subtask timeline" });
  await timeline.getByText("Worker accepted this stage.").waitFor();
  await timeline.getByText("View metadata").click();
  await byName(timeline, "JSON").click();
  assert.match(await timeline.locator("pre").textContent(), /"count": 2/);
  assert.doesNotMatch(await timeline.textContent(), /hidden access token/);
  await shot(page, "timeline");
  await page.keyboard.press("Escape");
  await timeline.waitFor({ state: "hidden" });
  await close();
  console.log("Language validation, failed/retried preview, pinned inference and timeline passed.");

  dialog = await openResult("Robotics adapter");
  await button("Use adapter").waitFor();
  await shot(page, "adapter");
  await page.evaluate(() => { window.showSaveFilePicker = undefined; });
  await button("Adapter 1 of 2").click();
  await eventually(() => state.downloads === 1, "Authenticated artifact download");
  assert.doesNotMatch(await page.content(), /sig=offline-only/);
  await page.evaluate(() => {
    window.fixtureRuntime.nativeFileSave = true;
    window.fixtureRuntime.fileResult = "exists";
    window.showSaveFilePicker = async ({ suggestedName }) => {
      window.suggestion = suggestedName;
      return (await navigator.storage.getDirectory()).getFileHandle("renamed.safetensors", { create: true });
    };
  });
  const output = button("Adapter 2 of 2");
  const gate = Promise.withResolvers();
  const pendingOutput = page.waitForRequest("**/test-output?*");
  await page.route("**/test-output?*", async route => {
    await gate.promise;
    await route.abort();
  }, { times: 1 });
  try {
    await output.click();
    await pendingOutput;
    await button("Cancel").click();
  } finally { gate.resolve(); }
  await dialog.getByText("Saving…").waitFor({ state: "hidden" });
  assert.equal(await dialog.getByRole("alert").count(), 0);
  await page.route("**/test-output?*", route => route.fulfill({
    status: 200, headers: { "Access-Control-Allow-Origin": "*" }, body: "",
  }), { times: 1 });
  await output.click();
  await dialog.getByText("Couldn’t save the file. Try again.").waitFor();
  await output.click();
  await dialog.getByText("Saved", { exact: true }).waitFor();
  assert.equal(await page.evaluate(() => window.suggestion), "tensor-adapter.safetensors");
  const savedContent = () => page.evaluate(async () => {
    const handle = await (await navigator.storage.getDirectory()).getFileHandle("renamed.safetensors");
    return (await handle.getFile()).text();
  });
  assert.equal(await savedContent(), "result");
  assert.doesNotMatch(await dialog.textContent(), /already exists/);
  assert.equal(await page.evaluate(() => window.fixtureRuntime.transferCalls.length), 0);
  await output.click();
  await dialog.getByText("This file already exists. Choose a new name.").waitFor();
  assert.equal(await savedContent(), "result");
  await page.evaluate(() => {
    window.showSaveFilePicker = async () => { throw new DOMException("Canceled", "AbortError"); };
  });
  await output.click();
  await dialog.getByText(/already exists/).waitFor({ state: "hidden" });
  assert.equal(await dialog.getByRole("alert").count(), 0);
  assert.equal(state.downloads, 2);
  await page.evaluate(() => {
    window.showSaveFilePicker = undefined;
    window.fixtureRuntime.nativeFileSave = false;
  });
  console.log("Subtask output contents, chosen name, existing data and picker cancellation passed.");
  await button("Use adapter").click();
  await chooseNetwork(dialog);
  await dialog.getByText("LoRA adapter from Robotics adapter").waitFor();
  await dialog.getByLabel("Name", { exact: true }).fill("Apply adapter");
  await next();
  await dialog.getByLabel("Prompt", { exact: true }).fill("The arm reached");
  await dialog.getByLabel("Devices", { exact: true }).fill("3");
  await next();
  await dialog.getByText("30 layers on 3 devices").waitFor();
  await submit();
  assert.equal(state.creates.at(-1).resumeFromTaskId, state.adapter.id);
  assert.equal(state.creates.at(-1).type, 1);
  assert.equal(state.creates.at(-1).revision, revision);
  assert.equal(state.creates.at(-1).workerCount, 3);
  assert.equal(state.trainingQuotes.length, 0, "Inference must never request training prices");
  console.log("Ephemeral storage download and reuse of a two-device adapter on three devices passed.");

  dialog = await openResult("Robotics adapter");
  await button("Continue training").click();
  await chooseNetwork(dialog);
  await dialog.getByLabel("Name", { exact: true }).fill("Continue robotics");
  await next();
  await dialog.getByLabel("Import text").setInputFiles(fixture("small.jsonl", Buffer.from('{"text":"one"}\n"two"')));
  await dialog.getByText("Execution settings").click();
  await dialog.getByLabel("Read JSON Lines").waitFor({ state: "attached" });
  await checkControlContrast(dialog.getByLabel("LoRA rank"));
  assert.equal(await dialog.getByLabel("Read JSON Lines").isChecked(), true);
  assert.equal(await dialog.getByLabel("Training text").inputValue(), '{"text":"one"}\n"two"');
  await dialog.getByLabel("Sequences per step").fill("4");
  await dialog.getByLabel("Epochs", { exact: true }).fill("2");
  const limit = dialog.getByLabel("Maximum training steps");
  assert.equal(await limit.inputValue(), "100");
  for (const invalid of ["1", "1000001"]) {
    await limit.fill(invalid);
    await next();
    await dialog.getByText(/at least one step per epoch/).waitFor();
  }
  await limit.fill("100");
  const big = Buffer.from('{"text":"robot movement through the warehouse"}\n'.repeat(6500));
  await dialog.getByLabel("Import text").setInputFiles(fixture("training.jsonl", big));
  await dialog.getByText("training.jsonl").waitFor();
  const plansBeforeLimit = state.plans.length;
  await next();
  await dialog.getByText(/between 3[.,\s]?250 and 1[.,\s]?000[.,\s]?000/).waitFor();
  assert.equal(state.plans.length, plansBeforeLimit, "A known step shortfall needs no remote preview");
  assert.equal(state.trainingQuotes.length, 0, "Reject underfunded training locally");
  await limit.fill("4000");
  await shot(page, "lora-input");
  state.queued = false;
  await next();
  await dialog.getByText(/6[.,\s]?500 sequences/).waitFor();
  const quote = dialog.getByRole("region", { name: "Quote" });
  assert.match(await quote.textContent(), /\$0\.48.*Up to 4[.,\s]?000 training steps/);
  const initialQuote = state.trainingQuotes.at(-1);
  assert.equal(initialQuote.uploads, 0);
  assert.equal(initialQuote.maxTrainingSteps, 4000);
  const preview = state.plans.at(-1);
  await shot(page, "lora-preview");
  await page.setViewportSize({ width: 320, height: 640 });
  await checkDialog(page);
  await shot(page, "lora-preview-mobile");
  await page.setViewportSize({ width: 1400, height: 900 });
  assert.equal(preview.datasetBytes, big.length);
  assert.equal(preview.prompt, "");
  assert.equal(preview.datasetUrl, undefined);
  assert.equal(preview.datasetSha256, undefined);
  assert.equal(state.uploads.length, 0, "Training data uploaded during preview");
  const createdBeforeUpload = state.creates.length;
  state.onNextUpload = () => page.clock.setFixedTime(new Date(Date.now() + 360000));
  await button("Request execution").click();
  await dialog.getByText(/training quote expired/).waitFor();
  await shot(page, "quote-expired");
  assert.equal(state.creates.length, createdBeforeUpload, "An expired quote cannot authorize submission");
  assert.equal(state.uploads.length, 1, "The file transfer started before the quote expired");
  await page.clock.setFixedTime(new Date());
  await quote.getByText("Expired quote").waitFor();
  state.trainingRate = .000125;
  const plansBeforeRenewal = state.plans.length;
  await button("Refresh quote").click();
  await quote.getByText("$0.5", { exact: true }).waitFor();
  assert.equal(state.plans.length, plansBeforeRenewal, "Renewing a quote must reuse the model preview");
  assert.equal(state.creates.length, createdBeforeUpload, "Changed prices require explicit confirmation");
  assert.notEqual(state.trainingQuotes.at(-1).quoteId, initialQuote.quoteId);
  state.trainingRate = .00012;
  state.failNextCreate = true;
  await button("Request execution").click();
  await dialog.getByText("Retry the same request.").waitFor();
  await submit();
  const continuation = state.creates.at(-1);
  assert.deepEqual(continuation, state.creates.at(-2));
  assert.equal(continuation.resumeFromTaskId, state.adapter.id);
  assert.equal(continuation.adapterRank, 4);
  assert.equal(continuation.type, 0);
  assert.equal(continuation.maxTrainingSteps, 4000);
  assert.equal(continuation.maxCostUsd, 0.5);
  assert.equal(continuation.quoteId, state.trainingQuotes.at(-1).quoteId);
  assert.equal(continuation.sequencesPerStep, 4);
  assert.equal(continuation.jsonLines, true);
  assert.equal(continuation.datasetSha256, createHash("sha256").update(big).digest("hex").toUpperCase());
  assert.match(continuation.datasetUrl, /fileType=1&inputName=dataset&fileExtension=jsonl$/);
  assert.equal(state.uploads.length, 1);
  dialog = await openResult("Continue robotics");
  const stepsBilled = /Training steps billed · 3[.,\s]?600 of 4[.,\s]?000/;
  await dialog.getByText(stepsBilled).waitFor();
  await byName(dialog, "View receipt").click();
  const receipt = page.getByRole("dialog", { name: "Compute receipt" });
  await receipt.getByText(stepsBilled).waitFor();
  assert.doesNotMatch(await receipt.textContent(), / in · .* out/);
  await shot(page, "lora-receipt");
  await page.keyboard.press("Escape");
  await receipt.waitFor({ state: "hidden" });
  await close();
  console.log("LoRA import, step limits, quote renewal after upload, retries and billed steps passed.");

  dialog = await openResult("Image classifier");
  await button("Download checkpoint").waitFor();
  await byName(dialog, "View receipt").waitFor();
  assert.doesNotMatch(await dialog.textContent(), /Training steps billed|Training step limit/);
  assert.equal(await button("Download checkpoint").count(), 1);
  assert.equal(await dialog.getByText(/128 samples/).count(), 3);
  assert.doesNotMatch(await dialog.textContent(), /trainable-f32|global-f32/);
  await shot(page, "training-results");
  await dialog.getByText("Model and inputs").click();
  await page.evaluate(() => { window.fixtureRuntime.nativeFileSave = true; });
  const nativeReference = button("model.onnx");
  await page.evaluate(() => { window.fixtureRuntime.fileResult = "exists"; });
  await nativeReference.click();
  await dialog.getByText("This file already exists. Choose a new name.").waitFor();
  await shot(page, "save-error");
  await page.evaluate(() => { window.fixtureRuntime.fileResult = "started"; });
  await nativeReference.click();
  await dialog.getByText("Saving…").waitFor();
  await checkIndeterminate(dialog, "model.onnx");
  await page.evaluate(() => {
    const bridge = window.fixtureRuntime;
    bridge.fire("files:progress", { id: bridge.fileId, phase: "downloading", received: 5, total: 10 });
  });
  await dialog.getByText("50%", { exact: true }).waitFor();
  await checkMeter(dialog, "model.onnx", 50);
  await shot(page, "save-native");
  await button("Cancel").click();
  await nativeReference.click();
  await dialog.getByText("Saving…").waitFor();
  await page.evaluate(() => {
    const bridge = window.fixtureRuntime;
    bridge.fire("files:progress", { id: bridge.fileId, phase: "saved" });
  });
  await dialog.getByText("Saved", { exact: true }).waitFor();
  const calls = await page.evaluate(() => window.fixtureRuntime.transferCalls);
  assert.deepEqual(calls.map(c => c.method), ["files:save", "files:save", "files:cancel", "files:save"]);
  assert.ok(calls[0].payload.reference.startsWith("/api/tasks/artifact?"));
  assert.doesNotMatch(JSON.stringify(calls), /https?:|sig=|offline-test-token/);
  assert.equal(state.downloads, 2);
  await page.evaluate(() => { window.fixtureRuntime.nativeFileSave = false; });
  console.log("Native file progress, cancellation, retry and relative references passed.");

  await close();

  dialog = await open("Graph pipeline");
  await dialog.getByText("ONNX file", { exact: true }).click();
  await dialog.getByLabel("ONNX model", { exact: true }).setInputFiles(fixture("packed-port.onnx"));
  await next();
  await dialog.getByText(/Export the model with dense numeric/).waitFor();
  assert.equal(await dialog.getByLabel("Input 1 name").count(), 0);
  assert.equal(await dialog.getByText("private-bridge-detail").count(), 0);
  await dialog.getByLabel("ONNX model", { exact: true }).setInputFiles(fixture("graph.onnx"));
  await next();
  assert.equal(await dialog.getByLabel("Input 1 name").inputValue(), "x");
  await dialog.getByLabel("JSON values").fill("[[1],[2],[3],[4]]");
  for (let i = 0; i < 3; i++) await button("Previous").click();
  await dialog.getByText("Request template", { exact: true }).click();
  for (let i = 0; i < 3; i++) await next();
  await dialog.getByLabel("Fix this value in the template").waitFor();
  assert.doesNotMatch(await dialog.textContent(), /Copy API key|\[\[1\]/);
  await shot(page, "onnx-api");
  for (let i = 0; i < 3; i++) await button("Previous").click();
  await dialog.getByText("Run now", { exact: true }).click();
  for (let i = 0; i < 3; i++) await next();
  await dialog.getByText("Execution settings").click();
  await dialog.getByLabel("Inference hardware").click();
  await page.getByRole("option", { name: "NPU (Windows ML)" }).click();
  await dialog.getByText("Requires a verified NPU", { exact: false }).waitFor();
  await dialog.getByLabel("Inference hardware").click();
  await page.getByRole("option", { name: "GPU (DirectML)" }).click();
  await dialog.getByLabel("Split the graph into stages").check();
  await select(dialog, /Split the calculation by/, "A matrix operation");
  await dialog.getByLabel("Parallel branches").fill("3");
  await select(dialog, /Split the calculation by/, "Layers");
  await dialog.getByLabel("Stages", { exact: true }).fill("2");
  await dialog.getByLabel("Microbatches").fill("4");
  const stageMemory = dialog.getByLabel("Memory per stage (MiB)");
  assert.equal(await stageMemory.inputValue(), "");
  assert.equal(await stageMemory.getAttribute("placeholder"), "Automatic");
  await shot(page, "automatic-memory");
  await stageMemory.fill("256");
  const checkNavigation = async () => {
    const visible = await byName(dialog, "Next").evaluate(button => {
      const box = button.getBoundingClientRect();
      const above = document.elementFromPoint(box.x + box.width / 2, box.y + box.height / 2);
      return box.y >= 0 && box.x >= 0 && box.right <= innerWidth && box.bottom <= innerHeight && button.contains(above);
    });
    assert.ok(visible, "Navigation must be visible without scrolling to the end of the form.");
  };
  await checkNavigation();
  await shot(page, "pipeline");
  await page.setViewportSize({ width: 360, height: 720 });
  await checkNavigation();
  await dialog.getByLabel("Memory per stage (MiB)").focus();
  await page.keyboard.press("Tab");
  const unobstructed = await dialog.getByLabel("Microbatches").evaluate(field => {
    const bounds = field.getBoundingClientRect();
    const footer = field.closest("form").querySelector("footer").getBoundingClientRect();
    return document.activeElement === field && bounds.y >= 0 && bounds.bottom <= footer.top;
  });
  assert.ok(unobstructed, "Keep the focused input above the navigation bar.");
  await checkNavigation();
  await shot(page, "pipeline-mobile");
  await page.setViewportSize({ width: 1400, height: 900 });
  assert.equal(await dialog.getByLabel("Output 1 name").inputValue(), "prediction");
  await shot(page, "onnx-output");
  await select(dialog.getByRole("group", { name: "Output 1" }), /Data type/, "File");
  const before = state.uploads.length;
  await next();
  await dialog.getByText("$0.00072", { exact: true }).waitFor();
  await shot(page, "onnx-quote");
  state.dropResponse = true;
  await submit();
  const inference = state.creates.at(-1);
  assert.deepEqual(inference, state.creates.at(-2));
  assert.equal(state.tasks.filter(item => item.id === inference.taskId).length, 1);
  assert.equal(state.uploads.length, before + 1);
  assert.equal(inference.definition.source, "onnx");
  assert.deepEqual(inference.run.inputs.x, [[1], [2], [3], [4]]);
  assert.deepEqual(inference.definition.resources, { requiresGpu: true });
  assert.deepEqual(inference.definition.partitioning, {
    enabled: true, requestedStageCount: 2, microBatchCount: 4, targetStageMemoryBytes: 256 * 1048576,
  });
  assert.equal(inference.definition.outputs[0].format, "npy");
  assert.match(inference.definition.model, /^\/api\/tasks\/artifact\?/);
  console.log("ONNX graph signature, GPU, microbatches, binary results and recovery of a lost response passed.");
  await combinedResult(page, state, inference.taskId);
  assert.equal(state.trainingQuotes.length, 2, "ONNX inference and templates must not request training prices");

  dialog = await open("Synchronous training");
  await select(dialog, /Execution mode/, "Training");
  await dialog.getByText("ONNX file", { exact: true }).click();
  await dialog.getByLabel("Training model").setInputFiles(fixture("train.onnx"));
  await dialog.getByLabel("Optimizer model").setInputFiles(fixture("optimizer.onnx"));
  await dialog.getByLabel("Initial checkpoint").setInputFiles(fixture("checkpoint"));
  await shot(page, "training-model");
  await next();
  const uploads = state.uploads.length;
  const features = dialog.getByLabel("Input 1 file");
  const labels = dialog.getByLabel("Target 1 file");
  assert.equal(await dialog.getByLabel("Target 1 name").inputValue(), "labels");
  await features.setInputFiles(fixture("images.npz"));
  await labels.setInputFiles(fixture("labels.npz"));
  await dialog.getByLabel("CPU devices").fill("2");
  await select(dialog, /Synchronize weights/, "After each global batch (Synchronous SGD)");
  await dialog.getByLabel("Learning rate").fill("0.001");
  await dialog.getByText("Batch and optimizer settings").click();
  await dialog.getByLabel("Global batch size").fill("1");
  await next();
  await dialog.getByText(/Use a global batch/).waitFor();
  await shot(page, "batch-error");
  await dialog.getByLabel("Global batch size").fill("16");
  assert.equal(await dialog.getByRole("alert").count(), 0, "A corrected value must clear the previous validation message");
  await next();
  await dialog.getByText(/number of examples in your training data/).waitFor();
  await dialog.getByLabel("Examples in dataset").fill("75");
  await shot(page, "training-input");
  await next();
  await quote.getByText(/5 training steps/).waitFor();
  assert.equal(state.trainingQuotes.at(-1).maxTrainingSteps, 5);
  await button("Previous").click();
  await features.setInputFiles(fixture("images.npy", trainingArray(98, 3)));
  await labels.setInputFiles(fixture("labels.npy", trainingArray(98)));
  await dialog.getByText("Detected 98 examples in images.npy.").waitFor();
  assert.equal(await dialog.getByLabel("Examples in dataset").count(), 0);
  await shot(page, "training-target");
  for (const [status, error] of [["unavailable", /Training quote unavailable/],
    ["mismatch", /verify the maximum training charge/], ["expired", /training quote expired/]]) {
    state.nextTrainingQuote = status;
    await next();
    await dialog.getByText(error).waitFor();
    assert.equal(state.uploads.length, uploads, "No uploads until a valid quote is accepted");
  }
  await next();
  await quote.getByText(/7 training steps/).waitFor();
  await button("Previous").click();
  await dialog.getByLabel("Epochs", { exact: true }).fill("3");
  await next();
  await quote.getByText(/21 training steps/).waitFor();
  await dialog.getByText(/3 epochs · 7 steps per epoch/).waitFor();
  assert.equal(state.uploads.length, uploads);
  await shot(page, "training-quote");
  await page.setViewportSize({ width: 320, height: 640 });
  await checkDialog(page);
  await shot(page, "training-quote-mobile");
  await page.setViewportSize({ width: 1400, height: 900 });
  state.failNextCreate = true;
  await button("Request execution").click();
  await dialog.getByText("Retry the same request.").waitFor();
  await submit();
  const training = state.creates.at(-1);
  assert.deepEqual(training, state.creates.at(-2));
  assert.equal(state.uploads.length, uploads + 5);
  assert.equal(training.type, 0);
  assert.equal(training.evalModelUrl, undefined);
  assert.equal(training.training.learningRate, 0.001);
  assert.equal(training.training.batchSize, 16);
  assert.equal(training.training.sampleCount, 98);
  assert.equal(training.training.maxTrainingSteps, 21);
  assert.equal(training.training.maxCostUsd, 0.00252);
  assert.equal(training.training.quoteId, state.trainingQuotes.at(-1).quoteId);
  assert.deepEqual(training.training.distributed, {
    enabled: true, workerCount: 2, localEpochs: 1, aggregationStrategy: "synchronous-sgd",
  });
  assert.match(training.training.outputs[0].fileUrl, /inputName=target_labels&fileExtension=npy/);
  assert.deepEqual(state.uploads.slice(-5).map(slot => slot.inputName), ["model", "optimizer", "checkpoint", "x", "target_labels"]);
  dialog = await openResult("Synchronous training");
  await dialog.getByText("Training step limit · 21").waitFor();
  assert.doesNotMatch(await dialog.textContent(), /Training steps billed/);
  await close();
  const row = page.getByRole("row").filter({ hasText: "Synchronous training" });
  await checkControlContrast(byName(row, "Stop task"), true);
  await byName(row, "Stop task").click();
  await checkControlContrast(byName(row, "Confirm stop"), true);
  await shot(page, "stop-task");
  assert.equal(state.allRequests.some(value => value.endsWith("/cancel")), false);
  await byName(row, "Confirm stop").click();
  await row.getByText("Failed").waitFor();
  console.log("ONNX training input and label uploads, synchronous validation, checkpoint filtering and stop confirmation passed.");

  dialog = await open("Converted classifier");
  await select(dialog, /Execution mode/, "Training");
  await dialog.getByText("ONNX file", { exact: true }).click();
  await dialog.getByLabel("Prepare training from an inference model").check();
  await dialog.getByLabel("ONNX model", { exact: true }).setInputFiles(fixture("generic.onnx"));
  await select(dialog, /Training goal/, "Classify examples");
  await dialog.getByText("Choose which weights to update").click();
  const weights = dialog.getByLabel("Weight names (optional)");
  await weights.fill("W\nmissing");
  await next();
  await dialog.getByText(/one weight name per line/).waitFor();
  await weights.fill("W\nb");
  await page.setViewportSize({ width: 320, height: 640 });
  await checkDialog(page);
  await shot(page, "training-prepare");
  await page.setViewportSize({ width: 1400, height: 900 });
  const beforeConversion = state.uploads.length;
  await next();
  await dialog.getByLabel("Input 1 file").setInputFiles(fixture("vectors.npy", trainingArray(8, 3)));
  await dialog.getByLabel("Target 1 file").setInputFiles(fixture("labels.npy", trainingArray(8)));
  assert.equal(await dialog.getByLabel("Target 1 name").inputValue(), "labels");
  assert.equal(await dialog.getByLabel("Target 1 name").isDisabled(), true);
  await dialog.getByText("Detected 8 examples in vectors.npy.").waitFor();
  await select(dialog, /How to share the work/, "Split the model by layers");
  await dialog.getByText("Partition settings").click();
  await dialog.getByLabel("Stages", { exact: true }).fill("3");
  await select(dialog, /How to share the work/, "Split a matrix calculation");
  await dialog.getByLabel("Parallel branches").fill("2");
  await next();
  await button("Request execution").waitFor();
  assert.equal(state.uploads.length, beforeConversion);
  const conversions = () => page.evaluate(() => window.fixtureRuntime.conversions);
  const previews = await conversions();
  assert.equal(previews.length, 1);
  assert.equal(previews[0].subtaskId, undefined);
  assert.deepEqual(previews[0].objective, { kind: "crossEntropy", output: "prediction", target: "labels", parameters: ["W", "b"] });
  await submit();
  const converted = state.creates.at(-1);
  const runs = await conversions();
  assert.equal(runs.length, 2);
  assert.equal(runs[1].sourceSha256, "b".repeat(64));
  assert.equal(runs[1].subtaskId, converted.initialSubtaskId);
  assert.equal(converted.training.capturedSgd.tensorParallel, true);
  assert.equal(converted.partitioning.requestedStageCount, 2);
  assert.equal(converted.training.distributed, undefined);
  assert.equal(converted.training.sampleCount, 8);
  assert.match(converted.optimizerModelUrl, /inputName=optimizer&fileExtension=onnx/);
  assert.match(converted.checkpointUrl, /inputName=checkpoint&fileExtension=ckpt/);
  assert.deepEqual(state.uploads.slice(beforeConversion).map(slot => slot.inputName), ["x", "target_labels"]);
  console.log("Local SGD preparation, model selection, narrow layout, review and submission passed.");

  dialog = await open("Hub classifier");
  await select(dialog, /Execution mode/, "Training");
  await dialog.getByText("Hugging Face", { exact: true }).click();
  await dialog.getByLabel("Hugging Face model ID").fill("lab/tiny");
  await dialog.getByLabel(/Train a prediction head/).check();
  await dialog.getByText(/Next downloads up to/).waitFor();
  await next();
  await dialog.getByLabel("Input 1 file").setInputFiles(fixture("vectors.npy", trainingArray(8, 3)));
  await dialog.getByLabel("Target 1 file").setInputFiles(fixture("labels.npy", trainingArray(8)));
  await dialog.getByText("Detected 8 examples in vectors.npy.").waitFor();
  await select(dialog, /How to share the work/, "Split the model by layers");
  await next();
  await dialog.getByText(/classifier.weight, classifier.bias/).waitFor();
  await submit();
  const pinned = (await conversions()).at(-1);
  assert.equal(pinned.hub.revision, "c".repeat(40));
  assert.equal(pinned.hub.model, "lab/tiny");
  assert.deepEqual(pinned.objective.parameters, ["classifier.weight", "classifier.bias"]);
  assert.equal(state.creates.at(-1).training.capturedSgd.tensorParallel, false);
  console.log("Pinned Hub classification, label binding, review and staged training passed.");

  dialog = await open("Hub adapter");
  await select(dialog, /Execution mode/, "Training");
  await dialog.getByText("Hugging Face", { exact: true }).click();
  await dialog.getByLabel("Hugging Face model ID").fill("lab/adapter");
  await dialog.getByLabel(/Train a prediction head/).check();
  await dialog.getByText("Choose which weights to update").click();
  await select(dialog, /Trainable weights/, "Named parameters");
  await dialog.getByLabel("Parameter names").fill("classifier.weight\n\nbad.bias");
  await next();
  await dialog.getByText(/Some parameter names did not match/).waitFor();
  await dialog.getByText("bad.bias", { exact: true }).waitFor();
  await select(dialog, /Trainable weights/, "Existing LoRA adapter");
  await next();
  await dialog.getByText(/Enter the base model ID/).waitFor();
  await dialog.getByLabel("LoRA base model ID").fill("lab/backbone");
  await page.setViewportSize({ width: 360, height: 680 });
  await checkDialog(page);
  await shot(page, "training-adapter");
  await next();
  await dialog.getByLabel("Input 1 file").setInputFiles(fixture("vectors.npy", trainingArray(8, 3)));
  await dialog.getByLabel("Target 1 file").setInputFiles(fixture("labels.npy", trainingArray(8)));
  await dialog.getByText("Detected 8 examples in vectors.npy.").waitFor();
  await select(dialog, /How to share the work/, "Split the examples");
  await dialog.getByLabel("Training microbatches").fill("3");
  await next();
  await dialog.getByText(/Frozen weights/).waitFor();
  await dialog.getByText("Train a LoRA adapter", { exact: true }).waitFor();
  await dialog.getByText(/3 microbatches/).waitFor();
  await checkDialog(page);
  await shot(page, "training-frozen-review");
  await page.setViewportSize({ width: 1400, height: 900 });
  await submit();
  const staged = state.creates.at(-1);
  assert.equal(staged.partitioning.microBatchCount, 3);
  assert.equal(staged.partitioning.requestedStageCount, 1);
  assert.equal(staged.training.capturedSgd.weights.revision, "f".repeat(40));
  assert.equal(staged.training.capturedSgd.weights.repository, "lab/backbone");
  assert.equal(staged.training.maxTrainingSteps, staged.training.epochs);
  const reviewed = (await conversions()).at(-1);
  assert.equal(reviewed.hub.baseModel, "lab/backbone@" + "f".repeat(40));
  assert.equal(reviewed.hub.frozen, "adapter");
  console.log("Frozen base, LoRA adapter and three unequal training microbatches passed.");

  dialog = await open("Local supervised module");
  await select(dialog, /Execution mode/, "Training");
  await dialog.getByText("ONNX file", { exact: true }).click();
  await byName(dialog, "Train a local Python model").click();
  await dialog.getByText(/Review the code in the desktop app/).waitFor();
  await page.setViewportSize({ width: 360, height: 680 });
  await checkDialog(page);
  await shot(page, "training-local-module");
  await page.setViewportSize({ width: 1400, height: 900 });
  const beforeModule = state.uploads.length;
  await next();
  await dialog.getByLabel("Input 1 file").setInputFiles(fixture("vectors.npy", trainingArray(8, 3)));
  await dialog.getByText("Detected 8 examples in vectors.npy.").waitFor();
  assert.equal(await dialog.getByLabel("Target 1 file").count(), 0);
  await select(dialog, /How to share the work/, "Split the model by layers");
  await next();
  await dialog.getByText(/Local Python model · bbbbbbbbbb/).waitFor();
  await dialog.getByText(/Loss · objective/).waitFor();
  assert.equal(state.uploads.length, beforeModule);
  await submit();
  const moduleCalls = (await conversions()).filter(item => item.name === "module");
  assert.equal(moduleCalls.length, 2);
  assert.equal(moduleCalls[0].subtaskId, undefined);
  assert.equal(moduleCalls[1].sourceSha256, "b".repeat(64));
  assert.equal(moduleCalls[1].objective.output, "objective");
  assert.equal(moduleCalls[1].subtaskId, state.creates.at(-1).initialSubtaskId);
  assert.deepEqual(state.uploads.slice(beforeModule).map(slot => slot.inputName), ["x"]);
  console.log("Reviewed local training module, embedded objective and submit-only uploads passed.");

  dialog = await open("Local architecture with external state");
  await select(dialog, /Execution mode/, "Training");
  await dialog.getByText("ONNX file", { exact: true }).click();
  await byName(dialog, "Train a local Python model").click();
  await dialog.getByText("Use weights from Hugging Face", { exact: true }).click();
  await dialog.getByLabel("Train selected weights from a public checkpoint").check();
  await dialog.getByLabel("Checkpoint file or index").fill("lab/backbone/model.py");
  await next();
  await dialog.getByText(/Enter the full Hugging Face path/).waitFor();
  await dialog.getByLabel("Checkpoint file or index").fill("lab/backbone/folder/model.safetensors");
  await page.setViewportSize({ width: 360, height: 680 });
  await checkDialog(page);
  await dialog.getByLabel("Checkpoint file or index").scrollIntoViewIfNeeded();
  await shot(page, "training-program-checkpoint");
  await page.setViewportSize({ width: 1400, height: 900 });
  await next();
  await dialog.getByLabel("Input 1 file").setInputFiles(fixture("vectors.npy", trainingArray(8, 3)));
  await dialog.getByText("Detected 8 examples in vectors.npy.").waitFor();
  await next();
  await dialog.getByText("lab/backbone/folder/model.safetensors@" + "f".repeat(40)).waitFor();
  await dialog.getByText(/Frozen weights/).waitFor();
  await submit();
  const linked = (await conversions()).at(-1);
  assert.deepEqual(linked.checkpoint, { model: "lab/backbone", file: "folder/model.safetensors", revision: "f".repeat(40) });
  assert.equal(linked.partition, true);
  assert.equal(linked.objective.output, "objective");
  console.log("Pinned external checkpoint and a reviewed local training module passed.");

  const first = state.tasks[0];
  while (state.tasks.length < 101) {
    state.tasks.push({ ...first, id: crypto.randomUUID(), name: `Archived ${state.tasks.length}` });
  }
  state.emit("TaskUpdated", { id: first.id });
  await byName(page, "Load more requests").click();
  const lastRequest = byName(page, "Archived 100");
  await lastRequest.waitFor();
  assert.equal(await lastRequest.count(), 1);
  for (const [width, height] of [[1146, 672], [390, 700], [1400, 900]]) {
    await page.setViewportSize({ width, height });
    await lastRequest.scrollIntoViewIfNeeded();
    assert.equal(await page.evaluate(() => document.scrollingElement.scrollHeight - innerHeight), 0,
      "Only the request history should scroll at " + width);
    for (const control of [byName(page, "New request"), lastRequest]) {
      assert.ok(await control.evaluate(node => {
        const { top, bottom } = node.getBoundingClientRect();
        return top >= 0 && bottom <= innerHeight;
      }), "Both the header and last request should stay visible at " + width);
    }
  }
  assert.deepEqual(state.invocations, [], "Requester subscribed to the provider queue.");
  console.log("Hub-triggered refresh, pagination and single-scroll request history passed.");
}

async function provider({ page, state }) {
  await page.getByText("6 subtasks", { exact: true }).waitFor();
  await eventually(() => state.connected, "Provider socket");
  await page.getByRole("button", { name: /Inference.*Running/ }).click();
  await page.getByText("GPU · 128 MiB RAM").waitFor();
  assert.doesNotMatch(await page.locator("body").textContent(), /private parameters/);
  state.emit("OnProgressUpdate", { subtask: state.provider, progress: 43 });
  await page.getByText("43%").waitFor();
  await checkMeter(page, "Task progress", 43);
  await shot(page, "provider");
  await eventually(() => state.invocations.length > 0, "Queue observer registration");
  assert.deepEqual(state.invocations, [["JoinAvailableTasks", "user-Requestor", "Observer", null]]);
  console.log("Account-specific provider queue and progress with redacted input data passed.");
}

async function sharing({ page, state }) {
  const start = byName(page, "Share this PC");
  const pause = byName(page, "Pause sharing");
  const answer = consent => page.evaluate(choice => { window.fixtureRuntime.consent = choice; }, consent);
  const calls = () => page.evaluate(() => window.fixtureRuntime.changes);
  const auth = () => page.evaluate(() => window.fixtureRuntime.authenticated);
  await page.getByText("2 subtasks completed").waitFor();
  await page.getByRole("button", { name: /Atlas.*This PC/ }).click();
  await byName(page, "More details").click();
  await page.getByText("8 cores").waitFor();
  await page.getByText("$0.0007", { exact: true }).waitFor();
  await page.getByText("17", { exact: true }).waitFor();
  await page.getByText("0", { exact: true }).waitFor();
  const metrics = await page.locator("body").textContent();
  assert.match(metrics, /76[.,]41 GFLOP\/s/);
  assert.match(metrics, /124[.,]62 GFLOP\/s/);
  assert.match(metrics, /Intel NPU/);
  assert.match(metrics, /OpenVINO · 61[.,]25 GFLOP\/s/);
  assert.match(metrics, /28 Mbps up/);
  assert.match(metrics, /43[.,]1 ms to API/);
  assert.doesNotMatch(metrics, /99999|5 tasks\/hour|TOPS/);
  assert.equal(await page.locator("time[datetime]").count(), 3);
  assert.match(metrics, /4 GiB budget/);
  await start.waitFor();
  assert.equal(await page.evaluate(() => "ready" in window.fixtureRuntime.status.capacity), false);
  assert.doesNotMatch(metrics, /latest Windows app/);
  assert.deepEqual(await auth(), [true, true], "Restored sign-in should survive a transient native bridge failure");
  assert.deepEqual(await calls(), [], "A fresh account does not start sharing");
  await start.click();
  const consent = page.getByRole("dialog", { name: "Earn by sharing this PC" });
  const accept = byName(consent, "Start sharing");
  await accept.waitFor();
  assert.doesNotMatch(await consent.textContent(), /Resume sharing when/i);
  const profiles = consent.getByRole("group", { name: "Sharing profiles" });
  assert.equal(await profiles.getByRole("button").count(), 4);
  assert.equal(await profiles.getByRole("button", { name: /Balanced/ }).getAttribute("aria-pressed"), "true");
  assert.equal(await consent.getByRole("spinbutton").count(), 0);
  const direct = consent.getByLabel(/Allow direct connections/);
  assert.equal(await direct.isChecked(), true, "First setup suggests a direct connection before consent");
  await profiles.getByRole("button", { name: /Light.*2 GiB cache/ }).waitFor();
  await profiles.getByRole("button", { name: /Balanced.*5 GiB cache/ }).waitFor();
  await profiles.getByRole("button", { name: /More power.*10 GiB cache/ }).waitFor();
  await shot(page, "sharing-dialog");
  await consent.getByRole("button", { name: /Light/ }).click();
  assert.equal(await consent.getByRole("spinbutton").count(), 0);
  await profiles.getByRole("button", { name: /Custom/ }).click();
  assert.equal(await consent.getByRole("spinbutton").count(), 3);
  assert.equal(await consent.getByLabel("Disk cache", { exact: true }).inputValue(), "2");
  await consent.getByLabel("CPU threads", { exact: true }).fill("8");
  assert.equal(await accept.isDisabled(), true);
  await profiles.getByRole("button", { name: /More power/ }).click();
  assert.equal(await accept.isDisabled(), false);
  assert.equal(await consent.getByRole("spinbutton").count(), 0);
  await profiles.getByRole("button", { name: /Custom/ }).click();
  assert.equal(await consent.getByLabel("CPU threads", { exact: true }).inputValue(), "8");
  await byName(consent, "Not now").click();
  assert.equal((await calls()).length, 0);
  await page.getByText("Sharing is off on this PC.").waitFor();
  await shot(page, "dashboard");
  await page.evaluate(() => { window.fixtureRuntime.status.capacity.ramGiB = 0; });
  await start.click();
  await consent.getByText(/Waiting for available memory/).waitFor();
  assert.equal(await accept.isDisabled(), true);
  assert.doesNotMatch(await consent.textContent(), /1–0/);
  await page.evaluate(() => { window.fixtureRuntime.status.capacity.ramGiB = 8; });
  await answer("fail");
  await accept.click();
  await consent.getByText(/Could not save your limits/).waitFor();
  await shot(page, "sharing-error");
  await answer("allow-relay");
  await direct.uncheck();
  await accept.click();
  await page.getByText("Sharing · Connected").waitFor();
  await page.evaluate(() => {
    window.fixtureRuntime.status.connected = false;
    window.fixtureRuntime.status.capacity.ramGiB = 0;
    document.dispatchEvent(new Event("visibilitychange"));
  });
  await page.getByText("Waiting for free memory or disk space…").waitFor();
  await pause.click();
  await start.waitFor();
  await page.evaluate(() => {
    window.fixtureRuntime.status.capacity.ramGiB = 8;
    document.dispatchEvent(new Event("visibilitychange"));
  });
  await start.click();
  await page.getByText("Sharing · Connected").waitFor();
  assert.equal(await consent.count(), 0);
  const changes = await calls();
  assert.deepEqual(changes[3].preferences, changes[1].preferences);
  assert.equal(changes[3].preferences.direct, false);
  await page.evaluate(() => {
    window.fixtureRuntime.status.completedLastHour = 7;
    document.dispatchEvent(new Event("visibilitychange"));
  });
  await page.getByText("2 subtasks completed").waitFor();
  await page.getByText("On this PC in the last 24 hours").waitFor();
  await shot(page, "consent");
  assert.deepEqual((await calls()).map(c => c.enabled), [true, true, false, true]);
  await page.getByRole("button", { name: /Casey Martin/ }).click();
  await page.getByRole("menuitem", { name: "Settings", exact: true }).click();
  await byName(page, "Edit sharing limits").click();
  const edit = page.getByRole("dialog", { name: "Sharing limits" });
  const editDirect = edit.getByLabel(/Allow direct connections/);
  assert.equal(await editDirect.isChecked(), false);
  await editDirect.check();
  const customize = edit.getByRole("button", { name: /Custom/ });
  assert.equal(await edit.getByLabel("RAM", { exact: true }).count(), 0);
  await shot(page, "sharing-limits");
  await customize.click();
  assert.equal(await edit.getByLabel("RAM", { exact: true }).inputValue(), "4");
  assert.equal(await edit.getByLabel("Disk cache", { exact: true }).inputValue(), "5");
  await edit.getByLabel("RAM", { exact: true }).fill("6");
  await edit.getByRole("button", { name: /Light/ }).click();
  assert.equal(await edit.getByLabel("RAM", { exact: true }).count(), 0);
  await customize.click();
  assert.equal(await edit.getByLabel("RAM", { exact: true }).inputValue(), "6");
  await shot(page, "sharing-custom");
  await edit.getByLabel("RAM", { exact: true }).press("Enter");
  await edit.waitFor();
  await byName(edit, "Save changes").click();
  await page.getByText("6 GiB", { exact: true }).waitFor();
  await shot(page, "settings");
  await byName(page, "Edit sharing limits").click();
  assert.equal(await customize.getAttribute("aria-pressed"), "true");
  assert.equal(await edit.getByLabel("RAM", { exact: true }).inputValue(), "6");
  const size = page.viewportSize();
  await page.setViewportSize({ width: 360, height: 740 });
  await shot(page, "sharing-custom-mobile");
  assert.equal(await edit.evaluate(element => element.scrollWidth <= element.clientWidth), true);
  if (size) await page.setViewportSize(size);
  await byName(edit, "Cancel").click();
  assert.deepEqual(state.invocations, [], "The dashboard must not register browser hardware.");
  await page.getByRole("button", { name: /Casey Martin/ }).click();
  await page.getByRole("menuitem", { name: "Disconnect" }).click();
  await page.waitForURL("**/auth/login");
  assert.deepEqual(await auth(), [true, true, false]);
  assert.equal(await page.evaluate(() => window.fixtureRuntime.status.enabled), false);
  assert.equal(await page.evaluate(() => localStorage.getItem("infinitegpu.auth.token")), null);
  console.log("Hydration, React sharing dialog, profiles, retry, relay, pause, direct, settings and sign-out passed.");
}

async function olderDesktop({ page, state }) {
  await page.getByRole("button", { name: /^This PC/ }).click();
  await page.getByText("2 cores", { exact: true }).waitFor();
  await page.getByText("Measurement time unavailable").first().waitFor();
  await page.getByText(/Update the Windows app to measure/).waitFor();
  await page.getByText("Couldn’t load sharing settings.").waitFor();
  await byName(page, "Try again").waitFor();
  const text = await page.locator("body").textContent();
  assert.doesNotMatch(text, /1000|234 ms|TOPS|1[.,]65 GHz|5 tasks\/hour|\$0.0|latest Windows app/);
  assert.match(text, /Unavailable/);
  assert.equal(await byName(page, "Share this PC").count(), 0);
  await shot(page, "legacy-metrics");
  await page.getByRole("button", { name: /legacy@example.test/ }).click();
  await page.getByRole("menuitem", { name: "Update profile" }).click();
  const form = await checkDialog(page);
  await form.getByLabel("First name").fill("Taylor");
  await form.getByLabel("Last name").fill("Smith");
  state.failProfile = true;
  await byName(form, "Save changes").click();
  await form.getByRole("alert").waitFor();
  await shot(page, "profile-error");
  assert.equal(await form.getByLabel("First name").inputValue(), "Taylor");
  await byName(form, "Save changes").click();
  await page.getByRole("button", { name: /Taylor Smith/ }).waitFor();
  console.log("Legacy host estimates hidden, profile without username and safe retry passed.");
}

async function publicMetrics() {
  const html = await readFile(new URL("../../landing/index.html", import.meta.url), "utf8");
  assert.doesNotMatch(html, /Math\.random|50\+ Active Providers|volume discounts|free credits/i);
  const context = await browser.newContext({ serviceWorkers: "block" });
  const site = "https://local-landing.test";
  const api = "https://api.infinite-gpu.scalerize.fr/api/tasks/network-stats";
  let requests = 0;
  const snapshot = { connectedNodes: 0, completionCountLastHour: 27, totalProvidedTasks: 352, measuredAtUtc: new Date().toISOString() };
  await context.route("**/*", route => {
    const request = route.request();
    if (request.url() === site + "/") return route.fulfill({ contentType: "text/html", body: html });
    if (request.url() === api) {
      assert.equal(request.headers().authorization, undefined);
      assert.equal(request.headers().cookie, undefined);
      requests++;
      return route.fulfill({
        headers: { "Access-Control-Allow-Origin": site },
        status: requests === 3 ? 503 : 200,
        json: requests === 2 ? { ...snapshot, connectedNodes: -1 } : snapshot,
      });
    }
    if (request.url().startsWith("https://cdn.tailwindcss.com/"))
      return route.fulfill({ contentType: "application/javascript", body: "window.tailwind = {}" });
    return route.fulfill({ status: 204 });
  });
  const page = await context.newPage();
  try {
    const values = () => page.locator("#devices-count,#hour-count,#day-count").allTextContents();
    await page.goto(site, { waitUntil: "networkidle" });
    assert.deepEqual(await values(), ["0", "27", "352"]);
    assert.match(await page.locator("#network-measurement").textContent(), /Network snapshot/);
    for (let i = 0; i < 2; i++) {
      await page.reload({ waitUntil: "networkidle" });
      assert.deepEqual(await values(), Array(3).fill("Unavailable"));
    }
    assert.equal(requests, 3);
    console.log("Public network counts preserve zero, reject malformed data and handle unavailable measurements.");
  } finally { await context.close(); }
}

async function expiredSession() {
  const { page, context, state } = await mockedDesktop(browser, files, "Provider", "/requests", true,
    { version: requiredDesktopVersion, expired: true });
  try {
    await page.waitForURL("**/auth/login");
    await page.getByRole("button", { name: "Sign in", exact: true }).waitFor();
    assert.ok(state.allRequests.includes("/api/tasks/my-tasks"));
    assert.equal(await page.evaluate(() => localStorage.getItem("infinitegpu.auth.user")), null);
    assert.equal(await page.evaluate(() => localStorage.getItem("infinitegpu.auth.token")), null);
    await page.waitForFunction(() => window.fixtureRuntime.authenticated.at(-1) === false);
    assert.deepEqual(state.browserErrors, []);
    assert.deepEqual(state.unexpected, []);
    console.log("Expired session cleared in web and desktop, login is available after upgrade.");
  } finally { await context.close(); }
}

async function desktopUpdates(native, signedIn = true) {
  const { page, context, state } = await mockedDesktop(browser, files, signedIn ? "Provider" : null,
    signedIn ? "/requests" : "/auth/login", false,
    { version: native ? "1.1.1.0" : "1.0.16.0", targetVersion: requiredDesktopVersion, native });
  try {
    await page.setViewportSize({ width: 390, height: 730 });
    if (!native) {
      const dialog = await checkDialog(page);
      await dialog.getByText("Update InfiniteGPU", { exact: true }).waitFor();
      const link = dialog.getByRole("link", { name: "Download for Windows" });
      assert.equal(await link.getAttribute("href"),
        `https://www.infinite-gpu.scalerize.fr/releases/stable/InfiniteGPU.Desktop-${requiredDesktopVersion}-x64.msi`);
      assert.equal(await dialog.getByRole("button", { name: "Copy download link" }).count(), 1);
      await shot(page, signedIn ? "download-legacy" : "download-before-login");
      if (!signedIn) {
        await page.goto(new URL("/auth/forgot-password", page.url()).href);
        await page.getByRole("textbox").first().waitFor();
        assert.equal(await page.getByRole("dialog").count(), 0);
      }
    } else {
      const dialog = page.getByRole("region", { name: "InfiniteGPU update" });
      const event = value => page.evaluate(next => window.fixtureRuntime.fire("updates:progress", next), value);
      await dialog.waitFor();
      assert.equal(await page.getByRole("dialog").count(), 0);
      await shot(page, "download-start");
      await byName(dialog, "Show update details").click();
      await dialog.getByText("Checking the release signature…").waitFor();
      await checkIndeterminate(dialog, "Update download", [320, 747, 1376]);
      await shot(page, "download-checking");
      await page.emulateMedia({ reducedMotion: "no-preference" });
      await event({ sequence: 3, phase: "downloading", received: 34 * 1024 ** 2, total: 100 * 1024 ** 2 });
      await event({ sequence: 2, phase: "downloading", received: 1, total: 100 });
      await dialog.getByText("34%").waitFor();
      await dialog.getByText("34 MiB of 100 MiB").waitFor();
      const tone = await checkMeter(dialog, "Update download", 34);
      await shot(page, "download-native");
      await page.emulateMedia({ colorScheme: "dark", reducedMotion: "reduce" });
      await page.locator("html.dark").waitFor();
      assert.notEqual(await checkMeter(dialog, "Update download", 34), tone);
      await shot(page, "download-native-dark");
      await event({ sequence: 4, phase: "downloading", received: 100, total: 100 });
      await dialog.getByText("100%").waitFor();
      await checkMeter(dialog, "Update download", 100);
      await byName(dialog, "Cancel download").click();
      await byName(dialog, "Download update").waitFor();
      await event({ sequence: 6, phase: "error", error: "invalid" });
      await dialog.getByText(/could not be verified/).waitFor();
      await shot(page, "download-error");
      await byName(dialog, "Retry download").click();
      await event({ sequence: 8, phase: "ready", version: requiredDesktopVersion });
      const open = byName(dialog, "Open installer");
      await open.waitFor();
      await dialog.getByText(/Finish setup and reopen InfiniteGPU/).waitFor();
      await shot(page, "download-ready");
      await page.emulateMedia({ colorScheme: "light" });
      await page.locator("html.light").waitFor();
      await open.click();
      await dialog.getByText(/A job is running/).waitFor();
      await page.setViewportSize({ width: 1360, height: 768 });
      await shot(page, "download-busy");
      const commands = await page.evaluate(() => window.fixtureRuntime.transferCalls);
      assert.deepEqual(commands.map(x => x.method), ["updates:status", "updates:start", "updates:cancel", "updates:start", "updates:open"]);
      assert.ok(commands.every(x => x.payload == null));
    }
    assert.deepEqual(state.browserErrors, []);
    assert.deepEqual(state.unexpected, []);
    assert.equal(state.downloads, 0);
    console.log("Desktop update flow passed", native ? "native" : "legacy");
  } finally { await context.close(); }
}

async function run() {
  if (process.argv.includes("--tensor-graph")) return tensorGraph(browser, files, shot);
  const requesterOnly = process.argv.includes("--requester");
  const sharingOnly = process.argv.includes("--sharing");
  if (!requesterOnly && !sharingOnly) {
    await desktopUpdates(false, false);
    await desktopUpdates(false);
    await desktopUpdates(true);
    await checkBackgroundUpdates(browser, files, requiredDesktopVersion, shot);
    if (process.argv.includes("--updates")) return;
    await expiredSession();
  }
  if (!sharingOnly) await tensorGraph(browser, files, shot);
  // Both screens are open to every authenticated account regardless of registration role.
  for (const [role, route, run, legacy] of [
    ["Provider", "/requests", requester], ["Requestor", "/requests", personal],
    ["Requestor", "/requests", taskResultFiles],
    ["Requestor", "/tasks", provider], ["Requestor", "/", sharing],
    ["Provider", "/", olderDesktop, true],
  ]) {
    if (requesterOnly && run !== requester && run !== personal && run !== taskResultFiles) continue;
    if (sharingOnly && run !== sharing && run !== olderDesktop) continue;
    const desktop = await mockedDesktop(browser, files, role, route, legacy);
    try {
      await run(desktop);
      assert.deepEqual(desktop.state.unexpected, []);
      assert.deepEqual(desktop.state.browserErrors, []);
    } catch (reason) {
      await shot(desktop.page, "failure").catch(() => undefined);
      console.error("Last UI state", (await desktop.page.locator("body").ariaSnapshot()).slice(-1800));
      console.error("Unexpected requests or browser errors", desktop.state.unexpected, desktop.state.browserErrors);
      throw reason;
    } finally {
      await desktop.context.close();
    }
  }
  if (!requesterOnly && !sharingOnly) await publicMetrics();
}

try {
  await run();
} finally {
  await browser.close();
}
