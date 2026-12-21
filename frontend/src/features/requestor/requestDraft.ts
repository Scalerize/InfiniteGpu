import type { AdapterSource, DistributedTraining, LanguageTaskRequest, RequestorInferencePayloadType } from "./types.ts";
import { RequestorTaskType } from "./types.ts";

export type Mode = "training" | "inference";
export type Source = "onnx" | "language";
export type TensorSource = {
  id: string;
  tensorName: string;
  payloadType: RequestorInferencePayloadType;
  payload: string;
  file: File | null;
};

export type TensorOutput = {
  id: string;
  tensorName: string;
  payloadType: RequestorInferencePayloadType;
  fileFormat: string;
};

export interface LanguageDraft {
  model: string;
  revision: string;
  prompt: string;
  file?: File;
  jsonLines: boolean;
  sequencesPerStep: string;
  workerCount: string;
  maxNewTokens: string;
  contextTokens: string;
  epochs: string;
  adapterRank: string;
  learningRate: string;
  adapter?: AdapterSource;
}

export interface OnnxDraft {
  model: File | null;
  optimizer: File | null;
  checkpoint: File | null;
  evalModel: File | null;
  inputs: TensorSource[];
  targets: TensorSource[];
  outputs: TensorOutput[];
  fillBindingsViaApi: boolean;
  requiresGpu: boolean;
  requiresNpu: boolean;
  partition: boolean;
  stageCount: string;
  stageMiB: string;
  microBatches: string;
  workerCount: string;
  epochs: string;
  batchSize: string;
  accumulation: string;
  learningRate: string;
  localEpochs: string;
  strategy: DistributedTraining["aggregationStrategy"];
}

export interface RequestDraft {
  name: string;
  mode: Mode;
  source: Source;
  language: LanguageDraft;
  onnx: OnnxDraft;
}

export const newTensor = (name = "", binary = false): TensorSource => ({
  id: crypto.randomUUID(),
  tensorName: name,
  payloadType: binary ? "Binary" : "Json",
  payload: "",
  file: null,
});

export const newOutput = (name = ""): TensorOutput => ({
  id: crypto.randomUUID(), tensorName: name, payloadType: "Json", fileFormat: "npy",
});

export function initialDraft(adapter?: AdapterSource, mode: Mode = "inference"): RequestDraft {
  return {
    name: "",
    mode,
    source: adapter ? "language" : "onnx",
    language: {
      model: adapter?.model ?? "HuggingFaceTB/SmolLM2-135M",
      revision: adapter?.revision ?? "",
      prompt: "",
      jsonLines: false,
      sequencesPerStep: "1",
      workerCount: "",
      maxNewTokens: "1",
      contextTokens: "",
      epochs: "1",
      adapterRank: String(adapter?.rank ?? 4),
      learningRate: "0.01",
      adapter,
    },
    onnx: {
      model: null, optimizer: null, checkpoint: null, evalModel: null,
      inputs: [], targets: [], outputs: [],
      fillBindingsViaApi: false,
      requiresGpu: false,
      requiresNpu: false,
      partition: false,
      stageCount: "",
      stageMiB: "2048",
      microBatches: "1",
      workerCount: "1",
      epochs: "1",
      batchSize: "",
      accumulation: "1",
      learningRate: "",
      localEpochs: "1",
      strategy: "local-sgd",
    },
  };
}

interface ModelSignature {
  inputs: Array<{ name: string }>;
  outputs: Array<{ name: string }>;
}

/** Training labels are inputs to TrainStep. Its first output is the loss. */
export function inferTensors(mode: Mode, graph?: ModelSignature) {
  const inputs = graph?.inputs.map(input => input.name) ?? [];
  if (mode === "inference") {
    return {
      inputs: (inputs.length ? inputs : [""]).map(name => newTensor(name)),
      targets: [],
      outputs: graph?.outputs.length ? graph.outputs.map(output => newOutput(output.name)) : [newOutput()],
    };
  }
  const labels = inputs.filter(name => /(^|[/._-])(labels?|targets?|y_true|ground_truth|y)$/i.test(name));
  const targets = labels.length && labels.length < inputs.length
    ? labels
    : inputs.length > 1 ? inputs.slice(-1) : [""];
  const features = inputs.filter(name => !targets.includes(name));
  return {
    inputs: (features.length ? features : [""]).map(name => newTensor(name, true)),
    targets: targets.map(name => newTensor(name, true)),
    outputs: [],
  };
}

export function languageRequest(draft: RequestDraft, taskId: string, previewRevision?: string): LanguageTaskRequest {
  const { name, language: text, mode } = draft;
  return {
    taskId,
    name: name.trim() || undefined,
    model: text.model.trim(),
    revision: previewRevision ?? (text.revision.trim().toLowerCase() || undefined),
    prompt: mode === "training" && text.file ? "" : text.prompt,
    workerCount: Number(text.workerCount),
    contextTokens: Number(text.contextTokens),
    resumeFromTaskId: text.adapter?.taskId,
    ...(mode === "training"
      ? {
          type: RequestorTaskType.Train,
          adapterRank: Number(text.adapterRank),
          epochs: Number(text.epochs),
          learningRate: Number(text.learningRate),
          sequencesPerStep: Number(text.sequencesPerStep),
          jsonLines: text.jsonLines,
          datasetBytes: text.file?.size,
        }
      : { type: RequestorTaskType.Inference, maxNewTokens: Number(text.maxNewTokens),
          ...(text.jsonLines && { jsonLines: true }) }),
  };
}

export function distributed(onnx: OnnxDraft): DistributedTraining | undefined {
  if (Number(onnx.workerCount) <= 1) return;
  return {
    enabled: true,
    workerCount: Number(onnx.workerCount),
    localEpochs: onnx.strategy === "synchronous-sgd" ? 1 : Number(onnx.localEpochs),
    aggregationStrategy: onnx.strategy,
  };
}

export function partitioning(onnx: OnnxDraft) {
  if (!onnx.partition || onnx.fillBindingsViaApi) return;
  return {
    enabled: true as const,
    targetStageMemoryBytes: Number(onnx.stageMiB) * 1024 * 1024,
    requestedStageCount: Number(onnx.stageCount),
    microBatchCount: Number(onnx.microBatches),
  };
}
