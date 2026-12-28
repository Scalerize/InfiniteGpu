/** Offline end-to-end rendering of the request wizard with desktop and API fixtures. */
import assert from "node:assert/strict";
import { mkdir, readFile, writeFile } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import { join } from "node:path";
import { launch, mockedDesktop, origin } from "./desktopHarness.mjs";
import { installPythonFixture, sampleNpy } from "./python.fixture.mjs";

const root = fileURLToPath(new URL("../../output/playwright/wizard/inference/", import.meta.url));
const slug = name => name.toLowerCase().replace(/[^a-z0-9]+/g, "-");
const targetNames = { Network: "InfiniteGPU network", "My PCs": "My PCs", Mixed: "Mixed" };
const sizes = [{ width: 1280, height: 850 }, { width: 390, height: 844 }];
const branches = [
  ["PyTorch", "JSON", "Sales forecast"],
  ["PyTorch", "NPY", "Sales forecast"],
  ["Hugging Face", "Chat", "Product descriptions"],
  ...["Single", "Layers", "Matrix"].map(split => ["ONNX", split, "Sales forecast"]),
  ...["Qwen4", "Text to audio", "Image to text", "Similarity", "Text to video", "Speech to text", "Video to text"]
    .map(name => ["Hugging Face", name, name]),
];
const file = name => ({ name, buffer: Buffer.from([1, 2, 3]), mimeType: "application/octet-stream" });
const manifestPath = join(root, "manifest.json");
const filter = new RegExp(process.env.IG_WIZARD_FILTER ?? ".", "i");
await mkdir(root, { recursive: true });
const manifest = process.env.IG_WIZARD_FILTER ? await readFile(manifestPath, "utf8")
  .then(JSON.parse, err => { if (err.code === "ENOENT") return []; throw err; })
  .then(rows => rows.filter(row => branches.some(([source, name]) =>
    row.source === source && row.variant.startsWith(name + " / ")))) : [];
const captures = new Map();

async function render(browser, files, source, branch, title, target) {
  const { page, context, state } = await mockedDesktop(browser, files, "Requestor", "/requests", false,
    { pythonDelegationVersion: 2 });
  page.setDefaultTimeout(20000);
  const folder = [source, branch, target].map(slug).join("/");
  const results = [];
  const dialog = page.getByRole("dialog");
  const button = name => dialog.getByRole("button", { name, exact: true });
  const click = name => button(name).click();
  const next = () => click("Next");
  const label = name => dialog.getByLabel(name, { exact: true });
  const exact = name => dialog.getByText(name, { exact: true });
  const heading = n => dialog.locator('[aria-label^="Step ' + n + ' of 5,"]');
  async function capture(n, detail = "") {
    await heading(n).waitFor();
    await dialog.locator('form[aria-busy="false"]').waitFor();
    const step = n + " " + await dialog.locator('[aria-current="step"]').innerText().then(s => s.split("\n").at(-1));
    const key = [n === 1 ? "request" : n === 2 ? slug(target) : n === 3 && source === "ONNX" ? "onnx" : folder,
      slug(step), slug(detail)].join("-");
    if (!captures.has(key)) {
      const records = [];
      await page.mouse.move(0, 0);
      const aria = await dialog.ariaSnapshot();
      assert.doesNotMatch(aria, /Export (and|or) test privately|Test on this PC|Run locally|Use a local Python model/i);
      await writeFile(join(root, folder, slug(step + " " + detail) + ".txt"), aria);
      for (const viewport of sizes) {
        await page.setViewportSize(viewport);
        for (const theme of ["Light", "Dark"]) {
          const colorScheme = theme.toLowerCase();
          await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
          await page.locator("html." + colorScheme).waitFor();
          const max = await dialog.evaluate(async el => {
            await document.fonts.ready;
            if (el.scrollWidth > el.clientWidth + 1) throw Error("Horizontal overflow");
            return el.scrollHeight - el.clientHeight;
          });
          const pages = Math.ceil(Math.max(0, max - 6) / 495);
          for (let i = 0; i <= pages; i++) {
            await dialog.evaluate((el, y) => el.scrollTo({ top: y, behavior: "instant" }),
              pages ? Math.ceil(i * max / pages) : 0);
            const variant = [theme, detail, i ? "Scroll " + (i + 1) : ""].filter(Boolean).join(" / ");
            const file = folder + "/" + slug(step + "-" + viewport.width + "-" + variant) + ".png";
            await page.screenshot({ path: join(root, file), animations: "disabled", caret: "hide" });
            records.push({ variant, file, ...viewport });
          }
        }
      }
      await page.setViewportSize(sizes[0]);
      await dialog.evaluate(el => el.scrollTo({ top: 0, behavior: "instant" }));
      captures.set(key, records);
    }
    for (const record of captures.get(key)) results.push({ ...record, delivery: "Run now", mode: "Inference",
      source, target, step, variant: branch + " / " + record.variant });
  }

  try {
    await mkdir(join(root, folder), { recursive: true });
    const create = page.getByRole("button", { name: "New request", exact: true });
    await create.waitFor();
    state.devices[0].personalOnly = true;
    if (source === "PyTorch") await installPythonFixture(page);
    if (["Text to video", "Video to text", "Speech to text"].includes(branch)) {
      await page.route(origin + "/api/models/inspect", route => {
        const { model } = route.request().postDataJSON();
        const text = { name: "prompt", kind: "text" };
        const video = { name: "video", kind: "binary", format: "mp4" };
        const speech = { name: "audio", kind: "audio", format: "wav" };
        const output = { name: "text", kind: "text" };
        const [inputs, outputs] = branch === "Text to video" ? [[text], [video]] :
          branch === "Video to text" ? [[video, { ...text, optional: true }], [output]] : [[speech], [output]];
        return route.fulfill({ json: { model, revision: "c".repeat(40), source: "pipeline",
          pipeline: slug(branch), inputs, outputs, distributed: false, modelBytes: 125829120 } });
      });
    }
    await create.click();
    await capture(1);
    await next();
    await dialog.getByRole("radio", { name: targetNames[target], exact: true }).check();
    if (target !== "Network") await dialog.getByText(/Connected devices · /).waitFor();
    await capture(2);
    await next();
    await label("Name").fill(title);
    const sources = dialog.getByRole("group", { name: "Model source" });
    assert.deepEqual(await sources.getByRole("radio").evaluateAll(items => items.map(el => el.value)),
      ["language", "onnx", "python"]);
    if (source === "PyTorch") {
      await exact("Python / PyTorch").click();
      await capture(3, "Choose files");
      await click("Choose PyTorch files");
      await dialog.getByText(/model.py · 3 files/).waitFor();
    } else if (source === "ONNX") {
      await exact("ONNX file").click();
      await capture(3, "Choose file");
      await label("ONNX model").setInputFiles(file("forecast.onnx"));
    } else {
      await exact("Hugging Face").click();
      await click(branch);
    }
    await capture(3);
    if (source === "Hugging Face") {
      await exact("Model revision").click();
      await capture(3, "Model revision");
      await exact("Model revision").click();
    }
    await next();
    await heading(4).waitFor();
    if (source === "PyTorch") {
      await exact("prediction").waitFor();
      assert.doesNotMatch(await dialog.innerText(), /Inference hardware|Execution settings|Automatic|DirectML|Windows ML/);
      assert.equal(await dialog.getByLabel("Input 1 name").inputValue(), "sample");
      if (branch === "NPY") {
        await dialog.getByLabel("Data type").click();
        await page.getByRole("option", { name: "File", exact: true }).click();
        await capture(4, "Choose file");
        await dialog.getByLabel("Input 1 file").setInputFiles(sampleNpy());
      } else {
        await capture(4, "Inputs");
        await dialog.getByLabel("JSON values").fill("[[1, 2, 3]]");
      }
    } else if (source === "ONNX") {
      await dialog.getByLabel("JSON values").fill("[[1],[2],[3],[4]]");
      await capture(4, "Inputs");
      const split = branch;
      await exact("Execution settings").click();
      assert.equal(await dialog.getByLabel("Inference hardware").count(), 0);
      if (split !== "Single") {
        await dialog.getByLabel("Split the graph into stages").check();
        if (split === "Matrix") {
          await dialog.getByLabel("Split the calculation by").click();
          await page.getByRole("option", { name: "A matrix operation" }).click();
          await dialog.getByLabel("Parallel branches").fill("3");
        } else await label("Stages").fill("2");
        await dialog.getByLabel("Microbatches").fill("4");
      }
    } else {
      if (branch === "Similarity") {
        await label("Text").fill("A red bicycle by the canal");
        await label("Other").fill("A bike parked next to the water");
      }
      if (branch === "Text to audio") {
        await label("Text").fill("Welcome to the studio.");
        await capture(4, "Text");
        await exact("Distribute this model").click();
        await dialog.getByLabel("Parallel passages").fill("3");
      }
      if (branch === "Image to text") await label("Image").setInputFiles(file("canal.png"));
      if (branch === "Speech to text") await label("Audio").setInputFiles(file("recording.wav"));
      if (branch === "Video to text") await label("Video").setInputFiles(file("canal.mp4"));
      if (["Qwen4", "Image to text", "Video to text"].includes(branch))
        await dialog.getByLabel("Prompt (optional)").fill("Describe the scene in two sentences.");
      if (["Chat", "Text to video"].includes(branch))
        await label("Prompt").fill(branch === "Chat" ? "Write a short description of a city bicycle." : "A river at sunrise.");
    }
    await capture(4);
    await next();
    await button(target === "My PCs" ? "Run on my PCs" : "Request execution").waitFor();
    assert.equal(await dialog.getByText("Keep this PC on until the task finishes.", { exact: true }).count(), source === "PyTorch" ? 1 : 0);
    await capture(5);
    if (source === "PyTorch") {
      assert.equal(await dialog.getByRole("checkbox").count(), 0);
      const calls = await page.evaluate(() => window.fixtureRuntime.pythonCalls);
      const destination = target === "My PCs" ? "personal" : target.toLowerCase();
      assert.equal(calls.length, 2);
      assert.equal(calls[0][0], "runtime:preparePython");
      assert.equal(calls[0][1].target, destination);
      assert.ok(!("hardware" in calls[0][1]));
      assert.ok(!("inputs" in calls[0][1]));
      assert.equal(calls[1][0], "runtime:quotePython");
      assert.equal(calls[1][1].taskId, calls[0][1].taskId);
      if (branch === "NPY") assert.deepEqual(await page.evaluate(() => window.fixtureRuntime.pythonFiles), ["sample.npy"]);
      else assert.equal(calls[1][1].inputs[0].json, "[[1, 2, 3]]");
      await exact("Details").click();
      await capture(5, "Details");
    }
    await click("Cancel");
    await dialog.waitFor({ state: "hidden" });
    assert.deepEqual(state.creates, []);
    assert.deepEqual(state.unexpected, []);
    assert.deepEqual(state.browserErrors, []);
    for (let i = manifest.length - 1; i >= 0; i--) {
      const item = manifest[i];
      if (item.source === source && item.target === target && item.variant.startsWith(branch + " / ")) manifest.splice(i, 1);
    }
    manifest.push(...results);
    await writeFile(manifestPath, JSON.stringify(manifest, null, 2));
    console.log("PASS", folder, results.length);
  } catch (reason) {
    console.error(folder, (await page.locator("body").ariaSnapshot()).slice(-1800), state.browserErrors, state.unexpected);
    throw reason;
  } finally { await context.close(); }
}

const { browser, files } = await launch();
try {
  for (const [source, branch, title] of branches) for (const target of Object.keys(targetNames)) {
    if (filter.test([source, branch, target].join(" "))) await render(browser, files, source, branch, title, target);
  }
} finally { await browser.close(); }
