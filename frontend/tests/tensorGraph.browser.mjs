import assert from "node:assert/strict";
import { mockedDesktop, origin } from "./desktopHarness.mjs";

function place(state, count) {
  const task = state.live;
  const source = state.rows.get(task.id)[0];
  const rows = Array.from({ length: count }, (_, index) => ({
    ...source, id: crypto.randomUUID(), progress: 10 + index, costUsd: .00072 / count,
    executionSpec: { ...source.executionSpec, language: {
      ...source.executionSpec.language, count, index, firstLayer: 0, layerCount: 40, totalLayers: 40,
    } },
  }));
  task.subtasksCount = count;
  state.topology = { taskId: task.id, devices: count, nodes: rows.map((row, i) => ({
    subtaskId: row.id, pc: "PC 0" + (i + 1), phase: "language-stage", level: 0, firstLayer: 1, lastLayer: 40,
    attempt: 1, itemIndex: i, itemCount: count, predecessors: [], chargedUsd: "0",
    decoder: { streamWeights: true, phaseWeights: count === 1, sliceWeightRows: count === 1,
      ...(count === 1 ? {} : { part: i + 1, parts: count, heads: i === 1 ? null : 8, neurons: 2048 }) },
  })) };
  state.rows.set(task.id, rows.reverse());
}

async function fits(dialog, width) {
  const clear = await dialog.evaluate(root => {
    const close = root.querySelector("button[aria-label='Close subtasks dialog']").getBoundingClientRect();
    const header = root.querySelector(":scope > header");
    const title = header.querySelector("h2").getBoundingClientRect();
    return close.left >= title.right && close.bottom <= header.nextElementSibling.getBoundingClientRect().top;
  });
  assert.equal(clear, true, "Close button overlaps title or content at " + width + "px");
  const overflow = await dialog.locator(".request-subtasks").evaluate(root =>
    [root, root.querySelector("table")?.parentElement, ...root.querySelectorAll("tbody tr, td, [data-execution-node]")]
      .filter(el => el && el.scrollWidth > el.clientWidth + 2).map(el => [el.className, el.scrollWidth, el.clientWidth]));
  assert.deepEqual(overflow, [], "Subtasks overflow at " + width + "px: " + JSON.stringify(overflow));
}

export async function tensorGraph(browser, files, shot) {
  const { page, context, state } = await mockedDesktop(browser, files, "Requestor", "/requests");
  try {
    await page.getByRole("button", { name: "Story generator", exact: true }).waitFor();
    place(state, 1);
    await page.goto(origin + "/requests?task=" + state.live.id);
    const dialog = page.getByRole("dialog", { name: "Story generator" });
    const button = name => dialog.getByRole("button", { name, exact: true });
    const timeline = page.getByRole("dialog", { name: "Subtask timeline" });
    const nodes = dialog.locator("[data-execution-node]");
    await dialog.getByText("Loads in sections").waitFor();
    assert.equal(await nodes.count(), 1);
    await dialog.getByText("1 subtask · 1 PC").waitFor();
    await shot(page, "decoder-local");
    await nodes.first().click();
    await timeline.getByText("Reads the model a few rows at a time").waitFor();
    await page.keyboard.press("Escape");
    await timeline.waitFor({ state: "hidden" });

    // A linked request can be placed again on a different group while the dialog is open.
    place(state, 3);
    const channels = state.rows.get(state.live.id);
    Object.assign(state.live, { status: "Completed", completionPercent: 100 });
    for (const row of channels) Object.assign(row, { status: "Completed", progress: 100 });
    state.emit("TaskCompleted", state.live);
    await dialog.getByText("Part 3 of 3", { exact: true }).waitFor();
    await dialog.getByRole("region", { name: "Final results" }).waitFor();
    await dialog.getByText("3 subtasks · 3 PCs").waitFor();
    assert.equal(await nodes.count(), 3);
    assert.equal(await dialog.locator("[data-dependency]").count(), 0);
    await dialog.locator("path[data-parallel]").waitFor({ state: "attached" });
    assert.equal(await dialog.locator("path[data-parallel]").count(), 1);
    for (let i = 0; i < 3; i++)
      assert.match(await nodes.nth(i).getAttribute("aria-label"), new RegExp("Layers 1–40, Part " + (i + 1) + " of 3"));
    await nodes.first().focus();
    await page.keyboard.press("Enter");
    await timeline.getByText(/8 attention heads.*2[,\s]?048 channels/).waitFor();
    await shot(page, "decoder-detail");
    await page.keyboard.press("Escape");
    await timeline.waitFor({ state: "hidden" });
    for (const width of [1400, 1000, 768, 530, 390, 320]) {
      const mode = width === 1400 || width === 320 ? "light" : "dark";
      await page.emulateMedia({ colorScheme: mode });
      await page.locator("html." + mode).waitFor();
      await page.setViewportSize({ width, height: width === 1400 ? 1050 : 900 });
      await nodes.last().scrollIntoViewIfNeeded();
      await fits(dialog, width);
      if (width === 1400 || width === 390 || width === 320) await shot(page, "decoder-graph-" + width);
      await button("List").click();
      assert.equal(await dialog.locator("path[data-parallel]").count(), 0);
      await nodes.nth(1).scrollIntoViewIfNeeded();
      await fits(dialog, width);
      assert.match(await nodes.nth(1).textContent(), /Part 2 of 3/);
      if (width === 390) await shot(page, "decoder-list-mobile");
      await button("Graph").click();
    }
    await nodes.nth(1).click();
    await timeline.getByText(/Part 2 of 3.*2[,\s]?048 channels/).waitFor();
    assert.doesNotMatch(await timeline.textContent(), /attention head/);
    assert.deepEqual(state.unexpected, []);
    assert.deepEqual(state.browserErrors, []);
    console.log("PASS decoder graph, local weight sections, linked regrouping, keyboard, timeline and six widths.");
  } catch (error) {
    await shot(page, "decoder-failure").catch(() => undefined);
    console.error((await page.locator("body").ariaSnapshot()).slice(-1600));
    throw error;
  } finally { await context.close(); }
}
