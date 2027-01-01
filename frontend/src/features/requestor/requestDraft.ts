import { defaultTaskLimits, type TaskLimits } from "./taskLimits.ts";
import type { RunTarget } from "./runTarget.ts";
import type { AdapterSource, DistributedTraining, LanguageTaskRequest, Partitioning, RequestorInferencePayloadType } from "./types.ts";
import type { MediaDraft } from "./mediaProcessor.ts";
import type { TextDraft } from "./textProcessor.ts";
import type { GenerationDraft } from "./generation.ts";
import { RequestorTaskType } from "./types.ts";
import type { ModelField, ModelSignature as InspectedModel, TemplateDefinition } from "../access/contracts.ts";
import type { TrainingObjective } from "../../shared/services/DesktopBridge.ts";
import type { KernelProfile } from "../../shared/kernelProfile.ts";
import { inspectedImage } from "../../shared/encodedImage.ts";
import { checkOnnxPorts } from "../../shared/onnxPorts.ts";
import type { AdapterDraft } from "./adapterLayout.ts";

export type Mode = "training" | "inference";
export type Source = "onnx" | "language";
export type TensorSource = {
  shared?: boolean;
  encodedImage?: true;
  id: string;
  tensorName: string;
  payloadType: RequestorInferencePayloadType;
  payload: string;
  file: File | null;
  fixed?: boolean;
  dataType?: string;
  shape?: number[];
};

export type TensorOutput = {
  id: string;
  tensorName: string;
  payloadType: RequestorInferencePayloadType;
  fileFormat: string;
  video?: boolean;
  dataType?: string;
  shape?: number[];
};

export interface LanguageDraft {
  model: string;
  revision: string;
  prompt: string;
  file?: File;
  jsonLines: boolean;
  sequencesPerStep: string;
  maxTrainingSteps: string;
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
  kernelProfile?: KernelProfile;
  trainingSource?: {
    kind: TrainingObjective["kind"];
    hub?: boolean;
    frozen?: "automatic" | "adapter" | "explicit";
    baseModel?: string;
    adapterScale?: string;
    module?: boolean;
    checkpoint?: string;
    split?: "inputs" | "layers" | "tensor";
    output?: string;
    target?: string;
    call?: string;
    parameters?: string;
    prepared?: { objective: TrainingObjective; sourceSha256: string; frozenBytes?: number };
  };
  optimizer: File | null;
  checkpoint: File | null;
  evalModel: File | null;
  inputs: TensorSource[];
  targets: TensorSource[];
  outputs: TensorOutput[];
  fillBindingsViaApi: boolean;
  partition: boolean;
  tensorParallel?: boolean;
  stageCount: string;
  stageMiB: string;
  microBatches: string;
  workerCount: string;
  epochs: string;
  batchSize: string;
  sampleCount: string;
  accumulation: string;
  learningRate: string;
  localEpochs: string;
  strategy: DistributedTraining["aggregationStrategy"];
}

export interface RequestDraft {
  limits: TaskLimits;
  target: RunTarget;
  name: string;
  mode: Mode;
  source: Source;
  language: LanguageDraft;
  onnx: OnnxDraft;
  inference: {
    pipeline: string;
    signature?: InspectedModel;
    guidance?: Partitioning["guidance"];
    values: Record<string, FieldValue>;
    storedModel?: string;
    graphFile?: string;
    capture?: boolean;
    call?: string;
    generation?: GenerationDraft;
    processor?: TextDraft;
    media?: MediaDraft;
    operation?: "encode" | "decode";
    programFile?: string;
    adapter?: AdapterDraft;
    library?: { task: string; className: string };
    componentPins?: Record<string, string>;
    savedDefinition?: TemplateDefinition;
    toolPolicy?: TemplateDefinition["toolPolicy"];
    allowTools?: boolean;
    maxItems: string;
    ceiling: string;
    keyId: string;
  };
}

export interface FieldValue { text: string; file?: File | null; fixed?: boolean }

/** Delivery choices survive a different model. Its executable and private inputs do not. */
export function newModelSelection({ maxItems, ceiling, keyId }: RequestDraft["inference"],
  pipeline = ""): RequestDraft["inference"] {
  return { maxItems, ceiling, keyId, pipeline, capture: false, values: {} };
}

/** A graph identity includes the imported package, its port bindings and its negotiated kernels. */
export function clearBindings(onnx: OnnxDraft): OnnxDraft {
  const { trainingSource } = onnx;
  return { ...onnx, kernelProfile: undefined, inputs: [], targets: [], outputs: [], sampleCount: "",
    trainingSource: trainingSource && { ...trainingSource, prepared: undefined } };
}

export function changeModelSource(draft: RequestDraft, source: Source,
  trainingSource?: OnnxDraft["trainingSource"]): RequestDraft {
  return { ...draft, source, inference: newModelSelection(draft.inference),
    onnx: { ...clearBindings(draft.onnx), model: null, optimizer: null, checkpoint: null, evalModel: null,
      trainingSource } };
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

export function renameTensor(row: TensorSource | TensorOutput, tensorName: string) {
  const changed = "file" in row && row.encodedImage && row.tensorName !== tensorName;
  return { tensorName, shared: undefined, ...(changed && {
    encodedImage: undefined, dataType: undefined, shape: undefined, file: null, payload: "", fixed: false,
  }) };
}

export function initialDraft(adapter?: AdapterSource, mode: Mode = "inference"): RequestDraft {
  return {
    name: "",
    target: "network",
    limits: defaultTaskLimits,
    mode,
    source: "language",
    inference: { pipeline: "", values: {}, maxItems: "1", ceiling: "", keyId: "" },
    language: {
      model: adapter?.model ?? "HuggingFaceTB/SmolLM2-135M",
      revision: adapter?.revision ?? "",
      prompt: "",
      jsonLines: false,
      sequencesPerStep: "1",
      maxTrainingSteps: "100",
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
      partition: false,
      stageCount: "",
      stageMiB: "",
      microBatches: "1",
      workerCount: "1",
      epochs: "1",
      batchSize: "",
      sampleCount: "",
      accumulation: "1",
      learningRate: "",
      localEpochs: "1",
      strategy: "local-sgd",
    },
  };
}

type TensorInfo = Pick<ModelField, "name" | "dataType" | "shape" | "encodedImage"> & { shared?: boolean };
interface ModelSignature { inputs: TensorInfo[]; outputs: TensorInfo[]; kernelProfile?: KernelProfile }

/** Training labels are inputs to TrainStep. Its first output is the loss. */
export function inferTensors(mode: Mode, graph?: ModelSignature, objective?: TrainingObjective) {
  if (graph) {
    checkOnnxPorts(graph.inputs);
    checkOnnxPorts(graph.outputs);
  }
  const inputs = graph?.inputs.map(input => input.name) ?? [];
  if (mode === "inference") {
    return {
      kernelProfile: graph?.kernelProfile,
      inputs: (inputs.length ? inputs : [""]).map((name, i) => {
        const port = graph?.inputs[i];
        const encoded = inspectedImage(port, graph?.kernelProfile);
        return { ...newTensor(name, encoded), dataType: port?.dataType, shape: port?.shape,
          ...(encoded && { encodedImage: true as const }) };
      }),
      targets: [],
      outputs: graph?.outputs.length ? graph.outputs.map(output => ({ ...newOutput(output.name),
        dataType: output.dataType, shape: output.shape })) : [newOutput()],
    };
  }
  if (objective && graph) {
    const training = graph.inputs.map(({ name, dataType, shape, shared }) =>
      ({ ...newTensor(name, true), dataType, shape, shared }));
    return {
      inputs: training.filter(port => port.tensorName !== objective.target),
      targets: training.filter(port => port.tensorName === objective.target),
      outputs: [],
    };
  }
  const rows = graph?.inputs.filter(input => !input.shared).map(input => input.name) ?? inputs;
  const labels = rows.filter(name => /(^|[/._-])(labels?|targets?|y_true|ground_truth|y)$/i.test(name));
  const targets = labels.length && labels.length < rows.length
    ? labels
    : rows.length > 1 ? rows.slice(-1) : rows.length === 1 && graph?.outputs.length ? [] : [""];
  const features = inputs.filter(name => !targets.includes(name));
  return {
    inputs: (features.length ? features : [""]).map(name => {
      const port = graph?.inputs.find(item => item.name === name);
      return { ...newTensor(name, true), ...(port?.shared && { shared: true, shape: port.shape, dataType: port.dataType }) };
    }),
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
  if (Number(onnx.workerCount) <= 1 || trainingPartition(onnx)) return;
  return {
    enabled: true,
    workerCount: Number(onnx.workerCount),
    localEpochs: onnx.strategy === "synchronous-sgd" ? 1 : Number(onnx.localEpochs),
    aggregationStrategy: onnx.strategy,
  };
}

export function trainingPartition(onnx: OnnxDraft) {
  const split = onnx.trainingSource?.split;
  const replicas = split === "inputs" && !!onnx.trainingSource?.frozen;
  if (!replicas && split !== "layers" && split !== "tensor") return;
  return {
    enabled: true as const, targetStageMemoryBytes: Number(onnx.stageMiB) * 1024 * 1024,
    requestedStageCount: replicas ? 1 : Number(onnx.stageCount), microBatchCount: Number(onnx.microBatches),
  };
}

export function graphResources({ kernelProfile }: OnnxDraft, saved?: TemplateDefinition["resources"]) {
  const limits: NonNullable<TemplateDefinition["resources"]> = {};
  if (saved) {
    for (const key of ["ramBytes", "diskBytes", "minimumComputeTops", "minimumNetworkMbps", "safetyFactor"] as const) {
      if (saved[key] != null) limits[key] = saved[key];
    }
  }
  if (kernelProfile) limits.kernelProfile = kernelProfile;
  return Object.keys(limits).length ? limits : undefined;
}

export function partitioning(onnx: OnnxDraft) {
  if (!onnx.partition) return;
  return {
    enabled: true as const,
    ...(onnx.tensorParallel && { tensorParallel: true }),
    targetStageMemoryBytes: Number(onnx.stageMiB) * 1024 * 1024,
    requestedStageCount: Number(onnx.stageCount),
    microBatchCount: Number(onnx.microBatches),
  };
}
