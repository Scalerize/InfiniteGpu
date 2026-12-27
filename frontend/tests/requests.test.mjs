import { platformOf } from "../src/shared/host.ts";
import test from "node:test";
import { isKernelProfile } from "../src/shared/kernelProfile.ts";
import { selectOperation, readAlternatives, chooseVariant, chooseComponents, initialComponent, chooseAdapter, choosePipelineAdapter,
  chooseLibraryComponent, chooseProgram, chooseGeneration, chooseImport, chooseCapture, editCapture } from "../src/features/requestor/modelSelection.ts";
import { mediaError, mediaInputs } from "../src/features/requestor/mediaProcessor.ts";
import { textOptions, textInputs } from "../src/features/requestor/textProcessor.ts";
import { textResult } from "../src/features/requestor/textResults.ts";
import { generateNoise } from "../src/features/requestor/generateNoise.ts";
import { generationOptions } from "../src/features/requestor/generation.ts";
import { generationInputs } from "../src/features/requestor/generationInputs.ts";
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { changeModelSource, initialDraft, inferTensors, languageRequest, newTensor, renameTensor, trainingPartition } from "../src/features/requestor/requestDraft.ts";
import { compatible as studioCompatible, formats as studioFormats, validateFile as validateStudioFile } from "../src/features/studio/files.ts";
import { frozenSourceError, reviewedWeights, matchesWeights } from "../src/features/requestor/trainingWeights.ts";
import { moduleCheckpoint } from "../src/features/requestor/hubSelector.ts";
import { argumentExamples } from "../src/features/requestor/callExamples.ts";
import { callError, trainingGoal } from "../src/features/requestor/modelCall.ts";
import { readDiagnostic, readLibraryChoices } from "../src/features/requestor/captureDiagnostic.ts";
import { adapterDraft, encodeLayout, inspectedAdapter, pipelineAdapter } from "../src/features/requestor/adapterLayout.ts";
import { inspectedGuidance, pipelinePartition, validateGuidance } from "../src/features/requestor/pipelinePartition.ts";

test("a single suggested library class requires an explicit choice", () => {
  const match = { task: "image-classification", className: "ExampleForImageClassification" };
  assert.deepEqual(readLibraryChoices([match]), [match]);
  for (const invalid of [[], [null], [match, match], [{ ...match, path: "download" }], [{ ...match, className: "x.y" }],
    [{ ...match, task: "../other" }], Array.from({ length: 33 }, (_, i) => ({ ...match, className: "M" + i }))])
    assert.equal(readLibraryChoices(invalid), undefined);
});

test("changing model source drops the previous graph, private inputs and prepared training only", () => {
  const draft = initialDraft();
  draft.target = "personal";
  draft.name = "same task";
  draft.language.model = "lab/v";
  draft.inference = { ...draft.inference, ceiling: "2", maxItems: "3", keyId: "4", guidance: 2,
    call: "old call", library: { task: "auto", className: "OldModel" }, componentPins: { a: "old" },
    processor: { text: "private" }, media: { file: "private.wav" }, signature: {}, savedDefinition: {},
    programFile: "previous.gguf", graphFile: "old.onnx", storedModel: "blob:old", values: { x: { text: "private" } } };
  draft.onnx = { ...draft.onnx, model: "old.onnx", kernelProfile: { version: 1, operators: 1, types: 2 },
    optimizer: "step", checkpoint: "checkpoint", sampleCount: "42", inputs: [newTensor("private")],
    trainingSource: { hub: true, kind: "loss", prepared: { sourceSha256: "old" } } };
  const clean = changeModelSource(draft, "onnx");
  assert.equal(clean.target, draft.target);
  assert.equal(clean.name, draft.name);
  assert.equal(clean.onnx.model, null);
  assert.equal(clean.onnx.optimizer, null);
  assert.equal(clean.onnx.checkpoint, null);
  assert.equal(clean.onnx.trainingSource, undefined);
  assert.equal(clean.onnx.kernelProfile, undefined);
  assert.equal(clean.onnx.sampleCount, "");
  assert.equal(clean.onnx.inputs.length, 0);
  assert.deepEqual(clean.inference, { pipeline: "", capture: false, values: {}, maxItems: "3", ceiling: "2", keyId: "4" });
  assert.equal(JSON.stringify(clean).includes("private"), false);
  assert.equal(draft.inference.processor.text, "private");
  const options = { repository: "lab/v", revision: "a".repeat(40), graphs: ["model.onnx"],
    variants: ["lab/v/blue"], baseModels: [], canCapture: true };
  for (const alternate of [chooseImport(draft, options, "model.onnx"), chooseVariant(draft, options, "lab/v/blue")]) {
    assert.equal(alternate.inference.guidance, undefined);
    assert.equal(alternate.inference.call, undefined);
    assert.equal(alternate.onnx.kernelProfile, undefined);
    assert.equal(alternate.onnx.trainingSource?.prepared, undefined);
  }
  assert.equal(chooseImport(draft, options, "other.onnx"), draft);
  const stale = { ...draft, language: { ...draft.language, revision: "b".repeat(40) } };
  assert.equal(chooseImport(stale, options, "model.onnx"), stale);
  assert.equal(chooseVariant(stale, options, "lab/v/blue"), stale);
});

test("model choices preserve compatible values and forget stale inputs", () => {
  const draft = initialDraft();
  const pin = "a".repeat(40);
  const output = [{ name: "video", kind: "binary" }];
  const prompt = { name: "prompt", kind: "text" };
  const inputs = [prompt, { name: "image", kind: "image" }];
  draft.inference.signature = { model: "lab/v", revision: pin, source: "pipeline", inputs, outputs: output,
    pipeline: "image-to-video", operations: [{ source: "pipeline", pipeline: "text-to-video", inputs: [prompt],
      outputs: output, runtime: "dotnet-pipelines-v2", distributed: true }] };
  draft.inference.values = { prompt: { text: "River" }, image: { text: "previous" } };
  const next = selectOperation(draft, "text-to-video");
  assert.equal(next.language.revision, pin);
  assert.equal(next.inference.values.prompt.text, "River");
  assert.equal(Object.hasOwn(next.inference.values, "image"), false);
  assert.equal(draft.inference.signature.pipeline, "image-to-video");
  assert.equal(selectOperation(draft, "unknown"), draft);
  const options = { repository: "lab/v", revision: pin, variants: ["lab/v/encoder"], graphs: ["model.onnx"],
    baseModels: ["lab/base"], canCapture: false };
  assert.deepEqual(readAlternatives(options, "lab/v", ""), options);
  for (const invalid of [{ repository: "wrong/v" }, { variants: ["lab/v/../other"] },
    { baseModels: ["other/path/module.py"] }, { graphs: ["https://unrelated/graph.onnx"] }])
    assert.equal(readAlternatives({ ...options, ...invalid }, "lab/v", pin), undefined);
  assert.equal(readAlternatives(options, "lab/v", "b".repeat(40)), undefined);
  draft.language.model = "lab/v";
  assert.equal(chooseVariant(draft, options, "lab/v/encoder").language.revision, pin);
  const state = { ...options, programFiles: ["updated/model.safetensors.index.json"],
    libraryComponents: [{ name: "encoder", library: "transformers", className: "NewEncoder" }] };
  draft.language.model = "lab/v";
  draft.language.revision = pin;
  assert.equal(chooseProgram(draft, state, "secret.bin"), draft);
  assert.equal(chooseProgram(draft, state, state.programFiles[0]).inference.programFile, state.programFiles[0]);
  const file = "some.version.safetensors";
  const variant = chooseVariant(draft, { ...options, variants: ["lab/v/blue/" + file] }, "lab/v/blue/" + file);
  const pinned = chooseProgram(variant, { ...state, programFiles: [file] }, file);
  assert.equal(pinned.language.model, "lab/v/blue");
  assert.equal(pinned.language.revision, pin);
  assert.equal(pinned.inference.programFile, file);
  assert.equal(chooseLibraryComponent(draft, state, "encoder").language.model, "lab/v/encoder");
  assert.equal(chooseLibraryComponent(draft, state, "other"), draft);
  assert.equal(readAlternatives({ ...state, libraryComponents: [{ name: "../../x", className: "Net", library: "diffusers" }] },
    "lab/v", pin), undefined);
  assert.equal(readAlternatives({ ...state, programFiles: ["module.py"] }, "lab/v", pin), undefined);
  for (const file of ["network.pt", "vision.pth", "model.ckpt", "pytorch_model.bin.index.json",
    "weights/encoder.msgpack", "weights/keras.h5", "x.bin", "my/state.gguf", "model-00001-of-00002.GGUF"]) {
    const source = { ...state, programFiles: [file] };
    assert.equal(chooseProgram(draft, source, file).inference.programFile, file);
  }
  for (const file of ["file.bin.exe", "state.safetensors.py", "../other/ph.bin", "https://another/site.h5", "x.gguf.index.json"])
    assert.equal(readAlternatives({ ...state, programFiles: [file] }, "lab/v", pin), undefined);
});
import { prepareModel, singlePcCapacity, templateDraft, validateModelStep } from "../src/features/requestor/modelRequest.ts";
import { exampleInputs } from "../src/features/access/inputExamples.ts";
import { inferenceFormats, inputFormats, validateDraft, validateStep } from "../src/features/requestor/requestValidation.ts";
import { buildOnnxRequest } from "../src/features/requestor/onnxSubmission.ts";
import { firstTrainingArray, readSampleCount, trainingBudget, trainingSize } from "../src/features/requestor/trainingQuote.ts";
import { trainingArray } from "./training.fixture.mjs";
import { readArtifact, storageUrl, artifactName, languageModel } from "../src/features/requestor/artifacts.ts";
import { displayMessage } from "../src/shared/utils/displayMessage.ts";
import { readSubtask, readTask } from "../src/features/requestor/taskStatus.ts";
import { decoderPart, decoderDetail, graphLayout, routeEdges } from "../src/features/requestor/subtaskGraph.ts";
import { adapterSource, languageReport, visibleOutputs, workLabel } from "../src/features/requestor/workResults.ts";
import { recordProgress } from "../src/features/requestor/taskActivity.ts";
import { inspectDataset } from "../src/features/requestor/datasetDigest.ts";
import { flattenPages } from "../src/shared/utils/flattenPages.ts";
import { DesktopBridge, DesktopUpdateRequired, normalizeHardwareMetrics, normalizeSharingStatus } from "../src/shared/services/DesktopBridge.ts";
import { validJsonTensor } from "../src/features/requestor/jsonTensor.ts";

test("startup version check guards model commands and file transfers even before the shell replies", async t => {
  const saved = Object.getOwnPropertyDescriptor(globalThis, "window");
  t.after(() => {
    if (saved) Object.defineProperty(globalThis, "window", saved);
    else delete globalThis.window;
  });
  const calls = [];
  const file = new File(["sample"], "never-upload.onnx");
  const task = { taskId: "local" };
  const host = response => ({
    async invoke(method) {
      calls.push(method);
      if (method === "app:getVersion") return response;
      throw new Error("Unexpected native command");
    },
  });
  const first = Promise.withResolvers();
  globalThis.window = {
    DesktopBridge: host(first.promise),
    chrome: { webview: { postMessageWithAdditionalObjects() { calls.push("sent"); } } },
  };
  const probe = DesktopBridge.invoke("app:getVersion");
  const capture = DesktopBridge.invoke("runtime:importOnnx", { capture: true });
  const transfer = DesktopBridge.importMediaGraph(file, task, new AbortController().signal);
  assert.deepEqual(calls, ["app:getVersion"]);
  first.resolve({ version: "1.2.11.0" });
  await Promise.all([
    probe, assert.rejects(capture, DesktopUpdateRequired), assert.rejects(transfer, DesktopUpdateRequired),
  ]);
  assert.deepEqual(calls, ["app:getVersion"]);

  const second = Promise.withResolvers();
  globalThis.window.DesktopBridge = host(second.promise);
  const operations = [
    ["importOnnx", signal => DesktopBridge.invoke("runtime:importOnnx", { ...task, capture: true }, signal)],
    ["prepareHubTraining", signal => DesktopBridge.invoke("runtime:prepareHubTraining", task, signal)],
    ["prepareModuleTraining", signal => DesktopBridge.invoke("runtime:prepareModuleTraining", task, signal)],
    ["decodeText", signal => DesktopBridge.invoke("runtime:decodeText", task, signal)],
    ...["export", "run"].map(mode => ["localModule " + mode,
      signal => DesktopBridge.invoke("runtime:localModule", { ...task, mode }, signal)]),
    ["importMediaGraph", signal => DesktopBridge.importMediaGraph(file, task, signal)],
    ["prepareTraining", signal => DesktopBridge.prepareTraining(file, task, signal)],
    ["listParameters", signal => DesktopBridge.parseOnnxModel(file, signal, true)],
  ];
  const canceled = operations.map(([name, start]) => {
    const controller = new AbortController();
    const pending = start(controller.signal);
    controller.abort();
    return assert.rejects(pending, { name: "AbortError" }, name);
  });
  assert.deepEqual(calls, ["app:getVersion", "app:getVersion"]);
  second.resolve({ version: "1.2.12.0" });
  await Promise.all(canceled);
  assert.deepEqual(calls, ["app:getVersion", "app:getVersion"]);
});

test("known older desktops reject capture before sending commands or files and keep historical imports and updates", async t => {
  const saved = Object.getOwnPropertyDescriptor(globalThis, "window");
  t.after(() => {
    if (saved) Object.defineProperty(globalThis, "window", saved);
    else delete globalThis.window;
  });
  const calls = [];
  const transfers = [];
  let version = "1.2.11.0";
  const bridge = {
    async invoke(method) {
      if (method === "app:getVersion") return { version };
      calls.push(method);
      return "sent";
    },
  };
  const signature = { inputs: [], outputs: [] };
  let receive;
  const webview = {
    addEventListener(_name, listener) { receive = listener; },
    removeEventListener() { receive = undefined; },
    postMessageWithAdditionalObjects(message, files) {
      transfers.push([message.name, files[0]]);
      receive({ data: { type: "methodResponse", requestId: message.requestId, status: "success", payload: signature } });
    },
  };
  globalThis.window = { DesktopBridge: bridge, chrome: { webview }, setTimeout, clearTimeout };
  const model = new File(["sample"], "model.onnx");
  const signal = new AbortController().signal;
  const request = { taskId: "local" };
  await DesktopBridge.invoke("app:getVersion");
  for (const method of ["runtime:localModule", "runtime:prepareHubTraining", "runtime:prepareModuleTraining", "runtime:decodeText"])
    await assert.rejects(DesktopBridge.invoke(method, request), DesktopUpdateRequired);
  await assert.rejects(DesktopBridge.invoke("runtime:importOnnx", { ...request, capture: true }), DesktopUpdateRequired);
  await assert.rejects(DesktopBridge.prepareTraining(model, request, signal), DesktopUpdateRequired);
  await assert.rejects(DesktopBridge.importMediaGraph(model, request, signal), DesktopUpdateRequired);
  await assert.rejects(DesktopBridge.parseOnnxModel(model, signal, true), DesktopUpdateRequired);
  assert.deepEqual(calls, []);
  assert.deepEqual(transfers, []);
  await DesktopBridge.invoke("runtime:importOnnx", { ...request, capture: undefined, file: "model.onnx" });
  await DesktopBridge.invoke("updates:status");
  assert.deepEqual(calls, ["runtime:importOnnx", "updates:status"]);
  for (const training of [false, true])
    assert.equal(await DesktopBridge.parseOnnxModel(model, signal, false, training), signature);
  assert.deepEqual(transfers, [["runtime:parseOnnxModel", model], ["runtime:parseOnnxModel", model]]);

  for (version of [undefined, "unknown", "0.0.0", "1.2.12", "1.2.12.0", "1.2.100.0"]) {
    globalThis.window.DesktopBridge = { ...bridge };
    await DesktopBridge.invoke("app:getVersion");
    assert.equal(await DesktopBridge.invoke("runtime:importOnnx", { ...request, capture: true }), "sent");
    assert.equal(await DesktopBridge.importMediaGraph(model, request, signal), signature);
  }
  globalThis.window.DesktopBridge = bridge;
  await assert.rejects(DesktopBridge.invoke("runtime:localModule", request), DesktopUpdateRequired);
  await DesktopBridge.invoke("app:getVersion");
  assert.equal(await DesktopBridge.invoke("runtime:localModule", request), "sent");
});

test("custom library signatures preserve the selected output and scalar objectives", () => {
  const draft = initialDraft(undefined, "training");
  draft.language.model = "lab/motion/unet";
  draft.source = "onnx";
  draft.limits = { ...draft.limits, onnx: { ...draft.limits.onnx, maxExternalModelGiB: 8 } };
  const signature = { inputs: [{ name: "sample", dtype: "float32", shape: ["rows", 3, 8, 8] },
    { name: "timestep", dtype: "int64", shape: ["rows"] }],
    dimensions: { rows: { min: 1, max: 8 } }, outputs: ["prediction"], outputPaths: { prediction: "sample" } };
  const settings = { kind: "mse", hub: true, frozen: "explicit", output: "prediction", target: "reference",
    parameters: "conv_out.weight\nconv_out.bias", call: JSON.stringify(signature) };
  draft.onnx.trainingSource = settings;
  assert.equal(validateStep(draft, 1), undefined);
  assert.deepEqual(trainingGoal(settings), { kind: "mse", output: "prediction", target: "reference",
    parameters: ["conv_out.weight", "conv_out.bias"] });
  assert.match(callError(settings.call, { ...settings, target: "sample" }), /separate name/);
  assert.match(callError(settings.call, { ...settings, output: "other" }), /selected output/);
  settings.kind = "loss";
  settings.output = "cost";
  settings.call = JSON.stringify({ ...signature, outputs: ["prediction", "cost"] });
  assert.equal(validateStep(draft, 1), undefined);
  assert.deepEqual(trainingGoal(settings), { kind: "loss", output: "cost", parameters: ["conv_out.weight", "conv_out.bias"] });
  settings.call = "";
  assert.match(validateStep(draft, 1), /signature/);
  for (const alteration of [{ source: { path: "untrusted.py" } }, { training: {} }, { version: 3 },
    { inputs: [{ ...signature.inputs[0], file: "x.npy" }] }, { outputs: ["sample"] },
    { dimensions: { rows: { min: 1, max: 1 } } }, { dimensions: {} },
    { inputs: [{ name: "sample", shape: [1], dtype: "unknown" }] }])
    assert.ok(callError(JSON.stringify({ ...signature, ...alteration })));
});

test("nested calls consume each input once and enforce related axes", () => {
  const valid = argumentExamples["Nested inputs"];
  const issue = changes => callError(JSON.stringify({ ...valid, ...changes }));
  assert.equal(issue({}), undefined);
  assert.equal(issue({ positional: false, inputTree: { data: { dict: { x: "x", states: { list: ["history"] } } } } }), undefined);
  for (const tree of [[{ tuple: ["x", "x", "history"] }], [], ["x"], [{ code: ["x", "history"] }],
    [{ tuple: ["history", "x"], dict: {} }], { x: "x", history: "history" }]) assert.match(issue({ inputTree: tree }), /input once/);
  const variants = [
    { extent: { base: "steps", scale: 2, offset: 2 } },
    { extent: { base: "steps", scale: 2, offset: 1 }, steps: { base: "batch", scale: 1, offset: 1 } },
    { extent: { base: "extent", scale: 1, offset: 0 } },
    { extent: { base: "steps", scale: 2 } }, {},
  ];
  for (const relations of variants) assert.match(issue({ relations }), /related dimension/);
  assert.match(issue({ dimensions: { ...valid.dimensions, extent: { min: 3, max: 65, example: 7 } } }), /related dimension/);
  assert.match(issue({ constants: { x: 1 } }), /separate name/);
  assert.match(issue({ outputPaths: { other: "scores.0" } }), /output names/);
});

test("decoder state example preserves cache pairs, length and return paths", () => {
  const valid = argumentExamples["Decoder with memory"];
  const issue = (changes, settings) => callError(JSON.stringify({ ...valid, ...changes }), settings);
  assert.equal(issue({}), undefined);
  assert.match(issue({}, { kind: "mse", frozen: "explicit" }), /during inference/);
  assert.match(issue({ outputPaths: { presentKey: "past_key_values.0.0", presentValue: "past_key_values.0.0" } }), /decoder layer/);
  assert.match(issue({ constants: { use_cache: false } }), /decoder layer/);
  assert.match(issue({ relations: undefined }), /decoder layer/);
  const config = {
    dimensions: { batch: { min: 1, max: 4 }, context: { min: 1, max: 16 } },
    inputTree: { ...valid.inputTree, past_key_values: { cache: { kind: "static", layers: [["key", "value"]] } } },
    relations: undefined,
  };
  const raised = capacity => valid.inputs.map(item => ({ ...item, shape: item.shape.map(s => s === "past" ? capacity : s) }));
  assert.equal(issue({ ...config, inputs: raised(16) }), undefined);
  assert.match(issue({ ...config, inputs: raised(15) }), /decoder layer/);
});

test("display only validated arguments from the installed library", () => {
  const valid = { version: 1, stage: "signature", required: ["index", "values"], optional: ["mask"] };
  assert.deepEqual(readDiagnostic(valid)?.required, valid.required);
  for (const change of [{ version: 2 }, { required: ["../data"] }, { optional: ["values"] }, { trace: "private" },
    { stage: "download" }, { optional: Array.from({ length: 31 }, (_, i) => "x" + i) }])
    assert.equal(readDiagnostic({ ...valid, ...change }), undefined);
  const choices = { stage: "objective", version: 1 };
  assert.deepEqual(readDiagnostic({ ...choices, invalidParameters: [1, 3] })?.invalidParameters, [1, 3]);
  for (const indices of [[2, 1], ["1"], [-1], [1, 1], [1023], []])
    assert.equal(readDiagnostic({ ...choices, invalidParameters: indices }), undefined);
});

test("bind a local training program to one checkpoint before submitting", () => {
  const draft = initialDraft(undefined, "training");
  draft.source = "onnx";
  draft.limits = { ...draft.limits, onnx: { ...draft.limits.onnx, maxExternalModelGiB: 8 } };
  const path = "lab/backbone/v2/blocks/model.safetensors.index.json";
  const revision = "f".repeat(40);
  const checkpoint = path + "@" + revision;
  const settings = { kind: "loss", module: true, checkpoint: path };
  draft.onnx.trainingSource = settings;
  assert.equal(frozenSourceError(settings, 8), undefined);
  assert.match(frozenSourceError(settings, 0), /not available/);
  assert.deepEqual(moduleCheckpoint(checkpoint), { model: "lab/backbone",
    file: "v2/blocks/model.safetensors.index.json", revision });
  assert.ok(moduleCheckpoint("lab/backbone/weights-00001-of-00011.gguf"));
  for (const bad of ["", "http://example.test/x", "lab/backbone", "lab/backbone/../file.bin", path + "@main",
    "a/b/model.py", "a/b/state-00002-of-00008.bin", "a/b/weights-00002-of-00011.gguf", checkpoint + "@extra"])
    assert.match(frozenSourceError({ ...settings, checkpoint: bad }, 8), /checkpoint/);
  const result = { objective: { parameters: ["projection.weight"] }, revision, frozenBytes: 123 };
  assert.throws(() => reviewedWeights(draft, { ...result, frozenBytes: undefined }), /frozen/);
  Object.assign(settings, reviewedWeights(draft, result), { prepared: result });
  assert.equal(settings.checkpoint, checkpoint);
  assert.equal(settings.frozen, "explicit");
  assert.equal(settings.split, "layers");
  assert.throws(() => reviewedWeights(draft, { ...result, revision: "a".repeat(40) }), /changed/);
  const digest = "d".repeat(64);
  const weights = { repository: "lab/backbone", captured: true, revision, graphBytes: 123,
    file: "v2/blocks/capture-" + digest + ".onnx", weightBytes: result.frozenBytes, digest };
  assert.ok(matchesWeights(draft, { programSha256: digest, weights }));
  assert.equal(matchesWeights(draft, { programSha256: digest, weights: { ...weights, repository: "lab/other" } }), false);
  assert.equal(matchesWeights(draft, { programSha256: digest, weights: { ...weights, revision: "e".repeat(40) } }), false);
});

test("verify the pinned base before uploading a staged training request", () => {
  const draft = initialDraft(undefined, "training");
  draft.source = "onnx";
  draft.limits = { ...draft.limits, onnx: { ...draft.limits.onnx, maxExternalModelGiB: 8 } };
  const baseModel = "lab/base@" + "c".repeat(40);
  const settings = { kind: "mse", hub: true, frozen: "adapter", baseModel: "lab/base" };
  draft.onnx.trainingSource = settings;
  const objective = { parameters: ["lora.A", "lora.B"] };
  const result = { objective, frozenBytes: 4 * 2 ** 30, baseModel };
  assert.equal(frozenSourceError(settings, 8), undefined);
  assert.match(frozenSourceError(settings, 0), /not available/);
  assert.match(frozenSourceError({ ...settings, baseModel: "http://localhost" }, 8), /base model/);
  assert.match(frozenSourceError({ ...settings, frozen: "explicit", parameters: "a\na" }, 8), /one per line/);
  assert.throws(() => reviewedWeights(draft, { ...result, frozenBytes: 9 * 2 ** 30 }), /frozen/);
  assert.throws(() => reviewedWeights(draft, { ...result, baseModel: "lab/other@" + "c".repeat(40) }), /base/);
  Object.assign(settings, reviewedWeights(draft, result), { prepared: result });
  assert.equal(settings.baseModel, baseModel);
  assert.equal(settings.split, "layers");
  const digest = "d".repeat(64);
  const weights = { repository: "lab/base", captured: true, revision: "c".repeat(40), graphBytes: 123,
    file: "capture-" + digest + ".onnx", weightBytes: result.frozenBytes, digest };
  const valid = { programSha256: digest, weights };
  assert.ok(matchesWeights(draft, valid));
  for (const tampered of [{ revision: "a".repeat(40) }, { repository: "lab/other" }, { captured: false },
    { file: "unbound.onnx" }, { weightBytes: result.frozenBytes - 1 }, { graphBytes: 0 }])
    assert.equal(matchesWeights(draft, { ...valid, weights: { ...weights, ...tampered } }), false);
  assert.equal(matchesWeights(draft, { programSha256: digest }), false);
});

test("one global optimizer step per epoch across unequal training microbatches", () => {
  const draft = initialDraft(undefined, "training");
  draft.source = "onnx";
  Object.assign(draft.onnx, { epochs: "4", learningRate: "0.01", microBatches: "3",
    trainingSource: { split: "inputs", frozen: "automatic", hub: true, kind: "crossEntropy" } });
  assert.equal(trainingPartition(draft.onnx).requestedStageCount, 1);
  assert.equal(trainingPartition(draft.onnx).microBatchCount, 3);
  assert.deepEqual(trainingSize(draft, 8), { maxTrainingSteps: 4, sampleCount: 8 });
  assert.throws(() => trainingSize(draft, 2), /microbatches/);
  draft.onnx.trainingSource.split = "tensor";
  draft.onnx.stageCount = "2";
  assert.equal(trainingPartition(draft.onnx).requestedStageCount, 2);
  assert.equal(trainingPartition(draft.onnx).microBatchCount, 3);
  assert.deepEqual(trainingSize(draft, 8), { maxTrainingSteps: 4, sampleCount: 8 });
});


const taskId = crypto.randomUUID();
const subtaskId = crypto.randomUUID();
const model = "HuggingFaceTB/SmolLM2-135M";
const revision = "a".repeat(40);

test("parallel guidance follows the inspected operation and never leaks across revisions", async () => {
  const draft = initialDraft();
  const base = { source: "pipeline", model: "lab/revision", revision, pipeline: "unseen", distributed: true,
    inputs: [], outputs: [], runtime: "dotnet-pipelines-v2" };
  const eligible = { ...base, pipeline: "alternate", supportsGuidancePair: true, operations: [base] };
  draft.inference.signature = eligible;
  assert.equal((await prepareModel(draft, taskId, assert.fail)).definition.partitioning, undefined);
  draft.inference.guidance = 2;
  draft.language.workerCount = "4";
  const { definition, request } = await prepareModel(draft, taskId, assert.fail);
  assert.deepEqual(definition.partitioning, { enabled: true, requestedStageCount: 4, targetStageMemoryBytes: 0,
    microBatchCount: 1, guidance: 2 });
  assert.equal(request.definition.partitioning, definition.partitioning);
  const edit = templateDraft({ definition, template: { name: "Reopen" } });
  assert.equal(inspectedGuidance(edit.inference, eligible), 2);
  assert.equal(inspectedGuidance(edit.inference, { ...eligible, revision: "b".repeat(40) }), undefined);
  assert.deepEqual(pipelinePartition(edit, eligible), definition.partitioning);
  const changed = selectOperation(draft, base.pipeline);
  assert.equal(changed.inference.signature.supportsGuidancePair, undefined);
  assert.equal(changed.inference.guidance, undefined);
  assert.equal((await prepareModel(changed, taskId, assert.fail)).definition.partitioning, undefined);
  for (const other of [base, { ...eligible, distributed: false }, { ...eligible, source: "language" }])
    assert.equal(pipelinePartition(draft, other), undefined);
});

test("guidance quotes require an explicit plan or an allowed fallback", () => {
  const pair = { pairedStages: 1, payloadBytes: 40, duplicatedWeightBytes: 200 };
  const fallback = { ...pair, pairedStages: 0, diagnostic: "guidance_unavailable" };
  validateGuidance(1, fallback);
  validateGuidance(2, pair);
  validateGuidance(undefined, undefined);
  assert.throws(() => validateGuidance(2, fallback));
  for (const plan of [undefined, {}, { ...pair, payloadBytes: -1 }, { ...pair, pairedStages: 0 },
    { ...pair, duplicatedWeightBytes: 1.5 }]) assert.throws(() => validateGuidance(1, plan));
});

test("Windows 1.2.2 sharing replies omit ready, including after saving limits", () => {
  const capacity = { ramGiB: 8, cacheGiB: 84, threads: 7 };
  const status = {
    signedIn: true, enabled: false, connected: false, direct: false, completedLastHour: 0,
    capacity, generation: 1, configured: true, ramGiB: 4, cacheGiB: 32, threads: 2,
    accelerators: true, minimumGrossHourly: 0,
  };
  const read = overrides => normalizeSharingStatus({ ...status, capacity: { ...capacity, ...overrides } });
  assert.deepEqual(normalizeSharingStatus(status), { ...status, capacity: { ...capacity, ready: true } });
  assert.equal("ready" in capacity, false);
  assert.equal(read({ ramGiB: 1, cacheGiB: 1 }).capacity.ready, true);
  assert.equal(read({ ramGiB: 0 }).capacity.ready, false);
  assert.equal(read({ cacheGiB: 0 }).capacity.ready, false);
  assert.equal(read({ ready: false }).capacity.ready, false);
  assert.equal(read({ ready: true, ramGiB: 0 }).capacity.ready, false);
  assert.equal(normalizeSharingStatus({ ...status, enabled: true, connected: true }).capacity.ready, true);
  for (const invalid of [{}, { ...status, capacity: null }, { ...status, signedIn: false, enabled: true }])
    assert.throws(() => normalizeSharingStatus(invalid), /sharing settings/);
  for (const invalid of [{ ready: "true" }, { ready: null }, { ramGiB: -1 }, { cacheGiB: undefined },
    { threads: 0 }, { threads: 1.5 }])
    assert.throws(() => read(invalid), /sharing settings/);
});

test("configured task limits control input validation and template sizes", () => {
  const draft = initialDraft();
  draft.source = "onnx";
  const current = draft.limits;
  draft.limits = { ...current, language: { ...current.language, maxPromptBytes: 4, maxWorkers: 2 },
    onnx: { ...current.onnx, maxItems: 8, maxModelMiB: 1 },
    pipelines: { ...current.pipelines, maxLabels: 2, maxLabelCharacters: 3 } };
  draft.onnx.model = { name: "test.onnx", size: 1048577 };
  assert.match(validateModelStep(draft, 1), /1 MiB/);
  draft.source = "language";
  draft.language.prompt = "éé";
  assert.equal(validateDraft(draft), undefined);
  draft.language.prompt += "!";
  assert.match(validateDraft(draft), /4 B/);
  draft.language.prompt = "ok";
  draft.language.workerCount = "3";
  assert.match(validateDraft(draft), /2 devices/);
  const classification = modelDraft("zero-shot-classification", [{ name: "labels", kind: "json" }]);
  classification.limits = draft.limits;
  classification.inference.values.labels = { text: '["one","two","end"]' };
  assert.match(validateModelStep(classification, 2), /1 to 2 labels/);
  classification.inference.values.labels.text = '["one","two"]';
  assert.equal(validateModelStep(classification, 2), undefined);
});

function modelDraft(pipeline, inputs) {
  const draft = initialDraft();
  draft.source = "language";
  draft.inference.signature = { source: "pipeline", model: "test/model", pipeline, inputs,
    outputs: [{ name: "result", kind: "json" }], distributed: false };
  return draft;
}

test("an image-only caption keeps its own inputs and generation limit", async () => {
  const draft = modelDraft("image-to-text", [{ name: "image", kind: "image", format: "png,jpg" }]);
  draft.inference.signature.outputs = [{ name: "text", kind: "text" }];
  draft.language.maxNewTokens = "0";
  draft.inference.values.image = { file: new File(["pic"], "pic.png"), text: "" };
  assert.match(validateModelStep(draft, 2), /Generate between/);
  draft.language.maxNewTokens = "17";
  assert.equal(validateModelStep(draft, 2), undefined);
  const prepared = await prepareModel(draft, taskId, () => "image-id");
  assert.equal(prepared.definition.pipeline, "image-to-text");
  assert.equal(prepared.definition.maxNewTokens, 17);
  assert.deepEqual({ ...prepared.request.run.inputs }, { image: "image-id" });
});

test("Qwen accepts a prompt or an image and a template can defer both to its caller", async () => {
  const draft = modelDraft("image-text-to-text", [
    { name: "image", kind: "image", format: "png,jpg", optional: true },
    { name: "prompt", kind: "text", optional: true },
  ]);
  const { values, signature } = draft.inference;
  assert.match(validateModelStep(draft, 2), /prompt or choose an image/);
  values.prompt = { text: "  " };
  assert.match(validateModelStep(draft, 2), /prompt or choose an image/);
  values.image = { file: new File(["pic"], "pic.png"), text: "" };
  assert.equal(validateModelStep(draft, 2), undefined);
  const prepared = await prepareModel(draft, taskId, () => "image-id");
  assert.deepEqual({ ...prepared.request.run.inputs }, { image: "image-id" });
  draft.onnx.fillBindingsViaApi = true;
  draft.inference.values = {};
  assert.equal(validateModelStep(draft, 2), undefined);
  assert.ok(exampleInputs(signature).prompt.trim());
  draft.inference.values.prompt = { fixed: true, text: "Private preset" };
  const saved = (await prepareModel(draft, taskId, assert.fail)).definition;
  assert.deepEqual(exampleInputs(saved), {});
});

test("PC capacity includes upload bytes, working space and the scheduler's 80% limit", () => {
  const model = { source: "pipeline", modelBytes: 113670775217, inputs: [{ name: "image" }] };
  assert.deepEqual(singlePcCapacity(model, {}), { ramGiB: 201, diskGiB: 133 });
  for (const patch of [{ distributed: true }, { source: "onnx" }, { source: "language" }, { modelBytes: 0 }])
    assert.equal(singlePcCapacity({ ...model, ...patch }, {}), undefined);
  const smaller = { ...model, modelBytes: 1158 * 2 ** 20 };
  assert.equal(singlePcCapacity(smaller, {}).ramGiB, 4);
  assert.equal(singlePcCapacity(smaller, { image: { file: { size: 10 * 2 ** 20 } } }).ramGiB, 5);
});

test("document word boxes preserve order, enforce byte and geometry limits and support template presets", async () => {
  const draft = modelDraft("document-question-answering", [
    { name: "image", kind: "image", optional: true },
    { name: "question", kind: "text" },
    { name: "word_boxes", kind: "json", maxBytes: 65536 },
  ]);
  const { values, signature } = draft.inference;
  const sample = exampleInputs(signature);
  assert.equal(sample.image, undefined);
  values.question = { text: sample.question };
  function check(boxes) {
    values.word_boxes = { text: JSON.stringify(boxes) };
    return validateModelStep(draft, 2);
  }
  const pair = ["Total", [0, 0, 1000, 1000]];
  assert.equal(check(sample.word_boxes), undefined);
  assert.equal(check(Array(512).fill(pair)), undefined);
  assert.equal(check([["é".repeat(64), [5, 5, 5, 5]]]), undefined);
  for (const invalid of [[], [null], {}, [[1, pair[1]]], [[" ", pair[1]]], [["é".repeat(65), pair[1]]],
    [pair.slice(1)], [pair.concat(1)], Array(513).fill(pair), Array(512).fill(["a".repeat(128), pair[1]])])
    assert.ok(check(invalid));
  for (const box of [[-1, 0, 1, 1], [1, 2, 1, 1], [2, 1, 1, 1], [0, 0, 1001, 1],
    [0, 0, 1.5, 1], [0, 0, 1], [0, 0, "1", 1], null])
    assert.match(check([pair, ["Item", box]]), /Word box 2/);
  draft.onnx.fillBindingsViaApi = true;
  assert.equal(validateModelStep(draft, 2), undefined);
  values.word_boxes.fixed = true;
  assert.match(validateModelStep(draft, 2), /Word box 2/);
  values.word_boxes.text = JSON.stringify(sample.word_boxes);
  assert.equal(validateModelStep(draft, 2), undefined);
  const saved = (await prepareModel(draft, taskId, assert.fail)).definition;
  assert.deepEqual(saved.inputs.at(-1).fixed, sample.word_boxes);
  assert.deepEqual(exampleInputs(saved), { question: sample.question });
  signature.inputs[0].optional = false;
  draft.onnx.fillBindingsViaApi = false;
  assert.match(validateModelStep(draft, 2), /file for image/);
});

test("pipeline labels use strings without changing ONNX tensors named labels or word_boxes", async () => {
  const draft = modelDraft("zero-shot-classification", [{ name: "labels", kind: "json", maxBytes: 4096 }]);
  const { signature, values } = draft.inference;
  values.labels = { text: JSON.stringify(exampleInputs(signature).labels) };
  assert.equal(validateModelStep(draft, 2), undefined);
  for (const labels of [[], [1], ["  "], ["a".repeat(101)], Array(65).fill("a")]) {
    values.labels.text = JSON.stringify(labels);
    assert.match(validateModelStep(draft, 2), /1 to 64 labels/);
  }
  const definition = { source: "onnx", model: "stored", maxItems: 1, inputs: [
    { name: "labels", kind: "json" }, { name: "word_boxes", kind: "json", fixed: [[4, 5]] },
  ], outputs: [{ name: "y", kind: "json" }] };
  const onnx = templateDraft({ template: { name: "Tensors" }, definition });
  assert.equal(validateModelStep(onnx, 2), undefined);
  const saved = (await prepareModel(onnx, taskId, assert.fail)).definition;
  assert.deepEqual(JSON.parse(JSON.stringify(saved.inputs)), definition.inputs);
  assert.deepEqual(exampleInputs(saved), { labels: [[1, 2]] });
});

test("editing a template preserves placement, tensor limits and precision without uploading a second model", async () => {
  const resources = { requiresGpu: true, ramBytes: 512 * 1048576, diskBytes: 2 * 1073741824, minimumComputeTops: 5 };
  const saved = { source: "onnx", model: "saved-graph", maxItems: 1, resources,
    partitioning: { enabled: true, targetStageMemoryBytes: 209715200, requestedStageCount: 2,
      microBatchCount: 3, warmReplicaCount: 2 },
    inputs: [{ name: "input", kind: "json", dataType: "float32", shape: [-1, 2], maxBytes: 680, fixed: [[4, 5]] }],
    outputs: [{ name: "scores", kind: "binary", format: "npy", shape: [-1, 1] }] };
  const template = { name: "Saved model", keyId: "k" };
  const draft = templateDraft({ definition: saved, template });
  const prepared = await prepareModel(draft, taskId, assert.fail);
  assert.equal(prepared.request, undefined);
  assert.deepEqual(JSON.parse(JSON.stringify(prepared.definition)), saved);
  draft.onnx.requiresGpu = false;
  assert.equal((await prepareModel(draft, taskId, assert.fail)).definition.resources, undefined);
  const text = { source: "language", model: "test/qwen", pipeline: "text-generation", maxItems: 1,
    precision: "bfloat16", inputs: [{ name: "prompt", kind: "text" }], outputs: [{ name: "text", kind: "text" }] };
  const another = templateDraft({ definition: text, template });
  another.inference.signature = { ...text, distributed: true };
  assert.equal((await prepareModel(another, taskId, assert.fail)).definition.precision, "bfloat16");
});
const modelUrl = `https://huggingface.co/${model}/tree/${revision}`;
const reference = (type, name, ext) =>
  `/api/tasks/artifact?taskId=${taskId}&subtaskId=${subtaskId}&fileType=${type}&inputName=${encodeURIComponent(name)}&fileExtension=${ext}`;
const upload = async (_file, item) => reference(item.fileType, item.inputName, item.fileExtension);
const file = name => new File(["sample"], name);
const graph = { inputs: [{ name: "x" }, { name: "y" }], outputs: [{ name: "loss" }] };

function onnx(mode = "inference") {
  const draft = initialDraft(undefined, mode);
  draft.source = "onnx";
  Object.assign(draft.onnx, inferTensors(mode, graph), {
    model: file("model.onnx"),
    optimizer: file("optimizer.onnx"),
    checkpoint: file("checkpoint"),
  });
  for (const row of draft.onnx.inputs) {
    row.file = file("examples.npy");
    row.payload = "[[1, 2]]";
  }
  for (const row of draft.onnx.targets) row.file = file("labels.npy");
  return draft;
}

test("training reads only the first few KiB of a NumPy v1–3 header and falls back on unknown data", async () => {
  const { onnx: data } = onnx("training");
  data.inputs[0].file = file("features.npz");
  assert.equal(firstTrainingArray(data), data.targets[0].file);
  for (const version of [1, 2, 3]) {
    const array = new File([trainingArray(3000, version)], "examples.NPY");
    data.inputs[0].file = array;
    assert.equal(firstTrainingArray(data), array);
    const slice = array.slice.bind(array);
    array.arrayBuffer = () => assert.fail("Reading the whole training array");
    array.slice = (start, end) => {
      assert.equal(start, 0);
      assert.ok(end <= 8192);
      return slice(start, end);
    };
    assert.equal(await readSampleCount(array), 3000);
  }
  const huge = trainingArray(4, 2);
  huge.writeUInt32LE(99999, 8);
  for (const malformed of [huge, trainingArray(0), trainingArray(42, 4), trainingArray(2).subarray(0, 120), "unknown"])
    assert.equal(await readSampleCount(new File([malformed], "bad.npy")), undefined);
  assert.equal(await readSampleCount({ slice() { throw new Error("File removed"); } }), undefined);
  data.inputs[0].file = file("input.json");
  data.targets[0].file = file("labels.npz");
  assert.equal(firstTrainingArray(data), undefined);
});

test("ONNX tensor text counts UTF-8 bytes and uses the configured training budgets", () => {
  const draft = onnx();
  const limits = { ...draft.limits, onnx: { ...draft.limits.onnx, maxTensorTextMiB: 1, maxEpochs: 3, maxTrainingSteps: 5 } };
  draft.limits = limits;
  const input = draft.onnx.inputs[0];
  Object.assign(input, { payloadType: "Text", payload: "é".repeat(524288) });
  assert.equal(validateStep(draft, 2), undefined);
  input.payload += "a";
  assert.match(validateStep(draft, 2), /NPY or NPZ/);
  const training = onnx("training");
  training.limits = limits;
  training.onnx.epochs = "4";
  assert.match(validateStep(training, 2), /3 epochs/);
  Object.assign(training.onnx, { epochs: "3", batchSize: "1" });
  assert.throws(() => trainingSize(training, 2), /within 5 steps/);
});

test("ONNX steps round each epoch on the full dataset, independently of local device count", () => {
  const draft = onnx("training");
  Object.assign(draft.onnx, { epochs: "3", batchSize: "16", accumulation: "2" });
  assert.throws(() => trainingSize(draft), /number of examples/);
  assert.deepEqual(trainingSize(draft, 98), { maxTrainingSteps: 12, sampleCount: 98 });
  Object.assign(draft.onnx, { workerCount: "3", sampleCount: "98" });
  assert.deepEqual(trainingSize(draft), { maxTrainingSteps: 12, sampleCount: 98 });
  assert.equal(trainingSize(draft, 64).maxTrainingSteps, 6);
  assert.throws(() => trainingSize(draft, 2), /CPU devices/);
  draft.onnx.strategy = "synchronous-sgd";
  assert.equal(trainingSize(draft).maxTrainingSteps, 21);
  draft.onnx.batchSize = "0";
  assert.deepEqual(trainingSize(draft), { maxTrainingSteps: 3, sampleCount: undefined });
  assert.deepEqual(trainingSize(draft, 98), { maxTrainingSteps: 3, sampleCount: 98 });
  Object.assign(draft.onnx, { workerCount: "1", batchSize: "1", epochs: "10000", accumulation: "1" });
  assert.equal(trainingSize(draft, 1000).maxTrainingSteps, 10000000);
  assert.throws(() => trainingSize(draft, 1001), /10,000,000/);
  for (const count of [-1, 0, 1.5, 2147483648]) assert.throws(() => trainingSize(draft, count), /number of examples/);
});

test("LoRA limits cover all epochs and at least one window per example with a configurable ceiling", () => {
  const draft = initialDraft(undefined, "training");
  draft.source = "language";
  Object.assign(draft.language, { epochs: "2", sequencesPerStep: "4", prompt: "learn" });
  assert.equal(trainingSize(draft).maxTrainingSteps, 100);
  for (const limit of ["0", "1", "3.5", "10001"]) {
    draft.language.maxTrainingSteps = limit;
    assert.match(validateDraft(draft), /training step limit/);
  }
  draft.language.maxTrainingSteps = "3249";
  assert.throws(() => trainingSize(draft, undefined, 6500), /training step limit/);
  draft.language.maxTrainingSteps = "3250";
  assert.equal(trainingSize(draft, undefined, 6500).maxTrainingSteps, 3250);
  draft.language.maxTrainingSteps = "10000";
  assert.equal(trainingSize(draft, undefined, 20000).maxTrainingSteps, 10000);
  assert.throws(() => trainingSize(draft, undefined, 20001), /more than 10,000/);
  draft.limits = { ...draft.limits, language: { ...draft.limits.language, maxTrainingSteps: 20000 } };
  draft.language.maxTrainingSteps = "10002";
  assert.equal(trainingSize(draft, undefined, 20001).maxTrainingSteps, 10002);
  Object.assign(draft.language, { maxTrainingSteps: "2", jsonLines: true, prompt: '"ok"\r\n'.repeat(5) });
  assert.throws(() => trainingSize(draft), /training step limit/);
});

test("only a valid unexpired quote bound to the reviewed training draft authorizes a maximum charge", () => {
  const draft = onnx("training");
  const quote = { unit: "step", units: 1, rateVersion: "rate", quoteId: "approved", maximumUsd: "0.000123",
    expiresAtUtc: new Date(Date.now() + 60000).toISOString() };
  const review = { draft, taskId, quote };
  assert.deepEqual(trainingBudget(draft, taskId, review), { maxTrainingSteps: 1, maxCostUsd: 0.000123, quoteId: "approved" });
  const personal = { ...draft, target: "personal" };
  const free = { draft: personal, taskId, quote: { ...quote, maximumUsd: "0.000000000000" } };
  assert.deepEqual(trainingBudget(personal, taskId, free), { maxTrainingSteps: 1, maxCostUsd: 0, quoteId: "approved" });
  assert.throws(() => trainingBudget(personal, taskId, { ...free, quote }), /maximum training charge/);
  assert.throws(() => trainingBudget(personal, taskId, review), /review/);
  assert.throws(() => trainingBudget(draft, taskId), /review/);
  assert.throws(() => trainingBudget(draft, subtaskId, review), /review/);
  assert.throws(() => trainingBudget({ ...draft }, taskId, review), /review/);
  for (const invalid of [{ unit: "epoch" }, { units: 0 }, { units: 2 }, { quoteId: " " }, { rateVersion: "" },
    { maximumUsd: "0" }, { maximumUsd: "-1" }, { maximumUsd: "NaN" }, { maximumUsd: "0x20" }, { maximumUsd: [1] }])
    assert.throws(() => trainingBudget(draft, taskId, { ...review, quote: { ...quote, ...invalid } }), /maximum training charge/);
  for (const expiresAtUtc of ["unknown", "", new Date(0).toISOString()])
    assert.throws(() => trainingBudget(draft, taskId, { ...review, quote: { ...quote, expiresAtUtc } }), /expired/);
  assert.throws(() => trainingSize(initialDraft()), /Choose training/);
});

test("automatic language execution pins the preview commit and preserves prompt whitespace", () => {
  const draft = initialDraft();
  assert.equal(draft.source, "language");
  draft.language.prompt = " Once upon a  ";
  assert.equal(validateDraft(draft), undefined);
  const plan = languageRequest(draft, taskId);
  assert.equal(plan.model, model);
  assert.equal(plan.workerCount, 0);
  assert.equal(plan.revision, undefined);
  assert.equal(plan.maxNewTokens, 1);
  assert.equal(plan.prompt, draft.language.prompt);
  assert.deepEqual(languageRequest(draft, taskId, revision), { ...plan, revision });
});

test("language limits validate UTF-8 bytes, public model names, ranks, context and steps", () => {
  const draft = initialDraft();
  draft.source = "language";
  draft.language.prompt = "🌍".repeat(32768);
  assert.equal(validateDraft(draft), undefined);
  draft.language.prompt += "!";
  assert.match(validateDraft(draft), /128 KiB/);
  draft.language.prompt = "ok";
  for (const [field, value] of [["model", "org/../model"], ["model", "x/y.git"], ["model", "x/a--b"],
    ["revision", "main"], ["workerCount", "25"], ["contextTokens", "32769"], ["maxNewTokens", "0"]]) {
    const saved = draft.language[field];
    draft.language[field] = value;
    assert.ok(validateDraft(draft), field);
    draft.language[field] = saved;
  }
  draft.mode = "training";
  for (const [field, value] of [["epochs", "0"], ["learningRate", ""], ["adapterRank", "65"], ["sequencesPerStep","33"]]) {
    const saved = draft.language[field];
    draft.language[field] = value;
    assert.ok(validateDraft(draft), field);
    draft.language[field] = saved;
  }
});

test("batched inference keeps input order and caps both prompt count and total output", () => {
  const draft = initialDraft();
  draft.source = "language";
  Object.assign(draft.language, { jsonLines: true, prompt: '"ok"\r\n\r\n{"text":"next"}', maxNewTokens: "2048" });
  assert.equal(validateDraft(draft), undefined);
  const request = languageRequest(draft, taskId);
  assert.equal(request.prompt, draft.language.prompt);
  assert.equal(request.jsonLines, true);
  assert.equal(request.maxNewTokens, 2048);
  assert.equal(request.epochs, undefined);
  draft.language.maxNewTokens = "2049";
  assert.match(validateDraft(draft), /4,096-token/);
  draft.language.maxNewTokens = "32";
  draft.language.prompt = '"ok"\n'.repeat(128);
  assert.equal(validateDraft(draft), undefined);
  draft.language.prompt += '"extra"';
  assert.match(validateDraft(draft), /128 prompts/);
  draft.language.prompt = '"ok"\n{"other":"bad"}';
  assert.match(validateDraft(draft), /Line 2/);
});

test("JSONL requires text records and a shared dataset is previewed without sending its contents", () => {
  const draft = initialDraft();
  draft.mode = "training";
  draft.source = "language";
  Object.assign(draft.language, { jsonLines: true, prompt: '"ok"\n{"other":"bad"}' });
  assert.match(validateDraft(draft), /Line 2/);
  draft.language.prompt = '"ok"\n\n{"text":"also ok"}';
  assert.equal(validateDraft(draft), undefined);
  draft.language.file = new File(["record\n".repeat(20000)], "examples.txt");
  draft.language.sequencesPerStep = "4";
  const request = languageRequest(draft, taskId);
  assert.equal(request.prompt, "");
  assert.equal(request.datasetBytes, draft.language.file.size);
  assert.equal(request.sequencesPerStep, 4);
  assert.equal(request.datasetUrl, undefined);
  assert.equal(request.datasetSha256, undefined);
  assert.equal(request.maxNewTokens, undefined);
});

test("dataset checks preserve SHA-256 across reads, split UTF-8 and CRLF, without a whole-file read", async () => {
  const text = "a".repeat(1021) + "\r\n";
  const data = text.repeat(1025) + "🌍\n\nlast";
  const source = new Blob([data]);
  source.arrayBuffer = () => { throw new Error("whole-file read"); };
  const progress = [];
  const result = await inspectDataset(source, false, percent => progress.push(percent));
  assert.equal(result.sequences, 1027);
  assert.equal(result.sha256, createHash("sha256").update(data).digest("hex").toUpperCase());
  assert.equal(progress.at(-1), 100);
  assert.equal((await inspectDataset(new Blob(['"one"\r\n{"text":"two"}']), true)).sequences, 2);
});

test("dataset validation rejects malformed UTF-8, oversized single lines and invalid JSONL", async () => {
  await assert.rejects(inspectDataset(new Blob([Uint8Array.of(0xc0, 0x80)]), false), /UTF-8/);
  await assert.rejects(inspectDataset(new Blob(["x".repeat(131073)]), false), /128 KiB/);
  await assert.rejects(inspectDataset(new Blob(["{bad}"]), true), /Line 1/);
  await assert.rejects(inspectDataset(new Blob(["\n   \n"]), false), /sequence/);
  await assert.rejects(inspectDataset({ size: 2 ** 30 + 1 }, false), /1 GiB/);
  assert.equal((await inspectDataset(new Blob(["x".repeat(131072), "\r\n"]), false)).sequences, 1);
});

test("a prepared model uses reviewed SGD files and uploads only the dataset", async () => {
  const draft = onnx("training");
  const objective = { kind: "loss", output: "loss", parameters: ["W", "b"] };
  const sourceSha256 = "d".repeat(64);
  const signature = { ...graph, inputs: [{ name: "x", shape: [-1, 3], dataType: "float32" }] };
  const prepared = {
    signature, sourceSha256, modelUrl: reference(0, "model", "onnx"),
    optimizerModelUrl: reference(0, "optimizer", "onnx"), checkpointUrl: reference(0, "checkpoint", "ckpt"),
  };
  Object.assign(draft.onnx, inferTensors("training", signature, objective), {
    trainingSource: { kind: "loss", prepared: { objective, sourceSha256 } },
    optimizer: null, checkpoint: null, evalModel: file("ignored.onnx"),
  });
  draft.onnx.inputs[0].file = file("features.npy");
  assert.equal(validateDraft(draft), undefined);
  const files = [];
  const send = async (item, address) => {
    files.push(item.name);
    return upload(item, address);
  };
  const run = assets => buildOnnxRequest(draft, taskId, subtaskId, send, assets);
  await assert.rejects(run(undefined), /training model/);
  await assert.rejects(run({ ...prepared, sourceSha256: "a".repeat(64) }), /training model/);
  await assert.rejects(run({ ...prepared, optimizerModelUrl: prepared.modelUrl }), /match/);
  await assert.rejects(run({ ...prepared, checkpointUrl: prepared.checkpointUrl.replace(subtaskId, crypto.randomUUID()) }), /match/);
  const request = await run(prepared);
  assert.deepEqual(files, ["features.npy"]);
  assert.deepEqual(request.training.outputs, []);
  assert.equal(request.modelUrl, prepared.modelUrl);
  assert.equal(request.checkpointUrl, prepared.checkpointUrl);
  assert.equal(request.evalModelUrl, undefined);
  assert.deepEqual(draft.onnx.inputs[0].shape, [-1, 3]);
  draft.onnx.trainingSource.prepared = undefined;
  assert.match(validateDraft(draft), /prepare/);
});

test("a raw training graph with one input can supply its loss without a fabricated target", () => {
  const draft = onnx("training");
  const signature = { inputs: [{ name: "x", shape: [-1, 3] }], outputs: [{ name: "objective", shape: [] }] };
  Object.assign(draft.onnx, inferTensors("training", signature));
  assert.deepEqual(draft.onnx.targets, []);
  draft.onnx.inputs[0].file = file("x.npy");
  assert.equal(validateDraft(draft), undefined);
});

test("shared features and scalars never set the training sample count", () => {
  const source = { inputs: [{ name: "bias", shape: [4], shared: true },
    { name: "gain", shape: [], shared: true }, { name: "x", shape: [-1, 4] }, { name: "labels", shape: [-1, 2] },
    { name: "context", shape: [1, 4], shared: true }], outputs: [] };
  for (const objective of [undefined, { kind: "mse", target: "labels" }]) {
    const result = inferTensors("training", source, objective);
    assert.deepEqual(result.targets.map(t => t.tensorName), ["labels"]);
    assert.deepEqual(result.inputs.filter(t => t.shared).map(t => t.tensorName), ["bias", "gain", "context"]);
    for (const row of result.inputs) row.file = file(row.tensorName + ".npy");
    assert.equal(firstTrainingArray(result).name, "x.npy");
    result.inputs[2].file = null;
    assert.equal(firstTrainingArray(result), undefined);
  }
});

test("prepared training follows explicit input roles even for a nonstandard target name", () => {
  const source = { inputs: [{ name: "labels" }, { name: "features" }, { name: "expected" }], outputs: [] };
  const result = inferTensors("training", source, { kind: "mse", target: "expected" });
  assert.deepEqual(result.inputs.map(item => item.tensorName), ["labels", "features"]);
  assert.deepEqual(result.targets.map(item => item.tensorName), ["expected"]);
});

test("ONNX labels are TrainStep inputs, never the loss output; uploads retain exact tensor names", async () => {
  const draft = onnx("training");
  assert.deepEqual(draft.onnx.targets.map(item => item.tensorName), ["y"]);
  draft.onnx.inputs[0].tensorName = "layer/δ:1";
  Object.assign(draft.onnx, { epochs: "9", workerCount: "4", localEpochs: "3" });
  const result = await buildOnnxRequest(draft, taskId, subtaskId, upload);
  assert.equal(result.type, 0);
  assert.equal(result.fillBindingsViaApi, false);
  assert.equal(result.training.inputs[0].fileUrl, reference(1, "layer/δ:1", "npy"));
  assert.equal(result.training.outputs[0].fileUrl, reference(1, "target_y", "npy"));
  assert.equal(result.checkpointUrl, reference(0, "checkpoint", "ckpt"));
  assert.equal(result.evalModelUrl, undefined);
  assert.deepEqual(result.training.distributed, { enabled: true, workerCount: 4, localEpochs: 3, aggregationStrategy: "local-sgd" });
  assert.equal(result.inference, undefined);
  assert.equal(result.training.epochs, 9);
});

test("synchronous SGD enforces global batch size, learning rate and a single local step", async () => {
  const draft = onnx("training");
  Object.assign(draft.onnx, { workerCount: "2", batchSize: "1", strategy: "synchronous-sgd", accumulation: "4", localEpochs: "5" });
  assert.match(validateDraft(draft), /global batch/);
  draft.onnx.batchSize = "2";
  assert.match(validateDraft(draft), /learning rate/);
  draft.onnx.learningRate = "0.001";
  const result = await buildOnnxRequest(draft, taskId, subtaskId, upload);
  assert.equal(result.training.distributed.localEpochs, 1);
  assert.equal(result.training.gradientAccumulationSteps, 1);
  assert.equal(result.training.batchSize, 2);
  assert.equal(result.training.learningRate, 0.001);
});

test("invalid inputs block all uploads including a direct final submit", async () => {
  const draft = onnx("training");
  draft.onnx.targets[0].file = null;
  let calls = 0;
  await assert.rejects(buildOnnxRequest(draft, taskId, subtaskId, () => ++calls), /non-empty/);
  assert.equal(calls, 0);
  draft.onnx.targets[0].file = file("labels.npy");
  draft.onnx.targets[0].tensorName = "x";
  assert.match(validateDraft(draft), /different names/);
  draft.onnx.inputs.push(newTensor("x", true));
  assert.match(validateStep(draft, 2), /unique/);
});

test("generated FP32 noise is a reproducible, bounded, row-major NPY file", async () => {
  const noise = seed => generateNoise([1, 3, 5, 5], seed, 1024);
  const bytes = await noise(9).arrayBuffer();
  assert.deepEqual(bytes, await noise(9).arrayBuffer());
  assert.notDeepEqual(bytes, await noise(10).arrayBuffer());
  assert.equal(await readSampleCount(noise(9)), 1);
  const view = new DataView(bytes);
  const start = view.getUint16(8, true) + 10;
  assert.equal(start % 64, 0);
  assert.equal(bytes.byteLength, start + 75 * 4);
  assert.match(new TextDecoder().decode(bytes.slice(10, start)), /'descr': '<f4'.*'shape': \(1, 3, 5, 5\)/);
  for (let i = start; i < bytes.byteLength; i += 4) assert.ok(Number.isFinite(view.getFloat32(i, true)));
  assert.throws(() => generateNoise([1, 32, 1024, 1024], 0, 1 << 29), /dimensions/);
  assert.throws(() => generateNoise([1, 1, 1, 1], 0, 10), /smaller/);
});

test("pipeline adapters pin both repositories, file, rule and strength in the quote and template", async () => {
  const started = initialDraft();
  started.language.model = "lab/factors/folder";
  const revision = "a".repeat(40);
  const choice = { repository: "lab/factors", revision, graphs: [], variants: [], baseModels: ["lab/base"],
    canCapture: false, canCombine: true, adapterFiles: ["first.safetensors", "second.safetensors"] };
  const draft = choosePipelineAdapter(started, choice);
  const adapter = draft.inference.adapter;
  assert.equal(draft.inference.capture, false);
  assert.equal(draft.language.revision, revision);
  assert.match(validateStep(draft, 1), /file/);
  Object.assign(adapter.layout, { file: "second.safetensors", scaling: "global", alpha: "6" });
  adapter.baseModel = "lab/base/component";
  adapter.scale = "0.625";
  assert.equal(validateStep(draft, 1), undefined);
  const request = pipelineAdapter(adapter);
  assert.deepEqual(request, { file: "second.safetensors", basis: "lab/base/component", scale: 0.625,
    scaling: "alphaOverRank", alpha: 6, version: 1 });
  const sha = "b".repeat(40);
  const signature = { source: "pipeline", model: draft.language.model, revision, pipeline: "text-to-video",
    componentPins: { [adapter.baseModel]: "lab/base@" + sha }, adapter: { ...request, basis: request.basis + "@" + sha },
    inputs: [{ name: "prompt", kind: "text" }], outputs: [{ name: "video", kind: "binary", format: "mp4" }] };
  for (const changed of [{ adapter: undefined }, { source: "language" }, { componentPins: {} },
      { adapter: { ...signature.adapter, scale: 0.2 } }, { adapter: { ...signature.adapter, file: "first.safetensors" } }])
    assert.throws(() => inspectedAdapter(adapter, { ...signature, ...changed }));
  draft.inference.adapter = inspectedAdapter(adapter, signature);
  assert.deepEqual(pipelineAdapter(adapterDraft(signature.adapter)), signature.adapter);
  draft.inference.signature = signature;
  draft.inference.values = { prompt: { text: "Sunrise" } };
  const { definition } = await prepareModel(draft, taskId, assert.fail);
  assert.deepEqual(definition.adapter, signature.adapter);
  assert.deepEqual(definition.componentPins, signature.componentPins);
  const restored = templateDraft({ definition, template: { name: "Video" } });
  assert.deepEqual(pipelineAdapter(restored.inference.adapter), signature.adapter);
  assert.equal(validateStep(restored, 1), undefined);
  assert.equal(choosePipelineAdapter(started, { ...choice, adapterFiles: undefined }), started);
});

test("the selected checkpoint and its base revision survive dependency prompts and template editing", () => {
  const started = initialDraft();
  started.language.model = "lab/factors";
  const sha = "b".repeat(40);
  const choice = { repository: started.language.model, revision: "a".repeat(40), graphs: [], variants: [],
    baseModels: ["lab/base"], canCapture: false, canCombine: true, adapterFiles: ["first.safetensors"],
    components: [{ role: "adapter_basis", candidates: ["lab/base/sub"], library: "pipeline" },
      { role: "encoder", candidates: ["public/text"], library: "transformers" }],
    componentPins: { "lab/base/sub": "lab/base@" + sha } };
  const values = { adapter_basis: "lab/base/sub", encoder: "public/text" };
  const draft = choosePipelineAdapter(started, choice);
  const adapter = draft.inference.adapter;
  Object.assign(adapter.layout, { file: "first.safetensors", scaling: "baked" });
  for (const file of ["network.Q4_K_M.gguf", "model.amaf.safetensors", "UPPER.GGUF"]) {
    adapter.baseModel = "lab/base/sub/" + file;
    assert.equal(validateStep(draft, 1), undefined);
    const resumed = chooseComponents(draft, choice, values);
    const pinned = resumed.inference.adapter;
    assert.equal(pinned.baseModel, adapter.baseModel + "@" + sha);
    assert.deepEqual(resumed.inference.componentPins, { ...choice.componentPins, "public/text": "" });
    const confirmed = pipelineAdapter(pinned);
    assert.deepEqual(confirmed, { version: 2, file: "first.safetensors", basis: "lab/base/sub@" + sha,
      basisFile: file, scale: 1, scaling: "baked" });
    const signature = { source: "pipeline", adapter: confirmed, componentPins: resumed.inference.componentPins };
    assert.equal(inspectedAdapter(adapter, signature).baseModel, pinned.baseModel);
    assert.deepEqual(pipelineAdapter(adapterDraft(confirmed)), confirmed);
    assert.throws(() => inspectedAdapter(adapter, { ...signature, adapter: { ...confirmed, basisFile: "another.gguf" } }));
    assert.throws(() => inspectedAdapter(adapter, { ...signature, adapter: { ...confirmed, version: 1 } }));
  }
  adapter.baseModel = "lab/base/sub/part.gguf@" + "c".repeat(40);
  assert.equal(chooseComponents(draft, choice, values), draft);
  adapter.baseModel = "lab/other";
  assert.equal(chooseComponents(draft, choice, values), draft);
  for (const file of ["x-00001-of-00002.safetensors", "model.ckpt", "my.pt", "../x.gguf", "a.safetensors.index.json"]) {
    adapter.baseModel = "lab/base/" + file;
    assert.ok(validateStep(draft, 1));
    assert.throws(() => pipelineAdapter(adapter));
  }
});

test("joint processors keep the caption and file private and check shared token lengths", async () => {
  const started = initialDraft();
  started.language.model = "lab/mixed";
  const draft = chooseCapture(started, { repository: started.language.model, revision: "a".repeat(40),
    graphs: [], variants: [], baseModels: [], canCapture: true, canProcessMedia: true, canTokenize: true });
  draft.inference.media.file = new File(["input"], "personal.WAV");
  draft.inference.processor.text = "Private query";
  assert.equal(validateStep(draft, 1), undefined);
  draft.inference.processor.textPair = "other";
  assert.match(validateStep(draft, 1), /single text/);
  const signature = { inputs: [{ name: "input_values", dataType: "float32", shape: [-1, 4] },
    { name: "input_ids", dataType: "int64", shape: [-1, -1] },
    { name: "attention_mask", dataType: "int32", shape: [-1, -1] }], outputs: [{ name: "logits" }] };
  const fields = inferTensors("inference", signature);
  const npy = (type, n) => btoa("\x93NUMPY\x01\x00\x76\x00" +
    ("{'descr': '" + type + "', 'fortran_order': False, 'shape': (1, " + n + "), }").padEnd(117) +
    "\n" + "\x00".repeat(Number(type[2]) * n));
  const report = { className: "JointProcessor", textLength: 3, tensors: {
    input_values: npy("<f4", 4), input_ids: npy("<i8", 3), attention_mask: npy("<i4", 3) } };
  const combined = mediaInputs(fields, report, 1024, 8);
  assert.deepEqual(combined.inputs.map(f => f.file.name), ["input_values.npy", "input_ids.npy", "attention_mask.npy"]);
  assert.throws(() => mediaInputs(fields, report, 1024));
  assert.throws(() => mediaInputs(fields, report, 1024, 2));
  assert.throws(() => mediaInputs(fields, { ...report, tensors: { ...report.tensors, attention_mask: npy("<i4", 2) } }, 1024, 8));
  assert.throws(() => mediaInputs(fields, { ...report, textLength: 2 }, 1024, 8));
});

test("files that generate text use a distinct pinned tokenizer and verified output ports", () => {
  const started = initialDraft();
  started.language.model = "lab/mixed";
  const draft = chooseCapture(started, { repository: started.language.model, revision: "a".repeat(40),
    graphs: [], variants: [], baseModels: [], canCapture: true, canProcessMedia: true, canTokenize: true });
  const settings = draft.inference.processor;
  draft.inference.media.file = new File(["input"], "personal.WAV");
  settings.maxNewTokens = "7";
  assert.equal(textOptions(settings, true), undefined);
  assert.equal(validateStep(draft, 1), undefined);
  for (const change of [{ text: "private" }, { textPair: "pair" }, { maxNewTokens: "0" }, { maxNewTokens: "129" }])
    assert.throws(() => textOptions({ ...settings, ...change }, true));
  assert.throws(() => textOptions(settings));
  const fields = inferTensors("inference", {
    inputs: [{ name: "input_values", dataType: "float32", shape: [-1, 3] }],
    outputs: [{ name: "generated_ids", dataType: "int64", shape: [-1, 7] },
      { name: "generated_length", dataType: "int64", shape: [-1] }],
  });
  const decoder = { className: "SampleTokenizer", version: 1, sha256: "a".repeat(64),
    configSha256: "b".repeat(64), vocabSize: 24, maxNewTokens: 7 };
  const header = "{'descr': '<f4', 'fortran_order': False, 'shape': (1, 3), }".padEnd(117) + "\n";
  const report = { className: "FeatureExtractor", decoder,
    tensors: { input_values: btoa("\x93NUMPY\x01\x00\x76\x00" + header + "\x00".repeat(12)) } };
  assert.equal(mediaInputs(fields, report, 1024, undefined, 7).inputs[0].file.name, "input_values.npy");
  assert.throws(() => mediaInputs(fields, report, 1024));
  assert.throws(() => mediaInputs(fields, report, 1024, 8, 7));
  assert.throws(() => mediaInputs(fields, report, 1024, undefined, 8));
  assert.throws(() => mediaInputs(fields, { ...report, decoder: null }, 1024, undefined, 7));
  assert.throws(() => mediaInputs({ ...fields, outputs: [...fields.outputs].reverse() }, report, 1024, undefined, 7));
});


test("media preparation verifies the NPY type, axes, length and port before including private input files", async () => {
  const started = initialDraft();
  started.language.model = "lab/media";
  const choice = { repository: started.language.model, revision: "a".repeat(40), graphs: [], variants: [],
    baseModels: [], canCapture: true, canProcessMedia: true };
  const draft = chooseCapture(started, choice);
  const input = new File(["input"], "personal.WAV");
  draft.inference.media.file = input;
  assert.equal(validateStep(draft, 1), undefined);
  assert.match(mediaError(new File(["x"], "not-an-image.py")), /WAV/);
  assert.match(mediaError({ name: "large.bmp", size: 16777217 }), /16 MiB/);
  const signature = { inputs: [{ name: "input_values", dataType: "float32", shape: [-1, 3] }],
    outputs: [{ name: "logits", dataType: "float32", shape: [-1, 4] }] };
  const fields = inferTensors("inference", signature);
  const header = "{'descr': '<f4', 'fortran_order': False, 'shape': (1, 3), }".padEnd(117) + "\n";
  const bytes = "\x93NUMPY\x01\x00\x76\x00" + header + "\x00".repeat(12);
  const report = { className: "FeatureExtractor", tensors: { input_values: btoa(bytes) } };
  const prepared = mediaInputs(fields, report, 1024);
  const file = prepared.inputs[0].file;
  assert.equal(file.name, "input_values.npy");
  assert.equal(file.size, bytes.length);
  assert.equal(await file.text().then(text => text.includes(input.name)), false);
  assert.throws(() => mediaInputs(fields, report, 64));
  for (const data of [bytes.slice(0, -1), bytes + "X", bytes.replace("<f4", "<i4"), bytes.replace("1, 3", "3, 1")])
    assert.throws(() => mediaInputs(fields, { ...report, tensors: { input_values: btoa(data) } }, 1024));
  const next = { ...draft, source: "onnx", inference: { ...draft.inference, storedModel: "saved", capture: false,
    media: { file: input, className: report.className } }, onnx: { ...draft.onnx, ...prepared } };
  const result = await prepareModel(next, taskId, async file => file.name);
  assert.equal(result.request.run.inputs.input_values, "input_values.npy");
  assert.equal(JSON.stringify(result.request).includes(input.name), false);
  assert.equal(editCapture(next).inference.media.file, input);
  assert.equal(editCapture(next).inference.media.className, undefined);
  assert.equal(chooseCapture({ ...started, onnx: { ...started.onnx, fillBindingsViaApi: true } }, choice).inference.media, undefined);
});

test("the optional tokenizer binds dynamic text ports, respects the pin and refuses invalid or fixed inputs", async () => {
  const started = initialDraft();
  started.language.model = "lab/text/folder";
  const choice = { repository: "lab/text", revision: "a".repeat(40), graphs: [], variants: [], baseModels: [],
    canCapture: true, canTokenize: true };
  for (const invalid of [{ canCapture: false }, { canTokenize: "yes" }])
    assert.equal(readAlternatives({ ...choice, ...invalid }, started.language.model, ""), undefined);
  const draft = chooseCapture(started, choice);
  const settings = draft.inference.processor;
  assert.equal(draft.language.model, "lab/text/folder");
  assert.equal(draft.language.revision, choice.revision);
  assert.equal(textOptions(settings), undefined);
  settings.textPair = "Second";
  assert.match(validateStep(draft, 1), /first text/);
  settings.text = " Première phrase ";
  settings.maxLength = "4097";
  assert.match(validateStep(draft, 1), /whole number/);
  settings.maxLength = "4";
  assert.equal(validateStep(draft, 1), undefined);
  assert.deepEqual(textOptions(settings), { text: settings.text, textPair: "Second", maxLength: 4 });
  assert.throws(() => textOptions({ ...settings, text: "é".repeat(32768) }), /64 KiB/);
  const tokens = { input_ids: [1, 42, 0, 5], attention_mask: [1, 1, 0, 1] };
  const report = { className: "DemoTokenizer", length: 4, truncated: true };
  const fields = inferTensors("inference", {
    inputs: Object.keys(tokens).map(name => ({ name, shape: [-1, -1], dataType: "int64" })),
    outputs: [{ name: "predictions", dataType: "float32", shape: [-1, 5] }],
  });
  const bind = (tokens, result = report) => textInputs(4, fields, tokens, result);
  assert.throws(() => bind({ ...tokens, input_ids: [1, 2, 3, 2147483648] }));
  assert.throws(() => bind({ ...tokens, attention_mask: [1, 2, 0, 1] }));
  assert.throws(() => bind({ ...tokens, extra: [] }));
  assert.throws(() => bind(tokens, { ...report, length: 5 }));
  const next = { ...draft, source: "onnx", inference: { ...draft.inference, capture: false,
      processor: { ...settings, report }, storedModel: "saved" }, onnx: { ...draft.onnx, ...bind(tokens) } };
  const prepared = await prepareModel(next, taskId, assert.fail);
  assert.deepEqual(prepared.request.run.inputs.attention_mask, [tokens.attention_mask]);
  assert.equal(JSON.stringify(prepared.request).includes(settings.text), false);
  assert.equal(JSON.stringify(prepared.definition).includes(settings.textPair), false);
  const edit = editCapture(next);
  assert.deepEqual(edit.inference.processor, { ...settings, report: undefined });
  assert.equal(edit.inference.storedModel, undefined);
  assert.equal(edit.onnx.inputs.length, 0);
  assert.equal(chooseCapture({ ...started, onnx: { ...started.onnx, fillBindingsViaApi: true } }, choice)
    .inference.processor, undefined);
  fields.inputs[0].shape = [1, 4];
  assert.throws(() => bind(tokens));
});

test("generation uses the verified decoder, vocabulary and matching non-padded length per item", () => {
  const draft = { text: "jour rouge", textPair: "", maxLength: "16", maxNewTokens: "4" };
  assert.deepEqual(textOptions(draft), { text: draft.text, maxLength: 16, generation: { maxNewTokens: 4 } });
  for (const change of [{ text: " " }, { textPair: "x" }, { maxNewTokens: "0" }, { maxNewTokens: "129" }])
    assert.throws(() => textOptions({ ...draft, ...change }));
  const decoder = { className: "SampleTokenizer", version: 1, sha256: "a".repeat(64), configSha256: "b".repeat(64),
    vocabSize: 24, maxNewTokens: 4 };
  const report = { className: decoder.className, decoder, truncated: false, length: 2 };
  const tokens = { input_ids: [4, 5], attention_mask: [1, 1] };
  const fields = inferTensors("inference", {
    inputs: Object.keys(tokens).map(name => ({ name, shape: [-1, -1], dataType: "int64" })),
    outputs: [{ name: "generated_ids", dataType: "int64", shape: [-1, 4] },
      { name: "generated_length", dataType: "int64", shape: [-1] }],
  });
  assert.equal(textInputs(16, fields, tokens, report, 4).inputs[0].payload, "[[4,5]]");
  assert.throws(() => textInputs(16, fields, tokens, report));
  assert.throws(() => textInputs(16, fields, tokens, report, 3));
  assert.throws(() => textInputs(16, fields, { ...tokens, input_ids: [24, 1] }, report, 4));
  assert.throws(() => textInputs(16, fields, tokens, { ...report, className: "Other" }, 4));
  assert.throws(() => textInputs(16, { ...fields, outputs: [...fields.outputs].reverse() }, tokens, report, 4));
  const digest = "f".repeat(64);
  const source = { repository: "lab/text", revision: "d".repeat(40), file: "folder/capture-" + digest + ".onnx",
    digest, decoder };
  const tensor = (name, data, shape) => ({ name, format: "json", payload: JSON.stringify({ dtype: "int64", shape, data }) });
  for (const prefix of ["", "item-2-"]) {
    const ids = { ...tensor(prefix + "generated_ids", [4, 5, 2, 0], [1, 4]), textDecoder: source };
    const length = tensor(prefix + "generated_length", [3], [1]);
    const read = (file, others = [length]) => textResult(file, [file, ...others]);
    assert.deepEqual(read(ids), { source, tokenIds: [4, 5, 2] });
    for (const change of [{ repository: "../out" }, { file: "../" + source.file }, { digest: "b".repeat(64) },
        { revision: "main" }, { decoder: { ...decoder, version: 2 } }, { decoder: { ...decoder, maxNewTokens: 3 } }])
      assert.equal(read({ ...ids, textDecoder: { ...source, ...change } }), undefined);
    for (const bad of [[], [length, length], [{ ...length, name: "item-5-generated_length" }],
        [tensor(length.name, [0], [1])], [tensor(length.name, [5], [1])]]) assert.equal(read(ids, bad), undefined);
    for (const values of [[-1, 0, 0, 0], [24, 3, 0, 0], [1, 1, 0], [4, 5, 2, 0.5]])
      assert.equal(read({ ...ids, ...tensor(ids.name, values, [1, 4]) }), undefined);
  }
});

test("generation choices bind exact inputs and never fix the example text in a template", async () => {
  const original = initialDraft();
  original.language.model = "lab/model";
  const choice = { repository: "lab/model", revision: "a".repeat(40), graphs: [], variants: [],
    libraryTasks: ["text-to-image", "text-to-video"], baseModels: [], canCapture: false };
  assert.equal(chooseGeneration(original, choice, "image-to-video"), original);
  assert.equal(readAlternatives({ ...choice, libraryTasks: ["constructor"] }, "lab/model", ""), undefined);
  const draft = chooseGeneration(original, choice, "text-to-image");
  assert.equal(draft.language.revision, choice.revision);
  assert.match(validateStep(draft, 1), /prompt/);
  const settings = draft.inference.generation;
  settings.prompt = "Soft light";
  assert.equal(validateStep(draft, 1), undefined);
  assert.deepEqual(generationOptions(settings), { task: "text-to-image", prompt: "Soft light", negativePrompt: "",
    width: 256, height: 256, steps: 3, guidance: 2 });
  const tokens = { input_ids: [1, 42], negative_input_ids: [1, 2] };
  const fields = inferTensors("inference", {
    inputs: [...Object.keys(tokens).map(name => ({ name, shape: [1, 2], dataType: "int64" })),
      { name: "latents", shape: [1, 4, 32, 32], dataType: "float32" }],
    outputs: [{ name: "images", shape: [1, 3, 256, 256], dataType: "float32" }],
  });
  const bind = (tokens, template = false) => generationInputs(settings, fields, tokens, null, template, 1048576);
  assert.throws(() => bind({ ...tokens, input_ids: [1] }), /different inputs/);
  assert.throws(() => bind({ ...tokens, input_ids: [1, -2] }), /different inputs/);
  assert.throws(() => bind({ ...tokens, other: [1, 2] }), /different inputs/);
  const next = { ...draft, source: "onnx", inference: { ...draft.inference, storedModel: "saved", capture: false },
    onnx: { ...draft.onnx, ...bind(tokens) } };
  assert.equal(validateModelStep(next, 2), undefined);
  const direct = await prepareModel(next, taskId, async file => file.name);
  assert.equal(direct.definition.outputs[0].format, "png");
  assert.deepEqual(direct.request.run.inputs.input_ids, [[1, 42]]);
  assert.equal(direct.request.run.inputs.latents, "latents.npy");
  const edited = editCapture(next);
  assert.equal(edited.source, "language");
  assert.equal(edited.inference.capture, true);
  assert.equal(edited.inference.storedModel, undefined);
  assert.equal(edited.inference.generation.prompt, settings.prompt);
  const viaApi = { ...next, onnx: { ...next.onnx, ...bind(tokens, true), fillBindingsViaApi: true } };
  const saved = await prepareModel(viaApi, taskId, assert.fail);
  assert.ok(saved.definition.inputs.every(field => field.fixed === undefined));
  assert.ok(viaApi.onnx.inputs.every(field => !field.file && !field.payload));
  assert.equal(JSON.stringify(saved).includes("Soft light"), false);
  const video = chooseGeneration(original, choice, "text-to-video");
  Object.assign(video.inference.generation, { prompt: "A stream", seed: "-1" });
  assert.match(validateStep(video, 1), /seed/);
  Object.assign(video.inference.generation, { seed: "3", width: "2048", height: "2048", frames: "129" });
  assert.match(validateStep(video, 1), /fewer frames/);
});

test("the component and adapter selectors only send the candidates of this exact model", () => {
  const draft = initialDraft();
  draft.language.model = "lab/model";
  const choice = { repository: "lab/model", revision: "a".repeat(40), graphs: [], variants: [],
    canCombine: true, baseModels: ["lab/base"], canCapture: false,
    components: [{ role: "encoder", library: "transformers", candidates: ["lab/base/text"] }] };
  assert.equal(chooseAdapter(draft, choice, "bad/other"), draft);
  assert.equal(chooseAdapter(draft, choice, "lab/base").inference.adapter.scale, "1");
  const raw = { ...choice, adapterFiles: ["first.safetensors", "sub/second.safetensors"] };
  const picked = chooseAdapter(draft, raw, "lab/base");
  const layout = picked.inference.adapter.layout;
  assert.throws(() => encodeLayout(layout), /adapter file/);
  layout.file = raw.adapterFiles[1];
  assert.throws(() => encodeLayout(layout), /scaling rule/);
  layout.scaling = "global";
  layout.prefix = "diffusion_model.";
  assert.throws(() => encodeLayout(layout), /positive alpha/);
  layout.alpha = "16";
  const mapping = [{ source: "block.0.qkv", targets: ["block.q", "block.k", "block.v"], reshape: [4, 3, 8], transpose: [1, 0, 2] }];
  layout.projections = JSON.stringify(mapping);
  assert.deepEqual(encodeLayout(layout), { file: "sub/second.safetensors", prefix: "diffusion_model.",
    scaling: "alphaOverRank", alpha: 16, projections: mapping });
  assert.throws(() => encodeLayout({ ...layout, projections: '[{"type":"script"}]' }), /list/);
  assert.throws(() => encodeLayout({ ...layout, prefix: "path/." }), /prefix/);
  assert.equal(chooseAdapter(draft, { ...raw, adapterFiles: ["../x.safetensors"] }, "lab/base"), draft);
  assert.equal(chooseComponents(draft, choice, { encoder: "other/source" }), draft);
  const compatible = { ...choice, components: choice.components.map(c => ({ ...c, allowCompatibleSource: true })) };
  assert.deepEqual(chooseComponents(draft, compatible, { encoder: "  my/team/text  " }).inference.componentPins,
    { "my/team/text": "" });
  for (const encoder of ["", "http://bad", "my/../source", "me/file@main", "me/one/model.safetensors", "a".repeat(392)])
    assert.equal(chooseComponents(draft, compatible, { encoder }), draft);
  assert.equal(chooseComponents(draft, { ...choice, components: [...compatible.components,
    { role: "decoder", library: "transformers", allowCompatibleSource: true, candidates: [] }] },
    { encoder: "mine/text", decoder: "mine/other" }), draft);
  assert.deepEqual(chooseComponents(draft, choice, { encoder: "lab/base/text" }).inference.componentPins, { "lab/base/text": "" });
  assert.equal(readAlternatives({ ...choice, componentPins: { "lab/base/text": "other/repo@" + "c".repeat(40) } },
    "lab/model", ""), undefined);
});

test("a component retry keeps a unique selection without claiming a revision", () => {
  const item = { role: "encoder", library: "text", candidates: ["lab/default", "lab/chosen"] };
  const draft = { "lab/chosen": "" };
  assert.equal(initialComponent(item, undefined, draft), "lab/chosen");
  assert.equal(initialComponent(item, { "lab/default": "lab/default@" + "a".repeat(40) }, draft), "lab/default");
  assert.equal(initialComponent(item, {}, { ...draft, "lab/default": "" }), "");
  assert.equal(initialComponent(item, {}, Object.create(draft)), "");
  assert.equal(initialComponent({ ...item, optional: true, candidates: ["lab/chosen"] }), "");
  assert.equal(initialComponent({ ...item, optional: true, candidates: ["lab/chosen"] }, {}, draft), "lab/chosen");
  assert.deepEqual(draft, { "lab/chosen": "" });
});

test("kernel requirements follow a graph through direct submission, template editing and replacement", async () => {
  const kernelProfile = { version: 1, operators: 34, types: 130 };
  const draft = onnx();
  draft.onnx.kernelProfile = inferTensors("inference", { ...graph, kernelProfile }).kernelProfile;
  assert.deepEqual((await buildOnnxRequest(draft, taskId, subtaskId, upload)).resources, { kernelProfile });
  draft.onnx.fillBindingsViaApi = true;
  const { definition } = await prepareModel(draft, taskId, async () => "public");
  assert.deepEqual(definition.resources, { kernelProfile });
  const restored = templateDraft({ template: { name: "Kernel" }, definition });
  restored.onnx.requiresGpu = true;
  assert.deepEqual((await prepareModel(restored, taskId, assert.fail)).definition.resources,
    { kernelProfile, requiresGpu: true });
  Object.assign(restored.onnx, inferTensors("inference", graph));
  assert.equal(restored.onnx.kernelProfile, undefined);
});

test("forecast inputs keep numeric files and JSON while rejecting tokenized text before submission", () => {
  const draft = onnx();
  Object.assign(draft.onnx, inferTensors("inference", {
    inputs: [{ name: "past_values", dataType: "float32", shape: [-1] }],
    outputs: [{ name: "mean_predictions", dataType: "float32", shape: [1, 128] },
      { name: "full_predictions", dataType: "float32", shape: [1, 128, 10] }],
  }));
  const [series] = draft.onnx.inputs;
  assert.deepEqual(inputFormats(series), ["npy", "npz", "json"]);
  series.payload = "[1,2,3]";
  assert.equal(validateModelStep(draft, 2), undefined);
  series.payloadType = "Text";
  assert.match(validateModelStep(draft, 2), /File or JSON/);
  series.payloadType = "Binary";
  for (const ext of ["txt", "png", "mp4"]) {
    series.file = file("series." + ext);
    assert.match(validateModelStep(draft, 2), /supported file type/);
  }
  for (const ext of ["npy", "npz", "json"]) {
    series.file = file("series." + ext);
    assert.equal(validateModelStep(draft, 2), undefined);
  }
});

test("text inputs follow the built-in tokenizer shape and keep legacy signatures usable", () => {
  const draft = onnx();
  const [input] = draft.onnx.inputs;
  assert.deepEqual(inputFormats(input), inferenceFormats);
  for (const [dataType, shape, allowed] of [
    [undefined, undefined, true], [undefined, [-1, -1], true], ["Int64", undefined, true],
    ["int64", [-1, -1], true], ["int64", [1, 2], true], ["int64", [1, 512], true],
    ["int64", [1, 513], false], ["int64", [1, 1], false], ["int64", [2, -1], false],
    ["int64", [-1], false], ["int64", [], false], ["int32", [1, 20], false], ["float32", undefined, false],
  ]) {
    Object.assign(input, { dataType, shape, payloadType: "Text", payload: "example" });
    assert.equal(inputFormats(input).includes("txt"), allowed);
    assert.equal(validateModelStep(draft, 2) === undefined, allowed);
    Object.assign(input, { payloadType: "Binary", file: file("input.TXT") });
    assert.equal(validateModelStep(draft, 2) === undefined, allowed);
  }
});

test("media choices follow NCHW image and video decoding while prepared NumPy files remain valid", () => {
  const draft = onnx();
  const [input] = draft.onnx.inputs;
  for (const [dataType, shape, image, video] of [
    ["float32", [-1, 3, 384, 384], true, true], ["float32", [1, 3, -1, -1], true, true],
    ["float32", [1, 1, 32, 32], true, false], ["float32", [1, 4, 32, 32], true, false],
    ["float", [5, 3, 16, 16], false, true], ["float32", [-1, -1, -1, -1], true, true],
    ["float32", undefined, true, true], [undefined, [1, 3, 8, 8], true, true],
    ["float32", [1, 32, 32, 3], false, false], ["float32", [1, 3, 0, 32], false, false],
    ["float32", [-1, 3, 4, 8, 8], false, false], ["float32", [-1, 80, 3000], false, false],
    ["float16", [1, 3, 16, 16], false, false], ["int64", [1, 3, 16, 16], false, false],
  ]) {
    Object.assign(input, { dataType, shape, payloadType: "Binary" });
    for (const [ext, allowed] of [["png", image], ["apng", image], ["jpg", image], ["gif", video],
      ["mp4", video], ["npy", true], ["txt", false]]) {
      input.file = file("values." + ext);
      const description = `${dataType} [${shape}] .${ext}`;
      assert.equal(inputFormats(input).includes(ext), allowed, description);
      assert.equal(validateModelStep(draft, 2) === undefined, allowed, description);
    }
  }
});

const imageSignature = {
  kernelProfile: { version: 1, operators: 256, types: 4, cpuOnly: true },
  inputs: [{ name: "data", dataType: "uint8", shape: [6], encodedImage: true }],
  outputs: [{ name: "pixels", dataType: "uint8", shape: [-1, -1, 3] }],
};

test("encoded images keep their port through direct requests, template editing and Studio", async () => {
  const draft = onnx();
  Object.assign(draft.onnx, inferTensors("inference", imageSignature));
  const [image] = draft.onnx.inputs;
  assert.equal(image.payloadType, "Binary");
  assert.equal(image.encodedImage, true);
  assert.ok(inputFormats(image).includes("jp2"));
  assert.ok(!inputFormats(image).includes("txt"));
  assert.ok(!inferenceFormats.includes("jp2"));
  image.file = file("photo.JP2");
  const request = await buildOnnxRequest(draft, taskId, subtaskId, upload);
  assert.equal(request.inference.bindings[0].fileUrl, reference(1, "data", "jp2"));
  const send = async item => item.name;
  assert.equal((await prepareModel(draft, taskId, send)).request.run.inputs.data, image.file.name);
  draft.onnx.fillBindingsViaApi = true;
  const { definition } = await prepareModel(draft, taskId, send);
  const field = definition.inputs[0];
  assert.equal(field.encodedImage, true);
  assert.equal(field.kind, "binary");
  assert.deepEqual(studioFormats(field), inputFormats(image));
  assert.ok(studioCompatible(field, "PnM"));
  assert.ok(!studioCompatible(field, "avi"));
  assert.ok(!studioCompatible({ ...field, format: "png" }, "ppm"));
  await validateStudioFile(field, image.file);
  await assert.rejects(() => validateStudioFile(field, new File(["tiny"], "photo.png")), /exactly 6 bytes/);
  const restored = templateDraft({ template: { name: "Image" }, definition });
  const [row] = restored.onnx.inputs;
  assert.equal(row.file, null);
  assert.equal(row.encodedImage, true);
  const json = obj => JSON.parse(JSON.stringify(obj));
  assert.deepEqual(json((await prepareModel(restored, taskId, assert.fail)).definition), json(definition));
  row.file = image.file;
  Object.assign(row, renameTensor(row, "elsewhere"));
  assert.equal(row.file, null);
  assert.equal(row.encodedImage, undefined);
  assert.equal((await prepareModel(restored, taskId, assert.fail)).definition.inputs[0].encodedImage, undefined);
});

test("ONNX ports reject nontransferable input and output types before constructing a draft", () => {
  const x = { name: "x", dataType: "float32" }, y = { name: "y", dataType: "bfloat16" };
  for (const dataType of ["int2", "uint2", "int4", "UInt4", "float4e2m1", "float8e4m3fnuz",
      "float8e4m3fn", "float8e5m2", "float8e5m2fnuz", "FLOAT8E8M0", "complex64", "complex128", "string"]) {
    for (const mode of ["inference", "training"]) {
      assert.throws(() => inferTensors(mode, { inputs: [{ ...x, dataType }], outputs: [y] }), /dense numeric/);
      assert.throws(() => inferTensors(mode, { inputs: [x], outputs: [{ ...y, dataType }] }), /dense numeric/);
    }
  }
  for (const dataType of [undefined, "float32", "float64", "int8", "uint8", "int16", "uint16", "int32",
      "uint32", "int64", "uint64", "float16", "bfloat16", "bool"]) {
    const result = inferTensors("inference", { inputs: [{ ...x, dataType }], outputs: [y] });
    assert.equal(result.inputs[0].dataType, dataType);
  }
});

test("encoded images require a matching kernel profile, a dense byte vector and an inspected input", async () => {
  const { inputs: [port], kernelProfile } = imageSignature;
  const parse = (input, profile) => inferTensors("inference", {
    inputs: [input], outputs: [port], kernelProfile: profile,
  });
  for (const change of [{ encodedImage: undefined, name: "image" }, { shape: [0] }, { shape: [] },
    { shape: [6, 1] }, { dataType: "int8" }, { shared: true }]) {
    const graph = parse({ ...port, ...change }, kernelProfile);
    assert.equal(graph.inputs[0].encodedImage, undefined);
    assert.equal(graph.outputs[0].encodedImage, undefined);
    assert.equal(graph.inputs[0].payloadType, "Json");
  }
  for (const profile of [undefined, { ...kernelProfile, cpuOnly: false }, { ...kernelProfile, types: 2 }]) {
    const input = parse(port, profile).inputs[0];
    assert.deepEqual(inputFormats(input), ["npy", "npz", "json"]);
    assert.equal(input.encodedImage, undefined);
  }
  assert.equal(inferTensors("training", imageSignature).inputs[0].encodedImage, undefined);
  const draft = onnx();
  Object.assign(draft.onnx, parse(port, kernelProfile));
  const [image] = draft.onnx.inputs;
  image.file = new File(["short"], "test.tiff");
  assert.match(validateModelStep(draft, 2), /exactly 6 bytes/);
  image.shape = [-1];
  assert.equal(validateModelStep(draft, 2), undefined);
  image.shape = [6];
  image.file = new File(["longer than six bytes"], "values.npy");
  assert.equal(validateModelStep(draft, 2), undefined);
  image.payloadType = "Text";
  assert.match(validateModelStep(draft, 2), /File or JSON/);
  image.payloadType = "Json";
  const data = [0, 1, 2, 3, 4, 255];
  for (const value of [data, { dtype: "uint8", shape: [6], data }]) {
    image.payload = JSON.stringify(value);
    assert.equal(validateModelStep(draft, 2), undefined);
  }
  for (const value of [[256, 1, 2, 3, 4, 255], data.slice(1), { dtype: "int8", data }, { shape: [2, 3], data }]) {
    image.payload = JSON.stringify(value);
    assert.match(validateModelStep(draft, 2), /byte array/);
  }
});

test("CPU-only graph requirements keep the selected device visible until the user changes it", async () => {
  const kernelProfile = { version: 1, operators: 256, types: 2, cpuOnly: true };
  assert.ok(isKernelProfile(kernelProfile));
  assert.ok(!isKernelProfile({ ...kernelProfile, cpuOnly: "yes" }));
  assert.ok(!isKernelProfile({ ...kernelProfile, operators: 1 }));
  const draft = onnx();
  draft.onnx.kernelProfile = kernelProfile;
  for (const key of ["requiresGpu", "requiresNpu"]) {
    draft.onnx[key] = true;
    await assert.rejects(() => buildOnnxRequest(draft, taskId, subtaskId, assert.fail), /Choose CPU/);
    assert.equal(draft.onnx[key], true);
    draft.onnx[key] = false;
  }
  assert.deepEqual((await buildOnnxRequest(draft, taskId, subtaskId, upload)).resources, { kernelProfile });
  draft.onnx.fillBindingsViaApi = true;
  const { definition } = await prepareModel(draft, taskId, async () => "public");
  assert.deepEqual(templateDraft({ template: { name: "CPU" }, definition }).onnx.kernelProfile, kernelProfile);
});

test("explicit tensor inference persists its branch count through the template and task forms", async () => {
  const draft = onnx();
  Object.assign(draft.onnx, { partition: true, tensorParallel: true, stageCount: "1" });
  assert.match(validateDraft(draft), /parallel branches/);
  draft.onnx.stageCount = "3";
  const built = await buildOnnxRequest(draft, taskId, subtaskId, upload);
  assert.equal(built.partitioning.tensorParallel, true);
  assert.equal(built.partitioning.requestedStageCount, 3);
  draft.onnx.fillBindingsViaApi = true;
  const parsed = await prepareModel(draft, taskId, async () => "public");
  assert.equal(templateDraft({ template: { name: "A" }, definition: parsed.definition }).onnx.tensorParallel, true);
});

test("ONNX pipeline emits stage budgets, microbatches and an explicit GPU reservation", async () => {
  const draft = onnx();
  draft.onnx.partition = true;
  assert.equal(draft.onnx.stageMiB, "");
  const automatic = await buildOnnxRequest(draft, taskId, subtaskId, upload);
  assert.equal(automatic.partitioning.targetStageMemoryBytes, 0);
  Object.assign(draft.onnx, { stageMiB: "-1", stageCount: "256", microBatches: "17", requiresGpu: true });
  assert.match(validateDraft(draft), /whole number/);
  draft.onnx.stageMiB = "128";
  assert.match(validateDraft(draft), /4,096/);
  draft.onnx.stageCount = "3";
  draft.onnx.inputs[0].payloadType = "Binary";
  const result = await buildOnnxRequest(draft, taskId, subtaskId, upload);
  assert.deepEqual(result.partitioning, { enabled: true, requestedStageCount: 3, microBatchCount: 17, targetStageMemoryBytes: 128 * 1048576 });
  assert.deepEqual(result.resources, { requiresGpu: true });
  assert.equal(result.inference.bindings[0].fileUrl, reference(1, "x", "npy"));
  assert.equal(result.inference.bindings[1].payload, "[[1, 2]]");
});

test("NPU reservations apply only to ONNX inference and never leak into CPU training", async () => {
  for (const fillBindingsViaApi of [false, true]) {
    const request = onnx();
    Object.assign(request.onnx, { requiresNpu: true, fillBindingsViaApi });
    const result = await buildOnnxRequest(request, taskId, subtaskId, upload);
    assert.deepEqual(result.resources, { requiresNpu: true });
    request.onnx.requiresNpu = false;
    assert.equal((await buildOnnxRequest(request, taskId, subtaskId, upload)).resources, undefined);
  }
  const training = onnx("training");
  training.onnx.requiresNpu = true;
  assert.equal((await buildOnnxRequest(training, taskId, subtaskId, upload)).resources, undefined);
});

test("API-bound inference sends no stale manual data and never uploads input files", async () => {
  const draft = onnx();
  draft.onnx.inputs[0].payloadType = "Binary";
  draft.onnx.inputs[1].payload = "secret";
  draft.onnx.fillBindingsViaApi = true;
  draft.onnx.partition = true;
  let uploads = 0;
  const result = await buildOnnxRequest(draft, taskId, subtaskId, (...args) => { uploads++; return upload(...args); });
  assert.equal(uploads, 1);
  assert.equal(result.initialSubtaskId, undefined);
  assert.equal(result.partitioning, undefined);
  assert.ok(result.inference.bindings.every(input => input.payload === null && input.fileUrl === null));
});

test("authenticated artifact references, allowed storage and public models are separate namespaces", () => {
  const address = reference(2, "layer/δ:1", "npy");
  assert.equal(readArtifact(address).inputName, "layer/δ:1");
  assert.equal(artifactName(address), "layer/δ:1.npy");
  for (const bad of [address + "&sig=foo", "//example.com" + address, address + "#x", "/api/tasks/other?a=1"])
    assert.equal(readArtifact(bad), undefined);
  assert.equal(artifactName(modelUrl), model);
  assert.equal(languageModel("https://huggingface.co.example.org/" + model), undefined);
  const blob = "infinitegpu.blob.core.windows.net";
  assert.equal(storageUrl("https://" + blob + "/x?sig=foo").hostname, blob);
  for (const bad of ["https://attacker@" + blob, "http://" + blob, "https://" + blob + ".example.org", "javascript:alert(1)"])
    assert.equal(storageUrl(bad), undefined);
  assert.equal(storageUrl("http://127.0.0.1:10000/devstoreaccount1/test"), undefined);
  assert.ok(storageUrl("http://127.0.0.1:10000/devstoreaccount1/test", true));
  assert.equal(displayMessage("Failed upload ?sig=foo", "safe"), "safe");
  assert.equal(displayMessage("Authorization: Bearer offline", "safe"), "safe");
  assert.equal(displayMessage("My issue.\n at Service.Client", "safe"), "safe");
  assert.equal(displayMessage("pk-12345678-00000000000000000000000000000000", "safe"), "safe");
  assert.equal(displayMessage("Choose a supported model.", "safe"), "Choose a supported model.");
});

test("compact checkpoints and nonterminal activations remain private, while final model files remain visible", () => {
  const row = { status: "Completed", outputArtifacts: [{ tensorName: "updated_weights", training: { encoding: "ort-checkpoint" } }] };
  assert.equal(visibleOutputs(row).length, 1);
  for (const encoding of ["trainable-f32-v1", "global-f32-v1", "unrecognized"])
    assert.equal(visibleOutputs({ ...row, outputArtifacts: [{ training: { encoding } }] }).length, 0);
  assert.equal(visibleOutputs({ ...row, executionSpec: { trainingRound: { isFinal: false }, runMode: "training-aggregate" } }).length, 0);
  assert.equal(visibleOutputs({ ...row, partition: { isTerminal: false } }).length, 0);
  assert.equal(visibleOutputs({ ...row, outputArtifacts: [{ fileUrl: reference(2, "x", "igt") }] }).length, 0);
});

test("subtasks hide stored IGPA files without hiding other downloads", () => {
  const audio = { tensorName: "voice", fileUrl: reference(2, "voice", "wav"), fileFormat: "wav" };
  const outputArtifacts = [
    { tensorName: "activation", fileFormat: "IGPA" },
    { tensorName: "legacy", fileFormat: ".iGpa " },
    { tensorName: "internal.IGPA", fileUrl: "https://example.test/legacy" },
    { tensorName: "unavailable", payloadType: "Binary", fileFormat: "bin", fileUrl: null },
    { tensorName: "activation", fileUrl: "https://example.test/artifact?fileExtension=IGPA&expiry=1" },
    { tensorName: "activation0", fileUrl: reference(2, "activation0", "igpa") },
    { tensorName: "activation1", fileUrl: reference(2, "activation1", "IGPA"), fileFormat: "bin" },
    { tensorName: "activation", fileUrl: "https://example.test/activation.igpa?version=1" },
    audio,
  ];
  assert.deepEqual(visibleOutputs({ status: "Completed", outputArtifacts }), [audio]);
  assert.deepEqual(visibleOutputs({ status: "Completed", outputArtifacts: [] }), []);
});

test("resume requires the complete set of stage adapters and pins the same base revision", () => {
  const task = readTask({ id: taskId, modelUrl, type: "Train", status: 3, subtasksCount: 2, apiKey: "secret" });
  const rows = [0,1].map(index => readSubtask({
    id: crypto.randomUUID(), taskId, status: 3, taskType: 0, partition: { isTerminal: index === 1 },
    executionSpec: { language: { model, revision, index, count: 2, adapterRank: 8, firstLayer: 7 * index, layerCount: 7 } },
    outputArtifacts: [{ tensorName: "adapter", fileUrl: reference(2, "adapter", "safetensors") }, { tensorName: "stage", payload: '{"loss":0.1}' }],
  }));
  assert.equal(task.apiKey, undefined);
  assert.equal(workLabel(rows[1]).detail, "Layers 8–14");
  assert.equal(languageReport(rows[0]).loss, 0.1);
  assert.equal(visibleOutputs(rows[0]).length, 1);
  assert.equal(adapterSource(task, [rows[0], rows[0]]), undefined);
  const adapter = adapterSource(task, rows);
  assert.deepEqual(adapterSource({ ...task, subtasksCount: 3 }, rows), adapter, "exclude replaced attempts");
  assert.equal(adapterSource(task, rows.slice(0, 1)), undefined);
  const inconsistent = structuredClone(rows);
  inconsistent[1].executionSpec.language.count = 3;
  assert.equal(adapterSource(task, inconsistent), undefined);
  const next = initialDraft(adapter, "training");
  next.language.workerCount = "3";
  const request = languageRequest(next, crypto.randomUUID());
  assert.equal(request.resumeFromTaskId, task.id);
  assert.equal(request.revision, revision);
  assert.equal(request.adapterRank, 8);
  assert.equal(request.workerCount, 3);
});

test("progress ignores out-of-order heartbeats, retains streaming text and bounds loss history", () => {
  const subtask = { id: subtaskId, taskId };
  const first = recordProgress(undefined, {
    subtask, progress: 10, lastHeartbeatAtUtc: "2026-01-02T00:00:00Z",
    language: { phase: "inference", text: " time", completed: 1, total: 3 },
  });
  const stale = recordProgress(first, { subtask, progress: 1, lastHeartbeatAtUtc: "2026-01-01T00:00:00Z" });
  assert.equal(stale, first);
  const fresh = recordProgress(first, { subtask, progress: 50, lastHeartbeatAtUtc: "2026-01-03T00:00:00Z" });
  assert.equal(fresh.language.text, " time");
  let value;
  for (let i = 0; i < 80; i++) {
    value = recordProgress(value, { subtask, progress: i, language: { phase: "training", loss: i, completed: i, total: 80 } });
  }
  assert.equal(value.losses.length, 64);
  assert.equal(value.losses.at(-1), 79);
});

test("paging preserves the freshest copy at a moving boundary", () => {
  const data = flattenPages({ pages: [[{ id: 1 }, { id: 2, version: 3 }], [{ id: 2, version: 1 }, { id: 3 }]] });
  assert.deepEqual(data, [{ id: 1 }, { id: 2, version: 3 }, { id: 3 }]);
});

test("legacy link speeds, public pings and theoretical TOPS are never interpreted as measured throughput", () => {
  const before = normalizeHardwareMetrics({
    cpuCores: 8, gpuName: "Example", cpuFrequencyGhz: 4, networkDownlinkMbps: 1000,
    networkLatencyMs: 120, cpuTops: 400, gpuTops: 1000, memoryTotalGb: 32,
  });
  assert.equal(before.measured, false);
  assert.equal(before.cpuCores, 8);
  assert.equal(before.memoryTotalGb, 32);
  assert.equal(before.cpuFrequencyGhz, null);
  assert.equal(before.networkDownlinkMbps, null);
  assert.equal(before.networkLatencyMs, null);
  assert.equal(before.cpuGflops, null);
  assert.equal(before.gpuGflops, null);
});

test("NPU inventory requires a recent host contract with actual EP calibration and preserves absent FP32", () => {
  const base = { npuName: "AMD NPU", npuProvider: "VitisAIExecutionProvider", npuGflops: 30,
    metricsVersion: 2, calibratedAt: "2026-12-21T18:30:00Z" };
  assert.equal(normalizeHardwareMetrics(base).npuName, "AMD NPU");
  assert.equal(normalizeHardwareMetrics(base).npuGflops, 30);
  const quantized = normalizeHardwareMetrics({ ...base, npuGflops: null, npuTops: 50 });
  assert.equal(quantized.npuProvider, base.npuProvider);
  assert.equal(quantized.npuGflops, null);
  for (const invalid of [{ metricsVersion: 1 }, { npuProvider: "CPUExecutionProvider" }, { calibratedAt: null },
    { npuName: "Unknown" }, { npuProvider: null }]) {
    const hardware = normalizeHardwareMetrics({ ...base, ...invalid });
    assert.equal(hardware.npuName, null);
    assert.equal(hardware.npuProvider, null);
    assert.equal(hardware.npuGflops, null);
  }
});

test("ONNX JSON preserves scalar and empty shapes and rejects malformed tensors locally", async () => {
  for (const value of [
    7, false, [], [[1], [2]], { dtype: "bool", shape: [], data: [true] },
    { dtype: "uint8", shape: [1, 0, 3], data: [] },
    { dtype: "bfloat16", shape: [2, 2], data: [1, 2, 3, 4] },
  ]) assert.equal(validJsonTensor(value), true);
  for (const value of [
    null, "tokens", {}, [true, 0], [[1], [2, 3]], { shape: [2], data: [1] },
    { dtype: "int32", data: [0.5] }, { dtype: "uint64", data: [-1] }, { dtype: "complex", data: [1] },
  ]) assert.equal(validJsonTensor(value), false);
  const draft = onnx();
  const raw = '{"dtype":"uint64","data":[18446744073709551615]}';
  draft.onnx.inputs[0].payload = raw;
  const body = await buildOnnxRequest(draft, taskId, subtaskId, upload);
  assert.equal(body.inference.bindings[0].payload, raw);
});

test("hardware measurements preserve real zeros and reject impossible or unavailable values", () => {
  const current = normalizeHardwareMetrics({
    metricsVersion: 2, timestamp: "invalid date", cpuCores: 3.5, cpuGflops: 34.18, gpuGflops: Number.NaN,
    gpuName: "Unknown", memoryTotalGb: 32, memoryAvailableGb: 40, storageTotalGb: 256, storageFreeGb: 0,
    networkDownlinkMbps: "", networkUplinkMbps: -1, networkLatencyMs: 0,
  });
  assert.equal(current.measured, true);
  assert.equal(current.timestamp, null);
  assert.equal(current.cpuCores, null);
  assert.equal(current.cpuGflops, 34.18);
  assert.equal(current.gpuGflops, null);
  assert.equal(current.gpuName, null);
  assert.equal(current.memoryAvailableGb, null);
  assert.equal(current.storageFreeGb, 0);
  assert.equal(current.networkDownlinkMbps, null);
  assert.equal(current.networkUplinkMbps, null);
  assert.equal(current.networkLatencyMs, 0);
});

test("parallel decoder parts have no serial edge, keep their real parent and ignore replaced parts", () => {
  const part = { part: 1, parts: 2, neurons: 64, heads: 1 };
  const nodes = [
    { subtaskId: "encoder", level: 0, predecessors: [] },
    { subtaskId: "a", level: 1, predecessors: ["encoder"], decoder: part },
    { subtaskId: "b", level: 1, predecessors: ["encoder"], decoder: { ...part, part: 2 } },
    { subtaskId: "prior", level: 1, predecessors: [], replacedBy: "b", decoder: { ...part, parts: 4 } },
  ];
  const plan = graphLayout(nodes, [{ id: "b" }, { id: "a" }, { id: "encoder" }]);
  assert.equal(plan.parts, 2);
  assert.deepEqual(plan.ordered.map(r => r.id), ["encoder", "a", "b"]);
  assert.deepEqual(plan.parents("a"), plan.parents("b"));
  const boxes = new Map(plan.ordered.map(({id}, i) =>
    [id, { x: 10, y: i * 50, right: 90, bottom: i * 50 + 25, center: 50 }]));
  assert.deepEqual(routeEdges(plan, boxes, [0, 100]).map(link => link.id), ["encodera", "encoderb"]);
  assert.equal(decoderPart(part).label, "Part 1 of 2");
  assert.equal(decoderPart({ ...part, part: 3 }), undefined);
  assert.equal(decoderDetail(part), "Part 1 of 2 · 1 attention head · 64 channels");
  assert.equal(decoderDetail({ sliceWeightRows: true }), "Reads the model a few rows at a time");
  const solo = graphLayout([{ level: 0, predecessors: [], subtaskId: "one", decoder: { phaseWeights: true } }], [{ id: "one" }]);
  assert.equal(solo.parts, 0);
  assert.equal(solo.sectioned, true);
  assert.equal(solo.byId.size, 1);
});

test("mobile metrics require a matching platform and verified NPU placement", () => {
  const phone = platformOf({ operatingSystem: "android", deviceKind: "phone" });
  assert.equal(tech(phone, true).npuName, "Verified accelerator");
  assert.equal(tech(phone, false).npuName, null);
  assert.equal(tech({ deviceKind: "phone", operatingSystem: "ios" }, true).npuName, null);
  assert.equal(platformOf({ operatingSystem: "windows", deviceKind: "phone" }), undefined);
  assert.equal(platformOf({ operatingSystem: "android", deviceKind: "desktop" }), undefined);
  function tech(platform, verified) {
    return normalizeHardwareMetrics({
      metricsVersion: 2, calibratedAt: "2026-12-21T18:30:00Z", npuProvider: "QNNExecutionProvider",
      npuName: "Verified accelerator", npuVerified: verified,
    }, platform);
  }
});
