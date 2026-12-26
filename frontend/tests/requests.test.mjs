import test from "node:test";
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { initialDraft, inferTensors, languageRequest, newTensor } from "../src/features/requestor/requestDraft.ts";
import { prepareModel, singlePcCapacity, templateDraft, validateModelStep } from "../src/features/requestor/modelRequest.ts";
import { exampleInputs } from "../src/features/access/inputExamples.ts";
import { validateDraft, validateStep } from "../src/features/requestor/requestValidation.ts";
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
import { normalizeHardwareMetrics, normalizeSharingStatus } from "../src/shared/services/DesktopBridge.ts";
import { validJsonTensor } from "../src/features/requestor/jsonTensor.ts";

const taskId = crypto.randomUUID();
const subtaskId = crypto.randomUUID();
const model = "HuggingFaceTB/SmolLM2-135M";
const revision = "a".repeat(40);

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
