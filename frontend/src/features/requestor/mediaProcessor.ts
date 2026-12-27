import type { OnnxDraft, TensorSource } from "./requestDraft.ts";
import { matchesGeneration } from "./textProcessor.ts";
import type { TokenDecoder } from "./textResults.ts";

interface PreparedMedia { textLength?: number; decoder?: TokenDecoder | null }
export interface MediaDraft extends PreparedMedia { file: File | null; className?: string }
export interface MediaReport extends PreparedMedia { className: string; tensors: Record<string, string> }

const types = { float32: ["<f4", 4], int32: ["<i4", 4], int64: ["<i8", 8], bool: ["|b1", 1] } as const;

export function mediaError(file: File) {
  if (!file.size || file.size > 16 * 1048576) return "Choose a non-empty image or WAV file up to 16 MiB.";
  if (!/\.(?:png|jpe?g|bmp|webp|wav)$/i.test(file.name)) return "Choose a PNG, JPEG, BMP, WebP or PCM WAV file.";
}

function invalid(): never {
  throw new Error("The prepared media does not match the model inputs. Choose another file or provide tensors directly.");
}

/** Verify the desktop-produced NPY header before offering this input for upload. */
const textPorts = new Set(["input_ids", "token_type_ids", "attention_mask", "position_ids"]);

function tensorFile(port: TensorSource, data: string, limit: number, textLength?: number) {
  let shape = port.shape;
  if (textLength !== undefined && textPorts.has(port.tensorName)) {
    if (!shape || shape.length !== 2 || shape[1] !== -1 && shape[1] !== textLength ||
        !["int64", "int32"].includes(port.dataType ?? "") &&
        !(port.tensorName === "attention_mask" && port.dataType === "bool")) invalid();
    shape = [shape[0], textLength];
  }
  const type = port.dataType;
  if (typeof data !== "string" || data.length > Math.ceil(limit / 3) * 4 ||
      !type || !Object.hasOwn(types, type) || !shape || shape.length < 1 || shape.length > 6 ||
      shape[0] !== -1 || !shape.slice(1).every(d => Number.isSafeInteger(d) && d > 0) ||
      !/^[a-zA-Z_]\w{0,127}$/.test(port.tensorName)) invalid();
  const [dtype, width] = types[type as keyof typeof types];
  const dims = [1, ...shape.slice(1)];
  const bytes = dims.reduce((n, d) => n * d, Number(width));
  if (bytes > limit || data.length > Math.ceil((bytes + 1024) / 3) * 4) invalid();
  const raw = atob(data);
  const start = 10 + raw.charCodeAt(8) + raw.charCodeAt(9) * 256;
  if (raw.slice(0, 8) !== "\x93NUMPY\x01\x00" || start % 64 || raw.length !== start + bytes || raw.length > limit ||
      raw.slice(10, start).trim() !== "{'descr': '" + dtype + "', 'fortran_order': False, 'shape': (" +
        dims.join(", ") + (dims.length === 1 ? "," : "") + "), }") invalid();
  const buffer = new Uint8Array(raw.length);
  for (let i = 0; i < buffer.length; ++i) buffer[i] = raw.charCodeAt(i);
  return new File([buffer], port.tensorName + ".npy", { type: "application/octet-stream" });
}

export function mediaInputs(fields: Pick<OnnxDraft, "inputs" | "outputs" | "targets">, report: MediaReport | undefined,
    limit: number, maxTokens?: number, maxNewTokens?: number) {
  if (!report || typeof report.className !== "string" || !/^[A-Za-z]\w{0,127}$/.test(report.className) ||
      !report.tensors || typeof report.tensors !== "object" || Array.isArray(report.tensors)) invalid();
  const names = new Set(Object.keys(report.tensors));
  if (names.size !== fields.inputs.length || names.size < 1 || names.size > 8) invalid();
  if (!matchesGeneration(fields.outputs, maxNewTokens, report.decoder) ||
      report.decoder && (maxTokens !== undefined || !["input_values", "input_features", "pixel_values"].some(n => names.has(n)))) invalid();
  if (maxTokens !== undefined) {
    if (!Number.isInteger(maxTokens) || maxTokens < 1 || maxTokens > 4096 ||
        !Number.isInteger(report.textLength) || report.textLength! < 1 || report.textLength! > maxTokens ||
        !names.has("input_ids") || ![...names].some(name => !textPorts.has(name))) invalid();
  } else if (report.textLength != null) invalid();
  let budget = 32 * 1048576 + names.size * 1024;
  const inputs = fields.inputs.map((row): TensorSource => {
    if (!names.delete(row.tensorName)) invalid();
    const file = tensorFile(row, report.tensors[row.tensorName], Math.min(limit, budget), report.textLength);
    budget -= file.size;
    return { ...row, file, payloadType: "Binary", payload: "" };
  });
  return { ...fields, inputs };
}
