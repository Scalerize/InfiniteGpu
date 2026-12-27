import { validHubSelector } from "./hubSelector.ts";
import type { TaskResultFile } from "./taskResults.ts";

export interface TokenDecoder {
  version: 1;
  className: string;
  sha256: string;
  configSha256: string;
  vocabSize: number;
  maxNewTokens: number;
}

export interface PinnedDecoder {
  repository: string;
  revision: string;
  file: string;
  digest: string;
  decoder: TokenDecoder;
}

const hash = /^[a-f0-9]{64}$/;
export function isDecoder(value?: TokenDecoder | null): value is TokenDecoder {
  return !!value && value.version === 1 && typeof value.className === "string" && /^[A-Za-z]\w{0,127}$/.test(value.className) &&
    typeof value.sha256 === "string" && hash.test(value.sha256) &&
    typeof value.configSha256 === "string" && hash.test(value.configSha256) &&
    Number.isInteger(value.vocabSize) && value.vocabSize > 0 && value.vocabSize <= 0x7fff_ffff &&
    Number.isInteger(value.maxNewTokens) && value.maxNewTokens > 0 && value.maxNewTokens <= 128;
}

function read(file: TaskResultFile, size: number) {
  if (!file.payload || file.format !== "json" || file.payload.length > 4096) return;
  try {
    const tensor = JSON.parse(file.payload);
    if (tensor?.dtype !== "int64" || !Array.isArray(tensor.shape) || tensor.shape[0] !== 1 ||
        (size === 0 ? tensor.shape.length !== 1 : tensor.shape.length !== 2 || tensor.shape[1] !== size) ||
        !Array.isArray(tensor.data) || tensor.data.length !== (size || 1)) return;
    return tensor.data as number[];
  } catch { return; }
}

export function textResult(file: TaskResultFile, files: TaskResultFile[]) {
  const match = /^(item-\d+-)?generated_ids$/.exec(file.name);
  const source = file.textDecoder;
  if (!match || !source || !isDecoder(source.decoder) ||
      typeof source.file !== "string" || source.file.length > 1024 ||
      typeof source.digest !== "string" || !hash.test(source.digest) ||
      source.file.split("/").at(-1) !== `capture-${source.digest}.onnx` ||
      typeof source.revision !== "string" || !/^[a-f0-9]{40}$/.test(source.revision) ||
      typeof source.repository !== "string" || source.repository.split("/").length !== 2 ||
      !validHubSelector(source.repository + "/" + source.file)) return;
  const lengthName = (match[1] ?? "") + "generated_length";
  const lengths = files.filter(row => row.name === lengthName);
  if (lengths.length !== 1) return;
  const length = read(lengths[0], 0)?.[0];
  const ids = read(file, source.decoder.maxNewTokens);
  if (!ids || !length || !Number.isInteger(length) || length < 1 || length > ids.length ||
      ids.some(id => !Number.isInteger(id) || id < 0 || id >= source.decoder.vocabSize)) return;
  return { source, tokenIds: ids.slice(0, length) };
}
