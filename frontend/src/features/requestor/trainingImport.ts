import { queryOptions, type QueryClient } from "@tanstack/react-query";
import { DesktopBridge, verifyTraining, type OnnxModelParseResult, type TrainingObjective,
  type PreparedTraining, type TrainingImport } from "../../shared/services/DesktopBridge";
import { host } from "../../shared/host";
import { readPythonModel, type PythonRequest } from "./pythonSession";
import { desktopImport } from "./importGraph";
import { reviewedWeights, weightNames } from "./trainingWeights";
import { moduleCheckpoint } from "./hubSelector";
import { trainingGoal } from "./modelCall";
import { inferTensors, trainingPartition, type OnnxDraft, type RequestDraft } from "./requestDraft";

const models = new WeakMap<File, string>();

/** Two file objects with the same display name, size and timestamp may have different model graphs. */
export function trainingSignature(file: File) {
  let key = models.get(file);
  if (!key) {
    key = crypto.randomUUID();
    models.set(file, key);
  }
  return queryOptions({
    queryKey: ["local-training-signature", key],
    queryFn: ({ signal }) => DesktopBridge.parseOnnxModel(file, signal, true),
    networkMode: "always",
    staleTime: Infinity,
    gcTime: 0,
    retry: false,
  });
}

function objectiveFor(settings: NonNullable<OnnxDraft["trainingSource"]>, graph: OnnxModelParseResult): TrainingObjective {
  const available = new Set(graph.parameters);
  if (!available.size) throw new Error("No trainable FP32 weights were found. Try a different model or prepared files.");
  const output = settings.output || graph.outputs[0]?.name;
  if (!output || !graph.outputs.some(value => value.name === output)) throw new Error("Select a model output to train.");
  const names = weightNames(settings.parameters);
  if (new Set(names).size !== names.length || names.some(name => !available.has(name)))
    throw new Error("Use one weight name per line and check the names against the selected model.");
  const { kind } = settings;
  let target: string | undefined;
  if (kind !== "loss") {
    const taken = new Set([...graph.inputs, ...graph.outputs].map(p => p.name));
    target = kind === "mse" ? "target" : "labels";
    while (taken.has(target) || available.has(target)) target = "_" + target;
  }
  return { kind, output, target, parameters: names.length ? names : [...available] };
}

function options(draft: RequestDraft, taskId: string) {
  return { taskId, maxModelMiB: draft.limits.onnx.maxModelMiB, personal: draft.target === "personal",
    ...(draft.onnx.trainingSource?.module && draft.onnx.trainingSource.checkpoint !== undefined && {
      checkpoint: moduleCheckpoint(draft.onnx.trainingSource.checkpoint),
      maxExternalModelGiB: draft.limits.onnx.maxExternalModelGiB,
    }) };
}

async function hubTraining(draft: RequestDraft, request: TrainingImport, signal: AbortSignal) {
  const { language, inference: { library } } = draft;
  const settings = draft.onnx.trainingSource!;
  const result = await desktopImport<PreparedTraining>("runtime:prepareHubTraining", {
    ...request, maxExternalModelGiB: draft.limits.onnx.maxExternalModelGiB,
    hub: { model: language.model.trim(), revision: language.revision.trim().toLowerCase() || undefined,
      frozen: settings.frozen, baseModel: settings.frozen === "adapter" ? settings.baseModel?.trim() : undefined,
      adapterScale: settings.frozen === "adapter" ? Number(settings.adapterScale ?? 1) : undefined,
      libraryTask: library?.task, className: library?.className,
      call: settings.call?.trim() || undefined },
  }, signal);
  return verifyTraining(result, request);
}

export async function prepareTraining(draft: RequestDraft, taskId: string, client: QueryClient, signal: AbortSignal) {
  const { model, trainingSource } = draft.onnx;
  if (trainingSource?.module) {
    const request: TrainingImport = { ...options(draft, taskId), objective: { kind: "loss", output: "loss", parameters: [] } };
    const delegation: PythonRequest | undefined = host.pythonDelegation && !request.checkpoint && draft.mode === "training"
      ? { version: 1, mode: "training", taskId, target: draft.target, name: draft.name.trim() } : undefined;
    const prepared = await desktopImport<PreparedTraining>("runtime:prepareModuleTraining",
      { ...request, ...(delegation && { delegation }) }, signal);
    if (delegation && prepared && "status" in prepared) {
      const live = readPythonModel(delegation, prepared);
      if (!live) throw new Error("Training preparation canceled.");
      return { live };
    }
    const { objective } = verifyTraining(prepared, request);
    if (!objective || !objective.output?.trim() ||
        (objective.kind === "loss" ? objective.target != null :
          !request.checkpoint || !["mse", "crossEntropy"].includes(objective.kind) || !objective.target?.trim()) ||
        !objective.parameters?.length || new Set(objective.parameters).size !== objective.parameters.length ||
        !objective.parameters.every(name => typeof name === "string" && name.trim()))
      throw new Error("Review your Python training request and its objective.");
    return preparedDraft(draft, prepared, objective);
  }
  if (trainingSource?.hub) {
    const goal = trainingGoal(trainingSource);
    const prepared = await hubTraining(draft, { ...options(draft, taskId), objective: goal }, signal);
    const { objective, revision } = prepared;
    if (!objective || objective.kind !== goal.kind || objective.output !== goal.output ||
        (objective.target ?? undefined) !== goal.target ||
        !objective.parameters?.length || !revision || !/^[a-f0-9]{40}$/i.test(revision) ||
        (draft.language.revision.trim() && revision !== draft.language.revision.trim().toLowerCase()))
      throw new Error("Review your model and its training goal.");
    return preparedDraft({ ...draft, language: { ...draft.language, revision } }, prepared, objective);
  }
  if (!model || !trainingSource) throw new Error("Select a model first.");
  const graph = await client.fetchQuery(trainingSignature(model));
  signal.throwIfAborted();
  const objective = objectiveFor(trainingSource, graph);
  const { signature, sourceSha256 } = await DesktopBridge.prepareTraining(model,
    { ...options(draft, taskId), objective }, signal);
  signal.throwIfAborted();
  return {
    ...draft, onnx: {
      ...draft.onnx, ...inferTensors("training", signature, objective),
      trainingSource: { ...trainingSource, prepared: { objective, sourceSha256 } },
    },
  };
}

function preparedDraft(draft: RequestDraft, prepared: PreparedTraining, objective: TrainingObjective): RequestDraft {
  const { signature, sourceSha256, frozenBytes } = prepared;
  const staged = reviewedWeights(draft, prepared);
  return { ...draft, onnx: { ...draft.onnx,
    ...(staged.frozen && { workerCount: "1", batchSize: "", accumulation: "1",
      learningRate: draft.onnx.learningRate || "0.001" }),
    ...inferTensors("training", signature, objective),
    trainingSource: { ...draft.onnx.trainingSource!, ...staged, prepared: { objective, sourceSha256, frozenBytes } } } };
}

export function uploadTraining(draft: RequestDraft, taskId: string, subtaskId: string, signal: AbortSignal) {
  const { trainingSource, model } = draft.onnx;
  if (!trainingSource?.prepared || (!model && !trainingSource.hub && !trainingSource.module))
    throw new Error("Go back and prepare your training model.");
  const request = {
    ...options(draft, taskId), ...trainingSource.prepared, subtaskId,
    partition: !!trainingPartition(draft.onnx), tensorParallel: trainingSource.split === "tensor",
  };
  if (trainingSource.module)
    return desktopImport<PreparedTraining>("runtime:prepareModuleTraining", request, signal)
      .then(reply => verifyTraining(reply, request));
  return trainingSource.hub ? hubTraining(draft, request, signal) : DesktopBridge.prepareTraining(model!, request, signal);
}
