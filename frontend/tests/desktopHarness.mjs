/**
 * Isolated WebView2 substitute. No web server or real API, storage account or credentials.
 * The regular Vite build stays untouched. Pages, workers, files and sockets all use mocks.
 */
import assert from "node:assert/strict";
import { existsSync } from "node:fs";
import { readFile } from "node:fs/promises";
import path from "node:path";
import { chromium } from "playwright";
import { build } from "vite";
import { accessData, accessResponse } from "./access.fixture.mjs";

export const origin = "http://127.0.0.1:43873";
// Exercise the exact production bundle without sending fixture credentials to an external API.
const apiOrigin = process.env.IG_PREVIEW_DIR && process.env.IG_PREVIEW_API_ORIGIN
  ? new URL(process.env.IG_PREVIEW_API_ORIGIN).origin : origin;
const hubOrigin = apiOrigin.replace(/^http/, "ws");
export const blobOrigin = "https://infinitegpu.blob.core.windows.net";
export const model = "HuggingFaceTB/SmolLM2-135M";
export const revision = "a".repeat(40);
const testToken = "offline-test-token";
const revisionUrl = `https://huggingface.co/${model}/tree/${revision}`;
const media = { ".html": "text/html", ".js": "text/javascript", ".css": "text/css", ".png": "image/png", ".svg": "image/svg+xml" };

async function assets(backendOrigin) {
  const alternate = process.env.IG_PREVIEW_DIR;
  if (alternate) return async name => readFile(path.resolve(alternate, name));
  const result = await build({
    mode: "test",
    envDir: false,
    logLevel: "error",
    define: {
      "import.meta.env.VITE_BACKEND_URL": JSON.stringify(backendOrigin),
      "import.meta.env.VITE_STRIPE_PUBLISHABLE_KEY": JSON.stringify("pk_test_ui_offline"),
    },
    build: { write: false },
  });
  const emitted = new Map((Array.isArray(result) ? result[0] : result).output
    .map(item => [item.fileName, item.type === "chunk" ? item.code : item.source]));
  return name => emitted.get(name);
}

export function installBridge({ role, token, retryAuth, legacy, release }) {
  if (window !== window.top) return;
  const user = legacy ? { id: "legacy", role, email: "legacy@example.test" } :
    { id: `user-${role}`, role, userName: "Casey", firstName: "Casey", lastName: "Martin" };
  if (role && !release?.mobile && (!release?.expired || !sessionStorage.getItem("legacy-session-initialized"))) {
    if (release?.expired) sessionStorage.setItem("legacy-session-initialized", "1");
    window.localStorage.setItem("infinitegpu.auth.user", JSON.stringify(user));
    window.localStorage.setItem("infinitegpu.auth.token", token);
  }
  if (location.pathname === "/finance") {
    window.Stripe = () => ({
      elements: () => ({
        create(_type, { style }) {
          const input = document.createElement("input");
          input.placeholder = "Card number";
          input.style.width = "100%";
          input.style.color = style.base.color;
          input.setAttribute("aria-label", "Offline card component");
          input.readOnly = true;
          return {
            on(name, callback) {
              if (name === "change") window.fixtureRuntime.cardError = () =>
                callback({ complete: false, error: { type: "validation_error" } });
            },
            update({ style }) { input.style.color = style.base.color; },
            mount(container) { container.appendChild(input); },
            destroy() { input.remove(); },
          };
        },
      }),
    });
  }
  const bridge = window.fixtureRuntime = {
    authenticated: [], changes: [], consent: "cancel",
    transferCalls: [], nativeFileSave: release?.nativeFileSave === true,
    status: { ...(release?.mobile && { sharingAllowed: true }), signedIn: false, enabled: false, connected: false, direct: false, completedLastHour: 0,
      // Desktop 1.2.2 sends the three limits without the internal Ready property.
      capacity: { ramGiB: 8, cacheGiB: 84, threads: 7 }, generation: 1, configured: true,
      ramGiB: 4, cacheGiB: 32, threads: 2, accelerators: true, minimumGrossHourly: 0 },
  };
  if (release?.mobile) Object.assign(bridge.status, { signedIn: !!role, firstSetup: true, direct: true });
  const handlers = new Map();
  let updateSequence = release?.updateStatus?.sequence ?? 0;
  bridge.fire = (name, value) => {
    if (name === "updates:progress" && Number.isSafeInteger(value?.sequence))
      updateSequence = Math.max(value.sequence, updateSequence);
    handlers.get(name)?.forEach(f => f(value));
  };
  const trainingResponse = (request, name) => {
    const { taskId, subtaskId, objective } = request;
    (bridge.conversions ??= []).push({ ...request, name });
    const reference = (key, ext = "onnx") => subtaskId &&
      `/api/tasks/artifact?taskId=${taskId}&subtaskId=${subtaskId}&fileType=0&inputName=${key}&fileExtension=${ext}`;
    return {
      signature: {
        inputs: [{ name: "x", dataType: "float32", shape: [-1, 3] },
          ...objective.target ? [{ name: objective.target, shape: [-1], dataType: "int64" }] : []],
        outputs: [{ name: "loss" }],
      },
      sourceSha256: "b".repeat(64),
      modelUrl: reference("model"), optimizerModelUrl: reference("optimizer"), checkpointUrl: reference("checkpoint", "ckpt"),
      capturedSgd: request.partition && subtaskId ? {
        trainingUrl: reference("model"), programUrl: reference("program"), manifestUrl: reference("manifest", "json"),
        graphSha256: "1".repeat(64), checkpointSha256: "2".repeat(64), programSha256: "3".repeat(64),
        manifestSha256: "4".repeat(64), tensorParallel: request.tensorParallel, loss: "loss",
        gradients: ["dW", "db"], checkpointBytes: 123,
        ...((request.hub?.frozen || request.checkpoint) && { weights: { captured: true, repository: "lab/backbone",
          revision: "f".repeat(40), file: "capture-" + "3".repeat(64) + ".onnx",
          weightBytes: 5 * 2 ** 30, graphBytes: 4300, digest: "3".repeat(64) } }),
      } : null,
    };
  };
  window.DesktopBridge = {
    invoke: async (method, payload) => {
      if (method === "runtime:pythonSessions") return { version: 1, sessions: bridge.pythonSessions ?? [] };
      if (method === "auth:getSession" && release?.mobile) return role ? { user, token } : null;
      if (method === "device:getIdentifier") return { identifier: "local-desktop" };
      if (method === "app:getVersion" && release?.missingVersion) throw new Error("Missing version response");
      if (method === "app:getVersion") return {
        ...(!release?.mobile && !release?.windowsV1 && {
          deviceKind: "desktop", operatingSystem: "windows", bridgeVersion: 1,
          pythonDelegationVersion: release?.pythonDelegationVersion,
        }),
        ...(release?.mobile && { deviceKind: "phone", operatingSystem: "android", bridgeVersion: 1,
          bridgeMethods: release.bridgeMethods ?? ["hardware:getMetrics", "provider:getSharing", "provider:setSharing", "OpenStripeConnect"] }),
        version: release?.version ?? "2.0.0.0", nativeUpdates: release?.native, nativeFileSave: bridge.nativeFileSave,
        backgroundUpdates: release?.background, velopack: release?.velopack ?? (release?.native && !release.windowsV1),
      };
      if (method.startsWith("updates:") || method.startsWith("files:")) {
        bridge.transferCalls.push({ method, payload });
        if (method === "files:save") {
          bridge.fileId = payload.id;
          return bridge.fileResult ?? "started";
        }
        if (method === "files:cancel") {
          bridge.fire("files:progress", { id: payload.id, phase: "canceled" });
          return true;
        }
        if (method === "updates:status") {
          if (release?.holdStatus) await new Promise(resolve => { bridge.resolveStatus = resolve; });
          if (release?.statusError) throw new Error("Synthetic private update failure");
          return release?.updateStatus ?? { phase: "idle", sequence: 0 };
        }
        if (method === "updates:start") return { phase: "checking", sequence: ++updateSequence };
        if (method === "updates:cancel") return { phase: "idle", sequence: ++updateSequence };
        if (method === "updates:open" && bridge.holdRestart)
          await new Promise(resolve => { bridge.resumeRestart = resolve; });
        if (method === "updates:open") return {
          version: release.targetVersion, sequence: ++updateSequence,
          ...(bridge.openUpdate ?? { phase: "ready", error: "busy" }),
        };
        throw new Error("Unrecognized offline method.");
      }
      if (method === "runtime:prepareHubTraining") {
        if (payload.hub.frozen === "explicit" && payload.objective.parameters[1] === "bad.bias")
          return { error: "Some parameter names did not match trainable weights.",
            diagnostic: { version: 1, stage: "objective", invalidParameters: [1] } };
        if (payload.hub.frozen === "adapter") return {
          ...trainingResponse(payload, payload.hub.model),
          revision: "c".repeat(40), baseModel: "lab/backbone@" + "f".repeat(40), frozenBytes: 5 * 2 ** 30,
          objective: { ...payload.objective, parameters: ["attention.lora_A", "attention.lora_B"] },
        };
        return { ...trainingResponse(payload, payload.hub.model), revision: "c".repeat(40),
          objective: { ...payload.objective, parameters: ["classifier.weight", "classifier.bias"] } };
      }
      if (method === "runtime:prepareModuleTraining") {
        return { ...trainingResponse(payload, "module"),
          ...(payload.checkpoint && { revision: "f".repeat(40), frozenBytes: 5 * 2 ** 30 }),
          objective: { kind: "loss", output: "objective", parameters: ["projection.weight", "projection.bias"] } };
      }
      if (method === "runtime:decodeText") {
        bridge.graph = payload;
        (bridge.decoded ??= []).push(payload);
        if (bridge.holdImport) await new Promise(resolve => { bridge.resumeImport = resolve; });
        return { text: "jour rouge" };
      }
      if (method === "runtime:importOnnx") {
        bridge.graph = payload;
        if (payload.processor?.generation) {
          const { maxNewTokens } = payload.processor.generation;
          const tokens = { input_ids: [4, 5], attention_mask: [1, 1] };
          const decoder = { className: "SampleTokenizer", version: 1, sha256: "a".repeat(64), configSha256: "b".repeat(64),
            vocabSize: 24, maxNewTokens };
          return { model: "/api/tasks/artifact?taskId=" + payload.taskId, revision: payload.revision, tokens,
            processor: { className: decoder.className, decoder, length: 2, truncated: false },
            file: "capture.onnx", signature: { inputs: Object.keys(tokens).map(name => ({ name, dataType: "int64", shape: [-1, -1] })),
              outputs: [{ name: "generated_ids", dataType: "int64", shape: [-1, maxNewTokens] },
                { name: "generated_length", dataType: "int64", shape: [-1] }] } };
        }
        if (payload.processor) {
          const tokens = { input_ids: [4, 5, 6, 8], attention_mask: [1, 1, 1, 1], token_type_ids: [0, 0, 1, 1] };
          return { model: "/api/tasks/artifact?taskId=" + payload.taskId, revision: payload.revision, tokens,
            processor: { className: "SampleTokenizer", length: 4, truncated: true },
            file: "capture.onnx", signature: { inputs: Object.keys(tokens).map(name => ({ name, dataType: "int64", shape: [-1, -1] })),
              outputs: [{ name: "logits", dataType: "float32", shape: [-1, 3] }] } };
        }
        if (payload.generation) {
          const { task, frames, height, width, sequenceLength } = payload.generation;
          const ids = Array(sequenceLength).fill(42);
          const tokens = { input_ids: ids, negative_input_ids: ids, attention_mask: ids.map(() => 1),
            negative_attention_mask: ids.map(() => 0) };
          return { model: "/api/tasks/artifact?taskId=" + payload.taskId, revision: payload.revision, tokens,
            file: "capture.onnx", signature: { inputs: [
              ...Object.keys(tokens).map(name => ({ name, dataType: "int64", shape: [1, sequenceLength] })),
              { name: "latents", dataType: "float32", shape: [1, 4, 2, 8, 8] },
              ...(task === "image-to-video" ? [{ name: "image", dataType: "float32", shape: [1, 3, height, width] }] : []),
            ], outputs: [{ name: "frames", dataType: "float32", shape: [1, frames, 3, height, width] }] } };
        }
        if (payload.repository === "lab/signature" && !payload.call)
          return { error: "Check the model’s inputs and outputs. You can define a model signature in the advanced options.",
            diagnostic: { version: 1, stage: "signature", required: ["input_ids"], optional: ["position_ids"] } };
        if (payload.baseModel && !payload.libraryTask) return {
          error: "Choose what the installed model library should prepare.",
          choices: [{ task: "text-classification", className: "TextForClassification" },
            { task: "feature-extraction", className: "TextModel" }],
        };
        if (bridge.holdImport) await new Promise(resolve => { bridge.resumeImport = resolve; });
        return { model: "/api/tasks/artifact?taskId=" + payload.taskId, revision: "a".repeat(40),
          file: payload.file ?? "model.onnx", signature: { inputs: [{ name: "input_ids", dataType: "int64", shape: [-1, -1] }],
            outputs: [{ name: "last_hidden_state", dataType: "float32", shape: [-1, -1, 384] }] } };
      }
      if (method === "auth:setToken") {
        const signedIn = payload.token === token;
        if (!signedIn && payload.token !== null) throw new Error("Unrecognized credential.");
        bridge.authenticated.push(signedIn);
        if (retryAuth && bridge.authenticated.length === 1) throw new Error("Bridge starting");
        Object.assign(bridge.status, { signedIn, enabled: false, connected: false, direct: false, firstSetup: signedIn });
        return true;
      }
      if (method === "hardware:getMetrics") {
        if (legacy) return { networkDownlinkMbps: 1000, networkLatencyMs: 234, cpuTops: 100, gpuTops: 500,
          cpuFrequencyGhz: 1.65, cpuCores: 2, memoryTotalGb: 8 };
        return { metricsVersion: 2, timestamp: new Date().toISOString(), calibratedAt: new Date(Date.now() - 180000).toISOString(),
          cpuCores: 8, cpuFrequencyGhz: 4.2, cpuGflops: 76.41, gpuGflops: 124.62,
          npuName: "Intel NPU", npuProvider: "OpenVINOExecutionProvider", npuGflops: 61.25,

          memoryAvailableGb: 6, memoryTotalGb: 16, gpuName: "Intel Iris Xe", videoMemoryAvailable: 1.5, videoMemoryBudgetGb: 4,
          networkDownlinkMbps: 125, networkUplinkMbps: 28, networkLatencyMs: 43.1,
          storageFreeGb: 20, storageTotalGb: 256, cpuTops: 99999, gpuTops: 99999,
          ...(release?.mobile && { gpuName: "Mobile GPU", npuName: "Phone accelerator",
            npuProvider: "LiteRT", npuVerified: true }) };
      }
      if (method === "provider:getSharing") return legacy ? {} : { ...bridge.status };
      if (method === "provider:setSharing") {
        bridge.changes.push(payload);
        if (!bridge.status.signedIn || bridge.consent === "fail" || payload.generation !== bridge.status.generation)
          throw new Error("Sharing failed");
        Object.assign(bridge.status, payload.preferences, { firstSetup: false });
        bridge.status.generation++;
        bridge.status.enabled = bridge.status.connected = payload.enabled;
        if (!payload.enabled) delete bridge.status.suspensionReason;
        return { ...bridge.status };
      }
      return {};
    },
    emit(name, payload) {
      if (name === "runtime:cancelImport" && bridge.graph?.taskId === payload.taskId) {
        bridge.importCanceled = true;
        bridge.holdImport = false;
        bridge.resumeImport?.();
      }
    },
    on(name, callback) {
      if (!handlers.has(name)) handlers.set(name, new Set());
      handlers.get(name).add(callback);
    },
    off(name, callback) { handlers.get(name)?.delete(callback); },
  };
  if (release?.mobile) return;
  window.chrome ??= {};
  const view = new EventTarget();
  view.postMessageWithAdditionalObjects = (message, files) => {
    const training = files[0].name === "train.onnx";
    let payload = {
      inputs: training ? [{ name: "x" }, { name: "labels" }] : [{ name: "x" }],
      outputs: [{ name: training ? "loss" : "prediction" }],
      parameters: message.payload?.listParameters ? ["W", "b"] : undefined,
    };
    if (message.name === "runtime:parseOnnxModel" && files[0].name === "packed-port.onnx")
      payload = { code: "unsupported_onnx_port", error: "private-bridge-detail" };
    if (message.name === "runtime:importMediaGraph") {
      const header = "{'descr': '<f4', 'fortran_order': False, 'shape': (1, 3, 2, 2), }".padEnd(117) + "\n";
      const file = btoa("\x93NUMPY\x01\x00\x76\x00" + header + "\x00".repeat(48));
      bridge.localFile = files[0].name;
      const text = message.payload.processor?.text;
      bridge.graph = message.payload;
      const limit = message.payload.mediaGeneration?.maxNewTokens;
      const decoder = limit && { className: "SampleTokenizer", version: 1, sha256: "a".repeat(64),
        configSha256: "b".repeat(64), vocabSize: 24, maxNewTokens: limit };
      const ids = "{'descr': '<i8', 'fortran_order': False, 'shape': (1, 4), }".padEnd(117) + "\n";
      const tokenFile = btoa("\x93NUMPY\x01\x00\x76\x00" + ids + "\x00".repeat(32));
      payload = { model: "/api/tasks/artifact?taskId=" + message.payload.taskId, revision: message.payload.revision,
        media: { className: text ? "JointProcessor" : "ImageProcessorPil", decoder,
          ...(text && { textLength: 4 }), tensors: { pixel_values: file, ...(text && { input_ids: tokenFile }) } },
        file: "capture.onnx",
        signature: { inputs: [{ name: "pixel_values", dataType: "float32", shape: [-1, 3, 2, 2] },
          ...(text ? [{ name: "input_ids", dataType: "int64", shape: [-1, -1] }] : [])],
          outputs: limit ? [{ name: "generated_ids", dataType: "int64", shape: [-1, limit] },
            { name: "generated_length", dataType: "int64", shape: [-1] }]
            : [{ name: "logits", dataType: "float32", shape: [-1, 3] }] } };
    }
    if (message.name === "runtime:prepareTraining") {
      payload = trainingResponse(message.payload, files[0].name);
    }
    queueMicrotask(() => view.dispatchEvent(new MessageEvent("message", {
      data: { type: "methodResponse", requestId: message.requestId, status: "success", payload },
    })));
  };
  window.chrome.webview = view;
}

function stage(index, count, rank) {
  const firstLayer = Math.floor(index * 30 / count);
  return {
    model, revision, index, count, firstLayer, layerCount: Math.floor((index + 1) * 30 / count) - firstLayer,
    totalLayers: 30, adapterRank: rank, peakBytes: 240 * 1024 ** 2, diskBytes: 100 * 1024 ** 2,
  };
}

function address({ taskId, subtaskId, inputName, fileExtension, fileType }) {
  return `/api/tasks/artifact?taskId=${taskId}&subtaskId=${subtaskId}&fileType=${fileType}&inputName=${encodeURIComponent(inputName)}&fileExtension=${fileExtension}`;
}

const now = new Date(Date.now() - 23000).toISOString();
function task(name, type, status, subtasksCount = 2, id = crypto.randomUUID()) {
  return {
    id, name, type, status, modelUrl: revisionUrl, createdAt: now, durationSeconds: 2.4,
    estimatedCost: status === "Completed" ? 0.00072 : 0, subtasksCount, completionPercent: status === "Completed" ? 100 : 0,
  };
}

function work(task, index, count, outputArtifacts, executionSpec) {
  return {
    id: crypto.randomUUID(), taskId: task.id, status: task.status === "Completed" ? 3 : "Executing",
    taskType: task.type, progress: 5, costUsd: 0.00036,
    createdAtUtc: now, startedAtUtc: now, outputArtifacts, executionSpec,
    partition: { isTerminal: index === count - 1 },
  };
}

function languageRows(task) {
  return Array.from({ length: task.subtasksCount }, (_, index) => {
    const train = task.type === "Train";
    const count = task.subtasksCount;
    const row = work(task, index, count, [], { language: stage(index, count, train ? 4 : 0), runMode: "language-stage" });
    if (task.status === "Completed") {
      row.outputArtifacts.push({
        tensorName: "stage", payloadType: "Json",
        payload: JSON.stringify({ loss: train ? 0.22 : null, initialLoss: train ? 1.31 : null, version: 3, sentBytes: 174921 }),
      });
      if (train) row.outputArtifacts.push({
        tensorName: "adapter", payloadType: "Binary", fileFormat: "safetensors",
        fileUrl: address({ taskId: task.id, subtaskId: row.id, fileType: 2, inputName: "adapter", fileExtension: "safetensors" }),
      });
      else if (index === 0) row.outputArtifacts.push({ tensorName: "text", payloadType: "Text", payload: " time" });
    }
    return row;
  }).reverse();
}

function trainingRows(task) {
  return ["ort-checkpoint", "global-f32-v1", "trainable-f32-v1"].map((encoding, index) => {
    const aggregate = index !== 2;
    const row = work(task, 0, 1, [], {
      runMode: aggregate ? "training-aggregate" : "training",
      trainingRound: { index: index ? 1 : 2, epochOffset: index ? 1 : 2, epochCount: 1, totalEpochs: 3,
        isFinal: index === 0, isSynchronous: false },
      trainConfig: { distributed: { workerCount: 2 } },
    });
    row.outputArtifacts.push({
      tensorName: "updated_weights", fileFormat: "ckpt", payloadType: "Binary",
      fileUrl: address({ taskId: task.id, subtaskId: row.id, fileType: 4, inputName: aggregate ? "aggregate" : "worker-0", fileExtension: "ckpt" }),
      training: { encoding, roundIndex: index ? 1 : 2, shardIndex: aggregate ? -1 : 0, sampleCount: 128, meanLoss: 0.01 * (index + 1) },
    });
    return row;
  });
}

export async function chooseNetwork(dialog) {
  const run = dialog.getByText("Run now", { exact: true });
  await run.or(dialog.getByRole("radio", { name: "InfiniteGPU network" })).waitFor();
  if (await run.isVisible()) await dialog.getByRole("button", { name: "Next", exact: true }).click();
  await dialog.getByRole("radio", { name: "InfiniteGPU network" }).check();
  await dialog.getByRole("button", { name: "Next", exact: true }).click();
}

function createState() {
  const live = task("Story generator", "Inference", "InProgress");
  live.estimatedCost = 0.00092;
  const adapter = task("Robotics adapter", "Train", "Completed");
  const training = task("Image classifier", "Train", "Completed", 3);
  training.modelUrl = address({ taskId: training.id, subtaskId: crypto.randomUUID(), fileType: 0, inputName: "model", fileExtension: "onnx" });
  const tasks = [live, adapter, training];
  const rows = new Map([[live.id, languageRows(live)], [adapter.id, languageRows(adapter)], [training.id, trainingRows(training)]]);
  const devices = ["Atlas", "Orion", "Nova"].map((displayName, index) => ({
    id: crypto.randomUUID(), displayName, isCurrent: index === 0, connected: index === 1, busy: index === 1,
    completedLast24Hours: [2, 1, 0][index],
    lastSeenAtUtc: new Date(Date.now() - (index === 2 ? 28 * 3600000 : 28000)).toISOString(),
    measurements: {
      metricsVersion: 2, timestamp: index === 2 ? new Date(Date.now() - 28 * 3600000).toISOString() : now,
      calibratedAt: new Date(Date.now() - 32 * 3600000).toISOString(), cpuCores: 16, cpuFrequencyGhz: 4.7, cpuGflops: 192.7,
      gpuName: ["Intel Iris Xe", "NVIDIA GeForce RTX 4090", "GeForce RTX 3060"][index],
      gpuVendor: "NVIDIA", gpuGflops: 3875.42, videoMemoryAvailable: index === 2 ? 9 : 19, videoMemoryBudgetGb: index === 2 ? 12 : 24,
      memoryTotalGb: 64, memoryAvailableGb: 39, storageFreeGb: 245, storageTotalGb: 1024,
      networkDownlinkMbps: 672, networkUplinkMbps: 55, networkLatencyMs: 16.8,
    },
  }));
  const provider = {
    ...rows.get(live.id)[0], progress: 11, deviceId: devices[1].id, personal: false, costUsd: null,
    resourceRequirements: { requiresGpu: true, ramBytes: 128 * 1048576 },
    parametersJson: "private parameters never shown",
  };
  const history = [provider, ...[0, 1, 0, 0, 2].map((index, i) => ({
    id: crypto.randomUUID(), taskId: crypto.randomUUID(), deviceId: devices[index].id,
    taskType: i === 1 ? "Train" : "Inference", status: i === 3 ? "Failed" : "Completed",
    progress: i === 3 ? 32 : 100, durationSeconds: [19, 200, 8, 4, 26][i], personal: i === 2,
    costUsd: [0.00042, 0.00381, null, null, 0.00053][i],
    createdAtUtc: new Date(Date.now() - [5, 12, 17, 26, 1800][i] * 60000).toISOString(),
  }))];
  for (const row of history.slice(1)) {
    const start = Date.parse(row.createdAtUtc) + 2000;
    row.startedAtUtc = new Date(start).toISOString();
    row[row.status === "Completed" ? "completedAtUtc" : "failedAtUtc"] = new Date(start + row.durationSeconds * 1000).toISOString();
    row.resourceRequirements = { requiresGpu: true, ramBytes: 512 * 1048576, videoMemoryBytes: 1024 * 1048576 };
  }
  return {
    live, adapter, training, tasks, rows, provider, devices, history, connected: false,
    ...accessData(),
    token: testToken, newsletterChoices: [], rejectRegistration: false,
    registration: null, resendSeconds: 60, confirmations: 0,
    allRequests: [], plans: [], creates: [], uploads: [], downloads: 0, nextUpload: 0, resultFiles: new Map(), taskOutputs: new Map(),
    trainingQuotes: [], nextTrainingQuote: "ok", trainingRate: .00012,
    fileHashes: [], failNextPreviewAfter: null, failNextCreate: false, dropResponse: false, queued: false,
    unexpected: [], browserErrors: [], invocations: [],
  };
}

async function serveApi(route, url, state) {
  const request = route.request();
  if (url.pathname === "/api/auth/recaptcha") return route.fulfill({ json: { enabled: false } });
  if (url.pathname === "/api/auth/register") {
    assert.equal(request.headers().authorization, undefined);
    assert.equal(request.method(), "POST");
    assert.equal(url.search, "");
    const body = request.postDataJSON();
    assert.deepEqual(Object.keys(body).sort(), ["email", "password", "subscribeToNewsletter", "userName"]);
    assert.equal(body.userName, "Casey");
    assert.equal(body.email, "casey@fixtures.scalerize.fr");
    assert.equal(body.password.length, 20);
    assert.equal(typeof body.subscribeToNewsletter, "boolean");
    state.allRequests.push(url.pathname);
    state.newsletterChoices.push(body.subscribeToNewsletter);
    if (state.rejectRegistration) {
      state.rejectRegistration = false;
      return route.fulfill({ status: 503, json: { error: "Please try again." } });
    }
    if (state.registrationDelay) await state.registrationDelay;
    const challengeId = crypto.randomUUID();
    state.registration = { account: body, challengeId };
    return route.fulfill({ status: 202, json: { challengeId, resendSeconds: state.resendSeconds } });
  }
  if (url.pathname === "/api/auth/register/confirm") {
    assert.equal(request.headers().authorization, undefined);
    assert.equal(request.headers()["x-infinitegpu-recaptcha"], undefined);
    assert.equal(request.method(), "POST");
    assert.equal(url.search, "");
    const { code, ...attempt } = request.postDataJSON();
    assert.deepEqual(attempt, state.registration);
    assert.match(code, /^\d{6}$/);
    state.allRequests.push(url.pathname);
    state.confirmations++;
    if (code !== "012345") return route.fulfill({ status: 400, json: { error: "Check the code or request a new one." } });
    state.registration = null;
    return route.fulfill({ json: { token: state.token } });
  }
  if (url.pathname === "/api/auth/reset-password") {
    assert.equal(request.headers().authorization, undefined);
    assert.equal(request.headers().referer, undefined);
    assert.equal(request.method(), "POST");
    const reset = request.postDataJSON();
    assert.equal(reset.email, "casey@example.test");
    assert.equal(reset.token, "reset-in-browser");
    assert.equal(reset.newPassword.length, 20);
    state.allRequests.push(url.pathname);
    return route.fulfill({ status: 204 });
  }
  assert.equal(request.headers().authorization, "Bearer " + state.token);
  const post = () => {
    assert.equal(request.method(), "POST");
    return request.postDataJSON();
  };
  const personal = url.pathname.startsWith("/api/personal/");
  state.allRequests.push(url.pathname);
  const mixed = url.pathname.startsWith("/api/mixed/");
  const path = url.pathname.replace(/^\/api\/(personal|mixed)\//, "/api/");
  if (personal) {
    assert.equal(request.method(), "POST");
    assert.ok(["/api/model-runs", "/api/model-runs/quote", "/api/tasks/create", "/api/tasks/language",
      "/api/tasks/language/plan", "/api/tasks/training/quote", "/api/tasks/upload-url"].includes(path), url.pathname);
  }
  if (state.holdResponse?.endpoint === path && request.method() === "GET") await state.holdResponse.promise;
  const access = accessResponse(state, url, request, model, revision);
  if (access) return route.fulfill(access);
  if (state.expired && path === "/api/tasks/my-tasks")
    return route.fulfill({ status: 401, json: { error: "Please sign in again." } });
  const skip = Number(url.searchParams.get("skip"));
  const take = Number(url.searchParams.get("take"));
  if (path === "/api/task-limits") {
    const { TaskLimits } = JSON.parse(await readFile(new URL("../../backend/InfiniteGPU.Backend/appsettings.json", import.meta.url), "utf8"));
    const limits = JSON.parse(JSON.stringify(TaskLimits).replace(/"([A-Z])(\w*)":/g,
      (_, first, rest) => '"' + first.toLowerCase() + rest + '":'));
    // Use fixed, non-legacy thresholds for assertions even when local appsettings change.
    limits.language.maxWorkers = 7;
    limits.onnx.maxExternalModelGiB = 128;
    limits.language.maxTrainingSteps = 1000000;
    limits.pipelines.maxLabels = 37;
    return route.fulfill({ json: limits });
  }
  if (path === "/api/finance/summary") {
    assert.equal(request.method(), "GET");
    if (state.failSummary) return route.fulfill({ status: 503, json: { error: "Offline" } });
    const now = Date.now();
    return route.fulfill({ json: {
      balance: 137.25, availableBalance: 125.25, reservedUsd: 12, withdrawableBalance: 61.25, minimumSettlementUsd: 30,
      creditsLast24Hours: 9.5, debitsLast24Hours: 2.000000000001, nextPayout: null,
      userInfo: { country: null, hasConnectedAccount: false },
      ledgerEntries: [
        { entryId: crypto.randomUUID(), source: "escrow", kind: "Credit", amount: 9.5, balanceAfter: 137.25,
          title: "Compute earnings", detail: "Task 7e42e472e09840609e1f6cfca02f563d", occurredAtUtc: new Date(now - 3_600_000).toISOString() },
        { entryId: crypto.randomUUID(), source: "escrow", kind: "Debit", amount: 2, balanceAfter: 127.75,
          title: "Inference", detail: "Task 9d3489fc4b0d48da96ac6617cbf3ab49", occurredAtUtc: new Date(now - 8_640_000).toISOString() },
        { entryId: crypto.randomUUID(), source: "escrow", kind: "Debit", amount: 0.000000000001, balanceAfter: 129.75,
          title: "Compute charge", detail: "Task 28a8e2283d2c4dc19d414b71659dd3cd", occurredAtUtc: new Date(now - 9_000_000).toISOString() },
      ],
      ...state.financeSummary,
    } });
  }
  if (path === "/api/finance/connect") {
    assert.equal(request.method(), "POST");
    if (state.failConnect) return route.fulfill({ status: 503, json: { error: "Offline" } });
    return route.fulfill({ json: { ready: true } });
  }
  if (path === "/taskhub/negotiate") {
    return route.fulfill({ json: {
      connectionId: crypto.randomUUID(), connectionToken: crypto.randomUUID(), negotiateVersion: 1,
      availableTransports: [{ transport: "WebSockets", transferFormats: ["Text", "Binary"] }],
    } });
  }
  if (path === "/api/tasks/my-tasks/summary") {
    return route.fulfill({ json: state.totals ?? { active: 1, requested24h: 134, completed24h: 132, chargedUsd: 0.96823 } });
  }
  if (path === "/api/tasks/my-tasks") {
    assert.equal(take, 100);
    return route.fulfill({ json: state.tasks.slice(skip, skip + take) });
  }
  if (path === "/api/tasks/requestor-intake") {
    if (state.legacy)
      return route.fulfill({ json: { totalEarnings: "$0.0", taskThroughput: "5 tasks/hour" } });
    return route.fulfill({ json: {
      connectedNodes: 0, tasksPerHour: 5, totalProvidedTasks: 120, availableTasks: 2,
      providerEarningsUsd24h: 0.0007, completionCountLastHour: 17, measuredAtUtc: now,
      ...state.intake,
      totalEarnings: "$0.0", taskThroughput: "5 tasks/hour",
    } });
  }
  if (path === "/api/auth/user") {
    assert.equal(request.method(), "PUT");
    const body = request.postDataJSON();
    if (state.failProfile) {
      state.failProfile = false;
      return route.fulfill({ status: 503, json: { error: "Profile unavailable." } });
    }
    return route.fulfill({ json: { id: "legacy", ...body } });
  }
  if (path === "/api/tasks/training/quote") {
    const body = post();
    assert.deepEqual(Object.keys(body).sort(), ["maxTrainingSteps", "source", "taskId"]);
    assert.ok(["language", "onnx"].includes(body.source));
    assert.ok(Number.isInteger(body.maxTrainingSteps) && body.maxTrainingSteps > 0);
    assert.ok(body.maxTrainingSteps <= (body.source === "onnx" ? 10000000 : 1000000));
    const status = state.nextTrainingQuote;
    state.nextTrainingQuote = "ok";
    const quoteId = crypto.randomUUID();
    const maximumUsd = personal ? "0" : String(Number((state.trainingRate * body.maxTrainingSteps).toFixed(6)));
    state.trainingQuotes.push({ ...body, quoteId, maximumUsd, uploads: state.uploads.length });
    if (status === "unavailable")
      return route.fulfill({ status: 503, json: { error: "Training quote unavailable." } });
    return route.fulfill({ json: {
      quoteId, maximumUsd, unit: "step", units: body.maxTrainingSteps + (status === "mismatch" ? 1 : 0),
      profile: "cpu", rateVersion: "2026-12", outputUnits: 0,
      expiresAtUtc: new Date(Date.now() + (status === "expired" ? -60000 : 300000)).toISOString(),
    } });
  }
  if (path === "/api/tasks/language/plan") {
    const body = post();
    for (const key of ["maxTrainingSteps", "quoteId", "maxCostUsd"]) assert.equal(body[key], undefined);
    state.plans.push(body);
    if (state.failNextPreviewAfter) {
      await state.failNextPreviewAfter;
      state.failNextPreviewAfter = null;
      return route.fulfill({ status: 422, json: { error: "Choose a public model with a valid revision." } });
    }
    const count = body.workerCount || 2;
    return route.fulfill({ json: {
      model, revision, queued: state.queued, workersOnline: 3, contextTokens: 256, totalModelBytes: 300 * 1024 ** 2,
      sequencesPerStep: body.sequencesPerStep ?? 1, concurrentSequences: Math.min(body.sequencesPerStep ?? 1, 2),
      chunkTokens: 64, stages: Array.from({ length: count }, (_, i) => stage(i, count, body.type === 0 ? 4 : 0)),
    } });
  }
  if (path === "/api/model-runs") {
    const body = post();
    assert.equal(body.taskId, request.headers()["idempotency-key"]);
    assert.equal(body.run.quoteId, personal ? "personal-quote" : "test-quote");
    assert.equal(body.run.max_cost_usd, personal ? 0 : 0.00072);
    state.creates.push(body);
    const existing = state.tasks.find(item => item.id === body.taskId);
    if (existing) assert.deepEqual(body, state.creates.at(-2));
    else {
      const { definition: model } = body;
      const language = model.source === "language";
      const result = task(body.name || model.model, "Inference", language ? "Completed" : "Pending",
        language ? model.workerCount || 2 : 1, body.taskId);
      if (mixed) result.mixed = true;
      if (personal) Object.assign(result, { personal, estimatedCost: 0 });
      if (!language) Object.assign(result, { modelUrl: model.source === "onnx" ? model.model :
        `https://huggingface.co/${model.model}/tree/${model.revision}#pipeline`, fillBindingsViaApi: false });
      state.tasks.unshift(result);
      state.rows.set(result.id, language ? languageRows(result) : []);
    }
    if (state.dropResponse) {
      state.dropResponse = false;
      return route.abort("connectionreset");
    }
    return route.fulfill({ status: 202, json: { taskId: body.taskId } });
  }
  if (path === "/api/tasks/create" || path === "/api/tasks/language") {
    const body = post();
    if (body.type === 0) {
      const source = path.endsWith("language") ? "language" : "onnx";
      const budget = source === "language" ? body : body.training;
      const quote = state.trainingQuotes.at(-1);
      assert.equal(quote.source, source);
      assert.equal(quote.taskId, body.taskId);
      assert.equal(budget.quoteId, quote.quoteId);
      assert.equal(budget.maxCostUsd, Number(quote.maximumUsd));
      assert.equal(budget.maxTrainingSteps, quote.maxTrainingSteps);
      assert.equal(body.sampleCount, undefined);
      if (source === "onnx")
        for (const key of ["maxTrainingSteps", "quoteId", "maxCostUsd"]) assert.equal(body[key], undefined);
    }
    state.creates.push(body);
    if (state.failNextCreate) {
      state.failNextCreate = false;
      return route.fulfill({ status: 503, json: { error: "Retry the same request." } });
    }
    const existing = state.tasks.find(item => item.id === body.taskId);
    if (existing) {
      assert.deepEqual(body, state.creates.at(-2), "A replay must match the initial submission.");
      return route.fulfill({ json: existing });
    }
    const language = path.endsWith("language");
    const result = task(body.name || "New run", body.type === 0 ? "Train" : "Inference",
      language ? "Completed" : "Pending", language ? (body.workerCount || 2) : 1, body.taskId);
    if (personal) Object.assign(result, { personal, estimatedCost: 0 });
    if (!language) Object.assign(result, { modelUrl: body.modelUrl, fillBindingsViaApi: body.fillBindingsViaApi });
    state.tasks.unshift(result);
    state.rows.set(result.id, language ? languageRows(result) : []);
    if (state.dropResponse) {
      state.dropResponse = false;
      return route.abort("connectionreset");
    }
    return route.fulfill({ status: 201, json: result });
  }
  if (path === "/api/tasks/upload-url") {
    const slot = post();
    state.uploads.push(slot);
    const uploadUri = `${blobOrigin}/fake/${++state.nextUpload}?sig=offline-only`;
    return route.fulfill({ json: { blobUri: address(slot), uploadUri } });
  }
  if (path === "/api/tasks/artifact") {
    assert.equal(request.headers().accept, "application/json");
    const subtask = url.searchParams.get("subtaskId");
    const file = state.resultFiles.has(subtask) ? subtask : "test-output";
    return route.fulfill({ json: { downloadUrl: `${blobOrigin}/${file}?sig=offline-only` } });
  }
  if (path === "/api/subtasks/devices") {
    if (request.method() === "PUT") {
      assert.deepEqual(request.postDataJSON(), { identifier: "local-desktop", operatingSystem: state.deviceOS });
      state.remembered = true;
      return route.fulfill({ status: 204 });
    }
    assert.equal(url.searchParams.get("identifier"), "local-desktop");
    if (state.devicesUnavailable) return route.fulfill({ status: 503, json: {} });
    return route.fulfill({ json: { items: state.legacy ? [] : state.devices, next: null } });
  }
  if (path === "/api/subtasks/history") {
    const device = url.searchParams.get("deviceId");
    const personal = url.searchParams.get("personal");
    const cursor = url.searchParams.get("cursorId");
    const items = state.history.filter(row => (!device || row.deviceId === device) &&
      (personal === null || String(row.personal) === personal));
    const start = cursor ? items.findIndex(row => row.id === cursor) + 1 : 0;
    if (cursor) assert.equal(url.searchParams.get("cursorUtc"), items[start - 1].createdAtUtc);
    return route.fulfill({ json: items.slice(start, start + take) });
  }
  const taskId = path.split("/")[3];
  const match = state.tasks.find(item => item.id === taskId);
  if (match) {
    if (path.endsWith("/results")) {
      const explicit = state.taskOutputs.get(taskId);
      if (explicit) return route.fulfill({ json: explicit });
      if (match.id === state.training.id) return route.fulfill({ json: [{
        name: "updated_weights", format: "ckpt", fileUrl: state.rows.get(match.id)[0].outputArtifacts[0].fileUrl,
      }] });
      if (match.type === "Train") return route.fulfill({ json: [{ name: "adapter", format: "safetensors", generated: true }] });
      return route.fulfill({ json: [{ name: "text", format: "txt", payload: " time" }] });
    }
    if (path.endsWith("/topology")) {
      if (state.topology?.taskId === taskId) return route.fulfill({ json: state.topology });
      const items = state.rows.get(taskId) ?? [];
      const stages = items.map((item, index) => {
        const language = item.executionSpec?.language;
        const layer = item.partition?.topologyLevel;
        const batch = item.executionSpec?.shard?.index;
        const previous = items.find(row => row.replacedBy === item.id) ?? items.filter(row => !row.replacedBy).find(row =>
          language ? row.executionSpec?.language?.index === language.index - 1 :
          layer === 0 ? row.executionSpec?.runMode === "compile" :
          layer > 0 && row.partition?.topologyLevel === layer - 1 && row.executionSpec?.shard?.index === batch);
        const level = language?.index ?? (layer == null ? 0 : layer + 1);
        return { subtaskId: item.id, pc: "PC " + (items.length - index).toString().padStart(2, "0"),
          firstLayer: language ? language.firstLayer + 1 : undefined, lastLayer: language ? language.firstLayer + language.layerCount : undefined,
          phase: item.executionSpec?.runMode, level, predecessors: previous ? [previous.id] : [],
          status: item.status, incident: item.incident, replacedBy: item.replacedBy, attempt: previous?.replacedBy === item.id ? 2 : 1,
          itemIndex: index, itemCount: items.length, chargedUsd: String(item.costUsd ?? 0) };
      });
      return route.fulfill({ json: { taskId, devices: stages.length, nodes: stages.sort((a,b) => a.level - b.level) } });
    }
    if (path.endsWith("/receipt")) {
      const request = state.creates.find(item => item.taskId === taskId && item.type === 0);
      const { maxTrainingSteps, maxCostUsd } = request?.training ?? request ?? {};
      const billedTrainingSteps = !request || match.status !== "Completed" ? null :
        request.training ? maxTrainingSteps : Math.ceil(maxTrainingSteps * .9);
      const usd = n => String(Number(n.toFixed(12)));
      const charge = match.personal ? 0 : request ? (billedTrainingSteps ?? 0) * maxCostUsd / maxTrainingSteps : .00072;
      const rows = state.rows.get(taskId) ?? [];
      const each = charge / Math.max(1, rows.length);
      return route.fulfill({ json: { taskId, maximumUsd: usd(match.personal ? 0 : maxCostUsd ?? .00092),
        reservedUsd: request && match.status === "Pending" ? usd(maxCostUsd) : "0", chargedUsd: usd(charge),
        providerUsd: usd(charge * .85), feeUsd: usd(charge * .15), rateVersion: "2026-12", unit: request ? "step" : "token",
        maxTrainingSteps, billedTrainingSteps,
        lines: rows.map((row, i) => ({ subtaskId: row.id, engine: "cpu", phase: request ? "training" : "inference",
          inputUnits: !request?.training && i === 0 ? billedTrainingSteps : null, ramBytes: 536870912,
          normalizedSeconds: 1, activeSeconds: 1, chargedUsd: usd(each), providerUsd: usd(each * .85) })) } });
    }
    if (path.endsWith("/cancel")) {
      match.status = "Failed";
      return route.fulfill({ json: { cancelled: true } });
    }
    if (path.endsWith("/subtasks")) return route.fulfill({ json: state.rows.get(taskId)?.slice(skip, skip + take) ?? [] });
    if (path.includes("/subtasks/")) {
      const row = state.rows.get(taskId).find(item => path.endsWith(item.id));
      assert.ok(row);
      return route.fulfill({ json: {
        ...row,
        timeline: [{ id: crypto.randomUUID(), createdAtUtc: now, eventType: row.replacedBy ? "replaced" : "accepted",
          message: row.failureReason ?? "Worker accepted this stage.",
          metadataJson: JSON.stringify({ count: 2, accessToken: "hidden access token" }) }],
      } });
    }
    return route.fulfill({ json: match });
  }
  state.unexpected.push(path);
  return route.fulfill({ status: 404, json: {} });
}

async function serveStorage(route, state) {
  const request = route.request();
  assert.equal(request.headers().authorization, undefined);
  assert.equal(request.headers().referer, undefined);
  const headers = {
    "Access-Control-Allow-Origin": origin, "Access-Control-Allow-Methods": "OPTIONS, PUT, GET",
    "Access-Control-Allow-Headers": "content-type,x-ms-blob-type",
  };
  if (request.method() === "OPTIONS") return route.fulfill({ status: 204, headers });
  if (request.method() === "PUT") {
    assert.equal(request.headers()["x-ms-blob-type"], "BlockBlob");
    state.fileHashes.push(request.postDataBuffer()?.length ?? 0);
    if (state.onNextUpload) {
      const callback = state.onNextUpload;
      state.onNextUpload = null;
      await callback();
    }
    return route.fulfill({ status: 201, headers });
  }
  state.downloads++;
  const body = state.resultFiles.get(new URL(request.url()).pathname.slice(1)) ?? "result";
  return route.fulfill({ status: 200, headers: { ...headers, "Content-Disposition": 'attachment; filename="output.bin"' }, body });
}

export async function mockedDesktop(browser, files, role, startPath, legacy = false, release) {
  const context = await browser.newContext({
    viewport: { width: 1400, height: 900 }, serviceWorkers: "block", reducedMotion: "reduce",
    colorScheme: "light", locale: "en-US",
  });
  const state = createState();
  state.legacy = legacy;
  state.deviceOS = release?.mobile ? "android" : "windows";
  state.expired = release?.expired;
  if (startPath === "/auth/register") {
    const claims = { sub: "new-user", unique_name: "Casey", email: "casey@example.test", role: "Requestor" };
    state.token = testToken + "." + Buffer.from(JSON.stringify(claims)).toString("base64url") + ".fixture";
  }
  if (role !== "WebBrowser")
    await context.addInitScript(installBridge, { role, token: state.token, legacy, release, retryAuth: startPath === "/" && !legacy });
  await context.routeWebSocket(/.*/, ws => {
    const socket = new URL(ws.url());
    if (socket.origin !== hubOrigin || socket.pathname !== "/taskhub") {
      state.unexpected.push("Unexpected socket");
      return ws.close();
    }
    ws.onMessage(message => {
      const frame = JSON.parse(String(message).split("\x1e")[0]);
      if (frame.protocol === "json") {
        ws.send("{}\x1e");
        state.connected = true;
        state.emit = (target, payload) =>
          ws.send(JSON.stringify({ type: 1, target, arguments: [payload] }) + "\x1e");
      } else if (frame.target) {
        state.invocations.push([frame.target, ...frame.arguments]);
        if (frame.invocationId)
          ws.send(JSON.stringify({ type: 3, invocationId: frame.invocationId, result: null }) + "\x1e");
      }
    });
  });
  await context.route("**/*", async route => {
    const url = new URL(route.request().url());
    try {
      if (url.origin === blobOrigin) return await serveStorage(route, state);
      if (url.origin === apiOrigin && (url.pathname.startsWith("/api/") || url.pathname.startsWith("/taskhub/"))) {
        if (apiOrigin === origin) return await serveApi(route, url, state);
        const request = route.request();
        const headers = {
          "Access-Control-Allow-Origin": origin, "Access-Control-Allow-Credentials": "true",
          "Access-Control-Allow-Methods": "OPTIONS, GET, POST, PUT, DELETE, PATCH",
          "Access-Control-Allow-Headers": request.headers()["access-control-request-headers"] ?? "authorization,content-type",
        };
        if (request.method() === "OPTIONS") return await route.fulfill({ status: 204, headers });
        return await serveApi({
          request: () => request, abort: reason => route.abort(reason),
          fulfill: options => route.fulfill({ ...options, headers: { ...headers, ...options.headers } }),
        }, url, state);
      }
      if (url.origin !== origin) {
        state.unexpected.push(`${url.origin}${url.pathname}`);
        return await route.abort();
      }
      const asset = /^\/assets\/[\w.-]+$/.test(url.pathname);
      const studio = /^\/studio\/[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}(?:\/conversations\/[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12})?$/i.test(url.pathname);
      if (!asset && !studio && !["/", "/requests", "/studio", "/tasks", "/api-access", "/settings", "/finance", "/reset-password",
        "/auth/login", "/auth/register", "/auth/forgot-password", "/auth/reset-password"].includes(url.pathname))
        return route.fulfill({ status: 204 });
      const name = asset ? url.pathname.slice(1) : "index.html";
      return await route.fulfill({ contentType: media[path.extname(name)], body: await files(name) });
    } catch (reason) {
      state.unexpected.push(reason.message);
      await route.abort().catch(() => undefined);
    }
  });
  const page = await context.newPage();
  page.setDefaultTimeout(Number(process.env.IG_BROWSER_TIMEOUT_MS) || 7500);
  page.on("pageerror", error => state.browserErrors.push(error.message));
  page.on("console", event => {
    if (/offline-only|offline-test-token|hidden access token|offline-synthetic-copy-only/.test(event.text())) state.browserErrors.push("Sensitive console message");
  });
  await page.goto(origin + startPath);
  return { context, page, state };
}

export async function launch(backendOrigin = origin) {
  const files = await assets(backendOrigin);
  const channel = process.env.IG_BROWSER_CHANNEL ||
    (process.platform === "win32" && !existsSync(chromium.executablePath()) ? "msedge" : undefined);
  const browser = await chromium.launch({
    channel, headless: true,
    args: ["--disable-background-networking", "--disable-component-update", "--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE 127.0.0.1"],
  });
  return { browser, files };
}
