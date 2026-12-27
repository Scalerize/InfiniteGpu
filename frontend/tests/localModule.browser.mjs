import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { chooseNetwork, launch, mockedDesktop } from "./desktopHarness.mjs";

const { browser, files } = await launch();
try {
  const { page, context, state } = await mockedDesktop(browser, files, "Requestor", "/requests");
  try {
    await page.getByRole("button", { name: "New request", exact: true }).click();
    const dialog = page.getByRole("dialog");
    await chooseNetwork(dialog);
    await dialog.getByLabel("Name", { exact: true }).fill("Python test");
    await dialog.getByText("ONNX file", { exact: true }).click();
    const summary = dialog.getByText("Use a local Python model", { exact: true });
    const details = dialog.locator("details").filter({ hasText: "Use a local Python model" });
    const button = name => details.getByRole("button", { name, exact: true });
    await summary.click();
    await page.setViewportSize({ width: 360, height: 720 });
    assert.ok(await details.evaluate(element => element.scrollWidth <= element.clientWidth + 1));
    const graph = Buffer.from([8, 10, 4, 33]);
    await page.evaluate(reply => {
      const bridge = window.DesktopBridge;
      const previous = bridge.invoke.bind(bridge);
      const send = bridge.emit.bind(bridge);
      const probe = window.moduleProbe = { calls: [], cancel: [], reads: 0 };
      bridge.invoke = async (method, payload) => {
        if (method !== "runtime:localModule") return previous(method, payload);
        probe.calls.push(payload);
        if (payload.mode === "run") return { status: "saved" };
        if (probe.calls.length === 2) return { status: "unsupported" };
        if (probe.calls.length === 3) return new Promise(resolve => { probe.late = () => resolve(reply); });
        return reply;
      };
      bridge.emit = (method, payload) => {
        if (method === "runtime:cancelImport") probe.cancel.push(payload.taskId);
        else send(method, payload);
      };
      const view = window.chrome.webview;
      const original = view.postMessageWithAdditionalObjects;
      view.postMessageWithAdditionalObjects = (...args) => {
        probe.reads++;
        return original(...args);
      };
    }, {
      status: "ready", graph: graph.toString("base64"),
      sha256: createHash("sha256").update(graph).digest("hex"),
      signature: {
        inputs: [{ name: "sample", dataType: "float32", shape: [-1, 3] }],
        outputs: [{ name: "score", dataType: "float32", shape: [-1, 2] }],
      },
    });
    await button("Run locally").click();
    await details.getByText(/Results saved on this PC/).waitFor();
    assert.equal(await dialog.getByText("model.onnx", { exact: true }).count(), 0);
    await button("Export to ONNX").click();
    await details.getByRole("alert").waitFor();
    assert.equal(await page.evaluate(() => window.moduleProbe.calls.length), 2);
    await button("Export to ONNX").click();
    await button("Cancel").click();
    await page.evaluate(() => window.moduleProbe.late());
    assert.equal(await dialog.getByText("model.onnx", { exact: true }).count(), 0);
    await button("Export to ONNX").click();
    await details.getByText(/ONNX model added/).waitFor();
    await dialog.getByRole("button", { name: "Next", exact: true }).click();
    assert.equal(await dialog.getByLabel("Input 1 name").inputValue(), "sample");
    const input = dialog.getByRole("group", { name: "Input 1", exact: true });
    await input.getByRole("combobox", { name: "Data type" }).click();
    const file = page.getByRole("option", { name: "File", exact: true });
    await file.waitFor();
    assert.equal(await page.getByRole("option", { name: "Text", exact: true }).count(), 0);
    await file.click();
    const accepted = await input.locator('input[type="file"]').getAttribute("accept");
    assert.deepEqual(accepted.split(",").sort(), [".json", ".npy", ".npz"]);
    const probe = await page.evaluate(() => {
      const { calls, cancel, reads } = window.moduleProbe;
      return { calls, cancel, reads };
    });
    assert.deepEqual(probe.calls.map(item => item.mode), ["run", "export", "export", "export"]);
    assert.ok(probe.calls.every(item => JSON.stringify(Object.keys(item).sort()) === '["mode","taskId"]'));
    assert.equal(new Set(probe.calls.map(item => item.taskId)).size, 4);
    assert.deepEqual(probe.cancel, [probe.calls[2].taskId]);
    assert.equal(probe.reads, 0, "The synthetic File cannot be sent back to a native file picker.");
    assert.equal(state.uploads.length, 0);
    assert.equal(state.creates.length, 0);
    assert.deepEqual(state.unexpected, []);
    assert.deepEqual(state.browserErrors, []);
    console.log("PASS local Python UI, explicit actions, stale cancellation, signature and no upload.");
  } catch (reason) {
    console.error((await page.locator("body").ariaSnapshot()).slice(-1800));
    throw reason;
  } finally {
    await context.close();
  }
} finally {
  await browser.close();
}
