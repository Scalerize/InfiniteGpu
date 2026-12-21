import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { mkdir, readFile } from "node:fs/promises";
import path from "node:path";
import { launch, mockedDesktop, model, revision } from "./desktopHarness.mjs";
import { checkBackgroundUpdates } from "./updates.browser.mjs";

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

async function checkMeter(scope, label, value) {
  const meter = scope.getByRole("progressbar", { name: label, exact: true }).first();
  await meter.waitFor();
  assert.equal(await meter.getAttribute("aria-valuenow"), value == null ? null : String(value), label);
  const measurement = await meter.evaluate(async node => {
    await Promise.allSettled(node.getAnimations({ subtree: true })
      .filter(effect => effect instanceof CSSTransition).map(effect => effect.finished));
    const fill = node.firstElementChild;
    return {
      radius: getComputedStyle(node).borderRadius,
      fill: getComputedStyle(fill).backgroundColor,
      width: node.getBoundingClientRect().width,
      filled: fill.getBoundingClientRect().width,
    };
  });
  assert.notEqual(measurement.radius, "0px");
  assert.notEqual(measurement.fill, "rgba(0, 0, 0, 0)");
  assert.ok(measurement.width > 0);
  if (value != null) assert.ok(Math.abs(measurement.filled - measurement.width * value / 100) < 1, label);
  return measurement.fill;
}

async function checkDialog(page) {
  const form = page.getByRole("dialog");
  await form.waitFor();
  const snapshot = await form.ariaSnapshot();
  assert.match(snapshot, /dialog/);
  const clipped = await form.evaluate(element => element.scrollWidth > element.clientWidth + 1);
  assert.equal(clipped, false, "Modal overflows its viewport");
  return form;
}

async function combinedResult(page, state, taskId) {
  const job = state.tasks.find(item => item.id === taskId);
  Object.assign(job, { status: "Completed", completionPercent: 100, subtasksCount: 9 });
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
  rows.push({ id: crypto.randomUUID(), taskId, status: 3, taskType: 1, createdAtUtc: job.createdAt,
    executionSpec: { runMode: "compile" }, outputArtifacts: [] });
  state.rows.set(taskId, rows);
  state.emit("TaskCompleted", job);
  const row = page.getByRole("row").filter({ hasText: "Graph pipeline" });
  await row.getByText("Completed", { exact: true }).waitFor();
  await byName(row, "Graph pipeline").click();
  const dialog = await checkDialog(page);
  const full = dialog.getByRole("region", { name: "Combined results" });
  const download = byName(full, "prediction.npy");
  await download.waitFor();
  assert.equal(await dialog.getByText(/IGT transfer/).count(), 4);
  assert.doesNotMatch(await dialog.textContent(), /prediction\.igt/);
  await shot(page, "combined-results");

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
  assert.match(await page.locator("body").ariaSnapshot(), /Image classifier/);
  await eventually(() => state.connected, "SignalR handshake");
  await checkMeter(page, "Request progress", 0);
  await shot(page, "history");
  for (const width of [1400, 1152, 900, 390, 320]) {
    await page.setViewportSize({ width, height: 900 });
    const clipped = await page.locator(".request-history table").evaluate(node =>
      node.parentElement.scrollWidth > node.parentElement.clientWidth + 1);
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
  assert.equal(await byName(page, "Story generator").evaluate(node => node === document.activeElement), true);
  console.log("Live completion, preserved whitespace and keyboard focus passed.");

  dialog = await open("Next token");
  await shot(page, "model");
  await dialog.getByText("Hugging Face", { exact: true }).click();
  assert.equal(await dialog.getByLabel("Hugging Face model ID").inputValue(), model);
  await shot(page, "model-hf");
  await next();
  await next();
  await dialog.getByRole("alert").getByText("Enter a prompt.").waitFor();
  await shot(page, "prompt-error");
  assert.equal(state.plans.length, 0);
  await dialog.getByLabel("Prompt", { exact: true }).fill("Once upon a");
  await dialog.getByLabel("Devices", { exact: true }).fill("3");
  await shot(page, "prompt");
  state.failNextPreview = true;
  await next();
  await dialog.getByText("Choose a public model with a valid revision.").waitFor();
  await shot(page, "model-error");
  assert.equal(await dialog.getByLabel("Prompt", { exact: true }).inputValue(), "Once upon a");
  state.queued = true;
  await next();
  await dialog.getByText("30 layers on 3 devices").waitFor();
  assert.match(await dialog.ariaSnapshot(), /wait in the queue/);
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
  assert.equal(created.prompt, "Once upon a");
  assert.equal(created.maxNewTokens, 1);
  assert.equal(created.workerCount, 3);
  assert.equal(created.model, model);
  assert.equal(created.revision, revision);
  assert.equal(state.plans.at(-1).revision, undefined);
  assert.equal(state.plans.at(-1).taskId, created.taskId);
  assert.equal(state.uploads.length, 0);
  dialog = await openResult("Next token");
  await dialog.getByText("Generated text").waitFor();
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
  assert.doesNotMatch(await timeline.textContent(), /hidden access token/);
  await shot(page, "timeline");
  await page.keyboard.press("Escape");
  await timeline.waitFor({ state: "hidden" });
  await close();
  console.log("Language validation, failed/retried preview, pinned inference and timeline passed.");

  dialog = await openResult("Robotics adapter");
  await button("Use adapter").waitFor();
  await shot(page, "adapter");
  await button("Adapter 1 of 2").click();
  await eventually(() => state.downloads === 1, "Authenticated artifact download");
  assert.doesNotMatch(await page.content(), /sig=offline-only/);
  await page.evaluate(() => { window.fixtureRuntime.nativeFileSave = true; });
  const nativeReference = button("Adapter 2 of 2");
  await page.evaluate(() => { window.fixtureRuntime.fileResult = "exists"; });
  await nativeReference.click();
  await dialog.getByText("This file already exists. Choose a new name.").waitFor();
  await shot(page, "save-error");
  await page.evaluate(() => { window.fixtureRuntime.fileResult = "started"; });
  await nativeReference.click();
  await dialog.getByText("Saving…").waitFor();
  await page.evaluate(() => {
    const bridge = window.fixtureRuntime;
    bridge.fire("files:progress", { id: bridge.fileId, phase: "downloading", received: 5, total: 10 });
  });
  await dialog.getByText("50%", { exact: true }).waitFor();
  await checkMeter(dialog, "Adapter 2 of 2", 50);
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
  assert.equal(state.downloads, 1);
  await page.evaluate(() => { window.fixtureRuntime.nativeFileSave = false; });
  console.log("Native file progress, cancellation, retry and relative references passed.");
  await button("Use adapter").click();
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
  console.log("Ephemeral storage download and reuse of a two-device adapter on three devices passed.");

  dialog = await openResult("Robotics adapter");
  await button("Continue training").click();
  await dialog.getByLabel("Name", { exact: true }).fill("Continue robotics");
  await next();
  await dialog.getByLabel("Import text").setInputFiles(fixture("small.jsonl", Buffer.from('{"text":"one"}\n"two"')));
  await dialog.getByText("Execution settings").click();
  await dialog.getByLabel("Read JSON Lines").waitFor({ state: "attached" });
  assert.equal(await dialog.getByLabel("Read JSON Lines").isChecked(), true);
  assert.equal(await dialog.getByLabel("Training text").inputValue(), '{"text":"one"}\n"two"');
  await dialog.getByLabel("Sequences per step").fill("4");
  await dialog.getByLabel("Epochs", { exact: true }).fill("2");
  const big = Buffer.from('{"text":"robot movement"}\n'.repeat(6500));
  await dialog.getByLabel("Import text").setInputFiles(fixture("training.jsonl", big));
  await dialog.getByText("training.jsonl").waitFor();
  await shot(page, "lora-input");
  state.queued = false;
  await next();
  await dialog.getByText(/6[.,\s]?500 sequences/).waitFor();
  const preview = state.plans.at(-1);
  await shot(page, "lora-preview");
  assert.equal(preview.datasetBytes, big.length);
  assert.equal(preview.prompt, "");
  assert.equal(preview.datasetUrl, undefined);
  assert.equal(preview.datasetSha256, undefined);
  assert.equal(state.uploads.length, 0, "Training data uploaded during preview");
  state.failNextCreate = true;
  await button("Request execution").click();
  await dialog.getByText("Retry the same request.").waitFor();
  await submit();
  const continuation = state.creates.at(-1);
  assert.deepEqual(continuation, state.creates.at(-2));
  assert.equal(continuation.resumeFromTaskId, state.adapter.id);
  assert.equal(continuation.adapterRank, 4);
  assert.equal(continuation.type, 0);
  assert.equal(continuation.sequencesPerStep, 4);
  assert.equal(continuation.jsonLines, true);
  assert.equal(continuation.datasetSha256, createHash("sha256").update(big).digest("hex").toUpperCase());
  assert.match(continuation.datasetUrl, /fileType=1&inputName=dataset&fileExtension=jsonl$/);
  assert.equal(state.uploads.length, 1);
  console.log("Inline import, streaming JSONL worker, LoRA continuation and upload reuse passed.");

  dialog = await openResult("Image classifier");
  await button("Download checkpoint").waitFor();
  assert.equal(await button("Download checkpoint").count(), 1);
  assert.equal(await dialog.getByText(/128 samples/).count(), 3);
  assert.doesNotMatch(await dialog.textContent(), /trainable-f32|global-f32/);
  await shot(page, "training-results");
  await close();

  dialog = await open("Graph pipeline");
  await dialog.getByLabel("ONNX model", { exact: true }).setInputFiles(fixture("graph.onnx"));
  await next();
  assert.equal(await dialog.getByLabel("Input 1 name").inputValue(), "x");
  await dialog.getByLabel("JSON values").fill("[[1],[2],[3],[4]]");
  await dialog.getByLabel("Supply inputs through the API").check();
  await byName(dialog, "Copy API key").waitFor();
  await shot(page, "onnx-api");
  await dialog.getByLabel("Supply inputs through the API").uncheck();
  await dialog.getByText("Execution settings").click();
  await dialog.getByLabel("Inference hardware").click();
  await page.getByRole("option", { name: "NPU (Windows ML)" }).click();
  await dialog.getByText("Requires a verified NPU", { exact: false }).waitFor();
  await dialog.getByLabel("Inference hardware").click();
  await page.getByRole("option", { name: "GPU (DirectML)" }).click();
  await dialog.getByLabel("Split the graph into stages").check();
  await dialog.getByLabel("Stages", { exact: true }).fill("2");
  await dialog.getByLabel("Microbatches").fill("4");
  await dialog.getByLabel("Memory per stage (MiB)").fill("256");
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
  await next();
  assert.equal(await dialog.getByLabel("Output 1 name").inputValue(), "prediction");
  await shot(page, "onnx-output");
  await select(dialog, /Data type/, "File");
  const before = state.uploads.length;
  state.dropResponse = true;
  await submit();
  const inference = state.creates.at(-1);
  assert.deepEqual(inference, state.creates.at(-2));
  assert.equal(state.tasks.filter(item => item.id === inference.taskId).length, 1);
  assert.equal(state.uploads.length, before + 1);
  assert.equal(inference.type, 1);
  assert.deepEqual(inference.resources, { requiresGpu: true });
  assert.deepEqual(inference.partitioning, {
    enabled: true, requestedStageCount: 2, microBatchCount: 4, targetStageMemoryBytes: 256 * 1048576,
  });
  assert.equal(inference.inference.outputs[0].fileFormat, "npy");
  assert.match(inference.modelUrl, /^\/api\/tasks\/artifact\?/);
  console.log("ONNX graph signature, GPU, microbatches, binary results and recovery of a lost response passed.");
  await combinedResult(page, state, inference.taskId);

  dialog = await open("Synchronous training");
  await select(dialog, /Execution mode/, "Training");
  await dialog.getByLabel("Training model").setInputFiles(fixture("train.onnx"));
  await dialog.getByLabel("Optimizer model").setInputFiles(fixture("optimizer.onnx"));
  await dialog.getByLabel("Initial checkpoint").setInputFiles(fixture("checkpoint"));
  await shot(page, "training-model");
  await next();
  await dialog.getByLabel("Input 1 file").setInputFiles(fixture("images.npy"));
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
  await shot(page, "training-input");
  await next();
  assert.equal(await dialog.getByLabel("Target 1 name").inputValue(), "labels");
  await dialog.getByLabel("Target 1 file").setInputFiles(fixture("labels.npy"));
  await shot(page, "training-target");
  await button("Previous").click();
  await dialog.getByText("images.npy").waitFor();
  await next();
  await dialog.getByText("labels.npy").waitFor();
  const uploads = state.uploads.length;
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
  assert.deepEqual(training.training.distributed, {
    enabled: true, workerCount: 2, localEpochs: 1, aggregationStrategy: "synchronous-sgd",
  });
  assert.match(training.training.outputs[0].fileUrl, /inputName=target_labels&fileExtension=npy/);
  assert.deepEqual(state.uploads.slice(-5).map(slot => slot.inputName), ["model", "optimizer", "checkpoint", "x", "target_labels"]);
  const row = page.getByRole("row").filter({ hasText: "Synchronous training" });
  await byName(row, "Stop task").click();
  await shot(page, "stop-task");
  assert.equal(state.allRequests.some(value => value.endsWith("/cancel")), false);
  await byName(row, "Confirm stop").click();
  await row.getByText("Failed").waitFor();
  console.log("ONNX training input and label uploads, synchronous validation, checkpoint filtering and stop confirmation passed.");

  const first = state.tasks[0];
  while (state.tasks.length < 101) {
    state.tasks.push({ ...first, id: crypto.randomUUID(), name: `Archived ${state.tasks.length}` });
  }
  state.emit("TaskUpdated", { id: first.id });
  await byName(page, "Load more requests").click();
  await byName(page, "Archived 100").waitFor();
  assert.equal(await byName(page, "Archived 100").count(), 1);
  assert.deepEqual(state.invocations, [], "Requester subscribed to the provider queue.");
  console.log("Hub-triggered refresh and second history page passed.");
}

async function provider({ page, state }) {
  await page.getByText("Inference", { exact: true }).waitFor();
  await eventually(() => state.connected, "Provider socket");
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
  assert.deepEqual(await auth(), [true, true], "Restored sign-in should survive a transient native bridge failure");
  assert.deepEqual(await calls(), [], "Restoring sign-in must never start sharing");
  await start.click();
  await page.getByText("Sharing is off on this PC.").waitFor();
  await shot(page, "dashboard");
  await answer("fail");
  await start.click();
  await page.getByRole("alert").getByText("Could not change sharing. Check the Windows app.").waitFor();
  await shot(page, "sharing-error");
  await answer("allow-relay");
  await start.click();
  await page.getByText("Sharing · Connected").waitFor();
  await pause.click();
  await start.waitFor();
  await answer("allow-direct");
  await start.click();
  await page.getByText("Sharing · Direct connections allowed").waitFor();
  await page.evaluate(() => {
    window.fixtureRuntime.status.completedLastHour = 7;
    document.dispatchEvent(new Event("visibilitychange"));
  });
  await page.getByText("7 completed in the last hour").waitFor();
  await shot(page, "consent");
  assert.deepEqual(await calls(), [true, true, true, false, true].map(enabled => ({ enabled })));
  assert.deepEqual(state.invocations, [], "The dashboard must not register browser hardware.");
  await page.getByRole("button", { name: /Casey Martin/ }).click();
  await page.getByRole("menuitem", { name: "Disconnect" }).click();
  await page.waitForURL("**/auth/login");
  assert.deepEqual(await auth(), [true, true, false]);
  assert.equal(await page.evaluate(() => window.fixtureRuntime.status.enabled), false);
  assert.equal(await page.evaluate(() => localStorage.getItem("infinitegpu.auth.token")), null);
  console.log("Hydration, native consent, rejection and retry, relay, pause, direct and sign-out passed.");
}

async function olderDesktop({ page, state }) {
  await page.getByText("2 cores", { exact: true }).waitFor();
  await page.getByText("Measurement time unavailable").first().waitFor();
  await page.getByText(/Update the Windows app to measure/).waitFor();
  const text = await page.locator("body").textContent();
  assert.doesNotMatch(text, /1000|234 ms|TOPS|1[.,]65 GHz|5 tasks\/hour|\$0.0/);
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
      await checkMeter(dialog, "Update download");
      await shot(page, "download-checking");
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
  await desktopUpdates(false, false);
  await desktopUpdates(false);
  await desktopUpdates(true);
  await checkBackgroundUpdates(browser, files, requiredDesktopVersion, shot);
  if (process.argv.includes("--updates")) return;
  await expiredSession();
  // Both screens are open to every authenticated account regardless of registration role.
  for (const [role, route, run, legacy] of [
    ["Provider", "/requests", requester], ["Requestor", "/tasks", provider], ["Requestor", "/", sharing],
    ["Provider", "/", olderDesktop, true],
  ]) {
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
  await publicMetrics();
}

try {
  await run();
} finally {
  await browser.close();
}
