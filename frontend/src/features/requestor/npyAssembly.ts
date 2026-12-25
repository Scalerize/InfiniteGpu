import { sha256 } from "@noble/hashes/sha2.js";
import { bytesToHex } from "@noble/hashes/utils.js";

// The desktop supports up to 256 axes. Reserve enough ASCII digits for every Int32 dimension.
const headerBytes = 4096;
const memoryLimit = 256 * 1024 * 1024;
const magic = [0x93, 78, 85, 77, 80, 89, 1, 0];
const format = /^\{\s*'descr'\s*:\s*'(<[iuf][248]|\|[iub]1)'\s*,\s*'fortran_order'\s*:\s*False\s*,\s*'shape'\s*:\s*\(([\d, ]+)\)\s*,?\s*\}\s*$/;

export class NpyError extends Error {}

function invalid(): never {
  throw new NpyError("A microbatch has an invalid or incompatible NumPy layout.");
}

interface Layout {
  dtype: string;
  shape: number[];
  bytes: number;
}

/** Accept the little-endian numeric format emitted by the desktop. Never evaluate Python literals. */
export function layout(bytes: Uint8Array): Layout {
  const match = format.exec(new TextDecoder().decode(bytes));
  if (!match || bytes.at(-1) !== 10) invalid();
  const dtype = match[1];
  const dims = match[2].trim().replace(/,$/, "").split(",").map(value => value.trim());
  if (!dims.length || dims.length > 256 || dims.some(value => !/^\d{1,10}$/.test(value))) invalid();
  const shape = dims.map(Number);
  if (!shape[0] || shape.some(size => size > 2147483647)) invalid();
  let length = Number(dtype.at(-1));
  for (const size of shape) {
    length *= size;
    if (!Number.isSafeInteger(length) || length > 2147483647) invalid();
  }
  return { dtype, shape, bytes: length };
}

function header({ dtype, shape }: Layout) {
  const text = `{'descr': '${dtype}', 'fortran_order': False, 'shape': (${shape.join(", ")}${shape.length === 1 ? "," : ""}), }`;
  const bytes = new Uint8Array(headerBytes).fill(32);
  bytes.set(magic);
  new DataView(bytes.buffer).setUint16(8, bytes.length - 10, true);
  bytes.set(new TextEncoder().encode(text), 10);
  bytes[bytes.length - 1] = 10;
  return bytes;
}

interface PartStream { response: Response; digest: string }

/** Preserve every payload byte, including NaNs and 64-bit integers. Only the leading shape changes. */
export async function assembleNpy(count: number, read: (index: number) => Promise<PartStream>,
  target: FileSystemFileHandle | undefined, signal: AbortSignal): Promise<Blob | undefined> {
  if (!Number.isInteger(count) || count < 2 || count > 1024) invalid();
  signal.throwIfAborted();
  const sink = await target?.createWritable();
  const pieces: Blob[] = [];
  const rows: number[] = [];
  let combined: Layout | undefined;
  try {
    if (sink) await sink.write(new Uint8Array(headerBytes));
    for (let index = 0; index < count; index++) {
      signal.throwIfAborted();
      const { response, digest } = await read(index);
      if (response.status !== 200 || !response.body) throw new NpyError("A microbatch could not be downloaded.");
      const reader = response.body.getReader();
      const hash = sha256.create();
      const prefix = new Uint8Array(headerBytes);
      let used = 0;
      let end = 10;
      let remaining: number | undefined;
      try {
        while (true) {
          signal.throwIfAborted();
          const { value, done } = await reader.read();
          if (done) break;
          hash.update(value);
          let offset = 0;
          while (used < end && offset < value.length) {
            const take = Math.min(end - used, value.length - offset);
            prefix.set(value.subarray(offset, offset + take), used);
            used += take;
            offset += take;
            if (used === 10) {
              if (!magic.every((byte, i) => byte === prefix[i])) invalid();
              end = 10 + new DataView(prefix.buffer).getUint16(8, true);
              if (end <= 10 || end > prefix.length || end % 16) invalid();
            }
            if (used !== end) continue;
            const item = layout(prefix.subarray(10, end));
            const length = response.headers.get("Content-Length");
            if (length !== null && Number(length) !== item.bytes + end) invalid();
            rows.push(item.shape[0]);
            if (!combined) combined = item;
            else {
              if (item.dtype !== combined.dtype || item.shape.length !== combined.shape.length ||
                item.shape.some((n, i) => i > 0 && n !== combined!.shape[i])) invalid();
              combined.shape[0] += item.shape[0];
              if (combined.shape[0] > 2147483647) invalid();
              combined.bytes += item.bytes;
            }
            if (!sink && combined.bytes + headerBytes > memoryLimit)
              throw new NpyError("Use a browser with direct file saving for results over 256 MiB, or download individual microbatches.");
            remaining = item.bytes;
          }
          if (offset === value.length) continue;
          const bytes = value.subarray(offset);
          if (remaining === undefined || bytes.length > remaining) invalid();
          remaining -= bytes.length;
          if (sink) await sink.write(bytes);
          else pieces.push(new Blob([bytes]));
        }
        if (remaining !== 0) invalid();
        if (bytesToHex(hash.digest()) !== digest.toLowerCase())
          throw new NpyError("The SHA-256 check failed for a microbatch. The combined file was discarded.");
      } finally {
        hash.destroy();
        await reader.cancel().catch(() => undefined);
        reader.releaseLock();
      }
    }
    if (!combined) invalid();
    // Match the exact integer boundaries used by TrainingShardPlanner.ComputeRange in the desktop.
    const total = combined.shape[0];
    if (rows.some((n, i) => n !== Math.floor(total * (i + 1) / count) - Math.floor(total * i / count))) invalid();
    signal.throwIfAborted();
    const prefix = header(combined);
    if (!sink) return new Blob([prefix, ...pieces], { type: "application/octet-stream" });
    await sink.seek(0);
    await sink.write(prefix);
    signal.throwIfAborted();
    await sink.close();
  } catch (error) {
    await sink?.abort().catch(() => undefined);
    throw error;
  }
}
