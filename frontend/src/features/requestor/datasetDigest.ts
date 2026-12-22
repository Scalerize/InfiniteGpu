import { formatBytes } from "../../shared/utils/formatBytes.ts";
import { sha256 } from "@noble/hashes/sha2.js";
import { bytesToHex } from "@noble/hashes/utils.js";
import { datasetLimit, inlineLimit, jsonLineText, type DatasetDigest } from "./dataset.ts";

/** Hash the original file bytes, retaining at most one line across read boundaries. */
export async function inspectDataset(
  file: Blob,
  jsonLines: boolean,
  report?: (percent: number) => void, maxBytes = datasetLimit
): Promise<DatasetDigest> {
  if (!file.size || file.size > maxBytes) throw new Error(`Choose a non-empty text file up to ${formatBytes(maxBytes)}.`);
  const decoder = new TextDecoder("utf-8", { fatal: true });
  const sha = sha256.create();
  const line = new Uint8Array(inlineLimit + 1);
  let length = 0;
  let number = 1;
  let sequences = 0;
  let previous = -1;
  const tooLong = () => new Error(`Line ${number} exceeds 128 KiB. Split it into shorter examples.`);
  function finishLine() {
    if (length && line[length - 1] === 13) length--;
    if (length > inlineLimit) throw tooLong();
    let value;
    try { value = decoder.decode(line.subarray(0, length)); }
    catch { throw new Error(`Line ${number} is not valid UTF-8.`); }
    if (value.trim()) {
      if (jsonLines) jsonLineText(value, number);
      sequences++;
    }
    number++;
    length = 0;
  }

  try {
    // Explicit slices keep reads bounded even if the Blob implementation does not stream.
    const blockSize = 1024 * 1024;
    for (let offset = 0; offset < file.size; offset += blockSize) {
      const block = new Uint8Array(await file.slice(offset, offset + blockSize).arrayBuffer());
      sha.update(block);
      let start = 0;
      while (start < block.length) {
        const newline = block.indexOf(10, start);
        const end = newline < 0 ? block.length : newline;
        if (length + end - start > line.length) throw tooLong();
        line.set(block.subarray(start, end), length);
        length += end - start;
        if (newline >= 0) finishLine();
        start = end + 1;
      }
      const percent = Math.floor(100 * (offset + block.byteLength) / file.size);
      if (percent !== previous) report?.(percent);
      previous = percent;
    }
    if (length) finishLine();
    if (!sequences) throw new Error("Provide at least one sequence.");
    return { sha256: bytesToHex(sha.digest()).toUpperCase(), sequences };
  } finally {
    sha.destroy();
  }
}
