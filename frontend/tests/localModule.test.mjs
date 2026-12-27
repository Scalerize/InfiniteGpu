import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import test from "node:test";
import { readModuleResult } from "../src/features/requestor/localModule.ts";

const signature = {
  inputs: [{ name: "x", dataType: "float32", shape: [-1, 3] }],
  outputs: [{ name: "score", dataType: "float32", shape: [] }],
};

function response(bytes = Buffer.from([8, 10, 0])) {
  return {
    status: "ready",
    signature,
    graph: bytes.toString("base64"),
    sha256: createHash("sha256").update(bytes).digest("hex"),
  };
}

test("approved graph requirements survive export and reject unknown semantics", async () => {
  const kernelProfile = { version: 1, operators: 3, types: 65538 };
  const parse = profile => readModuleResult("export", { ...response(), signature: { ...signature, kernelProfile: profile } });
  assert.deepEqual((await parse(kernelProfile)).signature.kernelProfile, kernelProfile);
  for (const patch of [{ version: 2 }, { operators: 0 }, { operators: 512 }, { types: 256 }, { types: 2 ** 32 }])
    assert.equal((await parse({ ...kernelProfile, ...patch })).status, "error");
});

test("a local export retains the exact 8 MiB graph and scalar and dynamic shapes", async () => {
  const bytes = Buffer.alloc(8 * 1024 * 1024, 0xfb);
  const result = await readModuleResult("export", response(bytes));
  assert.equal(result.status, "ready");
  assert.equal(result.model.name, "model.onnx");
  assert.equal(result.model.size, bytes.length);
  assert.deepEqual(Buffer.from(await result.model.arrayBuffer()), bytes);
  assert.deepEqual(result.signature, signature);
});

test("reject empty, oversized and corrupt exports", async () => {
  for (const payload of [
    response(Buffer.alloc(0)),
    response(Buffer.alloc(8 * 1024 * 1024 + 1)),
    { ...response(), graph: "????" },
    { ...response(), sha256: "a".repeat(64) },
    { ...response(), signature: { inputs: [], outputs: [] } },
    { ...response(), signature: { inputs: signature.inputs, outputs: signature.inputs } },
    { ...response(), signature: { ...signature, inputs: [{ ...signature.inputs[0], shape: [-2] }] } },
    { ...response(), signature: { ...signature, inputs: [{ ...signature.inputs[0], shape: [1.5] }] } },
    { ...response(), signature: { ...signature, inputs: [{ ...signature.inputs[0], name: "../bad" }] } },
  ]) assert.equal((await readModuleResult("export", payload)).status, "error");
});

test("a local run cannot attach data to the form or disclose a script error", async () => {
  assert.deepEqual(await readModuleResult("run", { status: "saved" }), { status: "saved" });
  assert.deepEqual(await readModuleResult("export", { status: "canceled" }), { status: "canceled" });
  assert.equal((await readModuleResult("run", response())).status, "error");
  assert.equal((await readModuleResult("run", { ...response(), status: "saved" })).status, "error");
  assert.equal((await readModuleResult("export", { status: "saved" })).status, "error");
  const error = await readModuleResult("export", { status: "untrusted stderr", error: "/some/private/file" });
  assert.equal(error.status, "error");
  assert.doesNotMatch(error.message, /stderr|private/);
});
