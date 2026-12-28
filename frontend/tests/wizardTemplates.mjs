/** Desktop wizard captures. Every API and WebView2 call uses an isolated fixture. */
import assert from "node:assert/strict";
import { access, mkdir, readFile, writeFile } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import path from "node:path";
import { launch, mockedDesktop, origin } from "./desktopHarness.mjs";
import { installPythonGraphFixture } from "./python.fixture.mjs";

const output = fileURLToPath(new URL("../../output/playwright/wizard/templates/", import.meta.url));
const viewports = [{ width: 1280, height: 850 }, { width: 390, height: 844 }];
const manifestPath = path.join(output, "manifest.json");
const manifest = process.argv.includes("--resume") ? JSON.parse(await readFile(manifestPath, "utf8")) : [];
// An explicit rerun can keep unchanged steps from the previous gallery when only the source selector changed.
const previous = process.argv.includes("--reuse-unchanged") ?
  new Set(JSON.parse(await readFile(manifestPath, "utf8")).map(item => item.file)) : new Set();
const primaryPattern = /^(Create|Edit) \/ (Light|Dark)$/;
const slug = text => text.toLowerCase().replace(/[^a-z0-9]+/g, "-");
const destinations = [
  ["Network", "InfiniteGPU network", "Network"],
  ["My PCs", "My PCs", "Personal"],
  ["Mixed", "Mixed", "Mixed"],
];
const themes = ["Light", "Dark"];
const deliveries = ["Studio", "Template"];
const sources = ["Hugging Face", "ONNX", "PyTorch"];
const sourceLabels = { "Hugging Face": "Hugging Face", ONNX: "ONNX file", PyTorch: "Python / PyTorch" };
assert.equal(process.env.IG_PREVIEW_API_ORIGIN ?? origin, origin);
await mkdir(output, { recursive: true });

function studioFixture(page) {
  const id = "ddfffeee-0011-4234-88ef-811111111111";
  let saved;
  return page.route(origin + "/api/studios**", async route => {
    const request = route.request();
    const pathname = new URL(request.url()).pathname;
    const collection = pathname === "/api/studios";
    assert.ok(collection || pathname === "/api/studios/" + id);
    if (request.method() === "GET") {
      if (!collection) return route.fulfill({ json: saved });
      const json = saved ? [{ ...saved.template, ...saved.definition, count: 0, updatedAtUtc: new Date().toISOString() }] : [];
      return route.fulfill({ json });
    }
    assert.equal(request.method(), collection ? "POST" : "PATCH");
    const { name, definition, revision } = request.postDataJSON();
    assert.equal(revision, saved?.version ?? 0);
    const version = revision + 1;
    saved = {
      template: { id, name, revision: version, state: "Published", publishedVersion: version, latestVersion: version },
      definition, version, conversations: [],
    };
    return route.fulfill({ json: { id, version, revision: version } });
  }).then(() => () => saved);
}

async function scenario(browser, files, delivery, source, [target, option, routeTarget], viewport) {
  const { page, context, state } = await mockedDesktop(browser, files, "Provider", "/requests", false,
    { pythonDelegationVersion: 2 });
  const studio = delivery === "Studio";
  const python = source === "PyTorch";
  const onnx = source === "ONNX" || python;
  if (python) {
    await installPythonGraphFixture(page);
    await page.evaluate(() => {
      const bridge = window.DesktopBridge;
      const invoke = bridge.invoke.bind(bridge);
      window.moduleProbe.executionCalls = [];
      bridge.invoke = (method, payload) => {
        if (method === "runtime:preparePython" || method === "runtime:startPython") {
          window.moduleProbe.executionCalls.push(method);
          throw Error("Saving a prepared graph cannot start a live Python session.");
        }
        return invoke(method, payload);
      };
    });
  }
  const folder = [delivery, source, target, String(viewport.width)].map(slug).join("/");
  const title = python ? "Inventory forecast" : onnx ? "Demand forecast" : studio ? "Writing assistant" : "Product captions";
  const dialog = page.getByRole("dialog");
  const button = (name, root = dialog) => root.getByRole("button", { name, exact: true });
  const click = (name, root) => button(name, root).click();
  const next = () => click("Next");
  const radio = dialog.getByRole("radio", { name: option, exact: true });
  const names = [undefined, "Request", "Run on", "Model", "Inputs", delivery];
  const heading = number => dialog.getByLabel("Step " + number + " of 5, " + names[number], { exact: true });
  const studioState = await studioFixture(page);
  let action = "Create";
  page.setDefaultTimeout(30000);
  await page.setViewportSize(viewport);
  await mkdir(path.join(output, folder), { recursive: true });
  Object.assign(state.devices[0], { personalOnly: true });

  async function capture(number, detail = "") {
    await heading(number).waitFor();
    await dialog.locator('form[aria-busy="false"]').waitFor();
    await page.mouse.move(0, 0);
    assert.doesNotMatch(await dialog.innerText(), /Export (and|or) test privately|Use a local Python model|Run locally/i);
    if (python && number >= 3) {
      const text = await dialog.innerText();
      assert.doesNotMatch(text, /\b(CPU|GPU|NPU|hardware)\b|\brun now\b|\bstart inference\b/i);
      if (number === 3 && detail !== "Saved ONNX graph") {
        assert.doesNotMatch(text, /\bNPY\b|\.npy\b/i);
        assert.equal(await dialog.locator('input[accept*=".npy" i]').count(), 0);
        assert.equal(await dialog.getByLabel("Input 1 name").count(), 0);
      }
    }
    const step = number + " " + names[number];
    const overflow = await dialog.evaluate(async el => {
      await document.fonts.ready;
      if (el.scrollWidth > el.clientWidth + 1) throw Error("Horizontal overflow");
      return el.scrollHeight - el.clientHeight;
    });
    const pages = Math.ceil(Math.max(0, overflow - 6) / 515);
    for (const theme of themes) {
      const colorScheme = theme.toLowerCase();
      await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
      await page.locator("html." + colorScheme).waitFor();
      for (let index = 0; index <= pages; index++) {
        const part = index ? "Scroll " + (index + 1) : "";
        const variant = [action, theme, detail, part].filter(Boolean).join(" / ");
        const file = folder + "/" + slug(step + "-" + variant) + ".png";
        if (number !== 3 && !python && previous.has(file)) {
          await access(path.join(output, file));
        } else {
          await dialog.evaluate((el, y) => el.scrollTo({ top: y, behavior: "instant" }), pages ? Math.ceil(index * overflow / pages) : 0);
          await page.screenshot({ path: path.join(output, file), animations: "disabled", caret: "hide",
            mask: [page.locator("[data-private]")] });
        }
        // PyTorch templates use a prepared graph, never a live Python session. Reopening selects the saved ONNX graph.
        const importDetails = python ? {
          selectedSource: detail === "Saved ONNX graph" || (action === "Edit" && number === 2) ? "ONNX" : "PyTorch",
          preparedFormat: "ONNX", execution: "Prepared graph",
        } : {};
        manifest.push({ file, delivery, mode: "Inference", source, target, step, variant, ...viewport, ...importDetails });
      }
    }
    await dialog.evaluate(el => el.scrollTo({ top: 0, behavior: "instant" }));
  }

  async function configure(editing) {
    await heading(2).waitFor();
    if (editing) assert.equal(await button("Previous").count(), 0);
    else await radio.check();
    assert.ok(await radio.isChecked());
    if (target !== "Network") await dialog.getByRole("heading", { name: /Connected devices · 2/ }).waitFor();
    await capture(2);
    await next();

    const name = dialog.getByLabel(delivery + " name");
    await name.waitFor();
    const sourceTab = label => dialog.getByRole("radio", { name: label, exact: true });
    for (const label of Object.values(sourceLabels)) {
      await sourceTab(label).waitFor();
      assert.ok(await sourceTab(label).isEnabled());
    }
    const selected = sourceLabels[source];
    if (!editing) {
      await name.fill(title);
      await dialog.getByText(selected, { exact: true }).click();
    } else {
      assert.equal(await name.inputValue(), title);
      assert.ok(await sourceTab(python ? sourceLabels.ONNX : selected).isChecked());
      if (python) {
        await capture(3, "Saved ONNX graph");
        await dialog.getByText(selected, { exact: true }).click();
      }
    }
    if (python) {
      await capture(3, "Choose files");
      await click("Choose PyTorch files");
      await dialog.getByText("model.py", { exact: true }).waitFor();
      const imports = await page.evaluate(() => window.moduleProbe.calls);
      assert.equal(imports.length, editing ? 2 : 1);
      for (const request of imports) {
        assert.deepEqual(Object.keys(request), ["taskId"]);
        assert.match(request.taskId, /^[\da-f-]{36}$/i);
      }
    } else if (!editing && onnx) {
      await dialog.getByLabel("ONNX model").setInputFiles({
        name: "forecast.onnx", mimeType: "application/octet-stream", buffer: Buffer.from([1, 2, 3]),
      });
    } else if (!editing) await click(studio ? "Chat" : "Image to text");
    assert.ok(await sourceTab(selected).isChecked());
    await capture(3);
    if (!onnx) {
      const revision = dialog.getByText("Model revision", { exact: true });
      await revision.click();
      await capture(3, "Model revision");
      await revision.click();
    }
    await next();

    await heading(4).waitFor();
    if (onnx) {
      // Both sources use the ordinary tensor controls and accept input at call time.
      await dialog.getByLabel("Input 1 name", { exact: true }).waitFor();
      await dialog.getByText("Each call supplies its inputs.", { exact: false }).waitFor();
    }
    await capture(4);
    if (python) {
      const input = dialog.getByLabel("Input 1 name", { exact: true });
      const fix = dialog.getByLabel("Fix this value in the template", { exact: true });
      const json = dialog.getByLabel("JSON values", { exact: true });
      assert.equal(await input.inputValue(), "sample");
      assert.equal(await fix.isChecked(), false);
      assert.equal(await json.count(), 0);
      await fix.check();
      await json.fill("[[1, 2, 3]]");
      await capture(4, "Fixed input");
      // Save a constant on creation, then return to per-call values when saving a new version.
      if (editing) {
        await fix.uncheck();
        assert.equal(await json.count(), 0);
      }
    }
    if (onnx) {
      await dialog.getByText(/^(Pipeline|Execution) settings$/).click();
      await dialog.getByLabel("Split the graph into stages").check();
      const stages = dialog.getByLabel("Stages", { exact: true });
      if (editing && !python) assert.equal(await stages.inputValue(), "2");
      await stages.fill(editing ? "3" : "2");
      await capture(4, "Execution settings");
    } else if (!studio) {
      await dialog.getByLabel("Fix this value in the template").check();
      await dialog.getByLabel("Prompt (optional)").fill(editing ? "Summarize the product in five words." : "Describe the product in one sentence.");
      await capture(4, "Fixed prompt");
    }
    await next();

    await heading(5).waitFor();
    if (target !== "My PCs") await dialog.getByLabel("Max cost per call (USD)").fill(editing ? "0.025" : "0.015");
    if (!studio && !onnx) await dialog.getByLabel("Max items per call").fill(editing ? "8" : "10");
    const submit = editing ? "Save version" : studio ? "Create studio" : "Save draft";
    await button(submit).waitFor();
    await capture(5);
    await click(submit);
    if (studio) {
      await click("Back to studios");
      assert.equal(studioState().version, editing ? 2 : 1);
    } else {
      await dialog.waitFor({ state: "hidden" });
      assert.equal(state.templates[0].latestVersion, editing ? 2 : 1);
    }
    const saved = studio ? studioState().definition : state.definitions.get(state.templates[0].id).at(-1);
    assert.equal(saved.target, routeTarget);
    assert.equal(saved.source, onnx ? "onnx" : "pipeline");
    if (python) {
      assert.equal(saved.inputs.length, 1);
      const [input] = saved.inputs;
      assert.equal(input.name, "sample");
      assert.equal(input.dataType, "float32");
      assert.deepEqual(input.shape, [-1, 3]);
      assert.deepEqual(input.fixed, editing ? undefined : [[1, 2, 3]]);
      assert.ok(!saved.resources?.requiresGpu && !saved.resources?.requiresNpu);
      assert.deepEqual(await page.evaluate(() => window.moduleProbe.executionCalls), []);
    }
  }

  try {
    await click("New request", page);
    await dialog.getByRole("radio", { name: studio ? /^Studio/ : /^Request template/ }).check();
    await capture(1);
    await next();
    await configure(false);
    action = "Edit";
    if (studio) await click("Edit", page);
    else {
      await click("Details", page);
      await click("Edit as new version");
    }
    await configure(true);
    assert.equal(state.creates.length, 0);
    assert.deepEqual(state.browserErrors, []);
    assert.deepEqual(state.unexpected, []);
    console.log(folder, manifest.length);
  } catch (error) {
    console.error(folder, action, await dialog.first().innerText({ timeout: 500 }).catch(() => page.url()),
      state.unexpected, state.browserErrors);
    throw error;
  } finally {
    await context.close();
  }
}

const { browser, files } = await launch();
try {
  for (const destination of destinations)
    for (const source of sources.toReversed())
      for (const delivery of deliveries)
        for (const viewport of viewports) {
          const saved = manifest.filter(row => row.delivery === delivery && row.source === source && row.target === destination[0]
            && row.width === viewport.width && row.height === viewport.height);
          if (saved.length) {
            assert.equal(saved.filter(row => primaryPattern.test(row.variant)).length, themes.length * (5 + 4));
            for (const { file } of saved) await access(path.join(output, file));
            continue;
          }
          await scenario(browser, files, delivery, source, destination, viewport);
          await writeFile(manifestPath, JSON.stringify(manifest, null, 2) + "\n");
        }
  const primary = manifest.filter(item => primaryPattern.test(item.variant));
  assert.equal(primary.length, deliveries.length * sources.length * destinations.length * themes.length * viewports.length * (5 + 4));
  assert.equal(new Set(manifest.map(item => item.file)).size, manifest.length);
  console.log(primary.length + " primary captures, " + manifest.length + " with expanded settings and scrolling.");
} finally {
  await browser.close();
}
