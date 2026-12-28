import assert from "node:assert/strict";
import { origin } from "./desktopHarness.mjs";

// Use computed, composited colors, including CSS transitions, translucent backgrounds
// and the opacity of disabled controls. Canvas resolves Tailwind's OKLCH colors to sRGB.
export async function contrast(scope, name, theme) {
  const rows = await scope.evaluate(root => {
    const ctx = document.createElement("canvas").getContext("2d", { willReadFrequently: true });
    const rgba = color => {
      ctx.clearRect(0, 0, 1, 1);
      ctx.fillStyle = color;
      ctx.fillRect(0, 0, 1, 1);
      const [r, g, b, a] = ctx.getImageData(0, 0, 1, 1).data;
      return [r, g, b, a / 255];
    };
    const blend = (top, bottom) => {
      const weight = bottom[3] * (1 - top[3]);
      const alpha = top[3] + weight;
      if (!alpha) return [0, 0, 0, 0];
      return [...[0, 1, 2].map(i => (top[i] * top[3] + bottom[i] * weight) / alpha), alpha];
    };
    const luminance = rgba => {
      const [r, g, b] = rgba.slice(0, 3).map(v => v / 255)
        .map(v => v <= .04045 ? v / 12.92 : ((v + .055) / 1.055) ** 2.4);
      return .2126 * r + .7152 * g + .0722 * b;
    };
    for (const effect of document.getAnimations()) if (effect instanceof CSSTransition) effect.finish();
    const result = [];
    for (const node of [root, ...root.querySelectorAll("*")]) {
      const text = [...node.childNodes].filter(n => n.nodeType === Node.TEXT_NODE).map(n => n.data).join("").trim();
      if (!text || node.clientWidth < 2 && node.getBoundingClientRect().width < 2 ||
        node.closest("select, [aria-hidden=true], .sr-only") || getComputedStyle(node).visibility !== "visible") continue;
      let front = rgba(getComputedStyle(node).color);
      let back = [0, 0, 0, 0];
      for (let parent = node; parent; parent = parent.parentElement) {
        const style = getComputedStyle(parent);
        const bg = rgba(style.backgroundColor);
        front = blend(front, bg);
        back = blend(back, bg);
        front[3] *= Number(style.opacity);
        back[3] *= Number(style.opacity);
      }
      const fg = luminance(front);
      const bg = luminance(back);
      result.push({ text: text.slice(0, 55), ratio: (Math.max(fg, bg) + .05) / (Math.min(fg, bg) + .05),
        opaque: back[3] === 1, brightText: fg > bg });
    }
    return result;
  });
  assert.ok(rows.length, "No visible text in " + name);
  const failures = rows.filter(row => !row.opaque || row.ratio < 4.5 || theme === "dark" && !row.brightText);
  assert.deepEqual(failures, [], theme + " contrast on " + name + " " + JSON.stringify(failures));
  return Math.min(...rows.map(row => row.ratio));
}

export async function checkLoadingThemes({ page, state, shot, restoreViewport = { width: 1400, height: 900 } }) {
  const now = new Date().toISOString();
  const keyId = crypto.randomUUID();
  const templateId = crypto.randomUUID();
  state.keys = [{ id: keyId, name: "Catalog key", prefix: "ig_demo", isActive: true, usedUsd: "0", createdAtUtc: now, templates: 1 }];
  state.templates = [{ id: templateId, keyId, name: "Catalog descriptions", state: "Published",
    publishedVersion: 1, latestVersion: 1, updatedAtUtc: now, runs: 1 }];
  const run = { taskId: state.live.id, name: "API generation", keyId, templateId, templateVersion: 1, status: "InProgress",
    itemCount: 2, maximumUsd: "0.001", createdAt: now };
  state.activity = [run, { ...run, taskId: crypto.randomUUID(), name: "Manual retry", status: "Failed", templateId: null },
    { ...run, taskId: crypto.randomUUID(), name: "Product image", status: "Completed", chargedUsd: "0.0007", synthetic: true }];
  const main = page.getByRole("main");
  const dialog = page.getByRole("dialog");
  const go = path => () => page.goto(origin + path);
  const minima = { light: Infinity, dark: Infinity };
  const check = async (target, name, snapshot = false) => {
    for (const colorScheme of ["dark", "light"]) {
      await page.emulateMedia({ colorScheme });
      await page.locator("html." + colorScheme).waitFor();
      minima[colorScheme] = Math.min(minima[colorScheme], await contrast(target, name, colorScheme));
      if (snapshot) await shot(name + "-" + colorScheme);
    }
  };
  const hold = async (endpoint, open, label, name, scope = main) => {
    const gate = Promise.withResolvers();
    state.holdResponse = { endpoint, promise: gate.promise };
    const loading = scope.getByText(label, { exact: true });
    try {
      await Promise.all([page.waitForRequest(request => request.method() === "GET" && new URL(request.url()).pathname === endpoint), open()]);
      await loading.waitFor();
      await check(scope, name, true);
    } finally {
      state.holdResponse = undefined;
      gate.resolve();
    }
    await loading.waitFor({ state: "hidden" });
  };

  await hold("/api/api-activity", go("/api-access?tab=activity"), "Loading activity…", "activity-loading");
  const row = main.getByRole("button", { name: run.name });
  await row.waitFor();
  await check(main, "activity-rows", true);
  await page.setViewportSize({ width: 320, height: 760 });
  await check(main, "activity-narrow", true);
  for (const name of ["Filter by template", "Filter by API key"]) {
    await main.getByRole("combobox", { name }).click();
    const options = page.getByRole("listbox");
    await options.waitFor();
    await check(options, name);
    await page.keyboard.press("Escape");
  }
  await page.setViewportSize(restoreViewport);
  await hold("/api/tasks/" + run.taskId, () => row.click(), "Loading run…", "activity-run", dialog);
  await dialog.getByText("Layers 1–15").waitFor();
  await page.keyboard.press("Escape");
  await hold("/api/keys", go("/api-access?tab=keys"), "Loading keys…", "keys-loading");
  await main.getByText("Catalog key", { exact: true }).waitFor();
  await check(main, "API keys");
  await hold("/api/request-templates", go("/api-access"), "Loading templates…", "templates-loading");
  await main.getByText("Catalog descriptions", { exact: true }).waitFor();
  await check(main, "Templates");
  await hold("/api/subtasks/history", go("/tasks"), "Loading subtasks…", "subtasks-loading");
  await hold("/api/finance/summary", go("/finance"), "Loading financial data…", "finance-loading");
  console.log("Minimum contrast across held requests, Activity filters, menus and rows", minima);
}
