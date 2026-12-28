import { installPythonFixture, installPythonGraphFixture, sampleNpy } from "./python.fixture.mjs";
import assert from "node:assert/strict";
import { chooseNetwork, launch, mockedDesktop } from "./desktopHarness.mjs";

const { browser, files } = await launch();
try {
  await switchMode();
  await delegation();
  await dynamicTraining();
  const { page, context, state } = await mockedDesktop(browser, files, "Requestor", "/requests");
  try {
    const dialog = page.getByRole("dialog");
    const button = name => dialog.getByRole("button", { name, exact: true });
    const newRequest = page.getByRole("button", { name: "New request", exact: true });
    await newRequest.waitFor();
    await installPythonGraphFixture(page);
    async function open() {
      await newRequest.click();
      await chooseNetwork(dialog);
      await dialog.getByLabel("Name", { exact: true }).fill("Python test");
      await dialog.getByText("ONNX file", { exact: true }).click();
      assert.equal(await dialog.getByText(/Use a local Python model|Run locally|Export to ONNX/i).count(), 0);
      await dialog.getByText("Python / PyTorch", { exact: true }).click();
      assert.equal(await dialog.getByText(/Use a local Python model|Run locally|Export to ONNX/i).count(), 0);
    }
    await open();
    await page.setViewportSize({ width: 360, height: 720 });
    assert.ok(await dialog.evaluate(el => el.scrollWidth <= el.clientWidth + 1));
    await button("Choose PyTorch files").click();
    await dialog.getByText("model.py", { exact: true }).waitFor();
    await page.evaluate(() => { window.moduleProbe.deny = true; });
    await button("Choose PyTorch files").click();
    await dialog.getByRole("alert").waitFor();
    assert.equal(await dialog.getByText("model.py", { exact: true }).count(), 0);
    await button("Next").click();
    await dialog.getByText("Choose your PyTorch files.", { exact: true }).waitFor();
    await page.evaluate(() => { window.moduleProbe.defer = true; });
    await button("Choose PyTorch files").click();
    await page.waitForFunction(() => !!window.moduleProbe.late);
    await button("Cancel").click();
    await dialog.waitFor({ state: "hidden" });
    await page.evaluate(() => {
      window.moduleProbe.late();
      window.moduleProbe.defer = false;
    });
    await page.setViewportSize({ width: 1280, height: 850 });
    await open();
    assert.equal(await dialog.getByText("model.py", { exact: true }).count(), 0);
    await button("Choose PyTorch files").click();
    await dialog.getByText("model.py", { exact: true }).waitFor();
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
    assert.ok(probe.calls.every(item => JSON.stringify(Object.keys(item).sort()) === '["taskId"]'));
    assert.equal(new Set(probe.calls.map(item => item.taskId)).size, 4);
    assert.deepEqual(probe.cancel, [probe.calls[2].taskId]);
    assert.equal(probe.reads, 0, "The synthetic File cannot be sent back to a native file picker.");
    assert.equal(state.uploads.length, 0);
    assert.equal(state.creates.length, 0);
    assert.deepEqual(state.unexpected, []);
    assert.deepEqual(state.browserErrors, []);
    console.log("PASS Python graph import on a capture-only desktop, cancellation, signature and no local run.");
  } catch (reason) {
    console.error((await page.locator("body").ariaSnapshot()).slice(-1800));
    throw reason;
  } finally {
    await context.close();
  }
} finally {
  await browser.close();
}

async function switchMode() {
  const { page, context, state } = await mockedDesktop(browser, files, "Requestor", "/requests", false,
    { pythonDelegationVersion: 2 });
  try {
    await page.getByRole("button", { name: "New request", exact: true }).click();
    const dialog = page.getByRole("dialog");
    await chooseNetwork(dialog);
    await dialog.getByLabel("Name", { exact: true }).fill("Private review");
    await dialog.getByText("Python / PyTorch", { exact: true }).click();
    await dialog.getByRole("combobox", { name: "Execution mode" }).click();
    const training = page.getByRole("option", { name: "Training" });
    assert.equal(await page.getByRole("option", { name: /gradients/i }).count(), 0);
    await training.waitFor();
    assert.equal(await training.isDisabled(), false);
    await training.click();
    await dialog.getByText("PyTorch model", { exact: true }).waitFor();
    const sources = dialog.getByRole("group", { name: "Model source" });
    const options = () => sources.getByRole("radio").evaluateAll(inputs => inputs.map(input => input.value));
    assert.deepEqual(await options(), ["language", "onnx", "python"]);
    assert.ok(await sources.getByRole("radio", { name: "Python / PyTorch" }).isChecked());
    await dialog.getByRole("combobox", { name: "Execution mode" }).click();
    await page.getByRole("option", { name: "Inference", exact: true }).click();
    assert.deepEqual(await options(), ["language", "onnx", "python"]);
    assert.ok(await sources.getByRole("radio", { name: "Python / PyTorch" }).isChecked());
    await page.evaluate(() => {
      const fixture = window.fixtureRuntime;
      fixture.calls = [];
      const bridge = window.DesktopBridge;
      const invoke = bridge.invoke.bind(bridge);
      bridge.invoke = async (method, payload) => {
        if (method === "runtime:preparePython") {
          fixture.calls.push([method, payload]);
          return new Promise(resolve => { fixture.finishReview = () => resolve({ status: "canceled" }); });
        }
        if (method === "runtime:cancelPython") {
          fixture.calls.push([method, payload]);
          fixture.finishReview();
          return { status: "canceled" };
        }
        return invoke(method, payload);
      };
    });
    await dialog.getByRole("button", { name: "Choose PyTorch files" }).click();
    await dialog.getByText(/Reading model/).waitFor();
    await dialog.getByLabel("Name", { exact: true }).fill("New request name");
    await page.waitForFunction(() => window.fixtureRuntime.calls.length === 2);
    const calls = await page.evaluate(() => window.fixtureRuntime.calls);
    assert.deepEqual(calls.map(call => call[0]), ["runtime:preparePython", "runtime:cancelPython"]);
    assert.equal(calls[0][1].mode, "inference");
    assert.equal(calls[0][1].taskId, calls[1][1].taskId);
    assert.equal(await dialog.getByRole("button", { name: "Confirm and run" }).count(), 0);
    assert.deepEqual(state.creates, []);
    assert.deepEqual(state.uploads, []);
    assert.deepEqual(state.unexpected, []);
    assert.deepEqual(state.browserErrors, []);
    console.log("PASS three shared sources in inference and training, no launch after draft changes.");
  } finally { await context.close(); }
}

async function delegation() {
  const { page, context, state } = await mockedDesktop(browser, files, "Requestor", "/requests", false,
    { pythonDelegationVersion: 2 });
  const button = name => page.getByRole("button", { name, exact: true });
  const dialog = page.getByRole("dialog");
  try {
    await button("New request").waitFor();
    await installPythonFixture(page);
    for (const [label, target] of [["My PCs", "personal"], ["Mixed", "mixed"], ["InfiniteGPU network", "network"]]) {
      await button("New request").click();
      await button("Next").click();
      await dialog.getByRole("radio", { name: label, exact: true }).check();
      await button("Next").click();
      await dialog.getByLabel("Name", { exact: true }).fill("Dynamic " + target);
      await dialog.getByText("ONNX file", { exact: true }).click();
      assert.equal(await dialog.getByText(/Use a local Python model|Run locally|Export to ONNX/i).count(), 0);
      await dialog.getByText("Python / PyTorch", { exact: true }).click();
      assert.equal(await dialog.getByText(/export or test privately|test on this PC|run locally|export to ONNX/i).count(), 0);
      assert.equal(await dialog.getByRole("checkbox").count(), 0);
      if (target === "mixed") {
        await button("Choose PyTorch files").click();
        await dialog.getByText(/model.py · 3 files/).waitFor();
        await button("Previous").click();
        await dialog.getByRole("radio", { name: "My PCs", exact: true }).check();
        await button("Next").click();
        assert.ok(await dialog.getByRole("radio", { name: "Python / PyTorch" }).isChecked());
        assert.equal(await dialog.getByText(/model.py · 3 files/).count(), 0);
        await button("Next").click();
        await dialog.getByText("Choose your PyTorch files.", { exact: true }).waitFor();
        await button("Previous").click();
        await dialog.getByRole("radio", { name: label, exact: true }).check();
        await button("Next").click();
        assert.ok(await dialog.getByRole("radio", { name: "Python / PyTorch" }).isChecked());
        const revoked = await page.evaluate(() => window.fixtureRuntime.pythonCalls.slice(-2));
        assert.deepEqual(revoked.map(([method]) => method), ["runtime:preparePython", "runtime:cancelPython"]);
        assert.equal(revoked[0][1].taskId, revoked[1][1].taskId);
        await page.evaluate(() => { window.fixtureRuntime.denyNext = true; });
        await button("Choose PyTorch files").click();
        await dialog.getByText("The desktop did not approve this request.").waitFor();
        assert.equal(await button("Confirm and run").count(), 0);
        assert.equal(await page.evaluate(() => window.fixtureRuntime.pythonCalls
          .some(([method, payload]) => method === "runtime:startPython" &&
            payload.taskId === window.fixtureRuntime.pythonCalls.findLast(([name]) => name === "runtime:preparePython")[1].taskId)), false);
        await page.evaluate(() => { window.fixtureRuntime.expireNext = true; });
        await button("Choose PyTorch files").click();
        await dialog.getByText(/Choose the model again/).waitFor();
        const calls = await page.evaluate(() => window.fixtureRuntime.pythonCalls.slice(-2));
        assert.deepEqual(calls.map(call => call[0]), ["runtime:preparePython", "runtime:cancelPython"]);
        assert.equal(calls[0][1].taskId, calls[1][1].taskId);
      }
      await button("Choose PyTorch files").click();
      await dialog.getByText(/model.py · 3 files/).waitFor();
      await button("Next").click();
      await dialog.getByText("prediction", { exact: true }).waitFor();
      assert.equal(await dialog.getByLabel("Input 1 name").inputValue(), "sample");
      assert.equal(await page.evaluate(() => window.fixtureRuntime.pythonCalls.at(-1)[0]), "runtime:preparePython");
      await button("Next").click();
      await dialog.getByText(/Enter JSON values for sample/).waitFor();
      const values = dialog.getByLabel("JSON values");
      if (target === "personal") {
        await dialog.getByLabel("Data type").click();
        await page.getByRole("option", { name: "File", exact: true }).click();
        await dialog.getByLabel("Input 1 file").setInputFiles(sampleNpy());
      } else {
        await values.fill("[[1, 2, 3]]");
        if (target === "network") {
          await page.evaluate(() => { window.fixtureRuntime.rejectInput = true; });
          await button("Next").click();
          await dialog.getByText(/Check each input/).waitFor();
          assert.equal(await values.inputValue(), "[[1, 2, 3]]");
        }
      }
      assert.doesNotMatch(await dialog.innerText(), /Execution settings|Inference hardware|Automatic|DirectML|Windows ML/);
      await button("Next").click();
      const run = button(target === "personal" ? "Run on my PCs" : "Request execution");
      await run.waitFor();
      assert.equal(await run.isDisabled(), false);
      assert.equal(await dialog.getByRole("checkbox").count(), 0);
      assert.equal(await button("Confirm and run").count(), 0);
      const offer = await page.evaluate(() => window.fixtureRuntime.offer);
      assert.equal(offer.target, target);
      assert.equal(offer.mode, "inference");
      await dialog.getByText("Keep this PC on until the task finishes.", { exact: true }).waitFor();
      if (process.env.IG_SCREENSHOTS)
        await page.screenshot({ path: process.env.IG_SCREENSHOTS + "/python-inference-" + target + "-review.png", animations: "disabled" });
      await dialog.getByText("Details", { exact: true }).click();
      await dialog.getByText("2 GiB", { exact: true }).waitFor();
      await dialog.getByText("4 096", { exact: true }).waitFor();
      await dialog.getByText("1 048 576", { exact: true }).waitFor();
      await dialog.getByText(target === "personal" ? "No compute charge" : "$1.024", { exact: true }).waitFor();
      const calls = await page.evaluate(() => window.fixtureRuntime.pythonCalls);
      assert.equal(calls.at(-1)[0], "runtime:quotePython");
      const prepare = calls.findLast(([method]) => method === "runtime:preparePython");
      assert.deepEqual(Object.keys(prepare[1]).sort(), ["mode", "name", "target", "taskId", "version"]);
      if (target === "personal") assert.deepEqual(await page.evaluate(() => window.fixtureRuntime.pythonFiles), ["sample.npy"]);
      else assert.equal(calls.at(-1)[1].inputs[0].json, "[[1, 2, 3]]");
      await page.setViewportSize({ width: 360, height: 720 });
      assert.ok(await dialog.evaluate(el => el.scrollWidth <= el.clientWidth + 1));
      if (process.env.IG_SCREENSHOTS) {
        await run.scrollIntoViewIfNeeded();
        await page.screenshot({ path: process.env.IG_SCREENSHOTS + "/python-" + target + ".png", animations: "disabled" });
      }
      await page.setViewportSize({ width: 1280, height: 850 });
      if (process.env.IG_SCREENSHOTS) {
        await run.scrollIntoViewIfNeeded();
        await page.screenshot({ path: process.env.IG_SCREENSHOTS + "/python-" + target + "-desktop.png", animations: "disabled" });
      }
      if (target === "mixed") {
        await button("Cancel").click();
        await dialog.waitFor({ state: "hidden" });
        await page.waitForFunction(() => window.fixtureRuntime.pythonCalls.at(-1)[0] === "runtime:cancelPython");
        continue;
      }
      await run.click();
      await dialog.waitFor({ state: "hidden" });
      assert.equal(await page.evaluate(() => window.fixtureRuntime.pythonCalls
        .findLast(([name]) => name === "runtime:startPython")[1].quoteId), offer.quoteId);
      await page.getByText("Waiting for a device", { exact: true }).waitFor();
      if (target === "personal") {
        await button("Cancel run").click();
        await page.getByText("Canceled", { exact: true }).first().waitFor();
        continue;
      }
      await page.evaluate(() => {
        Object.assign(window.fixtureRuntime.pythonSessions[0],
          { state: "running", estimatedUsd: "0.012", delegatedOperations: 3 });
        window.fixtureRuntime.fire("runtime:pythonProgress");
      });
      await page.getByText(/3 operations delegated.*0.012 estimated/).waitFor();
      await page.evaluate(() => {
        Object.assign(window.fixtureRuntime.pythonSessions[0], { state: "completed", canSaveResults: true });
        window.fixtureRuntime.fire("runtime:pythonProgress");
      });
      await button("Save results").click();
      await page.getByText("Results saved on this PC.", { exact: true }).waitFor();
    }
    const starts = await page.evaluate(() => window.fixtureRuntime.pythonCalls.filter(call => call[0] === "runtime:startPython"));
    assert.equal(starts.length, 2);
    assert.ok(await page.evaluate(() => window.fixtureRuntime.pythonCalls.every(([method]) => method !== "runtime:localModule")));
    assert.ok(starts.every(([, payload]) => payload.confirmed && payload.version === 1));
    assert.deepEqual(state.creates, []);
    assert.deepEqual(state.uploads, []);
    assert.deepEqual(state.unexpected, []);
    assert.deepEqual(state.browserErrors, []);
    console.log("PASS Python delegation UI, all destinations, shared wizard, cancellation, progress and results.");
  } catch (reason) {
    console.error((await page.locator("body").ariaSnapshot()).slice(-1800), state.browserErrors, state.unexpected);
    throw reason;
  } finally { await context.close(); }
}

async function dynamicTraining() {
  const { page, context, state } = await mockedDesktop(browser, files, "Requestor", "/requests", false,
    { pythonDelegationVersion: 2 });
  const button = name => page.getByRole("button", { name, exact: true });
  const dialog = page.getByRole("dialog");
  try {
    await button("New request").waitFor();
    await installPythonFixture(page);
    await page.evaluate(() => { window.fixtureRuntime.dynamicSgd = true; });
    for (const [label, target] of [["My PCs", "personal"], ["Mixed", "mixed"], ["InfiniteGPU network", "network"]]) {
      await button("New request").click();
      await button("Next").click();
      await dialog.getByRole("radio", { name: label, exact: true }).check();
      await button("Next").click();
      await dialog.getByLabel("Name", { exact: true }).fill("Dynamic training " + target);
      await dialog.getByText("Python / PyTorch", { exact: true }).click();
      await dialog.getByRole("combobox", { name: "Execution mode" }).click();
      await page.getByRole("option", { name: "Training" }).click();
      await button("Next").click();
      await dialog.getByLabel("Step 4 of 5, Data", { exact: true }).waitFor();
      if (target === "personal") {
        await button("Previous").click();
        await dialog.getByText("PyTorch model", { exact: true }).waitFor();
        await button("Next").click();
        await dialog.getByLabel("Step 4 of 5, Data", { exact: true }).waitFor();
      }
      await dialog.getByLabel("Input 1 file").setInputFiles(sampleNpy());
      await dialog.getByLabel("Epochs", { exact: true }).fill("2");
      await dialog.getByLabel("Learning rate", { exact: true }).fill("0.02");
      await button("Next").click();
      await dialog.getByText("PyTorch training · model.py", { exact: true }).waitFor();
      await dialog.getByText("Keep this PC on until the task finishes.", { exact: true }).waitFor();
      assert.equal(await dialog.getByRole("checkbox").count(), 0);
      if (process.env.IG_SCREENSHOTS) {
        await page.screenshot({ path: process.env.IG_SCREENSHOTS + "/python-training-" + target + "-review.png", animations: "disabled" });
        await page.setViewportSize({ width: 360, height: 720 });
        assert.ok(await dialog.evaluate(el => el.scrollWidth <= el.clientWidth + 1));
        await page.screenshot({ path: process.env.IG_SCREENSHOTS + "/python-training-" + target + "-narrow.png", animations: "disabled" });
        await page.setViewportSize({ width: 1280, height: 850 });
      }
      const offer = await page.evaluate(() => window.fixtureRuntime.offer);
      assert.equal(offer.target, target);
      assert.equal(offer.mode, "training");
      assert.deepEqual(offer.training, { epochs: 2, learningRate: .02 });
      assert.deepEqual(await page.evaluate(() => window.fixtureRuntime.pythonFiles), ["sample.npy"]);
      await button(target === "personal" ? "Run on my PCs" : "Request execution").click();
      await dialog.waitFor({ state: "hidden" });
      assert.equal(await page.evaluate(() => window.fixtureRuntime.pythonCalls
        .findLast(([name]) => name === "runtime:startPython")[1].quoteId), offer.quoteId);
      await page.evaluate(() => {
        Object.assign(window.fixtureRuntime.pythonSessions[0], { state: "completed", canSaveResults: true });
        window.fixtureRuntime.fire("runtime:pythonProgress");
      });
    }
    assert.deepEqual(state.creates, []);
    assert.deepEqual(state.uploads, []);
    assert.deepEqual(state.unexpected, []);
    assert.deepEqual(state.browserErrors, []);
    console.log("PASS dynamic Python training, data on step 4, epochs, rate, three targets and quote binding.");
  } catch (reason) {
    console.error((await page.locator("body").ariaSnapshot()).slice(-1800), state.browserErrors, state.unexpected);
    throw reason;
  } finally { await context.close(); }
}
