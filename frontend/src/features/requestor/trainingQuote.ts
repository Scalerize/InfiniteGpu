import type { Quote } from "../access/contracts.ts";
import { distributed, trainingPartition, type OnnxDraft, type RequestDraft } from "./requestDraft.ts";
import type { TrainingBudget } from "./types.ts";
import { validMaximum } from "./runTarget.ts";

export interface TrainingReview {
  draft: RequestDraft;
  taskId: string;
  sampleCount?: number;
  quote: Quote;
}

export class ExpiredTrainingQuote extends Error {}

export function firstTrainingArray(onnx: OnnxDraft) {
  const isNpy = (row: OnnxDraft["inputs"][number]) => !row.shared && row.file?.name.toLowerCase().endsWith(".npy");
  return onnx.inputs.find(isNpy)?.file ?? onnx.targets.find(isNpy)?.file;
}

/** Read the leading dimension of a sample input. The worker verifies the roles and sizes. */
export async function readSampleCount(file: File): Promise<number | undefined> {
  try {
    const bytes = new Uint8Array(await file.slice(0, 8192).arrayBuffer());
    if (bytes.length < 12 || ![0x93, 78, 85, 77, 80, 89].every((v, i) => bytes[i] === v) ||
        ![1, 2, 3].includes(bytes[6]) || bytes[7] !== 0) return;
    const view = new DataView(bytes.buffer);
    const start = bytes[6] === 1 ? 10 : 12;
    const end = start + (start === 10 ? view.getUint16(8, true) : view.getUint32(8, true));
    if (end > bytes.length || bytes[end - 1] !== 10) return;
    const header = new TextDecoder().decode(bytes.subarray(start, end));
    const rows = Number(/['"]shape['"]\s*:\s*\(\s*(\d{1,10})\s*,/.exec(header)?.[1]);
    if (rows > 0 && rows <= 2147483647) return rows;
  } catch {
    // Unknown or unreadable headers use the same manual entry as NPZ and JSON.
  }
}

export function trainingSize(draft: RequestDraft, detected?: number, sequences?: number) {
  if (draft.mode !== "training") throw new Error("Choose training before requesting a training quote.");
  if (draft.source === "language") {
    const text = draft.language;
    const maxTrainingSteps = Number(text.maxTrainingSteps);
    const examples = sequences ?? (!text.file && text.jsonLines ? text.prompt.split(/\r\n|\n|\r/).filter(line => line.trim()).length : 1);
    // Each example needs at least one window. The exact count depends on tokenization.
    const minimum = Number(text.epochs) * Math.ceil(Math.max(1, examples) / Number(text.sequencesPerStep));
    const limit = draft.limits.language.maxTrainingSteps;
    if (minimum > limit)
      throw new Error(`This dataset needs more than ${limit.toLocaleString("en-US")} steps. Reduce epochs or increase sequences per step.`);
    if (!Number.isInteger(maxTrainingSteps) || maxTrainingSteps < minimum || maxTrainingSteps > limit)
      throw new Error(`Set the training step limit between ${minimum.toLocaleString()} and ${limit.toLocaleString()} for this dataset.`);
    return { maxTrainingSteps };
  }

  const { onnx } = draft;
  const batchSize = Number(onnx.batchSize);
  const sampleCount = detected ?? (batchSize || trainingPartition(onnx) ? Number(onnx.sampleCount) : undefined);
  if (sampleCount !== undefined && (!Number.isInteger(sampleCount) || sampleCount < 1 || sampleCount > 2147483647))
    throw new Error("Enter the number of examples in your training data.");
  if (sampleCount !== undefined && sampleCount < Number(onnx.workerCount))
    throw new Error("Choose no more CPU devices than there are examples in the dataset.");
  const staged = trainingPartition(onnx);
  if (staged && sampleCount !== undefined && staged.microBatchCount > sampleCount)
    throw new Error("Choose no more microbatches than there are examples in the dataset.");
  // Price the entire dataset once, regardless of how its rows are split across PCs.
  const accumulation = distributed(onnx)?.aggregationStrategy === "synchronous-sgd" ? 1 : Number(onnx.accumulation);
  const batches = batchSize && sampleCount ? Math.ceil(sampleCount / batchSize) : 1;
  const maxTrainingSteps = Number(onnx.epochs) * Math.ceil(batches / accumulation);
  if (!Number.isInteger(maxTrainingSteps) || maxTrainingSteps < 1 || maxTrainingSteps > draft.limits.onnx.maxTrainingSteps)
    throw new Error(`Keep training within ${draft.limits.onnx.maxTrainingSteps.toLocaleString("en-US")} steps. Reduce epochs or increase the batch size.`);
  return { maxTrainingSteps, sampleCount };
}

/** A changed draft, expired quote or incompatible server must never start an unpriced run. */
export function trainingBudget(draft: RequestDraft, taskId: string, review?: TrainingReview): TrainingBudget {
  if (!review || review.draft !== draft || review.taskId !== taskId)
    throw new Error("Go back and review the training quote before submitting.");
  const { quote, sampleCount } = review;
  const { maxTrainingSteps } = trainingSize(draft, sampleCount);
  if (quote?.unit !== "step" || quote.units !== maxTrainingSteps ||
      typeof quote.rateVersion !== "string" || !quote.rateVersion.trim() ||
      typeof quote.quoteId !== "string" || !quote.quoteId.trim() ||
      !validMaximum(draft.target, quote.maximumUsd))
    throw new Error("Couldn’t verify the maximum training charge. Request a new quote.");
  if (typeof quote.expiresAtUtc !== "string" || !(Date.parse(quote.expiresAtUtc) > Date.now()))
    throw new ExpiredTrainingQuote(draft.target === "personal" ? "The training plan expired. Refresh it to continue." :
      "The training quote expired. Refresh it and confirm the new maximum charge.");
  return { maxTrainingSteps, maxCostUsd: +quote.maximumUsd, quoteId: quote.quoteId };
}
