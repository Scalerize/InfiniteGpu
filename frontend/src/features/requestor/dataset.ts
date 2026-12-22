import { defaultTaskLimits } from "./taskLimits.ts";

// Individual training records must fit the native TrainingText.RecordBytes protocol.
export const inlineLimit = 128 * 1024;
export const datasetLimit = defaultTaskLimits.language.maxDatasetMiB * 1048576;

/** Validate a single independent JSONL sequence without exposing the text in errors. */
export function jsonLineText(line: string, number: number): string {
  let value: unknown;
  try { value = JSON.parse(line); } catch { /* Report the line, never its contents. */ }
  const text = typeof value === "string" ? value :
    value && typeof value === "object" && "text" in value ? value.text : undefined;
  if (typeof text !== "string" || !text.trim())
    throw new Error(`Line ${number} needs a JSON string or an object with a non-empty text field.`);
  return text;
}

export function checkJsonLines(text: string) {
  let count = 0;
  try {
    for (const [index, line] of text.split("\n").entries()) {
      if (!line.trim()) continue;
      jsonLineText(line, index + 1);
      count++;
    }
  } catch (reason) {
    return reason instanceof Error ? reason.message : "Invalid JSONL.";
  }
  if (!count) return "Provide at least one sequence.";
}

export interface DatasetDigest {
  sha256: string;
  sequences: number;
}
