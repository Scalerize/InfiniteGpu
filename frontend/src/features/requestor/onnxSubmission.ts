import { RequestorTaskType } from "./types.ts";
import type { CreateTaskRequestBody, GenerateTaskUploadUrlRequest } from "./api";
import type { RequestDraft, TensorSource } from "./requestDraft.ts";
import { distributed, partitioning } from "./requestDraft.ts";
import { extension, validateDraft } from "./requestValidation.ts";

export type SourceUpload = (file: File, address: GenerateTaskUploadUrlRequest) => Promise<string>;

/**
 * File identity is the task, subtask, kind and exact ONNX name.
 * Persist only stable references returned by the authenticated upload endpoint.
 */
export async function buildOnnxRequest(
  draft: RequestDraft,
  taskId: string,
  initialSubtaskId: string,
  upload: SourceUpload
): Promise<CreateTaskRequestBody> {
  const error = validateDraft(draft);
  if (error || draft.source !== "onnx") throw new Error(error || "Select an ONNX file.");
  const { name, mode, onnx } = draft;
  const training = mode === "training";
  const fillBindingsViaApi = !training && onnx.fillBindingsViaApi;
  const send = async (file: File | null, inputName: string, fileType: 0 | 1) => {
    if (!file) throw new Error(`Select the file for ${inputName}.`);
    return upload(file, {
      taskId, subtaskId: initialSubtaskId, inputName, fileType,
      fileExtension: extension(file, "ckpt"),
    });
  };

  const modelUrl = await send(onnx.model, "model", 0);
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
    return {
      ...common,
      type: RequestorTaskType.Train,
      optimizerModelUrl: await send(onnx.optimizer, "optimizer", 0),
      checkpointUrl: await send(onnx.checkpoint, "checkpoint", 0),
      evalModelUrl: onnx.evalModel ? await send(onnx.evalModel, "eval", 0) : undefined,
      training: {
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
    resources: onnx.requiresGpu ? { requiresGpu: true } : onnx.requiresNpu ? { requiresNpu: true } : undefined,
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
