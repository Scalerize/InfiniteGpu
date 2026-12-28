/**
 * Capture the real request wizard through the desktop harness, stopping at Review.
 * Run from frontend with node tests/wizardTraining.mjs. To reuse an offline Vite
 * bundle, set IG_PREVIEW_DIR and IG_PREVIEW_API_ORIGIN=http://127.0.0.1:43873.
 * --refresh-training-data updates the prepared ONNX files' Data step.
 * --refresh-models updates Model for each source and the PyTorch Review.
 */
import { installPythonFixture, sampleNpy } from "./python.fixture.mjs";
import assert from "node:assert/strict";
import { mkdir, readFile, writeFile } from "node:fs/promises";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { launch, mockedDesktop, model, origin } from "./desktopHarness.mjs";

const output = fileURLToPath(new URL("../../output/playwright/wizard/training/", import.meta.url));
const refreshData = process.argv.includes("--refresh-training-data");
const refreshModels = process.argv.includes("--refresh-models");
const refresh = refreshData || refreshModels;
const targets = { Network: "InfiniteGPU network", "My PCs": "My PCs", Mixed: "Mixed" };
const views = [
  { width: 1280, height: 850, theme: "Light" },
  { width: 1280, height: 850, theme: "Dark" },
  { width: 390, height: 844, theme: "Dark" },
  { width: 390, height: 844, theme: "Light" },
];
const scenarios = [
  { source: "ONNX", name: "Training files / Single CPU", prepared: true },
  { source: "ONNX", name: "Training files / Local SGD", prepared: true, split: "local" },
  { source: "ONNX", name: "Training files / Synchronous SGD", prepared: true, split: "sync" },
  { source: "ONNX", name: "From inference / Regression", goal: "mse", split: "inputs" },
  { source: "ONNX", name: "From inference / Classification", goal: "crossEntropy", split: "tensor" },
  { source: "ONNX", name: "From inference / Model loss", goal: "loss", split: "layers" },
  { source: "PyTorch", name: "Dynamic PyTorch", goal: "loss", dynamic: true },
  { source: "PyTorch", name: "PyTorch module", goal: "loss", split: "layers" },
  { source: "PyTorch", name: "Public checkpoint / Model loss", checkpoint: true, goal: "loss", split: "layers" },
  { source: "PyTorch", name: "Public checkpoint / Classification", checkpoint: true, goal: "crossEntropy", split: "inputs" },
  { source: "PyTorch", name: "Public checkpoint / Regression", checkpoint: true, goal: "mse", split: "tensor" },
  { source: "Hugging Face", name: "LoRA", corpus: "text" },
  { source: "Hugging Face", name: "LoRA / JSON Lines", corpus: "jsonl" },
  { source: "Hugging Face", name: "Continue LoRA training", corpus: "text", resume: true },
];
for (const weights of ["Prediction head", "Prediction head with a frozen base", "Named parameters", "Existing LoRA adapter"]) {
  const custom = weights === "Named parameters" || weights === "Existing LoRA adapter";
  const goals = { crossEntropy: "Classification", mse: "Regression", ...(custom && { loss: "Model loss" }) };
  for (const [goal, title] of Object.entries(goals)) {
    const split = goal === "loss" ? "tensor" : goal === "mse" ? "layers" : "inputs";
    scenarios.push({ source: "Hugging Face", name: weights + " / " + title, weights, goal, split });
  }
}

const slug = name => name.toLowerCase().replace(/[^a-z0-9]+/g, "-");
const button = (root, name) => root.getByRole("button", { name, exact: true });
const select = async (dialog, name, value) => {
  await dialog.getByRole("combobox", { name }).click();
  await dialog.page().getByRole("option", { name: value, exact: true }).click();
};
const file = (name, buffer = Buffer.from([1, 2, 3])) => ({ name, buffer, mimeType: "application/octet-stream" });

function array(name, shape, dtype = "<f4") {
  const bytes = shape.reduce((a, b) => a * b) * (dtype === "<i8" ? 8 : 4);
  const buffer = Buffer.alloc(128 + bytes);
  buffer.set([0x93, 78, 85, 77, 80, 89, 1, 0, 118, 0]);
  buffer.write(("{'descr': '" + dtype + "', 'fortran_order': False, 'shape': (" + shape.join(", ") + ",), }")
    .padEnd(117) + "\n", 10);
  return file(name, buffer);
}

// Extend only mock native responses for goals not represented by the basic
// fixture (frozen weights, numeric labels, supervised local checkpoints).
function nativeGoals({ goal }) {
  const bridge = window.DesktopBridge;
  const invoke = bridge.invoke.bind(bridge);
  bridge.trainingWizardCalls = [];
  bridge.invoke = async (method, payload) => {
    if (method === "runtime:prepareModuleTraining" || method === "runtime:startPython")
      bridge.trainingWizardCalls.push(method);
    const result = await invoke(method, payload);
    if (method === "runtime:prepareHubTraining" && payload.hub.frozen && !result.error)
      result.frozenBytes ??= 5 * 2 ** 30;
    if (method === "runtime:prepareModuleTraining" && payload.checkpoint && goal !== "loss") {
      result.objective = { ...result.objective, kind: goal, output: "prediction", target: "labels" };
      result.signature.inputs.push({ name: "labels", shape: [-1], dataType: "int64" });
    }
    if (result?.objective && goal === "mse") {
      const labels = result.signature.inputs.find(item => item.name === result.objective.target);
      if (labels) labels.dataType = "float32";
    }
    return result;
  };
  const view = window.chrome.webview;
  view.addEventListener("message", event => {
    const reply = event.data.payload;
    if (goal === "mse" && reply?.signature?.inputs?.length === 2)
      reply.signature.inputs[1].dataType = "float32";
    if (goal === "loss" && reply?.parameters && reply.outputs?.length === 1)
      reply.outputs[0].name = "loss";
  }, { capture: true });
}

async function configureModel(dialog, item) {
  // Both entry orders must retain the PyTorch source when switching modes.
  const startWithPython = item.source === "PyTorch" && !item.checkpoint;
  if (startWithPython) await dialog.getByText("Python / PyTorch", { exact: true }).click();
  if (!item.resume) await select(dialog, /Execution mode/, "Training");
  if (!item.resume) {
    const sources = dialog.getByRole("group", { name: "Model source", exact: true });
    const tabs = sources.getByRole("radio");
    assert.deepEqual(await tabs.evaluateAll(items => items.map(radio => radio.labels[0].innerText.trim())),
      ["Hugging Face", "ONNX file", "Python / PyTorch"]);
  }
  await dialog.getByLabel("Name", { exact: true }).fill(item.corpus ? "Warehouse robotics" :
    item.goal === "mse" ? "Estimate travel time" : "Classify robot movements");
  if (item.corpus) {
    if (item.resume) await dialog.getByText("LoRA adapter from Robotics adapter").waitFor();
    else await dialog.getByLabel("Hugging Face model ID").fill(model);
    return;
  }
  if (item.weights) {
    const adapter = item.weights === "Existing LoRA adapter";
    await dialog.getByLabel("Hugging Face model ID").fill(adapter ? "lab/adapter" : "lab/backbone");
    await dialog.getByLabel(/Train a prediction head/).check();
    if (item.weights !== "Prediction head") {
      await dialog.getByText("Choose which weights to update").click();
      await select(dialog, /Trainable weights/, item.weights);
      if (adapter) await dialog.getByLabel("LoRA base model ID").fill("lab/backbone");
      if (item.weights === "Named parameters") await dialog.getByLabel("Parameter names").fill("classifier.weight\nclassifier.bias");
    }
    if (item.goal === "mse") await select(dialog, /Training goal/, "Predict numerical values");
    if (item.goal === "loss") {
      await select(dialog, /Training goal/, "Use the model’s own loss");
      await dialog.getByText("Define inputs and outputs").click();
      await dialog.getByLabel("Model signature (JSON)").fill(JSON.stringify({
        inputs: [{ name: "x", dtype: "float32", shape: ["batch", 3] }],
        dimensions: { batch: { min: 1, max: 128 } }, outputs: ["loss"],
      }, null, 2));
      await dialog.getByLabel("Loss output").fill("loss");
    }
    return;
  }
  if (item.source === "PyTorch") {
    if (!startWithPython) await dialog.getByText("Python / PyTorch", { exact: true }).click();
    assert.ok(await dialog.getByRole("radio", { name: "Python / PyTorch", exact: true }).isChecked());
    await dialog.getByRole("heading", { name: "PyTorch model", exact: true }).waitFor();
    assert.equal(await dialog.locator('input[type="file"][accept*=".npy" i]').count(), 0);
    assert.equal(await dialog.getByLabel(/^(Input|Target) \d+ file$/).count(), 0);
    assert.deepEqual(await dialog.page().evaluate(() => window.DesktopBridge.trainingWizardCalls), []);
    if (item.checkpoint) {
      if (item.goal === "loss") await dialog.getByText("Training file format", { exact: true }).click();
      await dialog.getByText("Use weights from Hugging Face", { exact: true }).click();
      await dialog.getByLabel("Train selected weights from a public checkpoint").check();
      await dialog.getByLabel("Checkpoint file or index").fill("lab/backbone/model.safetensors");
    }
    return;
  }
  await dialog.getByText("ONNX file", { exact: true }).click();
  if (item.prepared) {
    await dialog.getByLabel("Training model").setInputFiles(file("train.onnx"));
    await dialog.getByLabel("Optimizer model").setInputFiles(file("optimizer.onnx"));
    await dialog.getByLabel("Initial checkpoint").setInputFiles(file("initial.ckpt"));
    if (item.split === "sync") await dialog.getByLabel("Evaluation model (optional)").setInputFiles(file("eval.onnx"));
  } else {
    await dialog.getByLabel("Prepare training from an inference model").check();
    await dialog.getByLabel("ONNX model", { exact: true }).setInputFiles(file("inference.onnx"));
    const goals = { mse: "Predict values", crossEntropy: "Classify examples", loss: "Use a loss from the model" };
    await select(dialog, /Training goal/, goals[item.goal]);
    if (item.goal === "crossEntropy") {
      await dialog.getByText("Choose which weights to update").click();
      await dialog.getByLabel("Weight names (optional)").fill("W\nb");
    }
  }
}

async function configureData(dialog, item) {
  if (item.source === "PyTorch") {
    await dialog.getByLabel("Step 4 of 5, Data", { exact: true }).waitFor();
    assert.deepEqual(await dialog.page().evaluate(() => window.DesktopBridge.trainingWizardCalls),
      ["runtime:prepareModuleTraining"]);
  }
  await dialog.getByLabel("Epochs", { exact: true }).fill("3");
  if (item.dynamic) {
    await dialog.getByLabel("Input 1 file").setInputFiles(sampleNpy());
    await dialog.getByLabel("Learning rate", { exact: true }).fill("0.001");
    return;
  }
  if (item.corpus) {
    const examples = [
      "The robot carries a parcel to the loading bay.",
      "At the end of the aisle, the robot slows down and turns left.",
      "When the light turns green, the conveyor starts.",
    ];
    if (item.corpus === "jsonl") {
      const lines = examples.map(text => JSON.stringify({ text })).join("\n");
      await dialog.getByLabel("Import text").setInputFiles(file("movements.jsonl", Buffer.from(lines)));
      await dialog.getByText("Execution settings").click();
      assert.equal(await dialog.getByLabel("Read JSON Lines").isChecked(), true);
      await dialog.getByLabel("Sequences per step").fill("2");
    } else await dialog.getByLabel("Training text").fill(examples.join("\n"));
    return;
  }
  await dialog.getByLabel("Input 1 file").setInputFiles(array("movements.npy", [96, 3]));
  const labels = dialog.getByLabel("Target 1 file");
  if (item.goal === "loss") assert.equal(await labels.count(), 0);
  else await labels.setInputFiles(item.goal === "mse" ? array("times.npy", [96]) : array("classes.npy", [96], "<i8"));
  await dialog.getByText("Detected 96 examples in movements.npy.").waitFor();
  if (item.prepared && item.split) {
    await dialog.getByLabel("CPU devices").fill("2");
    const sync = item.split === "sync";
    await select(dialog, /Synchronize weights/, sync ? "After each global batch (Synchronous SGD)" : "After local epochs (Local SGD)");
    if (sync) await dialog.getByLabel("Learning rate").fill("0.001");
    await dialog.getByText("Batch and optimizer settings").click();
    await dialog.getByLabel(sync ? "Global batch size" : "Local batch size").fill("16");
  } else if (item.split) {
    const splits = { tensor: "Split a matrix calculation", layers: "Split the model by layers", inputs: "Split the examples" };
    await select(dialog, /How to share the work/, splits[item.split]);
    if (item.split !== "inputs") {
      await dialog.getByText("Partition settings").click();
      await dialog.getByLabel(item.split === "tensor" ? "Parallel branches" : "Stages", { exact: true }).fill("2");
    }
    const micro = dialog.getByLabel("Training microbatches");
    if (await micro.isVisible()) await micro.fill("3");
  }
}

const manifestPath = path.join(output, "manifest.json");
const manifest = [];
const sourceFilter = process.env.IG_WIZARD_SOURCE;
if (sourceFilter) assert.ok(scenarios.some(item => item.source === sourceFilter));
const previous = refresh || sourceFilter ? JSON.parse(await readFile(manifestPath, "utf8")) : [];
const common = new Map();
async function capture(dialog, item, target, step) {
  if (refresh && !(refreshData && item.prepared && step === "4 Data") &&
      !(refreshModels && (step.endsWith(" Model") || item.source === "PyTorch" && step === "5 Review"))) {
    const saved = previous.filter(shot => shot.source === item.source && shot.target === target &&
      shot.step === step && shot.variant.replace(/ \/ (Light|Dark)(?: \/ Scroll \d+)?$/, "") === item.name);
    assert.ok(saved.length >= views.length, "Missing existing captures for " + [target, item.name, step].join(" / "));
    manifest.push(...saved);
    return;
  }
  const page = dialog.page();
  const total = item.resume ? 4 : 5;
  await dialog.getByLabel("Step " + step[0] + " of " + total + ", " + step.slice(2), { exact: true }).waitFor();
  await dialog.locator('form[aria-busy="false"]').waitFor();
  const text = await dialog.innerText();
  assert.doesNotMatch(text, /Export and test privately|Train a local Python model|Local Python model/i);
  if (item.source === "PyTorch") {
    const hardware = /^(?:CPU|GPU|NPU|Hardware|Accelerator|Processor|Execution device)(?:$| only$)/i;
    for (const role of ["combobox", "radio", "button", "checkbox"])
      assert.equal(await dialog.getByRole(role, { name: hardware }).count(), 0);
    if (step === "3 Model") assert.doesNotMatch(text, /\bNPY\b|\bNumPy\b/i);
  }
  if (item.source === "PyTorch" && step === "5 Review") assert.match(text, item.dynamic ? /PyTorch training · model.py/i : /Python model · /i);
  assert.equal(await dialog.getByRole("alert").count(), 0);
  const shared = step === "1 Request" ? "request" : step.endsWith("Run on") ? "run-" + total + "-" + slug(target) : null;
  const folder = shared ? "shared/" + shared : [item.source, item.name, target].map(slug).join("/");
  // The model editor is destination-independent. Check its complete accessibility
  // snapshot on each route before sharing an identical set of images.
  const key = step.endsWith(" Model") ? [item.source, item.name, await dialog.ariaSnapshot()].join("/") : shared;
  const shots = common.get(key) ?? [];
  if (!shots.length) {
    await page.mouse.move(0, 0);
    await mkdir(path.join(output, folder), { recursive: true });
    for (const { width, height, theme } of views) {
      const colorScheme = theme.toLowerCase();
      await page.setViewportSize({ width, height });
      await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
      await page.locator("html." + colorScheme).waitFor();
      if (item.prepared && step === "4 Data") {
        const add = await button(dialog, "Add target").boundingBox();
        const use = await button(dialog, "Use all tensors as inputs").boundingBox();
        assert.ok(add && use && (use.x >= add.x + add.width + 8 || use.y >= add.y + add.height),
          "Training target actions must be distinct");
      }
      const [extra, stride] = await dialog.evaluate(async node => {
        await document.fonts.ready;
        if (node.scrollWidth > node.clientWidth + 1) throw Error("Horizontal overflow");
        return [node.scrollHeight - node.clientHeight, node.clientHeight - node.querySelector("footer").offsetHeight - 80];
      });
      const pages = Math.ceil(Math.max(0, extra - 5) / stride);
      for (let i = 0; i <= pages; i++) {
        const part = theme + (i ? " / Scroll " + (i + 1) : "");
        const file = folder + "/" + slug(step + "-" + width + "-" + part) + ".png";
        const y = pages ? Math.ceil(extra * i / pages) : 0;
        await dialog.evaluate((node, y) => node.scrollTo({ top: y, behavior: "instant" }), y);
        await page.screenshot({ path: path.join(output, file), animations: "disabled", caret: "hide",
          mask: [page.locator("[data-private]")] });
        shots.push({ file, part, width, height });
      }
    }
    await page.setViewportSize({ width: 1280, height: 850 });
    await dialog.evaluate(node => node.scrollTo({ top: 0, behavior: "instant" }));
    if (key) common.set(key, shots);
  }
  for (const { part, ...shot } of shots) {
    manifest.push({ ...shot, delivery: "Run now", mode: "Training", source: item.source,
      target, step, variant: item.name + " / " + part });
  }
}

async function scenario(browser, files, item, target) {
  const { page, context, state } = await mockedDesktop(browser, files, "Requestor", "/requests", false, {
    pythonDelegationVersion: 2,
  });
  const dialog = page.getByRole("dialog");
  const next = () => button(dialog, "Next").click();
  const shot = (number, name) => capture(dialog, item, target, (number - (item.resume ? 1 : 0)) + " " + name);
  try {
    page.setDefaultTimeout(15000);
    state.devices[0].personalOnly = true;
    if (item.dynamic) {
      await installPythonFixture(page);
      await page.evaluate(() => { window.fixtureRuntime.dynamicSgd = true; });
    }
    await page.evaluate(nativeGoals, item);
    await page.setViewportSize({ width: 1280, height: 850 });
    if (item.resume) {
      await button(page, "Robotics adapter").click();
      await button(dialog, "Continue training").click();
    } else {
      await button(page, "New request").click();
      await dialog.getByRole("radio", { name: /^Run now/ }).check();
      await shot(1, "Request");
      await next();
    }
    const radio = dialog.getByRole("radio", { name: targets[target], exact: true });
    await radio.check();
    assert.ok(await radio.isChecked());
    if (target !== "Network") await dialog.getByRole("heading", { name: /Connected devices · [1-9]/ }).waitFor();
    await shot(2, "Run on");
    await next();
    await configureModel(dialog, item);
    await shot(3, "Model");
    if (refresh && !(refreshData && item.prepared) && !(refreshModels && item.source === "PyTorch")) {
      await shot(4, item.corpus ? "Corpus" : "Data");
      await shot(5, "Review");
      assert.deepEqual(state.browserErrors, []);
      assert.deepEqual(state.unexpected, []);
      console.log(item.source, item.name, target, manifest.length);
      return;
    }
    await next();
    await configureData(dialog, item);
    await shot(4, item.corpus ? "Corpus" : "Data");
    await next();
    const personal = target === "My PCs";
    await button(dialog, personal ? "Run on my PCs" : "Request execution").waitFor();
    await dialog.getByText(personal ? "No compute charge" : target === "Mixed" ? "Maximum network charge" : "Maximum charge",
      { exact: true }).waitFor();
    assert.equal(await dialog.getByText("Keep this PC on until the task finishes.", { exact: true }).count(), item.dynamic ? 1 : 0);
    if (item.dynamic) {
      const offer = await page.evaluate(() => window.fixtureRuntime.offer);
      assert.equal(offer.mode, "training");
      assert.deepEqual(offer.training, { epochs: 3, learningRate: .001 });
      assert.equal(offer.target, personal ? "personal" : target.toLowerCase());
      assert.equal(state.trainingQuotes.length, 0);
    } else {
      assert.equal(state.trainingQuotes.length, 1);
      assert.equal(state.trainingQuotes[0].source, item.corpus ? "language" : "onnx");
      assert.equal(Number(state.trainingQuotes[0].maximumUsd) === 0, personal);
    }
    await shot(5, "Review");
    if (item.source === "PyTorch")
      assert.deepEqual(await page.evaluate(() => window.DesktopBridge.trainingWizardCalls), ["runtime:prepareModuleTraining"]);
    assert.equal(state.creates.length, 0);
    assert.equal(state.uploads.length, 0);
    assert.deepEqual(state.browserErrors, []);
    assert.deepEqual(state.unexpected, []);
    console.log(item.source, item.name, target, manifest.length);
  } catch (error) {
    console.error(item, target, await dialog.first().ariaSnapshot({ timeout: 1000 }).catch(() => page.url()),
      state.unexpected, state.browserErrors);
    throw error;
  } finally { await context.close(); }
}

assert.equal(process.env.IG_PREVIEW_API_ORIGIN ?? origin, origin);
await mkdir(output, { recursive: true });
const { browser, files } = await launch();
try {
  for (const target of Object.keys(targets)) {
    for (const item of scenarios) {
      if ((sourceFilter && item.source !== sourceFilter) || (refreshData && !refreshModels && !item.prepared)) {
        manifest.push(...previous.filter(shot => shot.source === item.source && shot.target === target &&
          shot.variant.replace(/ \/ (Light|Dark)(?: \/ Scroll \d+)?$/, "") === item.name));
      } else await scenario(browser, files, item, target);
    }
  }
  await writeFile(manifestPath, JSON.stringify(manifest, null, 2) + "\n");
  console.log("Training:", scenarios.length, "variants ×", Object.keys(targets).length, "targets ×", views.length,
    "views,", manifest.length, "entries,", new Set(manifest.map(shot => shot.file)).size, "unique captures.");
} finally { await browser.close(); }
