import assert from "node:assert/strict";

export async function personal({ page, state }) {
  const button = (name, root = page) => root.getByRole("button", { name, exact: true });
  const dialog = page.getByRole("dialog");
  const next = () => button("Next", dialog).click();
  const personal = dialog.getByRole("radio", { name: "My PCs" });
  const network = dialog.getByRole("radio", { name: "InfiniteGPU network" });
  let count = 5;
  const mixed = dialog.getByRole("radio", { name: "Mixed", exact: true });
  const choosePersonal = async () => {
    if (count === 5) await next();
    await step(1);
    assert.deepEqual(await dialog.getByRole("radio").evaluateAll(inputs => inputs.map(input => input.value)),
      ["network", "mixed", "personal"]);
    assert.ok(await network.isChecked(), "New requests should default to the InfiniteGPU network");
    await personal.check();
  };
  const run = button("Run on my PCs", dialog);
  const step = async number => {
    await dialog.locator(`[aria-label^="Step ${number + count - 4} of ${count},"]`).waitFor();
    assert.equal(await dialog.locator("ol > li").count(), count);
    assert.ok(await dialog.evaluate(el => el.scrollWidth <= el.clientWidth + 1), "Dialog overflows on step " + number);
  };
  const submit = async name => {
    await step(4);
    assert.doesNotMatch(await dialog.textContent(), /Maximum charge|Request execution/);
    await run.click();
    await dialog.waitFor({ state: "hidden" });
    const row = page.getByRole("row").filter({ has: button(name) });
    await row.getByText("My PCs", { exact: true }).waitFor();
    await row.getByText("No charge", { exact: true }).waitFor();
    assert.equal(state.tasks[0].estimatedCost, 0);
    assert.equal(state.tasks[0].personal, true);
  };

  await button("Story generator").waitFor();
  state.devices.forEach(pc => { pc.connected = false; });
  await page.setViewportSize({ width: 320, height: 676 });
  await button("New request").click();
  await choosePersonal();
  await dialog.getByText("No devices connected").waitFor();
  state.devices[0].personalOnly = true;
  state.devices[1].connected = true;
  await button("Refresh", dialog).click();
  await dialog.getByText("Connected devices · 2").waitFor();
  await dialog.getByText("Ready", { exact: true }).waitFor();
  await dialog.getByText("Busy", { exact: true }).waitFor();
  await mixed.check();
  await dialog.getByText("Connected devices · 2").waitFor();
  await dialog.getByText(/Your devices run for free/).waitFor();
  await network.check();
  await next();
  await step(2);
  await dialog.getByLabel("Name", { exact: true }).fill("Personal story");
  await dialog.getByText("Hugging Face", { exact: true }).click();
  await next();
  await step(3);
  await dialog.getByLabel("Prompt", { exact: true }).fill("Once upon a");
  await next();
  await dialog.getByText("Maximum charge", { exact: true }).waitFor();
  await step(4);
  for (let i = 3; i > 0; i--) {
    await button("Previous", dialog).click();
    await step(i);
  }
  await personal.check();
  const start = state.allRequests.length;
  await next();
  assert.equal(await dialog.getByText("API template", { exact: true }).count(), 0);
  await next();
  assert.equal(await dialog.getByLabel("Prompt", { exact: true }).inputValue(), "Once upon a");
  state.personalMaximum = "0.001";
  await next();
  await dialog.getByRole("alert").getByText(/charge doesn’t match/).waitFor();
  assert.equal(state.creates.length, 0);
  assert.equal(await run.count(), 0);
  state.personalMaximum = "0";
  state.dropResponse = true;
  await next();
  await run.waitFor();
  await submit("Personal story");
  assert.equal(state.creates.length, 2);
  assert.deepEqual(state.creates[0], state.creates[1]);
  assert.equal(state.creates[0].run.max_cost_usd, 0);

  await page.setViewportSize({ width: 810, height: 750 });
  await button("New request").click();
  await choosePersonal();
  await next();
  await dialog.getByLabel("Name", { exact: true }).fill("Personal graph");
  await dialog.getByText("ONNX file", { exact: true }).click();
  await dialog.getByLabel("ONNX model", { exact: true }).setInputFiles({
    name: "graph.onnx", mimeType: "application/octet-stream", buffer: Buffer.from([1, 2, 3]),
  });
  await next();
  await dialog.getByLabel("JSON values").fill("[[1],[2]]");
  await next();
  await submit("Personal graph");
  assert.equal(state.creates.at(-1).definition.source, "onnx");

  await button("Robotics adapter").click();
  count = 4;
  await button("Continue training", dialog).click();
  await choosePersonal();
  await next();
  await dialog.getByLabel("Name", { exact: true }).fill("Personal training");
  await next();
  await dialog.getByLabel("Training text").fill("A robotic arm rotates.");
  await next();
  await submit("Personal training");
  assert.equal(state.creates.at(-1).maxCostUsd, 0);
  assert.equal(state.creates.at(-1).resumeFromTaskId, state.adapter.id);
  await button("Personal training").click();
  await button("Compute details", dialog).waitFor();
  await dialog.getByText(/Training steps completed/).waitFor();
  assert.doesNotMatch(await dialog.textContent(), /steps billed|Charged|Maximum charge/);
  await button("Compute details", dialog).click();
  await page.getByText(/Only PCs on your account/).waitFor();
  await page.keyboard.press("Escape");
  await button("Compute details", dialog).waitFor();
  await page.keyboard.press("Escape");
  await dialog.waitFor({ state: "hidden" });
  const calls = state.allRequests.slice(start);
  for (const route of ["model-runs", "model-runs/quote", "tasks/training/quote", "tasks/language",
    "tasks/language/plan", "tasks/upload-url"]) {
    assert.ok(calls.includes("/api/personal/" + route), "Missing personal route " + route);
    assert.ok(!calls.includes("/api/" + route), "Unexpected paid route " + route);
  }
  await button("New request").click();
  await next();
  await mixed.check();
  await next();
  await dialog.getByLabel("Name", { exact: true }).fill("Mixed story");
  await next();
  await dialog.getByLabel("Prompt", { exact: true }).fill("Once upon a");
  await next();
  await dialog.getByText("Maximum network charge").waitFor();
  await button("Request execution", dialog).click();
  await dialog.waitFor({ state: "hidden" });
  await page.getByRole("row").filter({ has: button("Mixed story") }).getByText("Mixed", { exact: true }).waitFor();
  assert.ok(state.allRequests.includes("/api/mixed/model-runs/quote"));
  assert.ok(state.allRequests.includes("/api/mixed/model-runs"));
  state.live.name = "Classifier-" + "x".repeat(114);
  state.live.estimatedCost = 12345.123456789012;
  state.live.modelUrl = "https://huggingface.co/example/" + "L".repeat(85) + "/tree/" + "a".repeat(40);
  await page.reload();
  const active = page.getByRole("row").filter({ hasText: state.live.name });
  await button("Stop task", active).click();
  for (const width of [320, 390, 480, 530, 690, 768, 800, 905, 961, 1000, 1218, 1420]) {
    await page.setViewportSize({ width, height: 800 });
    await button("Confirm stop", active).waitFor();
    const fits = await active.evaluate(row => [row, ...row.cells].every(el => el.scrollWidth <= el.clientWidth + 1));
    assert.ok(fits, "Long names and stop confirmation must fit at " + width);
  }
  await button("Keep running", active).click();
  assert.ok(!state.allRequests.some(path => path.endsWith("/cancel")));
  state.tasks = [];
  state.totals = { active: 0, requested24h: 0, completed24h: 0, chargedUsd: 0 };
  await page.reload();
  const empty = page.getByRole("heading", { name: "No requests yet" });
  await empty.waitFor();
  assert.equal(await empty.locator("..").evaluate(parent => parent.getAnimations({ subtree: true }).length), 0);
  console.log("My PCs discovery, target changes, rejected charge, retries, model uploads and training passed.");
}
