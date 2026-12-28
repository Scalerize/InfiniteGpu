import assert from "node:assert/strict";
import { readFile, writeFile, open } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import { chromium } from "playwright";
import { existsSync } from "node:fs";

const root = new URL("../../output/playwright/wizard/", import.meta.url);
const preview = process.argv.includes("--preview");
const data = [];
const images = new Set();
const scenarios = new Map();
for (const group of ["inference", "training", "templates"]) {
  const manifest = new URL(group + "/manifest.json", root);
  if (preview && !existsSync(manifest)) continue;
  const rows = JSON.parse(await readFile(manifest, "utf8"));
  assert.ok(rows.length, group);
  for (const row of rows) {
    const { file, source, mode, delivery, target, step, variant, width, height } = row;
    assert.match(file, /^[a-z0-9_/-]+\.png$/i);
    const parts = variant.split(" / ");
    const cut = parts.findIndex(name => ["Light", "Dark"].includes(name));
    assert.ok(cut > 0, variant);
    const option = parts.slice(0, cut).join(" / ");
    const theme = parts[cut];
    const detail = parts.slice(cut + 1).join(" / ");
    const src = group + "/" + file;
    if (!images.has(src)) {
      const handle = await open(new URL(src, root));
      try {
        const { buffer } = await handle.read(Buffer.alloc(24), 0, 24, 0);
        assert.equal(buffer.toString("hex", 0, 8), "89504e470d0a1a0a");
        assert.deepEqual([buffer.readUInt32BE(16), buffer.readUInt32BE(20)], [width, height], file);
      } finally { await handle.close(); }
      images.add(src);
    }
    const key = [delivery, source, mode, option].join(" · ");
    if (!scenarios.has(key)) scenarios.set(key, new Map());
    const route = scenarios.get(key);
    const view = [target, width, theme].join(" · ");
    if (!route.has(view)) route.set(view, new Set());
    route.get(view).add(step);
    data.push({ file: src, source, mode, delivery, target, step, option, theme, detail, width, height });
  }
}
assert.ok(data.length);
const coverage = ["Parcours\tConfiguration\tÉtapes"];
const captures = ["Parcours\tMode\tSource\tConfiguration\tDestination\tThème\tLargeur\tHauteur\tÉtape\tDétail\tPNG"];
for (const r of data) {
  const cells = [r.delivery, r.mode, r.source, r.option, r.target, r.theme, r.width, r.height, r.step, r.detail, r.file];
  for (const cell of cells) assert.doesNotMatch(String(cell), /[\r\n\t]|^[=+@-]/);
  captures.push(cells.join("\t"));
}
for (const [key, route] of scenarios) {
  if (!preview) {
    const expected = new Set();
    for (const target of ["Network", "My PCs", "Mixed"]) for (const width of [390, 1280])
      for (const theme of ["Light", "Dark"]) expected.add([target, width, theme].join(" · "));
    assert.deepEqual(new Set(route.keys()), expected, key);
  }
  for (const [view, steps] of route) {
    coverage.push([key, view, [...steps].sort().join(" → ")].join("\t"));
    const sequence = key.includes("Continue LoRA") ? [1, 2, 3, 4] :
      key.endsWith(" · Edit") ? [2, 3, 4, 5] : [1, 2, 3, 4, 5];
    if (!preview) assert.deepEqual([...steps].map(step => Number.parseInt(step, 10)).sort(), sequence, key + " " + view);
  }
}
const logo = (await readFile(new URL("../../landing/logo-blue.svg", import.meta.url), "utf8"))
  .replaceAll('fill="white"', 'fill="#000000"');
const page = (await readFile(new URL("wizardGallery.html", import.meta.url), "utf8"))
  .replace("LOGO_DATA", Buffer.from(logo).toString("base64"));
if (!preview) {
  assert.equal(scenarios.size, 49, "13 inference, 24 training and 12 studio / template variants");
  for (const mode of ["Inference", "Training"]) for (const source of ["Hugging Face", "ONNX", "PyTorch"]) {
    const deliveries = mode === "Inference" ? ["Run now", "Studio", "Template"] : ["Run now"];
    for (const delivery of deliveries) {
      assert.ok(data.some(r => r.mode === mode && r.source === source && r.delivery === delivery),
        "Missing route " + [mode, source, delivery].join(" / "));
    }
  }
}
const manifest = { data, scenarios: scenarios.size, images: images.size, preview };
await writeFile(new URL("index.html", root), page.replace("/*DATA*/", () => JSON.stringify(manifest).replaceAll("<", "\\u003c")));
await writeFile(new URL("couverture.tsv", root), "\ufeff" + coverage.join("\r\n") + "\r\n");
await writeFile(new URL("captures.tsv", root), "\ufeff" + captures.join("\r\n") + "\r\n");
console.log(fileURLToPath(root), data.length, "views,", images.size, "PNG,", scenarios.size, "scenarios");
const channel = process.env.IG_BROWSER_CHANNEL ||
  (process.platform === "win32" && !existsSync(chromium.executablePath()) ? "msedge" : undefined);
const browser = await chromium.launch({ channel, headless: true });
try {
  const tab = await browser.newPage({ viewport: { width: 1376, height: 900 } });
  const errors = [];
  tab.on("pageerror", e => errors.push(e.message));
  tab.on("request", r => { if (!r.url().startsWith("file:")) errors.push(r.url()); });
  await tab.goto(new URL("index.html", root).href);
  await tab.locator(".brand img").evaluate(img => img.decode());
  await tab.locator(".card img").first().evaluate(img => img.decode());
  assert.equal(await tab.locator(".card").count(), 8);
  await tab.locator(".card").first().click();
  await tab.keyboard.press("ArrowRight");
  await tab.locator("dialog img").evaluate(img => img.decode());
  assert.match(await tab.locator("#position").innerText(), /^2 /);
  await tab.keyboard.press("Escape");
  if (!preview) {
    for (const [id, delivery, mode, option] of [
      ["training", "Run now", "Training", "PyTorch module"], ["template", "Template", "Inference", "Create"],
      ["studio", "Studio", "Inference", "Create"], ["json", "Run now", "Inference", "JSON"],
      ["torch", "Run now", "Inference", "NPY"],
    ]) {
      await tab.locator("#" + id).click();
      assert.equal(await tab.inputValue("#source"), "PyTorch");
      assert.equal(await tab.inputValue("#delivery"), delivery);
      assert.equal(await tab.inputValue("#mode"), mode);
      assert.equal(await tab.inputValue("#option"), option);
      await tab.locator(".card img").first().evaluate(img => img.decode());
    }
  }
  await tab.locator("#reset").click();
  await tab.selectOption("#source", "ONNX");
  await tab.selectOption("#target", "Mixed");
  assert.ok(await tab.locator(".card").count());
  await tab.setViewportSize({ width: 390, height: 844 });
  assert.ok(await tab.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  assert.deepEqual(errors, []);
  console.log("PASS gallery filters, image viewer, keyboard, offline and narrow layout.");
} finally { await browser.close(); }
