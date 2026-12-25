import type { LanguageDraft, Mode, OnnxDraft, RequestDraft, TensorSource } from "./requestDraft.ts";
import { distributed, partitioning } from "./requestDraft.ts";

import { formatBytes } from "../../shared/utils/formatBytes.ts";
import type { TaskLimits } from "./taskLimits.ts";
import { checkJsonLines } from "./dataset.ts";
import { validJsonTensor } from "./jsonTensor.ts";

const number = (value: number) => value.toLocaleString("en-US");
export const formats = {
  training: ["npy", "npz", "json"],
  image: ["png", "jpg", "jpeg", "webp", "bmp", "tiff", "tif"],
  video: ["mp4", "m4v", "mov", "avi", "mkv", "webm", "wmv", "mpg", "mpeg", "gifv", "gif"],
};
export const inferenceFormats = [...formats.training, "txt", "apng", ...formats.image, ...formats.video];

export function extension(file: File, fallback = "") {
  return file.name.includes(".") ? file.name.split(".").at(-1)!.toLowerCase() : fallback;
}

function checkFile(file: File | null, label: string, allowed?: string[]) {
  if (!file || !file.size) return `Select a non-empty ${label} file.`;
  if (file.size > 2147483647) return "Each ONNX file must be smaller than 2 GiB. Use Hugging Face for sharded models.";
  if (allowed && !allowed.includes(extension(file))) return `Choose a supported file type for ${label}.`;
  if (!/^[\da-z]{1,16}$/i.test(extension(file, "ckpt"))) return "Use a short alphanumeric file extension.";
}

const integer = (value: string, min: number, max: number) =>
  Number.isInteger(Number(value)) && Number(value) >= min && Number(value) <= max;

function validateModel(text: LanguageDraft) {
  const name = text.model.trim();
  const [owner, model, ...folder] = name.split("/");
  if (!owner || !model || ![owner, model].every(part => /^[a-z0-9][\w.-]{0,95}$/i.test(part)) ||
      [owner, model].some(part => part.includes("..") || part.includes("--")) || /\.git$/i.test(model) ||
      folder.some(part => !/^[\w.-]+$/.test(part) || part === "." || part === ".."))
    return "Enter the Hugging Face model ID in owner/model format.";
  if (text.revision.trim() && !/^[\da-f]{40}$/i.test(text.revision.trim()))
    return "Enter a full 40-character commit hash, or leave the revision blank.";
}

function validateLanguage(text: LanguageDraft, mode: Mode, limits: TaskLimits["language"]) {
  const datasetLimit = limits.maxDatasetMiB * 1048576;
  if (mode === "training" && text.file) {
    if (!text.file.size || text.file.size > datasetLimit) return `Choose a non-empty dataset up to ${formatBytes(datasetLimit)}.`;
  } else {
    if (!text.prompt.trim()) return mode === "training" ? "Enter the training text." : "Enter a prompt.";
    if (new TextEncoder().encode(text.prompt).byteLength > limits.maxPromptBytes)
      return `Shorten the text to ${formatBytes(limits.maxPromptBytes)} or less in UTF-8.`;
    if (text.jsonLines) {
      const error = checkJsonLines(text.prompt);
      if (error) return error;
      if (mode === "inference") {
        const prompts = text.prompt.split(/\r\n|\n|\r/).filter(line => line.trim()).length;
        if (prompts > limits.maxInferenceSequences) return `Use up to ${limits.maxInferenceSequences} prompts in one batch.`;
        if (prompts * Number(text.maxNewTokens) > limits.maxNewTokens)
          return `Reduce new tokens per prompt to stay within the ${number(limits.maxNewTokens)}-token batch limit.`;
      }
    }
  }
  if (!integer(text.workerCount, 0, limits.maxWorkers)) return `Choose up to ${limits.maxWorkers} devices, or leave the field blank for automatic placement.`;
  if (!integer(text.contextTokens, 0, limits.maxContext)) return `The context can contain up to ${number(limits.maxContext)} tokens.`;
  if (mode === "inference") {
    if (!integer(text.maxNewTokens, 1, limits.maxNewTokens)) return `Generate between 1 and ${number(limits.maxNewTokens)} tokens.`;
    if (Number(text.contextTokens) && Number(text.contextTokens) < Number(text.maxNewTokens))
      return "The context must fit the prompt and all new tokens.";
    return;
  }
  if (!integer(text.epochs, 1, limits.maxTrainingSteps)) return `Choose between 1 and ${number(limits.maxTrainingSteps)} epochs.`;
  if (!integer(text.maxTrainingSteps, Number(text.epochs), limits.maxTrainingSteps))
    return `Set a training step limit of at least one step per epoch and no more than ${number(limits.maxTrainingSteps)} steps.`;
  if (!integer(text.adapterRank, 1, limits.maxAdapterRank)) return `Choose a LoRA rank between 1 and ${limits.maxAdapterRank}.`;
  if (!integer(text.sequencesPerStep, 1, limits.maxSequencesPerStep)) return `Choose between 1 and ${limits.maxSequencesPerStep} sequences per step.`;
  if (!(Number(text.learningRate) > 0 && Number(text.learningRate) <= 1))
    return "Choose a positive learning rate up to 1.";
}

function validateOnnxModel(onnx: OnnxDraft, mode: Mode, limits: TaskLimits["onnx"]) {
  if (mode === "inference" && onnx.model && onnx.model.size > limits.maxModelMiB * 1048576)
    return `Choose an ONNX model up to ${formatBytes(limits.maxModelMiB * 1048576)}.`;
  const fileError = checkFile(onnx.model, "model", ["onnx"]);
  if (fileError) return fileError;
  if (mode === "training") {
    return checkFile(onnx.optimizer, "optimizer", ["onnx"]) ||
      checkFile(onnx.checkpoint, "checkpoint") ||
      (onnx.evalModel ? checkFile(onnx.evalModel, "evaluation", ["onnx"]) : undefined);
  }
}

function validateTraining(onnx: OnnxDraft, limits: TaskLimits["onnx"]) {
  if (!integer(onnx.epochs, 1, limits.maxEpochs)) return `Choose between 1 and ${number(limits.maxEpochs)} epochs.`;
  if (!integer(onnx.batchSize, 0, 2147483647)) return "Choose a whole number for the batch size.";
  if (!integer(onnx.workerCount, 1, limits.maxTrainingWorkers)) return `Choose between 1 and ${limits.maxTrainingWorkers} devices.`;
  const strategy = distributed(onnx)?.aggregationStrategy;
  if (strategy === "synchronous-sgd" && Number(onnx.batchSize) && Number(onnx.batchSize) < Number(onnx.workerCount))
    return "Use a global batch at least as large as the device count, or leave it blank for the whole dataset.";
  if ((strategy === "synchronous-sgd" || onnx.learningRate) &&
    !(Number(onnx.learningRate) >= 1e-10 && Number(onnx.learningRate) <= 1))
    return "Choose a learning rate between 1e-10 and 1.";
  if (strategy !== "synchronous-sgd" && !integer(onnx.accumulation, 1, limits.maxGradientAccumulationSteps))
    return `Choose between 1 and ${number(limits.maxGradientAccumulationSteps)} gradient accumulation steps.`;
  if (strategy === "local-sgd" && !integer(onnx.localEpochs, 1, limits.maxLocalEpochs))
    return `Choose between 1 and ${number(limits.maxLocalEpochs)} epochs per synchronization.`;
}

function validatePartition(onnx: OnnxDraft, limits: TaskLimits["onnx"]) {
  if (!partitioning(onnx)) return;
  if (!integer(onnx.stageMiB, 0, Math.floor(Number.MAX_SAFE_INTEGER / 1048576)))
    return "Enter a whole number of MiB or leave memory blank for automatic placement.";
  if (!integer(onnx.stageCount, 0, limits.maxStages)) return `Choose up to ${limits.maxStages} stages, or leave the field blank for automatic placement.`;
  if (!integer(onnx.microBatches, 1, limits.maxMicroBatches)) return `Choose between 1 and ${number(limits.maxMicroBatches)} microbatches.`;
  if (Number(onnx.stageCount) * Number(onnx.microBatches) > limits.maxStageRuns)
    return `Reduce the number of stages or microbatches to fit ${number(limits.maxStageRuns)} stage runs.`;
}

function validateNames(rows: { tensorName: string }[], maximum: number) {
  if (!rows.length || rows.length > maximum) return `Define between 1 and ${maximum} tensors.`;
  const names = rows.map(row => row.tensorName);
  if (names.some(name => !name.trim() || name.length > 256 || /\p{Cc}/u.test(name)))
    return "Enter a name of up to 256 characters for each tensor.";
  if (new Set(names).size !== names.length) return "Use a unique name for each tensor.";
}

function validateSources(rows: TensorSource[], training: boolean, maxTextMiB: number, viaApi = false) {
  for (const row of rows) {
    if (viaApi && !row.fixed) continue;
    if (training || row.payloadType === "Binary") {
      const fileError = checkFile(row.file, row.tensorName, training ? formats.training : inferenceFormats);
      if (fileError) return fileError;
      if (row.file && ["json", "txt"].includes(extension(row.file)) && row.file.size > maxTextMiB * 1048576)
        return `JSON and text files support up to ${maxTextMiB} MiB. Use NPY or NPZ for larger tensors.`;
    } else {
      if (!row.payload.trim()) return `Enter the input for ${row.tensorName}.`;
      if (new TextEncoder().encode(row.payload).byteLength > maxTextMiB * 1048576) return "Use NPY or NPZ for large tensors.";
      if (row.payloadType === "Json") {
        try {
          if (!validJsonTensor(JSON.parse(row.payload)))
            return `Check ${row.tensorName}. Use a number, a boolean or a rectangular tensor with matching dimensions.`;
        } catch {
          return `Enter valid JSON for ${row.tensorName}.`;
        }
      }
    }
  }
}

export function validateStep(draft: RequestDraft, step: number): string | undefined {
  const { mode, onnx, source, language, limits } = draft;
  const training = mode === "training";
  if (step === 1) {
    if (draft.name.length > 256) return "Shorten the name to 256 characters.";
    if (source === "onnx" && !training && !onnx.model && draft.inference.storedModel && (onnx.fillBindingsViaApi || draft.inference.graphFile)) return;
    return source === "language" ? validateModel(language) : validateOnnxModel(onnx, mode, limits.onnx);
  }
  if (source === "language") return validateLanguage(language, mode, limits.language);
  if (step === 2) {
    if (!training) {
      const provided = onnx.inputs.filter(row => !onnx.fillBindingsViaApi || row.fixed);
      const files = provided.filter(row => row.payloadType === "Binary");
      if (files.length > limits.inference.maxBinaryFiles)
        return `Choose up to ${limits.inference.maxBinaryFiles} files.`;
      if (files.some(row => row.file && row.file.size > limits.onnx.maxInputMiB * 1048576))
        return `Choose input files up to ${formatBytes(limits.onnx.maxInputMiB * 1048576)} each.`;
      const bytes = provided.reduce((sum, row) => row.payloadType === "Binary" ? sum :
        sum + new TextEncoder().encode(row.payload).byteLength, 0);
      if (bytes > limits.inference.maxBodyMiB * 1048576)
        return `Keep the request under ${limits.inference.maxBodyMiB} MiB or upload tensor files.`;
    }
    return validateNames(onnx.inputs, training ? 128 : 252) ||
      validateSources(onnx.inputs, training, limits.onnx.maxTensorTextMiB, !training && onnx.fillBindingsViaApi) ||
      (training ? validateTraining(onnx, limits.onnx) : validatePartition(onnx, limits.onnx));
  }
  if (!training) return validateNames(onnx.outputs, 1024);
  const inputNames = new Set(onnx.inputs.map(row => row.tensorName));
  if (onnx.targets.some(row => inputNames.has(row.tensorName) || inputNames.has("target_" + row.tensorName)))
    return "Use different names for feature and target tensors.";
  return validateNames(onnx.targets, 124) || validateSources(onnx.targets, true, limits.onnx.maxTensorTextMiB);
}

export const validateDraft = (draft: RequestDraft) =>
  validateStep(draft, 1) || validateStep(draft, 2) || validateStep(draft, 3);
