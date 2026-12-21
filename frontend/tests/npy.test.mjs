import test from "node:test";
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { assembleNpy } from "../src/features/requestor/npyAssembly.ts";
import { batchOutputs, collectParts } from "../src/features/requestor/npyOutputs.ts";
import { workLabel } from "../src/features/requestor/workResults.ts";

const taskId = crypto.randomUUID();
const stageKey = "a".repeat(32) + ":2";
const hash = data => createHash("sha256").update(data).digest("hex");
function batch(index) {
  const id = crypto.randomUUID();
  return {
    taskId, id, status: "Completed", partition: { isTerminal: true, partitionKey: `${stageKey}:${index}` },
    executionSpec: { runMode: "inference", shard: { index, count: 3 } },
    outputArtifacts: [{
      tensorName: "logits", fileFormat: "npy", payloadType: "Binary", sha256: hash(String(index)),
      fileUrl: `/api/tasks/artifact?taskId=${taskId}&subtaskId=${id}&fileType=2&inputName=logits&fileExtension=npy`,
    }],
  };
}

test("collects all terminal outputs by microbatch index across pages, ignoring IGT transfers", async () => {
  const rows = [batch(2), batch(1), batch(0)];
  const step = batch(0);
  step.partition.isTerminal = false;
  step.outputArtifacts[0].fileFormat = "igt";
  assert.match(workLabel(step).detail, /IGT transfer/);
  assert.deepEqual(batchOutputs(taskId, [step]), []);
  const [output] = batchOutputs(taskId, rows);
  assert.deepEqual(output, { taskId, name: "logits", count: 3, stageKey });
  const parts = await collectParts(output, [rows[0], step], async skip => {
    assert.equal(skip, 2);
    return [rows[1], rows[2]];
  });
  assert.deepEqual(parts.map(p => p.sha256), [0, 1, 2].map(n => hash(String(n))));
});

test("refuses duplicate, missing, unsigned, swapped and cross-task outputs", async () => {
  const first = batch(0);
  const [output] = batchOutputs(taskId, [first]);
  const swapped = batch(2);
  swapped.outputArtifacts[0].fileUrl = first.outputArtifacts[0].fileUrl;
  const unsigned = batch(2);
  delete unsigned.outputArtifacts[0].sha256;
  for (const candidate of [batch(1), unsigned, swapped, { ...batch(2), taskId: crypto.randomUUID() }]) {
    await assert.rejects(collectParts(output, [first, batch(1), candidate], async () => []), /microbatches/);
  }
  assert.deepEqual(batchOutputs(taskId, [unsigned]), []);
  await assert.rejects(collectParts(output, [first], async () => [first]), /microbatches/);
});

function npy(body, dims, dtype = "<i8") {
  const header = Buffer.alloc(128, 32);
  header.set([147, 78, 85, 77, 80, 89, 1, 0, 118, 0]);
  header.write(`{'descr': '${dtype}', 'fortran_order': False, 'shape': (${dims}), }`, 10, "ascii");
  header[127] = 10;
  return Buffer.concat([header, body]);
}

const raw = Buffer.from(new BigInt64Array([9223372036854775807n, -4n, -9223372036854775808n]).buffer);
const samples = [npy(raw.subarray(0, 8), "1, 1"), npy(raw.subarray(8), "2, 1")];
function segment(bytes) {
  const stream = new ReadableStream({
    start(controller) {
      // Exercise read boundaries inside the magic, lengths, shape text and raw tensor elements.
      for (let i = 0; i < bytes.length; i += 3) controller.enqueue(bytes.subarray(i, i + 3));
      controller.close();
    },
  });
  return { digest: hash(bytes), response: new Response(stream) };
}

test("combines unbalanced arrays preserving signed 64-bit bits and row order", async () => {
  const result = await assembleNpy(2, async i => segment(samples[i]), undefined, new AbortController().signal);
  const file = Buffer.from(await result.arrayBuffer());
  const offset = 10 + file.readUInt16LE(8);
  assert.equal(offset % 64, 0);
  assert.match(file.subarray(10, offset).toString("ascii"), /'shape': \(3, 1\)/);
  assert.deepEqual(file.subarray(offset), raw);
});

function fileWriter() {
  const file = {
    position: 0, bytes: Buffer.alloc(8192), closed: false, aborted: false,
    async createWritable() { return this; },
    async seek(position) { this.position = position; },
    async write(data) { this.bytes.set(data, this.position); this.position += data.length; },
    async close() { this.closed = true; },
    async abort() { this.aborted = true; },
  };
  return file;
}

test("direct file saving replaces the header only after verifying every tensor", async () => {
  const file = fileWriter();
  const result = await assembleNpy(2, async i => segment(samples[i]), file, new AbortController().signal);
  assert.equal(result, undefined);
  assert.equal(file.closed, true);
  assert.equal(file.aborted, false);
  const offset = 10 + file.bytes.readUInt16LE(8);
  assert.deepEqual(file.bytes.subarray(offset, offset + raw.length), raw);
});

test("rejects malformed or corrupt shards and abandons partial file writes", async () => {
  const altered = Buffer.from(samples[1]);
  altered[0] = 0;
  for (const bad of [altered, npy(raw, "1, 3"), npy(raw, "3, 1", "<f8"), npy(raw, "3, 1", ">i8"),
    samples[1].subarray(0, -1), Buffer.concat([samples[1], Buffer.from([1])]), npy(raw, "3, __import__('os')")]) {
    const file = fileWriter();
    await assert.rejects(assembleNpy(2, async i => segment(i ? bad : samples[0]), file,
      new AbortController().signal), /layout/);
    assert.equal(file.aborted, true);
    assert.equal(file.closed, false);
  }
  const file = fileWriter();
  await assert.rejects(assembleNpy(2, async i => ({ ...segment(samples[i]), digest: hash("wrong") }),
    file, new AbortController().signal), /SHA-256/);
  assert.equal(file.aborted, true);
  assert.equal(file.closed, false);
  await assert.rejects(assembleNpy(2, async i => segment(samples[1 - i]), undefined,
    new AbortController().signal), /layout/);
});

test("limits the Blob fallback before buffering an oversized body and respects cancellation", async () => {
  const large = npy(Buffer.alloc(0), "40000000, 1");
  await assert.rejects(assembleNpy(2, async () => segment(large), undefined, new AbortController().signal), /256 MiB/);
  const stop = new AbortController();
  const file = fileWriter();
  await assert.rejects(assembleNpy(2, async i => {
    stop.abort();
    return segment(samples[i]);
  }, file, stop.signal), { name: "AbortError" });
  assert.equal(file.aborted, true);
  assert.equal(file.closed, false);
});
