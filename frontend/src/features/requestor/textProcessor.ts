import type { OnnxDraft, TensorSource } from "./requestDraft.ts";
import { tokenPayload } from "./tokenInputs.ts";
import { isDecoder, type TokenDecoder } from "./textResults.ts";

export interface ProcessedText {
  className: string;
  length: number;
  truncated: boolean;
  decoder?: TokenDecoder | null;
}

export interface TextDraft {
  text: string;
  textPair: string;
  maxLength: string;
  maxNewTokens?: string;
  report?: ProcessedText;
}

export const newTextDraft = (): TextDraft => ({ text: "", textPair: "", maxLength: "512" });

export function textError(value: TextDraft, withMedia = false) {
  if (withMedia && value.textPair) return "Use a single text with this file.";
  if (value.maxNewTokens !== undefined) {
    if (withMedia && value.text) return "Clear the text to generate a description from the file.";
    if (!withMedia && !value.text.trim()) return "Enter a prompt to generate text.";
    if (value.textPair) return "Use one prompt to generate text.";
    if (!/^\d+$/.test(value.maxNewTokens) || +value.maxNewTokens < 1 || +value.maxNewTokens > 128)
      return "Choose between 1 and 128 new tokens.";
  }
  if (!value.text && !value.textPair) return;
  if (!value.text.trim()) return "Enter the first text or clear both texts to provide tensor inputs.";
  if (value.textPair && !value.textPair.trim()) return "Enter a second text or leave it empty.";
  if (value.text.includes("\0") || value.textPair.includes("\0")) return "Remove null characters from the text.";
  const utf8 = new TextEncoder();
  if (utf8.encode(value.text).length + utf8.encode(value.textPair).length > 65536)
    return "Shorten the text to 64 KiB or less.";
  if (!/^\d+$/.test(value.maxLength) || +value.maxLength < 1 || +value.maxLength > 4096)
    return "Choose a whole number from 1 to 4,096 tokens.";
}

export function textOptions(value?: TextDraft, withMedia = false) {
  if (!value) return;
  const error = textError(value, withMedia);
  if (error) throw new Error(error);
  if (!value.text) return;
  return { text: value.text, ...(value.textPair && { textPair: value.textPair }), maxLength: Number(value.maxLength),
    ...(value.maxNewTokens && { generation: { maxNewTokens: Number(value.maxNewTokens) } }) };
}

export function matchesGeneration(outputs: OnnxDraft["outputs"], requested?: number, decoder?: TokenDecoder | null) {
  if (requested === undefined) return decoder == null;
  if (!isDecoder(decoder) || decoder.maxNewTokens !== requested || outputs.length !== 2) return false;
  const [ids, lengths] = outputs;
  return ids.tensorName === "generated_ids" && ids.dataType === "int64" &&
    ids.shape?.length === 2 && ids.shape[0] === -1 && ids.shape[1] === requested &&
    lengths.tensorName === "generated_length" && lengths.dataType === "int64" &&
    lengths.shape?.length === 1 && lengths.shape[0] === -1;
}

export function textInputs(maxLength: number, fields: Pick<OnnxDraft, "inputs" | "outputs" | "targets">,
    tokens?: Record<string, number[]>, report?: ProcessedText, maxNewTokens?: number) {
  const invalid = () => new Error("The text inputs do not match this model. Clear the text to supply tensors directly.");
  if (!tokens || !report || typeof report.className !== "string" || !/^[A-Za-z]\w{0,127}$/.test(report.className) ||
      !Number.isInteger(report.length) || report.length < 1 || report.length > maxLength || typeof report.truncated !== "boolean" ||
      !Object.hasOwn(tokens, "input_ids") || fields.inputs.length !== Object.keys(tokens).length) throw invalid();
  if (!matchesGeneration(fields.outputs, maxNewTokens, report.decoder) ||
      report.decoder && report.className !== report.decoder.className) throw invalid();
  const names = new Set(Object.keys(tokens));
  const inputs = fields.inputs.map((row): TensorSource => {
    if (!names.delete(row.tensorName) || !["input_ids", "attention_mask", "token_type_ids"].includes(row.tensorName) ||
        row.dataType !== "int64" || (row.tensorName === "input_ids" && report.decoder &&
          tokens.input_ids?.some(id => id >= report.decoder!.vocabSize))) throw invalid();
    return { ...row, payloadType: "Json", payload: tokenPayload(tokens, row, report.length, true) };
  });
  return { ...fields, inputs };
}
