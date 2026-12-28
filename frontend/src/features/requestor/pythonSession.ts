import { host } from "../../shared/host.ts";
import { DesktopBridge, quotePythonInputs } from "../../shared/services/DesktopBridge.ts";
import { validMaximum, type RunTarget } from "./runTarget.ts";
import type { Mode, TensorSource } from "./requestDraft.ts";

export const destinations = {
  network: "InfiniteGPU network", personal: "My PCs", mixed: "Mixed",
} as const;

export interface PythonRequest {
  version: 1;
  taskId: string;
  target: RunTarget;
  mode: Mode;
  name: string;
}

export interface PythonTraining { epochs: number; learningRate: number }

export interface PythonQuote extends Omit<PythonRequest, "name"> {
  training?: PythonTraining;
  inputs: { name: string; dtype: string; shape: number[]; bytes: number }[];
  outputs: string[];
  fileCount: number;
  quoteId: string;
  expiresAtUtc: string;
  unitPriceUsd: string;
  maxChargeUsd: string;
  maxDurationSeconds: number;
  maxTransferBytes: number;
  maxCalls: number;
  maxOperations: number;
}

export interface PythonModel extends PythonRequest {
  modelId: string;
  expiresAtUtc: string;
  inputs: PythonQuote["inputs"];
  outputs: string[];
  fileCount: number;
}

export function acceptsJson(dtype: string) {
  return /^(?:bool|u?int(?:8|16|32|64)|float(?:16|32|64))$/.test(dtype);
}

function validPorts(inputs: PythonQuote["inputs"] | undefined, outputs: string[] | undefined, fileCount: number | undefined, bound: boolean) {
  const port = (value: unknown) => typeof value === "string" && /^[a-zA-Z][a-zA-Z0-9_]{0,95}$/.test(value);
  return Array.isArray(inputs) && inputs.length <= 128 && Array.isArray(outputs) &&
    outputs.length > 0 && outputs.length <= 128 && positive(fileCount) && fileCount >= 2 && fileCount <= (bound ? 131 : 3) &&
    inputs.every(input => input && port(input.name) && typeof input.dtype === "string" &&
      /^[a-zA-Z0-9_]{1,32}$/.test(input.dtype) && (bound ? positive(input.bytes) : input.bytes === 0) &&
      Array.isArray(input.shape) && input.shape.length <= 32 && input.shape.every(positive)) && outputs.every(port) &&
    new Set([...inputs.map(input => input.name), ...outputs]).size === inputs.length + outputs.length;
}

export const sessionStates = {
  waiting: "Waiting for a device", running: "Running", canceling: "Canceling",
  completed: "Completed", canceled: "Canceled", failed: "Failed",
} as const;

export interface PythonSession extends Omit<PythonRequest, "version"> {
  state: keyof typeof sessionStates;
  delegatedOperations: number;
  estimatedUsd: string;
  maxChargeUsd: string;
  canSaveResults: boolean;
}

const errors = new Map([
  ["busy", "Finish your current Python run or close the open desktop dialog first."],
  ["storage", "Save an earlier run’s results in Requests to free space for this model."],
  ["exists", "That file already exists. Save the results under a different name."],
  ["invalid", "Check the selected files and try again."],
  ["denied", "The desktop did not approve this request."],
  ["expired", "The quote expired. Choose your files again to review new limits."],
  ["unsupported", "The selected devices can’t run this model."],
  ["budget", "The run reached an approved limit. Check the results in Requests."],
  ["timeout", "The desktop took too long to respond. Check Requests before trying again."],
]);

const unavailable = "Couldn’t confirm the request with the desktop app. Check Requests before trying again.";
export class PythonSessionError extends Error {}
export const sessionMessage = (reason: unknown) =>
  reason instanceof PythonSessionError ? reason.message : unavailable;

function statusOf(response: unknown) {
  const status = (response as { status?: unknown } | null)?.status;
  if (typeof status !== "string") throw new PythonSessionError(unavailable);
  if (errors.has(status)) throw new PythonSessionError(errors.get(status));
  return status;
}

function guid(value: unknown): value is string {
  return typeof value === "string" && /^[\da-f]{8}-(?:[\da-f]{4}-){3}[\da-f]{12}$/i.test(value) &&
    value !== "00000000-0000-0000-0000-000000000000";
}

function positive(value: unknown): value is number {
  return typeof value === "number" && Number.isSafeInteger(value) && value > 0;
}

function requireHost(mode?: Mode) {
  if (!host.pythonDelegation || (mode !== undefined && mode !== "inference" && mode !== "training"))
    throw new PythonSessionError("Update the Windows app to use this feature.");
}

export function readPythonQuote(request: PythonRequest, response: unknown): PythonQuote | null {
  const status = statusOf(response);
  if (status === "canceled") return null;
  const quote = (response as { quote?: Partial<PythonQuote> }).quote;
  if (status !== "ready" || quote?.version !== 1 || !guid(quote.quoteId) || !guid(quote.taskId) ||
      quote.taskId !== request.taskId || quote.target !== request.target || quote.mode !== request.mode ||
      !validMaximum(request.target, quote.maxChargeUsd) || !validMaximum(request.target, quote.unitPriceUsd) ||
      quote.maxChargeUsd.length > 28 || quote.unitPriceUsd.length > 28 ||
      !positive(quote.maxCalls) || !positive(quote.maxDurationSeconds) || !positive(quote.maxTransferBytes) || !positive(quote.maxOperations) ||
      typeof quote.expiresAtUtc !== "string" || !/(Z|[+-]\d\d:\d\d)$/.test(quote.expiresAtUtc) ||
      !(Date.parse(quote.expiresAtUtc) > Date.now())) throw new PythonSessionError("Couldn’t verify the quoted limits. Choose your files again.");
  const { inputs, outputs, fileCount, training } = quote;
  if (request.mode === "training" ? !training || !positive(training.epochs) || training.epochs > 64 ||
    !Number.isFinite(training.learningRate) || training.learningRate < 1e-10 || training.learningRate > 1 :
    training != null) throw new PythonSessionError("Check the training settings.");
  if (!inputs || !outputs || fileCount === undefined || !validPorts(inputs, outputs, fileCount, true))
    throw new PythonSessionError("Couldn’t read this model’s inputs and outputs.");
  return {
    inputs, outputs, fileCount,
    ...(training ? { training } : {}),
    version: 1, taskId: quote.taskId, target: quote.target, mode: quote.mode, quoteId: quote.quoteId,
    expiresAtUtc: quote.expiresAtUtc, unitPriceUsd: quote.unitPriceUsd, maxChargeUsd: quote.maxChargeUsd,
    maxCalls: quote.maxCalls, maxDurationSeconds: quote.maxDurationSeconds, maxTransferBytes: quote.maxTransferBytes, maxOperations: quote.maxOperations,
  };
}

export function readPythonModel(request: PythonRequest, response: unknown): PythonModel | null {
  const status = statusOf(response);
  if (status === "canceled") return null;
  const model = (response as { model?: PythonModel }).model;
  if (status !== "ready" || model?.version !== 1 || !guid(model.modelId) || !guid(model.taskId) ||
      model.taskId !== request.taskId || model.target !== request.target || model.mode !== request.mode ||
      typeof model.expiresAtUtc !== "string" || !(Date.parse(model.expiresAtUtc) > Date.now()) ||
      !validPorts(model.inputs, model.outputs, model.fileCount, false))
    throw new PythonSessionError("Couldn’t read this model’s inputs and outputs.");
  return { ...request, modelId: model.modelId, inputs: model.inputs, outputs: model.outputs,
    fileCount: model.fileCount, expiresAtUtc: model.expiresAtUtc };
}

export async function preparePython(request: PythonRequest) {
  requireHost(request.mode);
  if (request.mode !== "inference") throw new PythonSessionError("Use the training import in the Windows app.");
  return readPythonModel(request, await DesktopBridge.invoke("runtime:preparePython", request));
}

export async function quotePython(model: PythonModel, rows: TensorSource[], signal: AbortSignal, training?: PythonTraining) {
  requireHost(model.mode);
  if (rows.length !== model.inputs.length) throw new PythonSessionError("Check the model’s inputs.");
  const files: File[] = [];
  let bytes = 0, characters = 0;
  const inputs = rows.map((row, i) => {
    const { name, dtype } = model.inputs[i];
    if (row.tensorName !== name) throw new PythonSessionError("Check the model’s inputs.");
    if (row.payloadType === "Binary") {
      if (!row.file?.size || !/\.npy$/i.test(row.file.name)) throw new PythonSessionError(`Choose an NPY file for ${name}.`);
      bytes += row.file.size;
      if (bytes > 128 * 1024 * 1024) throw new PythonSessionError("Choose smaller input files.");
      files.push(row.file);
      return { name };
    }
    if (row.payloadType !== "Json" || !acceptsJson(dtype) || !row.payload.trim())
      throw new PythonSessionError(`Enter JSON values for ${name}.`);
    characters += row.payload.length;
    if (characters > 2 * 1024 * 1024) throw new PythonSessionError("Use an NPY file for large inputs.");
    try { JSON.parse(row.payload); }
    catch { throw new PythonSessionError(`Check the JSON for ${name}.`); }
    // Keep integer tokens intact, including int64 values beyond JavaScript's safe integer range.
    return { name, json: row.payload };
  });
  if (model.mode === "training" && (!training || !positive(training.epochs) || training.epochs > 64 ||
      !Number.isFinite(training.learningRate) || training.learningRate < 1e-10 || training.learningRate > 1))
    throw new PythonSessionError("Check the epochs and learning rate.");
  const response = await quotePythonInputs({ version: 1, taskId: model.taskId, modelId: model.modelId,
    inputs, ...(training && { training }) }, files, signal);
  signal.throwIfAborted();
  if ((response as { status?: string } | null)?.status === "invalid")
    throw new PythonSessionError("Check each input’s shape and data type.");
  const quote = readPythonQuote(model, response);
  if (training && (training.epochs !== quote?.training?.epochs ||
      Math.fround(training.learningRate) !== Math.fround(quote.training.learningRate)))
    throw new PythonSessionError("Check the training settings.");
  if (!quote || quote.inputs.length !== rows.length || quote.inputs.some((input, i) =>
    input.name !== model.inputs[i].name || input.dtype !== model.inputs[i].dtype) ||
    JSON.stringify(quote.outputs) !== JSON.stringify(model.outputs)) throw new PythonSessionError("Check the model’s inputs.");
  return quote;
}

export async function startPython(quote: PythonQuote, confirmed: boolean) {
  requireHost(quote.mode);
  if (!confirmed) throw new PythonSessionError("Review and accept the quoted limits first.");
  if (!(Date.parse(quote.expiresAtUtc) > Date.now())) throw new PythonSessionError(errors.get("expired"));
  const status = statusOf(await DesktopBridge.invoke("runtime:startPython", {
    version: 1, taskId: quote.taskId, quoteId: quote.quoteId, confirmed,
  }));
  if (status === "canceled") return false;
  if (status !== "accepted") throw new PythonSessionError(unavailable);
  return true;
}

export async function cancelPython(taskId: string) {
  requireHost();
  const status = statusOf(await DesktopBridge.invoke("runtime:cancelPython", { version: 1, taskId }));
  if (status !== "canceled" && status !== "canceling") throw new PythonSessionError(unavailable);
}

export async function savePythonResults(taskId: string) {
  requireHost();
  const status = statusOf(await DesktopBridge.invoke("runtime:savePythonResults", { version: 1, taskId }));
  if (status !== "saved" && status !== "canceled") throw new PythonSessionError(unavailable);
  return status === "saved";
}

export function activeSession(row: PythonSession) {
  return row.state === "waiting" || row.state === "running" || row.state === "canceling";
}

// Compare USD exactly at the API's 12-decimal precision.
function units(amount: string) {
  const [whole, fraction = ""] = amount.split(".");
  return BigInt(whole + fraction.padEnd(12, "0"));
}

export function readPythonSessions(response: unknown): PythonSession[] {
  const result = response as { version?: number; sessions?: PythonSession[] } | null;
  if (result?.version !== 1 || !Array.isArray(result.sessions) || result.sessions.length > 100)
    throw new PythonSessionError(unavailable);
  const ids = new Set<string>();
  return result.sessions.map(row => {
    if (!guid(row?.taskId) || ids.has(row.taskId) || typeof row.name !== "string" || !row.name.trim() ||
        row.name.length > 128 || typeof row.state !== "string" || !Object.hasOwn(sessionStates, row.state) ||
        typeof row.target !== "string" || !Object.hasOwn(destinations, row.target) ||
        !["inference", "training"].includes(row.mode) || typeof row.canSaveResults !== "boolean" ||
        (row.canSaveResults && activeSession(row)) || !(row.delegatedOperations === 0 || positive(row.delegatedOperations)) ||
        typeof row.estimatedUsd !== "string" || !/^\d{1,15}(?:\.\d{1,12})?$/.test(row.estimatedUsd) ||
        typeof row.maxChargeUsd !== "string" || row.maxChargeUsd.length > 28 ||
        !validMaximum(row.target, row.maxChargeUsd) || units(row.estimatedUsd) > units(row.maxChargeUsd))
      throw new PythonSessionError(unavailable);
    ids.add(row.taskId);
    return { taskId: row.taskId, name: row.name, target: row.target, mode: row.mode, state: row.state,
      delegatedOperations: row.delegatedOperations, estimatedUsd: row.estimatedUsd,
      maxChargeUsd: row.maxChargeUsd, canSaveResults: row.canSaveResults };
  });
}

export async function pythonSessions() {
  requireHost();
  return readPythonSessions(await DesktopBridge.invoke("runtime:pythonSessions", { version: 1 }));
}

export const pythonSessionsKey = (account: string) => ["pythonSessions", account] as const;
