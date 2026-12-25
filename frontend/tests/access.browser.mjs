import assert from "node:assert/strict";
import { mkdir } from "node:fs/promises";
import { createHash } from "node:crypto";
import path from "node:path";
import { chooseNetwork, launch, mockedDesktop } from "./desktopHarness.mjs";
import { checkLoadingThemes } from "./loading.browser.mjs";

const { browser, files } = await launch();
const { context, page, state } = await mockedDesktop(browser, files, "Provider", "/api-access");
page.setDefaultTimeout(12000);
const dialog = page.getByRole("dialog");
const button = (name, root = page) => root.getByRole("button", { name, exact: true });
const click = (name, root) => button(name, root).click();
const tab = name => page.getByRole("link", { name, exact: true }).click();
const file = name => ({ name, buffer: Buffer.from([1, 2, 3]), mimeType: "application/octet-stream" });
const hidden = () => dialog.waitFor({ state: "hidden" });
const shot = async name => {
  if (!process.env.IG_SCREENSHOTS) return;
  await mkdir(process.env.IG_SCREENSHOTS, { recursive: true });
  await page.screenshot({ path: path.join(process.env.IG_SCREENSHOTS, name + ".png"),
    animations: "disabled", mask: [page.locator("[data-private]")] });
};
async function checkMobile(name) {
  for (const width of [390, 320, 736]) {
    const height = width === 736 ? 414 : 800;
    await page.setViewportSize({ width, height });
    if (await dialog.count()) {
      const box = await dialog.boundingBox();
      assert.ok(Math.abs(box.x) < 1 && Math.abs(box.y - 48) < 1 && Math.abs(box.width - width) < 1 && Math.abs(box.height + 48 - height) < 1);
    }
    const clipped = await page.evaluate(() => [...document.querySelectorAll("main, [role=dialog], [role=dialog]>div, article")]
      .filter(el => el.scrollWidth > el.clientWidth + 2).map(el => el.tagName));
    assert.deepEqual(clipped, [], "Horizontal overflow in " + name + " at " + width);
    if (width === 390) await shot(name + "-mobile");
  }
  await page.setViewportSize({ width: 1400, height: 900 });
}

async function keys() {
  await button("New template").waitFor();
  await tab("API keys");
  await click("Create API key");
  await dialog.getByLabel("Key name").fill("Product catalogue");
  await dialog.getByLabel(/Monthly limit/).fill("12.50");
  assert.ok(await dialog.getByRole("radio", { name: /Assigned templates/ }).isChecked());
  await shot("new-key");
  await checkMobile("new-key");
  await click("Create key", dialog);
  await dialog.getByText("Save your API key").waitFor();
  assert.equal(await dialog.locator("textarea").inputValue(), "offline-synthetic-copy-only");
  await click("Done", dialog);
  await hidden();
  assert.doesNotMatch(await page.content(), /offline-synthetic-copy-only/);
  assert.doesNotMatch(await page.evaluate(() => JSON.stringify([localStorage, sessionStorage])), /offline-synthetic-copy-only/);
  await click("Create API key");
  await dialog.getByLabel("Key name").fill("Model tests");
  await dialog.getByRole("radio", { name: /direct inference/ }).check();
  assert.equal(await dialog.getByRole("checkbox", { name: /synthetic/i }).count(), 0);
  await click("Create key", dialog);
  await click("Done", dialog);
  await hidden();
  assert.equal(state.keys.length, 2);
  assert.equal(state.keys[0].templatesOnly, false);
  assert.equal(state.keys[0].synthetic, false);
  await page.getByText("Model tests", { exact: true }).waitFor();
  await shot("api-keys");
  await checkMobile("api-keys");
}

async function templates() {
  await tab("Templates");
  await click("New template");
  await dialog.getByLabel("Step 2 of 5, Run on").waitFor();
  assert.equal(await dialog.getByRole("button", { name: "Previous" }).count(), 0);
  await dialog.getByRole("radio", { name: "Mixed", exact: true }).check();
  await shot("template-mixed");
  await click("Next");
  await dialog.getByLabel("Template name").fill("Catalogue captions");
  await dialog.getByText("Hugging Face", { exact: true }).click();
  await click("Image to text");
  await click("Next");
  await dialog.getByLabel("Fix this value in the template").check();
  await dialog.getByLabel("Prompt (optional)").fill("Describe this item in ten words.");
  await shot("template-fields");
  await click("Next");
  await dialog.getByLabel("Max items per call").fill("10");
  await dialog.getByLabel("Max cost per call (USD)").fill("0.015");
  await dialog.getByRole("combobox", { name: "API key" }).click();
  await page.getByRole("option", { name: /Product catalogue/ }).click();
  await shot("template-review");
  await checkMobile("template-review");
  await click("Save draft");
  await hidden();
  const t = state.templates[0];
  assert.equal(t.keyId, state.keys[1].id);
  const catalogueKey = t.keyId;
  const def = state.definitions.get(t.id)[0];
  assert.equal(def.target, "Mixed");
  assert.equal(def.source, "pipeline");
  assert.equal(def.maxItems, 10);
  assert.equal(def.maxCostUsd, 0.015);
  assert.equal(def.inputs[1].fixed, "Describe this item in ten words.");
  assert.equal(state.creates.length, 0);
  await click("Details");
  const publication = dialog.getByRole("note").filter({ hasText: "You can copy the command now." });
  await button("Publish v1", publication).waitFor();
  const draftCommand = await dialog.locator("pre").textContent();
  assert.match(draftCommand, /--request POST/);
  assert.ok(draftCommand.includes(`/v1/templates/${t.id}/runs`));
  assert.ok(await button("Copy cURL", dialog).isEnabled());
  await shot("template-draft");
  await checkMobile("template-draft");
  await click("Publish v1", publication);
  await dialog.getByRole("combobox", { name: "API key" }).waitFor();
  assert.equal(t.state, "Draft");
  await click("Publish v1", dialog);
  await hidden();
  await page.getByText("Published v1").waitFor();
  await click("Details");
  await dialog.getByText("Copy cURL").waitFor();
  assert.equal(await publication.count(), 0);
  assert.equal(await dialog.locator("pre").textContent(), draftCommand);
  assert.match(await dialog.innerText(), /Product catalogue/);
  assert.match(await dialog.locator("pre").textContent(), /UPLOAD_ID/);
  assert.doesNotMatch(await dialog.locator("pre").textContent(), /ten words|offline-synthetic/);
  await shot("template-detail");
  await checkMobile("template-detail");
  await click("Edit as new version");
  assert.ok(await dialog.getByRole("radio", { name: "Mixed", exact: true }).isChecked());
  await click("Next");
  await click("Next");
  assert.equal(await dialog.getByLabel("Prompt (optional)").inputValue(), "Describe this item in ten words.");
  await dialog.getByLabel("Prompt (optional)").fill("Summarize this picture.");
  await click("Next");
  await click("Save version");
  await hidden();
  await page.getByText("Draft v2").waitFor();
  assert.equal(t.publishedVersion, 1);
  await click("Publish v2");
  await click("Publish v2", dialog);
  await hidden();
  await page.getByText("Published v2").waitFor();
  await click("More actions for Catalogue captions");
  await page.getByRole("menuitem", { name: "Change key" }).waitFor();
  await page.getByRole("menuitem", { name: "Pause" }).click();
  await click("Pause template", dialog);
  await hidden();
  await page.getByText("Paused v2").waitFor();
  await click("Details");
  await button("Publish v2", dialog).waitFor();
  assert.ok(await button("Copy cURL", dialog).isEnabled());
  await click("Previous version", dialog);
  await click("Publish v1", dialog);
  assert.equal(await dialog.getByLabel("Version to publish").inputValue(), "1");
  await click("Cancel", dialog);
  await hidden();
  await click("Publish v2");
  await click("Publish v2", dialog);
  await hidden();

  await click("New template");
  await dialog.getByLabel("Step 2 of 5, Run on").waitFor();
  assert.equal(await dialog.getByRole("button", { name: "Previous" }).count(), 0);
  await dialog.getByRole("radio", { name: "My PCs" }).check();
  await click("Next");
  await dialog.getByLabel("Template name").fill("Fraud score");
  await dialog.getByText("ONNX file", { exact: true }).click();
  await dialog.getByLabel("ONNX model").setInputFiles(file("graph.onnx"));
  await click("Next");
  await dialog.getByText("Execution settings").click();
  await dialog.getByLabel("Split the graph into stages").check();
  await dialog.getByLabel("Stages", { exact: true }).fill("2");
  await click("Next");
  await click("Create key", dialog);
  await dialog.getByLabel("Key name").fill("Scoring service");
  await click("Create key", dialog);
  await dialog.getByText("Save your API key").waitFor();
  await click("Done", dialog);
  await dialog.getByRole("combobox", { name: "API key" }).filter({ hasText: "Scoring service" }).waitFor();
  assert.equal(state.templates.length, 1, "Issuing a key must not also submit the template form");
  await click("Save draft");
  await hidden();
  assert.equal(state.templates[0].keyId, state.keys[0].id);
  const graph = state.definitions.get(state.templates[0].id)[0];
  assert.equal(graph.target, "Personal");
  assert.equal(graph.source, "onnx");
  assert.equal(graph.partitioning.requestedStageCount, 2);
  assert.deepEqual(graph.inputs.map(f => f.name), ["x"]);
  assert.equal(state.creates.length, 0);
  await button("Fraud score").waitFor();
  await shot("api-templates");
  await checkMobile("api-templates");
  await click("More actions for Fraud score");
  await page.getByRole("menuitem", { name: "Runs" }).waitFor();
  await shot("api-template-actions");
  await page.getByRole("menuitem", { name: "Archive" }).click();
  await click("Archive template", dialog);
  await hidden();
  await button("Fraud score").waitFor({ state: "hidden" });

  state.activity.push({ taskId: state.live.id, name: "API generation", keyId: t.keyId, templateId: t.id,
    templateVersion: 2, synthetic: false, status: "InProgress", itemCount: 2, maximumUsd: "0.001", createdAt: new Date().toISOString() });
  await tab("Runs");
  await button("API generation").waitFor();
  await shot("api-activity");
  await click("API generation");
  await dialog.getByText("Layers 1–15").waitFor();
  await page.keyboard.press("Escape");
  await hidden();

  await tab("API keys");
  await click("Rotate", page.getByRole("article").filter({ hasText: "Product catalogue" }));
  await click("Create replacement");
  await click("Done");
  await hidden();
  assert.equal(t.keyId, catalogueKey);
  await click("Finish rotation");
  await click("Switch and revoke");
  await hidden();
  assert.equal(t.keyId, state.keys[0].id);
  assert.equal(t.state, "Published");
  await click("Revoke", page.getByRole("article").filter({ hasText: state.keys[0].prefix }));
  await click("Revoke key", dialog);
  await hidden();
  assert.equal(t.keyId, null);
  assert.equal(t.state, "Paused");
}

async function modalities() {
  await tab("Requests");
  await click("New request");
  await chooseNetwork(dialog);
  await dialog.getByLabel("Name", { exact: true }).fill("Voice test");
  await dialog.getByText("Hugging Face", { exact: true }).click();
  await click("Text to audio");
  await dialog.getByLabel("Hugging Face model ID").fill("example/weights-only");
  state.rejectModel = true;
  await click("Next");
  await dialog.getByText(/weights without a model description/).waitFor();
  await dialog.getByLabel("Hugging Face model ID").waitFor();
  assert.equal(await dialog.getByText("Maximum charge").count(), 0);
  await shot("missing-model-description");
  state.rejectModel = false;
  await click("Text to audio");
  await click("Next");
  await dialog.getByLabel("Text", { exact: true }).fill("Good morning.");
  await dialog.getByText("Distribute this model").click();
  await dialog.getByLabel("Parallel passages").fill("3");
  await shot("audio-input");
  await click("Next");
  await dialog.getByText("Maximum charge").waitFor();
  await click("Request execution");
  await hidden();
  assert.equal(state.creates.at(-1).run.inputs.text, "Good morning.");
  assert.equal(state.creates.at(-1).definition.workerCount, 3);
  assert.equal(state.creates.at(-1).definition.outputs[0].format, "wav");
  const task = state.tasks[0];
  const id = crypto.randomUUID();
  const wav = Buffer.alloc(16044);
  wav.write("RIFF");
  wav.writeUInt32LE(wav.length - 8, 4);
  wav.write("WAVEfmt ", 8);
  wav.writeUInt32LE(16, 16);
  wav.writeUInt16LE(1, 20);
  wav.writeUInt16LE(1, 22);
  wav.writeUInt32LE(8000, 24);
  wav.writeUInt32LE(16000, 28);
  wav.writeUInt16LE(2, 32);
  wav.writeUInt16LE(16, 34);
  wav.write("data", 36);
  wav.writeUInt32LE(wav.length - 44, 40);
  state.resultFiles.set(id, wav);
  Object.assign(task, { status: "Completed", completionPercent: 100 });
  state.rows.set(task.id, [{ id, taskId: task.id, status: 3, taskType: 1, createdAtUtc: task.createdAt,
    executionSpec: { runMode: "pipeline" }, outputArtifacts: [{ tensorName: "audio", payloadType: "Binary", fileFormat: "wav",
      sha256: createHash("sha256").update(wav).digest("hex"),
      fileUrl: `/api/tasks/artifact?taskId=${task.id}&subtaskId=${id}&fileType=2&inputName=audio&fileExtension=wav` }] }]);
  state.emit("TaskCompleted", task);
  await click("Voice test");
  await click("Listen");
  const audio = page.locator("audio");
  await audio.waitFor();
  await page.waitForFunction(() => document.querySelector("audio")?.duration === 1);
  assert.match(await audio.getAttribute("src"), /^blob:/);
  assert.doesNotMatch(await page.content(), /sig=offline-only/);
  await shot("audio-preview");
  await click("Close preview");
  await page.locator("audio").waitFor({ state: "hidden" });
  await page.keyboard.press("Escape");
  await hidden();
  await click("New request");
  await chooseNetwork(dialog);
  await dialog.getByText("Hugging Face", { exact: true }).click();
  await click("Image to text");
  await click("Next");
  await click("Next");
  await dialog.getByText("Select a file for image.").waitFor();
  await dialog.getByLabel("Image", { exact: true }).setInputFiles(file("image.png"));
  await dialog.getByLabel("Prompt (optional)").fill("What is in this image?");
  await shot("vision-input");
  await checkMobile("vision-input");
  await click("Next");
  await click("Request execution");
  await hidden();
  const result = state.creates.at(-1);
  assert.equal(result.definition.pipeline, "image-text-to-text");
  assert.match(result.run.inputs.image, /inputName=image/);
  assert.equal(result.run.inputs.prompt, "What is in this image?");
  await click("New request");
  await chooseNetwork(dialog);
  await dialog.getByText("Hugging Face", { exact: true }).click();
  await click("Similarity");
  await click("Next");
  await dialog.getByLabel("Text", { exact: true }).fill("Grey cat");
  await dialog.getByLabel("Other", { exact: true }).fill("Gray cat");
  await click("Next");
  await click("Request execution");
  await hidden();
  assert.equal(state.creates.at(-1).definition.pipeline, "sentence-similarity");
  assert.deepEqual(state.creates.at(-1).run.inputs, { text: "Grey cat", other: "Gray cat" });
  assert.ok(!state.allRequests.includes("/api/auth/api-key"));
}

async function importGraph() {
  const start = async (auto = false) => {
    await click("New request");
    await chooseNetwork(dialog);
    await dialog.getByText("Hugging Face", { exact: true }).click();
    await dialog.getByLabel("Hugging Face model ID").fill("Xenova/all-MiniLM-L6-v2");
    if (auto) {
      state.graphOnly = true;
      await click("Next");
      await click("Use ONNX inputs");
      state.graphOnly = false;
      assert.ok(await dialog.getByLabel("Import an ONNX export").isChecked());
    } else {
      await dialog.getByText("Model revision", { exact: true }).click();
      await dialog.getByLabel("Import an ONNX export").check();
    }
    await dialog.getByLabel("ONNX path (optional)").fill("onnx/model_quantized.onnx");
  };
  await start(true);
  await checkMobile("hub-onnx");
  await page.evaluate(() => { window.fixtureRuntime.holdImport = true; });
  await click("Next");
  await page.waitForFunction(() => window.fixtureRuntime.graph != null);
  await click("Cancel", dialog);
  await hidden();
  await page.waitForFunction(() => window.fixtureRuntime.importCanceled);
  await start();
  await click("Next");
  await dialog.locator('input[value="input_ids"]').waitFor();
  const request = await page.evaluate(() => window.fixtureRuntime.graph);
  assert.equal(request.personal, false);
  assert.equal(request.repository, "Xenova/all-MiniLM-L6-v2");
  assert.equal(request.file, "onnx/model_quantized.onnx");
  await click("Previous", dialog);
  await dialog.getByText("onnx/model_quantized.onnx", { exact: true }).waitFor();
  await click("Next");
  await dialog.locator('input[value="input_ids"]').waitFor();
  await click("Cancel", dialog);
  await hidden();
}

async function guidedInputs() {
  const prior = state.quotes.length;
  await click("New request");
  await chooseNetwork(dialog);
  const sources = dialog.getByRole("group", { name: "Model source" });
  assert.deepEqual(await sources.getByRole("radio").evaluateAll(inputs => inputs.map(input => input.value)), ["language", "onnx"]);
  assert.ok(await sources.getByRole("radio", { name: "Hugging Face" }).isChecked());
  await click("Qwen4", dialog);
  assert.equal(await dialog.getByLabel("Hugging Face model ID").inputValue(), "Qwen/Qwen4-35B-A3B");
  await shot("qwen4-model-source");
  await click("Next");
  await dialog.getByText("201 GiB of RAM").waitFor();
  await dialog.getByText("133 GiB of disk").waitFor();
  await dialog.getByText(/105[.,]86 GiB of model files/).waitFor();
  await checkMobile("qwen-optional-inputs");
  await click("Next");
  await dialog.getByText("Enter a prompt or choose an image.").waitFor();
  assert.equal(state.quotes.length, prior);
  await dialog.getByLabel("Prompt (optional)").fill("Count to three.");
  await click("Next");
  await dialog.getByText("Maximum charge").waitFor();
  assert.deepEqual(state.quotes.at(-1).run.inputs, { prompt: "Count to three." });
  await page.keyboard.press("Escape");
  await hidden();

  await click("New request");
  await chooseNetwork(dialog);
  await dialog.getByText("Hugging Face", { exact: true }).click();
  await dialog.getByLabel("Hugging Face model ID").fill("example/layoutlm");
  await click("Next");
  await dialog.getByLabel("Question", { exact: true }).fill("What is the total?");
  const boxes = dialog.getByLabel("Word boxes", { exact: true });
  await checkMobile("document-inputs");
  await boxes.fill('[["Total", [25, 30, 20, 70]]]');
  await click("Next");
  await dialog.getByText(/Word box 1 must run from the top left/).waitFor();
  assert.equal(state.quotes.length, prior + 1);
  const valid = await boxes.getAttribute("placeholder");
  await boxes.fill(valid);
  await click("Next");
  await dialog.getByText("Maximum charge").waitFor();
  assert.deepEqual(state.quotes.at(-1).run.inputs, { question: "What is the total?", word_boxes: JSON.parse(valid) });
  await page.keyboard.press("Escape");
  await hidden();

  await click("New request");
  await chooseNetwork(dialog);
  await dialog.getByText("Hugging Face", { exact: true }).click();
  await dialog.getByLabel("Hugging Face model ID").fill("facebook/bart-large-mnli");
  await click("Next");
  await dialog.getByText("5 GiB of RAM").waitFor();
  await dialog.getByLabel("Text", { exact: true }).fill("A new discovery in physics.");
  const labels = dialog.getByLabel("Labels", { exact: true });
  await labels.fill("[1]");
  await click("Next");
  await dialog.getByText(/Enter 1 to 37 labels/).waitFor();
  assert.equal(state.quotes.length, prior + 2);
  await labels.fill(await labels.getAttribute("placeholder"));
  await click("Next");
  await dialog.getByText("Maximum charge").waitFor();
  assert.deepEqual(state.quotes.at(-1).run.inputs.labels, ["science", "sports"]);
  await page.keyboard.press("Escape");
  await hidden();
}

try {
  await page.setViewportSize({ width: 1400, height: 900 });
  if (!process.argv.includes("--loading")) {
    await keys();
    console.log("One-time reveal, per-key limits and scopes passed.");
    await templates();
    console.log("ONNX and Hugging Face versioning, key lifecycle and filtered run details passed.");
    await modalities();
    console.log("Image-to-text, text-to-audio, similarity, validation and private uploads passed.");
    await guidedInputs();
    await importGraph();
    console.log("ONNX Hub path, import cancellation, tensor signature and navigation passed.");
    console.log("Qwen prompt or image, PC capacity, document word boxes and zero-shot labels passed.");
  }
  await checkLoadingThemes({ page, state, shot });
  assert.deepEqual(state.unexpected, []);
  assert.deepEqual(state.browserErrors, []);
} catch (error) {
  await shot("access-failure").catch(() => undefined);
  console.error((await page.locator("body").ariaSnapshot()).replaceAll("offline-synthetic-copy-only", "[masked]").slice(-1400));
  console.error(state.unexpected, state.browserErrors);
  throw error;
} finally {
  await context.close();
  await browser.close();
}
