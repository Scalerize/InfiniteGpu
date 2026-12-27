import type { TrainingObjective } from "../../shared/services/DesktopBridge.ts";
import type { OnnxDraft } from "./requestDraft.ts";
import { weightNames } from "./trainingWeights.ts";
import { identifier, record, structureError, validBounds, type CallPort } from "./structuredCall.ts";

const allowed = new Set(["version", "inputs", "dimensions", "outputs", "outputPaths", "constants", "positional", "seed",
  "inputTree", "relations"]);
const numericType = /^(?:bool|bfloat16|float(?:16|32|64)|u?int(?:8|16|32|64))$/;
type Settings = NonNullable<OnnxDraft["trainingSource"]>;

export function trainingGoal(settings: Settings): TrainingObjective {
  const internal = settings.kind === "loss";
  const output = settings.call?.trim() && settings.output?.trim();
  return { kind: settings.kind, output: output || (internal ? "loss" : "logits"),
    ...(!internal && { target: settings.call?.trim() && settings.target?.trim() || "labels" }),
    parameters: settings.frozen === "explicit" ? weightNames(settings.parameters) : [] };
}

/** Check the common authoring mistakes locally. The desktop validates the original bytes and exported graph. */
export function callError(text?: string, settings?: Settings): string | undefined {
  if (!text?.trim()) return settings?.kind === "loss" ? "Define the model signature for its own loss." : undefined;
  if (new TextEncoder().encode(text).length > 256 * 1024) return "Keep the model signature under 256 KiB.";
  let data: unknown;
  try { data = JSON.parse(text); }
  catch { return "Check the JSON in the model signature."; }
  if (!record(data) || Object.keys(data).some(key => !allowed.has(key)) ||
      (Object.hasOwn(data, "version") && data.version !== 1))
    return "Include only the input and output definitions, dimensions and call options.";
  const { inputs, outputs, dimensions = {} } = data;
  if (!Array.isArray(inputs) || !inputs.length || inputs.length > 128 ||
      !Array.isArray(outputs) || !outputs.length || outputs.length > 128 || !outputs.every(identifier) ||
      !record(dimensions)) return "Name the inputs and outputs for this model.";
  const names = new Set<string>();
  const axes = new Set<string>();
  for (const input of inputs) {
    if (!record(input) || !identifier(input.name) || typeof input.dtype !== "string" ||
        !numericType.test(input.dtype) || !Array.isArray(input.shape) || input.shape.length > 16 ||
        Object.keys(input).some(k => k !== "name" && k !== "dtype" && k !== "shape"))
      return "Each input needs a name, a numeric or boolean dtype and a shape.";
    for (const axis of input.shape) {
      if (identifier(axis)) axes.add(axis);
      else if (!Number.isInteger(axis) || axis < 0 || axis >= 2 ** 31) return "Check each size in the input shapes.";
    }
    names.add(input.name);
  }
  if (names.size !== inputs.length || new Set([...names, ...outputs]).size !== inputs.length + outputs.length)
    return "Use a different name for each input and output.";
  const sizeError = "Give each variable dimension a positive minimum and a larger maximum.";
  if (axes.size !== Object.keys(dimensions).length || axes.size > 128) return sizeError;
  const limits = new Map<string, { min: number; max: number; example?: number }>();
  for (const name of axes) {
    const bound = dimensions[name];
    if (!validBounds(bound)) return sizeError;
    limits.set(name, bound);
  }
  const problem = structureError({ data, inputs: inputs as CallPort[], outputs, dimensions: limits, training: !!settings });
  if (problem) return problem;
  if (!settings) return;
  if (settings.frozen !== "explicit" && settings.frozen !== "adapter")
    return "Choose named parameters or an adapter for this training signature.";
  const { kind, target, output } = trainingGoal(settings);
  if (!outputs.includes(output)) return "Include the selected output in the model signature.";
  if (kind !== "loss" && (outputs.length !== 1 || !identifier(target) || names.has(target) ||
      output === target || output === "loss" || target === "loss"))
    return "For a prediction, choose one output and a separate name for the labels.";
}
