import { createHash } from "node:crypto";

export function sampleNpy() {
  const buffer = Buffer.alloc(140);
  buffer.set([0x93, 78, 85, 77, 80, 89, 1, 0, 118, 0]);
  buffer.write("{'descr': '<f4', 'fortran_order': False, 'shape': (1, 3), }".padEnd(117) + "\n", 10, "ascii");
  [1, 2, 3].forEach((value, i) => buffer.writeFloatLE(value, 128 + i * 4));
  return { name: "sample.npy", mimeType: "application/octet-stream", buffer };
}

export async function installPythonGraphFixture(page) {
  const graph = Buffer.from([8, 10, 4, 33]);
  await page.evaluate(reply => {
    const bridge = window.DesktopBridge;
    const invoke = bridge.invoke.bind(bridge);
    const emit = bridge.emit.bind(bridge);
    const probe = window.moduleProbe = { calls: [], cancel: [], reads: 0 };
    bridge.invoke = async (method, payload) => {
      if (method !== "runtime:localModule") return invoke(method, payload);
      probe.calls.push(payload);
      if (Object.keys(payload).join() !== "taskId") throw Error("Unexpected graph import fields");
      if (probe.deny) {
        probe.deny = false;
        return { status: "unsupported" };
      }
      if (probe.defer) return new Promise(resolve => { probe.late = () => resolve(reply); });
      return reply;
    };
    bridge.emit = (method, payload) => {
      if (method === "runtime:cancelImport") probe.cancel.push(payload.taskId);
      else emit(method, payload);
    };
    const view = window.chrome.webview;
    const post = view.postMessageWithAdditionalObjects;
    view.postMessageWithAdditionalObjects = (...args) => {
      probe.reads++;
      return post(...args);
    };
  }, {
    status: "ready", graph: graph.toString("base64"),
    sha256: createHash("sha256").update(graph).digest("hex"),
    signature: {
      inputs: [{ name: "sample", dataType: "float32", shape: [-1, 3] }],
      outputs: [{ name: "score", dataType: "float32", shape: [-1, 2] }],
    },
  });
}

export async function installPythonFixture(page) {
  await page.evaluate(() => {
    const fixture = window.fixtureRuntime;
    const bridge = window.DesktopBridge;
    const invoke = bridge.invoke.bind(bridge);
    fixture.pythonCalls = [];
    fixture.pythonSessions = [];
    const view = window.chrome.webview;
    const post = view.postMessageWithAdditionalObjects;
    view.postMessageWithAdditionalObjects = async (message, files) => {
      if (message.name !== "runtime:quotePython") return post(message, files);
      fixture.pythonFiles = files.map(file => file.name);
      const payload = await bridge.invoke(message.name, message.payload);
      view.dispatchEvent(new MessageEvent("message", {
        data: { type: "methodResponse", requestId: message.requestId, status: "success", payload },
      }));
    };
    bridge.invoke = async (method, payload) => {
      if (method === "runtime:localModule") {
        fixture.pythonCalls.push([method, payload]);
        throw Error("Unexpected export during delegation");
      }
      if (method === "runtime:prepareModuleTraining" && payload.delegation && fixture.dynamicSgd) {
        fixture.pythonCalls.push([method, payload]);
        fixture.model = { ...payload.delegation, modelId: crypto.randomUUID(), fileCount: 2,
          expiresAtUtc: new Date(Date.now() + 180000).toISOString(),
          inputs: [{ name: "sample", dtype: "float32", shape: [1, 3], bytes: 0 }],
          outputs: ["prediction", "loss"] };
        return { status: "ready", model: fixture.model };
      }
      if (!["runtime:preparePython", "runtime:quotePython", "runtime:startPython", "runtime:cancelPython",
        "runtime:savePythonResults"].includes(method)) return invoke(method, payload);
      fixture.pythonCalls.push([method, payload]);
      if (method === "runtime:preparePython") {
        if (fixture.denyNext) {
          fixture.denyNext = false;
          return { status: "denied" };
        }
        const lifetime = fixture.expireNext ? 150 : 180000;
        fixture.expireNext = false;
        fixture.model = { ...payload, modelId: crypto.randomUUID(), expiresAtUtc: new Date(Date.now() + lifetime).toISOString(),
          fileCount: 3, inputs: [{ name: "sample", dtype: "float32", shape: [1, 3], bytes: 0 }],
          outputs: ["prediction"] };
        return { status: "ready", model: fixture.model };
      }
      if (method === "runtime:quotePython") {
        const { target, taskId, modelId } = fixture.model;
        if (payload.modelId !== modelId || taskId !== payload.taskId || payload.inputs.length !== 1 ||
            payload.inputs[0].name !== "sample" || (!payload.inputs[0].json && !fixture.pythonFiles?.length))
          return { status: "invalid" };
        if (fixture.rejectInput) { fixture.rejectInput = false; return { status: "invalid" }; }
        const cost = target === "personal" ? "0" : "1.024";
        fixture.offer = { ...fixture.model, quoteId: crypto.randomUUID(), expiresAtUtc: new Date(Date.now() + 180000).toISOString(),
          unitPriceUsd: target === "personal" ? "0" : "0.00025", maxChargeUsd: cost,
          fileCount: 4, inputs: [{ name: "sample", dtype: "float32", shape: [1, 3], bytes: 140 }],
          outputs: fixture.model.outputs, training: payload.training, maxDurationSeconds: 360,
          maxCalls: 4096, maxOperations: 1_048_576, maxTransferBytes: 2 * 1024 ** 3 };
        return { status: "ready", quote: fixture.offer };
      }
      if (method === "runtime:startPython") {
        const { taskId, name, mode, target, maxChargeUsd } = fixture.offer;
        if (!payload.confirmed || payload.taskId !== taskId || payload.quoteId !== fixture.offer.quoteId)
          return { status: "denied" };
        fixture.pythonSessions = [{ taskId, mode, name, target, maxChargeUsd, state: "waiting",
          estimatedUsd: "0", delegatedOperations: 0, canSaveResults: false }];
        return { status: "accepted" };
      }
      if (method === "runtime:cancelPython") {
        const active = fixture.pythonSessions.find(run => run.taskId === payload.taskId);
        if (active) active.state = "canceled";
        return { status: "canceled" };
      }
      return { status: "saved" };
    };
  });
}
