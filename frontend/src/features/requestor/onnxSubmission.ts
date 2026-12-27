import { RequestorTaskType } from "./types.ts";
import type { CreateTaskRequestBody, GenerateTaskUploadUrlRequest } from "./api";
import type { RequestDraft, TensorSource } from "./requestDraft.ts";
import { distributed, graphResources, partitioning, trainingPartition } from "./requestDraft.ts";
import { matchesWeights } from "./trainingWeights.ts";
import { extension, validateDraft } from "./requestValidation.ts";
import { readArtifact } from "./artifacts.ts";
import type { PreparedTraining } from "../../shared/services/DesktopBridge.ts";

export type SourceUpload = (file: File, address: GenerateTaskUploadUrlRequest) => Promise<string>;

/**
 * File identity is the task, subtask, kind and exact ONNX name.
 * Persist only stable references returned by the authenticated upload endpoint.
 */
export async function buildOnnxRequest(
  draft: RequestDraft,
  taskId: string,
  initialSubtaskId: string,
  upload: SourceUpload,
  prepared?: PreparedTraining,
): Promise<CreateTaskRequestBody> {
  const error = validateDraft(draft);
  if (error || draft.source !== "onnx") throw new Error(error || "Select an ONNX file.");
  const { name, mode, onnx } = draft;
  const training = mode === "training";
  const conversion = training && onnx.trainingSource?.prepared;
  if ((conversion && (!prepared || prepared.sourceSha256 !== conversion.sourceSha256)) || (!conversion && prepared))
    throw new Error("Review your training model again.");
  const reference = (url: string | undefined, inputName: string, extension: string) => {
    const item = typeof url === "string" && readArtifact(url);
    if (!url || !item || item.fileType !== 0 || item.taskId !== taskId || item.subtaskId !== initialSubtaskId ||
        item.inputName !== inputName || item.fileExtension !== extension)
      throw new Error("The generated training files do not match this request.");
    return url;
  };
  const fillBindingsViaApi = !training && onnx.fillBindingsViaApi;
  const send = async (file: File | null, inputName: string, fileType: 0 | 1) => {
    if (!file) throw new Error(`Select the file for ${inputName}.`);
    return upload(file, {
      taskId, subtaskId: initialSubtaskId, inputName, fileType,
      fileExtension: extension(file, "ckpt"),
    });
  };

  const modelUrl = prepared ? reference(prepared.modelUrl, "model", "onnx") : await send(onnx.model, "model", 0);
  const common = {
    taskId,
    name: name.trim() || undefined,
    initialSubtaskId: fillBindingsViaApi ? undefined : initialSubtaskId,
    fillBindingsViaApi,
    modelUrl,
  };
  if (training) {
    const trainingTensors = async (rows: TensorSource[], prefix = "") => {
      const result = [];
      for (const row of rows) {
        result.push({
          tensorName: row.tensorName,
          payloadType: "Binary" as const,
          fileUrl: await send(row.file, prefix + row.tensorName, 1),
        });
      }
      return result;
    };
    const sync = distributed(onnx);
    const partition = trainingPartition(onnx);
    const program = prepared?.capturedSgd;
    if (partition) {
      if (!program || !matchesWeights(draft, program) || program.trainingUrl !== modelUrl ||
          program.tensorParallel !== (onnx.trainingSource?.split === "tensor") ||
          ![program.programSha256, program.manifestSha256, program.graphSha256, program.checkpointSha256].every(value =>
            /^[a-f0-9]{64}$/i.test(value)) || !program.loss || !program.gradients?.length || program.gradients.length > 1023)
        throw new Error("The generated program does not match your training settings.");
      reference(program.programUrl, "program", "onnx");
      reference(program.manifestUrl, "manifest", "json");
    }
    return {
      ...common,
      type: RequestorTaskType.Train,
      partitioning: partition,
      optimizerModelUrl: prepared ? reference(prepared.optimizerModelUrl, "optimizer", "onnx") : await send(onnx.optimizer, "optimizer", 0),
      checkpointUrl: prepared ? reference(prepared.checkpointUrl, "checkpoint", "ckpt") : await send(onnx.checkpoint, "checkpoint", 0),
      evalModelUrl: !prepared && onnx.evalModel ? await send(onnx.evalModel, "eval", 0) : undefined,
      training: {
        capturedSgd: partition ? program ?? undefined : undefined,
        epochs: Number(onnx.epochs),
        batchSize: Number(onnx.batchSize),
        learningRate: onnx.learningRate ? Number(onnx.learningRate) : undefined,
        gradientAccumulationSteps: sync?.aggregationStrategy === "synchronous-sgd" ? 1 : Number(onnx.accumulation),
        distributed: sync,
        inputs: await trainingTensors(onnx.inputs),
        outputs: await trainingTensors(onnx.targets, "target_"),
      },
    };
  }

  const bindings = [];
  for (const input of onnx.inputs) {
    const binary = input.payloadType === "Binary";
    bindings.push({
      tensorName: input.tensorName,
      payloadType: input.payloadType,
      payload: fillBindingsViaApi || binary ? null : input.payload,
      fileUrl: !fillBindingsViaApi && binary ? await send(input.file, input.tensorName, 1) : null,
    });
  }
  return {
    ...common,
    type: RequestorTaskType.Inference,
    resources: graphResources(onnx),
    partitioning: fillBindingsViaApi ? undefined : partitioning(onnx),
    inference: {
      bindings,
      outputs: onnx.outputs.map(({ tensorName, payloadType, fileFormat }) => ({
        tensorName,
        payloadType,
        fileFormat: payloadType === "Binary" ? fileFormat : undefined,
      })),
    },
  };
}
