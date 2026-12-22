import type { LanguageDraft, Mode, OnnxDraft, RequestDraft, TensorSource } from "./requestDraft.ts";
import { distributed, partitioning } from "./requestDraft.ts";

import { checkJsonLines, datasetLimit, inlineLimit } from "./dataset.ts";
import { validJsonTensor } from "./jsonTensor.ts";

export const promptByteLimit = inlineLimit;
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
  if (allowed && ["json", "txt"].includes(extension(file)) && file.size > 16 * 1024 ** 2)
    return "JSON and text files support up to 16 MiB. Use NPY or NPZ for larger tensors.";
  if (!/^[\da-z]{1,16}$/i.test(extension(file, "ckpt"))) return "Use a short alphanumeric file extension.";
}

const integer = (value: string, min: number, max: number) =>
  Number.isInteger(Number(value)) && Number(value) >= min && Number(value) <= max;

function validateModel(text: LanguageDraft) {
  const name = text.model.trim();
  if (!/^[a-z0-9][\w.-]{0,95}\/[a-z0-9][\w.-]{0,95}$/i.test(name) ||
      name.includes("..") || name.includes("--") || /\.git$/i.test(name))
    return "Enter the Hugging Face model ID in owner/model format.";
  if (text.revision.trim() && !/^[\da-f]{40}$/i.test(text.revision.trim()))
    return "Enter a full 40-character commit hash, or leave the revision blank.";
}

function validateLanguage(text: LanguageDraft, mode: Mode) {
  if (mode === "training" && text.file) {
    if (!text.file.size || text.file.size > datasetLimit) return "Choose a non-empty dataset up to 1 GiB.";
  } else {
    if (!text.prompt.trim()) return mode === "training" ? "Enter the training text." : "Enter a prompt.";
    if (new TextEncoder().encode(text.prompt).byteLength > promptByteLimit)
      return "Shorten the text to 128 KiB or less in UTF-8.";
    if (text.jsonLines) {
      const error = checkJsonLines(text.prompt);
      if (error) return error;
      if (mode === "inference") {
        const prompts = text.prompt.split(/\r\n|\n|\r/).filter(line => line.trim()).length;
        if (prompts > 128) return "Use up to 128 prompts in one batch.";
        if (prompts * Number(text.maxNewTokens) > 4096)
          return "Reduce new tokens per prompt to stay within the 4,096-token batch limit.";
      }
    }
  }
  if (!integer(text.workerCount, 0, 24)) return "Choose up to 24 devices, or leave the field blank for automatic placement.";
  if (!integer(text.contextTokens, 0, 32768)) return "The context can contain up to 32,768 tokens.";
  if (mode === "inference") {
    if (!integer(text.maxNewTokens, 1, 4096)) return "Generate between 1 and 4,096 tokens.";
    if (Number(text.contextTokens) && Number(text.contextTokens) < Number(text.maxNewTokens))
      return "The context must fit the prompt and all new tokens.";
    return;
  }
  if (!integer(text.epochs, 1, 10000)) return "Choose between 1 and 10,000 epochs.";
  if (!integer(text.maxTrainingSteps, Number(text.epochs), 10000))
    return "Set a training step limit of at least one step per epoch and no more than 10,000 steps.";
  if (!integer(text.adapterRank, 1, 64)) return "Choose a LoRA rank between 1 and 64.";
  if (!integer(text.sequencesPerStep, 1, 32)) return "Choose between 1 and 32 sequences per step.";
  if (!(Number(text.learningRate) > 0 && Number(text.learningRate) <= 1))
    return "Choose a positive learning rate up to 1.";
}

function validateOnnxModel(onnx: OnnxDraft, mode: Mode) {
  const fileError = checkFile(onnx.model, "model", ["onnx"]);
  if (fileError) return fileError;
  if (mode === "training") {
    return checkFile(onnx.optimizer, "optimizer", ["onnx"]) ||
      checkFile(onnx.checkpoint, "checkpoint") ||
      (onnx.evalModel ? checkFile(onnx.evalModel, "evaluation", ["onnx"]) : undefined);
  }
}

function validateTraining(onnx: OnnxDraft) {
  if (!integer(onnx.epochs, 1, 10000)) return "Choose between 1 and 10,000 epochs.";
  if (!integer(onnx.batchSize, 0, 2147483647)) return "Choose a whole number for the batch size.";
  if (!integer(onnx.workerCount, 1, 256)) return "Choose between 1 and 256 devices.";
  const strategy = distributed(onnx)?.aggregationStrategy;
  if (strategy === "synchronous-sgd" && Number(onnx.batchSize) && Number(onnx.batchSize) < Number(onnx.workerCount))
    return "Use a global batch at least as large as the device count, or leave it blank for the whole dataset.";
  if ((strategy === "synchronous-sgd" || onnx.learningRate) &&
    !(Number(onnx.learningRate) >= 1e-10 && Number(onnx.learningRate) <= 1))
    return "Choose a learning rate between 1e-10 and 1.";
  if (strategy !== "synchronous-sgd" && !integer(onnx.accumulation, 1, 10000))
    return "Choose between 1 and 10,000 gradient accumulation steps.";
  if (strategy === "local-sgd" && !integer(onnx.localEpochs, 1, 10000))
    return "Choose between 1 and 10,000 epochs per synchronization.";
}

function validatePartition(onnx: OnnxDraft) {
  if (!partitioning(onnx)) return;
  if (!integer(onnx.stageMiB, 64, Math.floor(Number.MAX_SAFE_INTEGER / 1048576)))
    return "Allow at least 64 MiB per stage.";
  if (!integer(onnx.stageCount, 0, 256)) return "Choose up to 256 stages, or leave the field blank for automatic placement.";
  if (!integer(onnx.microBatches, 1, 1024)) return "Choose between 1 and 1,024 microbatches.";
  if (Number(onnx.stageCount) * Number(onnx.microBatches) > 4096)
    return "Reduce the number of stages or microbatches to fit 4,096 stage runs.";
}

function validateNames(rows: { tensorName: string }[], maximum: number) {
  if (!rows.length || rows.length > maximum) return `Define between 1 and ${maximum} tensors.`;
  const names = rows.map(row => row.tensorName);
  if (names.some(name => !name.trim() || name.length > 256 || /\p{Cc}/u.test(name)))
    return "Enter a name of up to 256 characters for each tensor.";
  if (new Set(names).size !== names.length) return "Use a unique name for each tensor.";
}

function validateSources(rows: TensorSource[], training: boolean, viaApi = false) {
  for (const row of rows) {
    if (viaApi && !row.fixed) continue;
    if (training || row.payloadType === "Binary") {
      const fileError = checkFile(row.file, row.tensorName, training ? formats.training : inferenceFormats);
      if (fileError) return fileError;
    } else {
      if (!row.payload.trim()) return `Enter the input for ${row.tensorName}.`;
      if (row.payload.length > 16 * 1024 ** 2) return "Use NPY or NPZ for large tensors.";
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
  const { mode, onnx, source, language } = draft;
  const training = mode === "training";
  if (step === 1) {
    if (draft.name.length > 256) return "Shorten the name to 256 characters.";
    if (source === "onnx" && !training && !onnx.model && draft.inference.storedModel && onnx.fillBindingsViaApi) return;
    return source === "language" ? validateModel(language) : validateOnnxModel(onnx, mode);
  }
  if (source === "language") return validateLanguage(language, mode);
  if (step === 2) {
    return validateNames(onnx.inputs, training ? 128 : 252) ||
      validateSources(onnx.inputs, training, !training && onnx.fillBindingsViaApi) ||
      (training ? validateTraining(onnx) : validatePartition(onnx));
  }
  if (!training) return validateNames(onnx.outputs, 1024);
  const inputNames = new Set(onnx.inputs.map(row => row.tensorName));
  if (onnx.targets.some(row => inputNames.has(row.tensorName) || inputNames.has("target_" + row.tensorName)))
    return "Use different names for feature and target tensors.";
  return validateNames(onnx.targets, 124) || validateSources(onnx.targets, true);
}

export const validateDraft = (draft: RequestDraft) =>
  validateStep(draft, 1) || validateStep(draft, 2) || validateStep(draft, 3);
