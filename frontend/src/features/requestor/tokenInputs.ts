import type { TensorSource } from "./requestDraft.ts";

export function tokenPayload(inputs: Record<string, number[]>, row: TensorSource, length: number, dynamic = false) {
  const name = row.tensorName;
  const max = name.endsWith("attention_mask") ? 1 : 0x7fff_ffff;
  const ids = inputs[name];
  if (!Object.hasOwn(inputs, name) || !Array.isArray(ids) || ids.length !== length ||
      row.shape?.length !== 2 || row.shape[0] !== (dynamic ? -1 : 1) || row.shape[1] !== (dynamic ? -1 : length) ||
      !ids.every(n => Number.isInteger(n) && n >= 0 && n <= max))
    throw new Error("The converted model has different inputs. Check the vocabulary and token limits.");
  return JSON.stringify([ids]);
}
