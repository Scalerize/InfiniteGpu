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

async function assets() {
  const alternate = process.env.IG_PREVIEW_DIR;
  if (alternate) return async name => readFile(path.resolve(alternate, name));
  const result = await build({
    mode: "test",
    envDir: false,
    logLevel: "error",
    define: {
      "import.meta.env.VITE_BACKEND_URL": JSON.stringify(origin),
      "import.meta.env.VITE_STRIPE_PUBLISHABLE_KEY": JSON.stringify("pk_test_ui_offline"),
    },
    build: { write: false },
  });
  const emitted = new Map((Array.isArray(result) ? result[0] : result).output
    .map(item => [item.fileName, item.type === "chunk" ? item.code : item.source]));
  return name => emitted.get(name);
}

function installBridge({ role, token, retryAuth, legacy, release }) {
  if (window !== window.top) return;
  const user = legacy ? { id: "legacy", role, email: "legacy@example.test" } :
    { id: `user-${role}`, role, userName: "Casey", firstName: "Casey", lastName: "Martin" };
  if (role && (!release?.expired || !sessionStorage.getItem("legacy-session-initialized"))) {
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
    transferCalls: [], nativeFileSave: false,
    status: { signedIn: false, enabled: false, connected: false, direct: false, completedLastHour: 0 },
  };
  const handlers = new Map();
  let updateSequence = release?.updateStatus?.sequence ?? 0;
  bridge.fire = (name, value) => {
    if (name === "updates:progress" && Number.isSafeInteger(value?.sequence))
      updateSequence = Math.max(value.sequence, updateSequence);
    handlers.get(name)?.forEach(f => f(value));
  };
  window.DesktopBridge = {
    invoke: async (method, payload) => {
      if (method === "device:getIdentifier") return { identifier: "local-desktop" };
      if (method === "app:getVersion" && release?.missingVersion) throw new Error("Missing version response");
      if (method === "app:getVersion") return {
        version: release?.version ?? "999.0.0.0", nativeUpdates: release?.native, nativeFileSave: bridge.nativeFileSave,
        backgroundUpdates: release?.background,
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
        if (method === "updates:open") return {
          version: release.targetVersion, sequence: ++updateSequence,
          ...(bridge.openUpdate ?? { phase: "ready", error: "busy" }),
        };
        throw new Error("Unrecognized offline method.");
      }
      if (method === "auth:setToken") {
        const signedIn = payload.token === token;
        if (!signedIn && payload.token !== null) throw new Error("Unrecognized credential.");
        bridge.authenticated.push(signedIn);
        if (retryAuth && bridge.authenticated.length === 1) throw new Error("Bridge starting");
        Object.assign(bridge.status, { signedIn, enabled: false, connected: false, direct: false });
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
          storageFreeGb: 20, storageTotalGb: 256, cpuTops: 99999, gpuTops: 99999 };
      }
      if (method === "provider:getSharing") return legacy ? {} : { ...bridge.status };
      if (method === "provider:setSharing") {
        bridge.changes.push(payload);
        if (!bridge.status.signedIn || bridge.consent === "fail") throw new Error("No native consent");
        if (!payload.enabled || bridge.consent !== "cancel") {
          bridge.status.enabled = bridge.status.connected = payload.enabled;
          bridge.status.direct = payload.enabled && bridge.consent === "allow-direct";
        }
        return { ...bridge.status };
      }
      return {};
    },
    emit() {},
    on(name, callback) {
      if (!handlers.has(name)) handlers.set(name, new Set());
      handlers.get(name).add(callback);
    },
    off(name, callback) { handlers.get(name)?.delete(callback); },
  };
  window.chrome ??= {};
  const view = new EventTarget();
  view.postMessageWithAdditionalObjects = (message, files) => {
    const training = files[0].name === "train.onnx";
    const payload = {
      inputs: training ? [{ name: "x" }, { name: "labels" }] : [{ name: "x" }],
      outputs: [{ name: training ? "loss" : "prediction" }],
    };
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

function createState() {
  const live = task("Story generator", "Inference", "InProgress");
  const adapter = task("Robotics adapter", "Train", "Completed");
  const training = task("Image classifier", "Train", "Completed", 3);
  training.modelUrl = address({ taskId: training.id, subtaskId: crypto.randomUUID(), fileType: 0, inputName: "model", fileExtension: "onnx" });
  const tasks = [live, adapter, training];
  const rows = new Map([[live.id, languageRows(live)], [adapter.id, languageRows(adapter)], [training.id, trainingRows(training)]]);
  const provider = {
    ...rows.get(live.id)[0], progress: 11,
    resourceRequirements: { requiresGpu: true, ramBytes: 128 * 1048576 },
    parametersJson: "private parameters never shown",
  };
  return {
    live, adapter, training, tasks, rows, provider, connected: false,
    allRequests: [], plans: [], creates: [], uploads: [], downloads: 0, nextUpload: 0, resultFiles: new Map(),
    fileHashes: [], failNextPreview: false, failNextCreate: false, dropResponse: false, queued: false,
    unexpected: [], browserErrors: [], invocations: [],
  };
}

async function serveApi(route, url, state) {
  const request = route.request();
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
  assert.equal(request.headers().authorization, "Bearer " + testToken);
  const post = () => {
    assert.equal(request.method(), "POST");
    return request.postDataJSON();
  };
  const path = url.pathname;
  state.allRequests.push(path);
  if (state.expired && path === "/api/tasks/my-tasks")
    return route.fulfill({ status: 401, json: { error: "Please sign in again." } });
  const skip = Number(url.searchParams.get("skip"));
  const take = Number(url.searchParams.get("take"));
  if (path === "/api/finance/summary") {
    assert.equal(request.method(), "GET");
    if (state.failSummary) return route.fulfill({ status: 503, json: { error: "Offline" } });
    const now = Date.now();
    return route.fulfill({ json: {
      balance: 137.25, withdrawableBalance: 61.25, minimumSettlementUsd: 30,
      creditsLast24Hours: 9.5, debitsLast24Hours: 2, nextPayout: null,
      userInfo: { country: null, hasConnectedAccount: false },
      ledgerEntries: [
        { entryId: crypto.randomUUID(), source: "escrow", kind: "Credit", amount: 9.5,
          title: "Compute earnings", detail: "Task 7e42e472e09840609e1f6cfca02f563d", occurredAtUtc: new Date(now - 3_600_000).toISOString() },
        { entryId: crypto.randomUUID(), source: "escrow", kind: "Debit", amount: 2,
          title: "Inference", detail: "Task 9d3489fc4b0d48da96ac6617cbf3ab49", occurredAtUtc: new Date(now - 8_640_000).toISOString() },
      ],
    } });
  }
  if (path === "/api/finance/connect") {
    assert.equal(request.method(), "POST");
    if (state.failConnect) return route.fulfill({ status: 503, json: { error: "Offline" } });
    return route.fulfill({ json: { ready: true } });
  }
  if (path === "/api/auth/api-key") {
    assert.equal(request.method(), "GET");
    return route.fulfill({ json: { apiKey: "offline-synthetic-copy-only" } });
  }
  if (path === "/taskhub/negotiate") {
    return route.fulfill({ json: {
      connectionId: crypto.randomUUID(), connectionToken: crypto.randomUUID(), negotiateVersion: 1,
      availableTransports: [{ transport: "WebSockets", transferFormats: ["Text", "Binary"] }],
    } });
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
  if (path === "/api/tasks/language/plan") {
    const body = post();
    state.plans.push(body);
    if (state.failNextPreview) {
      state.failNextPreview = false;
      return route.fulfill({ status: 422, json: { error: "Choose a public model with a valid revision." } });
    }
    const count = body.workerCount || 2;
    return route.fulfill({ json: {
      model, revision, queued: state.queued, workersOnline: 3, contextTokens: 256, totalModelBytes: 300 * 1024 ** 2,
      sequencesPerStep: body.sequencesPerStep ?? 1, concurrentSequences: Math.min(body.sequencesPerStep ?? 1, 2),
      chunkTokens: 64, stages: Array.from({ length: count }, (_, i) => stage(i, count, body.type === 0 ? 4 : 0)),
    } });
  }
  if (path === "/api/tasks/create" || path === "/api/tasks/language") {
    const body = post();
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
  if (path === "/api/subtasks/device") {
    assert.equal(url.searchParams.get("identifier"), "local-desktop");
    return route.fulfill({ json: [state.provider] });
  }
  const taskId = path.split("/")[3];
  const match = state.tasks.find(item => item.id === taskId);
  if (match) {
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
        timeline: [{ id: crypto.randomUUID(), createdAtUtc: now, eventType: "accepted", message: "Worker accepted this stage.",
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
  state.expired = release?.expired;
  if (role !== "WebBrowser")
    await context.addInitScript(installBridge, { role, token: testToken, legacy, release, retryAuth: startPath === "/" && !legacy });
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
      if (!asset && !["/", "/requests", "/tasks", "/finance", "/reset-password",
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
  page.setDefaultTimeout(7500);
  page.on("pageerror", error => state.browserErrors.push(error.message));
  page.on("console", event => {
    if (/offline-only|offline-test-token|hidden access token/.test(event.text())) state.browserErrors.push("Sensitive console message");
  });
  await page.goto(origin + startPath);
  return { context, page, state };
}

export async function launch() {
  const files = await assets();
  const channel = process.env.IG_BROWSER_CHANNEL ||
    (process.platform === "win32" && !existsSync(chromium.executablePath()) ? "msedge" : undefined);
  const browser = await chromium.launch({
    channel, headless: true,
    args: ["--disable-background-networking", "--disable-component-update", "--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE 127.0.0.1"],
  });
  return { browser, files };
}
