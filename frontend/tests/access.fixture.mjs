import assert from "node:assert/strict";

export function accessData() {
  return { keys: [], templates: [], activity: [], bodies: [], quotes: [], definitions: new Map() };
}

export function accessResponse(state, url, req, defaultModel, revision) {
  const { pathname: path } = url;
  const method = req.method();
  const body = method !== "GET" && req.postData() ? req.postDataJSON() : undefined;
  const now = new Date().toISOString();
  if (path === "/api/models/inspect") {
    if (state.graphOnly) return { status: 422, json: { error: "This model includes an ONNX graph. Import the graph to use its tensor inputs." } };
    if (state.rejectModel) return { status: 422, json: { error: "This repository contains weights without a model description. Choose a model with a configuration or an ONNX graph." } };
    const native = body.model === defaultModel;
    if (body.model === "Qwen/Qwen4-35B-A3B") return { json: {
      source: "pipeline", model: body.model, revision, pipeline: "image-text-to-text", architecture: "qwen4_moe",
      inputs: [{ name: "image", kind: "image", format: "png,jpg", optional: true },
        { name: "prompt", kind: "text", optional: true }],
      outputs: [{ name: "text", kind: "text" }], distributed: false, modelBytes: 113670775217,
    } };
    if (body.model === "example/layoutlm") return { json: {
      source: "pipeline", model: body.model, revision, pipeline: "document-question-answering", architecture: "layoutlm",
      inputs: [{ name: "image", kind: "image", format: "png,jpg", optional: true },
        { name: "question", kind: "text" }, { name: "word_boxes", kind: "json", maxBytes: 65536 }],
      outputs: [{ name: "result", kind: "json" }], distributed: false,
    } };
    if (body.model === "facebook/bart-large-mnli") return { json: {
      source: "pipeline", model: body.model, revision, pipeline: "zero-shot-classification",
      inputs: [{ name: "text", kind: "text" }, { name: "labels", kind: "json", maxBytes: 4096 }],
      outputs: [{ name: "result", kind: "json" }], distributed: false, modelBytes: 1632149330,
    } };
    if (body.pipeline === "sentence-similarity") return { json: {
      source: "pipeline", model: body.model, revision, pipeline: body.pipeline,
      inputs: [{ name: "text", kind: "text" }, { name: "other", kind: "text" }],
      outputs: [{ name: "result", kind: "json" }], distributed: false, modelBytes: 90123456,
    } };
    const image = body.model.includes("SmolVLM");
    const voice = body.model.includes("vits");
    const inputs = image ? [{ name: "image", kind: "image", format: "png,jpg", maxBytes: 16777216 },
      { name: "prompt", kind: "text", optional: true }] : [{ name: voice ? "text" : "prompt", kind: "text", maxBytes: 65536 }];
    const outputs = voice ? [{ name: "audio", kind: "audio", format: "wav" }] : [{ name: "text", kind: "text" }];
    return { json: { source: native ? "language" : "pipeline", model: body.model, revision, inputs, outputs, distributed: native || voice,
      pipeline: image ? "image-text-to-text" : voice ? "text-to-audio" : "text-generation", modelBytes: 125829120 } };
  }
  if (path === "/api/model-runs/quote" || path === "/api/mixed/model-runs/quote" || path === "/api/personal/model-runs/quote") {
    const personal = path === "/api/personal/model-runs/quote";
    assert.equal(method, "POST");
    assert.ok(body.taskId);
    state.quotes.push(body);
    return { json: { quoteId: personal ? "personal-quote" : "test-quote", expiresAtUtc: new Date(Date.now() + 600000).toISOString(),
      maximumUsd: personal ? state.personalMaximum ?? "0" : "0.00072",
      profile: "cpu", transfersBilled: false, units: 1, outputUnits: 0, unit: "item" } };
  }
  if (path === "/api/api-activity") return { json: { items: state.activity.filter(run =>
    ["keyId", "templateId"].every(key => !url.searchParams.get(key) || url.searchParams.get(key) === run[key])) } };
  if (path.startsWith("/api/keys")) {
    if (method === "GET") return { json: { items: state.keys } };
    const [, , , id, action] = path.split("/");
    const previous = state.keys.find(item => item.id === id);
    if (action === "revoke") {
      previous.isActive = false;
      const replacement = url.searchParams.get("replacement");
      let templates = 0;
      for (const template of state.templates.filter(item => item.keyId === id)) {
        templates++;
        template.keyId = replacement;
        template.revision++;
        if (!replacement && template.state === "Published") template.state = "Paused";
      }
      return { json: { templates } };
    }
    const key = { ...(previous || body), id: crypto.randomUUID(), prefix: "ig_" + crypto.randomUUID().slice(0, 9),
      isActive: true, createdAtUtc: now, usedUsd: "0", rotatedFromId: previous?.id, templates: 0 };
    state.keys.unshift(key);
    return { status: 201, json: { id: key.id, prefix: key.prefix, secret: "offline-synthetic-copy-only" } };
  }
  if (path.startsWith("/api/request-templates")) {
    const [, , , id, action] = path.split("/");
    if (method === "GET" && !id) return { json: { items: state.templates.filter(t => t.state !== "Archived") } };
    let template = state.templates.find(t => t.id === id);
    if (method === "GET") {
      const version = +(url.searchParams.get("version") || template.latestVersion);
      return { json: { template, version, definition: state.definitions.get(template.id)[version - 1] } };
    }
    if (!template) {
      template = { id: crypto.randomUUID(), revision: 0, state: "Draft", latestVersion: 0, updatedAtUtc: now,
        name: body.name, keyId: body.keyId, runs: 0 };
      state.templates.unshift(template);
      state.definitions.set(template.id, []);
    }
    assert.equal(body.revision, template.revision);
    template.revision++;
    if (action === "publish") {
      assert.ok(state.keys.some(k => k.id === body.keyId && k.isActive));
      template.state = "Published";
      template.publishedVersion = body.version;
      template.keyId = body.keyId;
    } else if (action === "archive" || action === "pause") template.state = action === "pause" ? "Paused" : "Archived";
    else {
      state.definitions.get(template.id).push(body.definition);
      template.name = body.name;
      template.latestVersion++;
    }
    for (const key of state.keys) key.templates = state.templates.filter(item => item.keyId === key.id).length;
    return { json: { id: template.id, version: template.latestVersion, revision: template.revision, state: template.state } };
  }
}
