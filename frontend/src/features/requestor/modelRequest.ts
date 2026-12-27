import type { ModelField, ModelRequest, ModelSignature, RunInputs, TemplateDefinition, TemplateDetails } from "../access/contracts.ts";
import { acceptsImageOrPrompt } from "../access/inputExamples.ts";
import { graphResources, initialDraft, newOutput, newTensor, partitioning, type FieldValue, type RequestDraft, type TensorOutput,
  type TensorSource } from "./requestDraft.ts";
import { generationLimit, type TaskLimits } from "./taskLimits.ts";
import { jsonLineText } from "./dataset.ts";
import { adapterDraft } from "./adapterLayout.ts";
import { extension, validateStep } from "./requestValidation.ts";
import { pipelinePartition } from "./pipelinePartition.ts";
import { inspectedImage } from "../../shared/encodedImage.ts";

export function isTemplate(draft: RequestDraft) {
  return draft.mode === "inference" && !draft.language.adapter && draft.onnx.fillBindingsViaApi;
}
export function universal(draft: RequestDraft) { return draft.mode === "inference" && !draft.language.adapter; }
export function generative(signature: ModelSignature) {
  return ["text-generation", "image-to-text", "image-text-to-text", "video-text-to-text", "text2text-generation", "translation", "summarization", "automatic-speech-recognition"].includes(signature.pipeline ?? "");
}

// PipelineBundle.RequiredRam and ModelRunWriter include model files, working space and
// the item's uploads. Dispatch currently allocates up to 80% of shared capacity.
export function singlePcCapacity(model: ModelSignature, values: Record<string, FieldValue>) {
  const bytes = model.modelBytes;
  if (model.source !== "pipeline" || model.distributed || !bytes || !Number.isSafeInteger(bytes) || bytes < 0) return;
  const uploads = model.inputs.reduce((sum, field) => sum + (values[field.name]?.file?.size ?? 0), 0);
  const wholeGiB = (required: number) => Math.ceil(required / 0.8 / 2 ** 30);
  return {
    ramGiB: wholeGiB(1536 * 2 ** 20 + Math.floor(bytes * 1.5) + uploads),
    diskGiB: wholeGiB(256 * 2 ** 20 + bytes + uploads),
  };
}

const kind = (field: ModelField) => field.kind === "text" ? "Text" : field.kind === "json" ? "Json" : "Binary";
const modality = (type: TensorSource["payloadType"]) => type === "Text" ? "text" : type === "Json" ? "json" : "binary";
const fieldValue = (field: ModelField): FieldValue => ({
  text: field.fixed == null ? "" : field.kind === "text" ? String(field.fixed) : JSON.stringify(field.fixed),
  fixed: field.fixed != null,
});

export function templateDraft(editing?: TemplateDetails) {
  const draft = initialDraft();
  draft.onnx.fillBindingsViaApi = true;
  if (!editing) return draft;
  const { definition: model, template } = editing;
  draft.name = template.name;
  draft.target = model.target === "Personal" ? "personal" : model.target === "Mixed" ? "mixed" : "network";
  draft.source = model.source === "onnx" ? "onnx" : "language";
  draft.inference = {
    keyId: template.keyId ?? "", maxItems: String(model.maxItems), ceiling: String(model.maxCostUsd ?? ""),
    pipeline: model.pipeline ?? "", storedModel: model.source === "onnx" ? model.model : undefined,
    savedDefinition: model, componentPins: model.componentPins, adapter: model.adapter && adapterDraft(model.adapter),
    guidance: model.source === "pipeline" ? model.partitioning?.guidance : undefined,
    values: Object.fromEntries(model.inputs.map(f => [f.name, fieldValue(f)])),
  };
  if (model.source !== "onnx") {
    draft.language = { ...draft.language, model: model.model, revision: model.revision ?? "",
      maxNewTokens: String(model.maxNewTokens ?? 128), contextTokens: String(model.contextTokens || ""),
      workerCount: String(model.partitioning?.requestedStageCount || model.workerCount || "") };
  } else {
    const plan = model.partitioning;
    draft.onnx = { ...draft.onnx, requiresGpu: !!model.resources?.requiresGpu, requiresNpu: !!model.resources?.requiresNpu,
      kernelProfile: model.resources?.kernelProfile,
      partition: !!plan?.enabled, microBatches: String(plan?.microBatchCount ?? 1), stageCount: String(plan?.requestedStageCount || ""),
      tensorParallel: plan?.tensorParallel,
      stageMiB: plan?.targetStageMemoryBytes ? String(plan.targetStageMemoryBytes / 1048576) : "",
      inputs: model.inputs.map(f => ({ ...newTensor(f.name), fixed: f.fixed != null, payloadType: kind(f),
        ...(inspectedImage(f, model.resources?.kernelProfile) && { encodedImage: true as const }),
        dataType: f.dataType, shape: f.shape, payload: fieldValue(f).text })),
      outputs: model.outputs.map(f => ({ ...newOutput(f.name), payloadType: kind(f),
        dataType: f.dataType, shape: f.shape, fileFormat: f.format ?? "npy" })),
    };
  }
  return draft;
}

export function maximumItems(draft: RequestDraft) {
  if (draft.source === "onnx") return draft.onnx.partition ? 1 : draft.limits.onnx.maxItems;
  if (draft.inference.signature?.source === "language")
    return Math.max(1, Math.min(draft.limits.language.maxInferenceSequences, Math.floor(draft.limits.language.maxNewTokens / Number(draft.language.maxNewTokens || 1))));
  return draft.limits.pipelines.maxItems;
}

export function validateTemplateLimits(draft: RequestDraft) {
  const { ceiling, maxItems } = draft.inference;
  const max = maximumItems(draft);
  if (!Number.isInteger(+maxItems) || +maxItems < 1 || +maxItems > max)
    return `Choose between 1 and ${max} items per API call.`;
  if (draft.target !== "personal" && ceiling && (!Number.isFinite(+ceiling) || +ceiling < 0.000000000001 || +ceiling > 100000))
    return "Choose a positive USD limit up to 100,000 or leave it blank.";
}

const utf8 = new TextEncoder();

function validateWordBoxes(value: unknown, limits: TaskLimits["pipelines"]) {
  if (!Array.isArray(value) || !value.length || value.length > limits.maxWordBoxes)
    return `Enter 1 to ${limits.maxWordBoxes} word boxes in reading order.`;
  for (const [index, pair] of value.entries()) {
    const label = `Word box ${index + 1}`;
    if (!Array.isArray(pair) || pair.length !== 2)
      return `${label} needs a word and a box.`;
    const [word, box] = pair;
    if (typeof word !== "string" || !word.trim() || utf8.encode(word).length > limits.maxWordBytes)
      return `${label} needs a non-empty word of up to ${limits.maxWordBytes} UTF-8 bytes.`;
    if (!Array.isArray(box) || box.length !== 4 || box.some(n => !Number.isInteger(n) || n < 0 || n > 1000))
      return `${label} needs four whole numbers from 0 to 1,000.`;
    if (box[0] > box[2] || box[1] > box[3])
      return `${label} must run from the top left to the bottom right.`;
  }
}

function validateField(field: ModelField, entry: FieldValue | undefined, template: boolean, limits: TaskLimits["pipelines"]) {
  if (template && !entry?.fixed) return;
  if (field.kind === "image" || field.kind === "audio" || field.kind === "binary") {
    const file = entry?.file;
    if (!file) return field.optional ? undefined : `Select a file for ${field.name}.`;
    if (file.size === 0 || file.size > (field.maxBytes ?? 256 * 1048576)) return `Check the file size for ${field.name}.`;
    if (field.format && !field.format.split(",").includes(extension(file))) return `Choose a supported file for ${field.name}.`;
    return;
  }
  const text = entry?.text ?? "";
  if (!text.trim()) return field.optional && !entry?.fixed ? undefined : `Enter a value for ${field.name}.`;
  if (field.maxBytes && utf8.encode(text).byteLength > field.maxBytes) return `Shorten ${field.name} to ${field.maxBytes} UTF-8 bytes.`;
  if (field.kind === "json") {
    let value: unknown;
    try { value = JSON.parse(text); } catch { return `Enter valid JSON for ${field.name}.`; }
    if (value == null) return `Enter a non-null value for ${field.name}.`;
    if (field.name === "word_boxes") return validateWordBoxes(value, limits);
    if (field.name === "labels" && (!Array.isArray(value) || !value.length || value.length > limits.maxLabels ||
      value.some(v => typeof v !== "string" || !v.trim() || v.length > limits.maxLabelCharacters))) return `Enter 1 to ${limits.maxLabels} labels of up to ${limits.maxLabelCharacters} characters.`;
  }
}

export function validateModelStep(draft: RequestDraft, step: number) {
  if (draft.mode === "training" && draft.source === "onnx" && step === 2)
    return validateStep(draft, 2) || validateStep(draft, 3);
  if (!universal(draft)) return validateStep(draft, step);
  const template = isTemplate(draft);
  if (step === 1) {
    if (template && !draft.name.trim()) return "Name your template.";
    if (draft.name.length > 128) return "Shorten the name to 128 characters.";
    return validateStep(draft, step);
  }
  if (step === 3) return template ? validateTemplateLimits(draft) : undefined;
  if (draft.source === "onnx") {
    if (draft.onnx.inputs.length > 128 || draft.onnx.outputs.length > 128) return "Use up to 128 input and output fields.";
    return validateStep(draft, 2) || validateStep(draft, 3);
  }
  const { signature, values } = draft.inference;
  if (!signature) return "Inspect the model before choosing inputs.";
  if (!template && signature.source === "language") {
    const error = validateStep(draft, 2);
    if (error) return error;
    const max = signature.inputs[0]?.maxBytes;
    if (max && prompts(draft).some(value => utf8.encode(value).length > max))
      return `Shorten each prompt to ${max} UTF-8 bytes.`;
    return;
  }
  for (const field of signature.inputs) {
    const error = validateField(field, values[field.name], template, draft.limits.pipelines);
    if (error) return error;
  }
  if (!template && acceptsImageOrPrompt(signature) && !values.image?.file && !values.prompt?.text.trim())
    return "Enter a prompt or choose an image.";
  if (signature.source === "pipeline" && signature.distributed) {
    const count = +draft.language.workerCount;
    if (!Number.isInteger(count) || count < 0 || count > draft.limits.pipelines.maxStages)
      return "Check the number of partitions.";
  }
  if (generative(signature)) {
    const { maxNewTokens, workerCount, contextTokens } = draft.language;
    const max = generationLimit(draft.limits, signature.source === "language");
    if (!Number.isInteger(+maxNewTokens) || +maxNewTokens < 1 || +maxNewTokens > max)
      return `Generate between 1 and ${max.toLocaleString("en-US")} tokens.`;
    if (signature.source === "language" && signature.distributed && (!Number.isInteger(+workerCount) || +workerCount < 0 || +workerCount > draft.limits.language.maxWorkers ||
        !Number.isInteger(+contextTokens) || +contextTokens < 0 || +contextTokens > draft.limits.language.maxContext ||
        (+contextTokens !== 0 && +contextTokens < +maxNewTokens))) return "Check the device count and context length.";
  }
}

function prompts(draft: RequestDraft) {
  const { jsonLines, prompt } = draft.language;
  return jsonLines ? prompt.split("\n").flatMap((line, i) => line.trim() ? [jsonLineText(line, i + 1)] : []) : [prompt];
}

export type UploadInput = (file: File, name: string, model: boolean) => Promise<string>;
export type Prepared = { definition: TemplateDefinition; request?: ModelRequest };

function tensorField(row: TensorSource | TensorOutput): ModelField {
  const field: ModelField = { name: row.tensorName, kind: modality(row.payloadType), dataType: row.dataType, shape: row.shape };
  if ("fileFormat" in row && row.payloadType === "Binary") field.format = row.fileFormat;
  return field;
}

export async function prepareModel(draft: RequestDraft, taskId: string, upload: UploadInput): Promise<Prepared> {
  const { inference, onnx, language } = draft;
  const template = isTemplate(draft);
  const name = draft.name.trim() || undefined;
  let definition: TemplateDefinition;
  const inputs: RunInputs = Object.create(null);
  if (draft.source === "onnx") {
    const model = onnx.model ? await upload(onnx.model, "model", true) : inference.storedModel;
    if (!model) throw new Error("Choose an ONNX file.");
    const saved = inference.savedDefinition?.model === model ? inference.savedDefinition : undefined;
    const fields = (rows: (TensorSource | TensorOutput)[], original?: ModelField[]) => rows.map(row => {
      const field = tensorField(row);
      if ("file" in row && inspectedImage(row, onnx.kernelProfile)) field.encodedImage = true;
      const old = original?.find(f => f.name === field.name &&
        (f.kind === field.kind || (field.kind === "binary" && (f.kind === "audio" || f.kind === "image"))));
      if (!old) return field;
      const restored = { ...old, ...field, kind: old.kind, fixed: undefined };
      if (!field.encodedImage) delete restored.encodedImage;
      return restored;
    });
    const plan = partitioning(onnx);
    const sameDevice = !!saved?.resources?.requiresGpu === onnx.requiresGpu &&
      !!saved?.resources?.requiresNpu === onnx.requiresNpu;
    definition = { source: "onnx", model, inputs: fields(onnx.inputs, saved?.inputs), outputs: fields(onnx.outputs, saved?.outputs),
      partitioning: plan && { ...plan, warmReplicaCount: saved?.partitioning?.warmReplicaCount }, maxItems: 1,
      resources: saved && sameDevice ? saved.resources : graphResources(onnx) };
    for (const [i, row] of onnx.inputs.entries()) {
      if (template && !row.fixed) continue;
      const value = row.payloadType === "Binary" ? await upload(row.file!, row.tensorName, false) :
        row.payloadType === "Json" ? JSON.parse(row.payload) : row.payload;
      if (template) definition.inputs[i].fixed = value;
      else inputs[row.tensorName] = value;
    }
  } else {
    const signature = inference.signature!;
    const { source, model, revision, pipeline, outputs, distributed } = signature;
    const partition = pipelinePartition(draft, signature);
    definition = { source, model, revision, pipeline, outputs, maxItems: 1,
      ...(partition && { partitioning: partition }),
      ...(signature.componentPins && { componentPins: signature.componentPins }),
      ...(signature.adapter && { adapter: signature.adapter }),
      precision: model === inference.savedDefinition?.model ? inference.savedDefinition.precision : undefined,
      inputs: signature.inputs.map(f => ({ ...f, fixed: undefined })),
      maxNewTokens: generative(signature) ? +language.maxNewTokens : Math.min(128, draft.limits.pipelines.maxNewTokens),
      contextTokens: source === "language" && distributed ? +language.contextTokens : 0, workerCount: distributed ? +language.workerCount : 1 };
    if (source === "language" && !template) {
      const items = prompts(draft).map(prompt => ({ prompt }));
      definition.maxItems = items.length;
      const run = items.length === 1 ? { inputs: items[0] } : { items };
      return { definition, request: { taskId, name, definition, run } };
    }
    for (const field of definition.inputs) {
      const entry = inference.values[field.name];
      if (!entry || (template && !entry.fixed) || (!entry.file && !entry.text.trim())) continue;
      const value = entry.file ? await upload(entry.file, field.name, false)
        : field.kind === "json" ? JSON.parse(entry.text) : entry.text;
      if (template) field.fixed = value;
      else inputs[field.name] = value;
    }
  }
  return template ? { definition } : { definition, request: { taskId, name, definition, run: { inputs } } };
}
