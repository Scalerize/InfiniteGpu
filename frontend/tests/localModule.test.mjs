import { configureHost, host } from "../src/shared/host.ts";
import { readPythonQuote, readPythonSessions, startPython, preparePython } from "../src/features/requestor/pythonSession.ts";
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
  const parse = profile => readModuleResult({ ...response(), signature: { ...signature, kernelProfile: profile } });
  assert.deepEqual((await parse(kernelProfile)).signature.kernelProfile, kernelProfile);
  for (const patch of [{ version: 2 }, { operators: 0 }, { operators: 512 }, { types: 256 }, { types: 2 ** 32 }])
    assert.equal((await parse({ ...kernelProfile, ...patch })).status, "error");
});

test("a local export retains the exact 8 MiB graph and scalar and dynamic shapes", async () => {
  const bytes = Buffer.alloc(8 * 1024 * 1024, 0xfb);
  const result = await readModuleResult(response(bytes));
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
  ]) assert.equal((await readModuleResult(payload)).status, "error");
});

test("capture accepts only an exported graph and never discloses a script error", async () => {
  assert.deepEqual(await readModuleResult({ status: "canceled" }), { status: "canceled" });
  assert.equal((await readModuleResult({ ...response(), status: "saved" })).status, "error");
  assert.equal((await readModuleResult({ status: "saved" })).status, "error");
  const error = await readModuleResult({ status: "untrusted stderr", error: "/some/private/file" });
  assert.equal(error.status, "error");
  assert.doesNotMatch(error.message, /stderr|private/);
});

const request = { version: 1, taskId: crypto.randomUUID(), mode: "inference", name: "Custom model", target: "network" };
const quote = { ...request, quoteId: crypto.randomUUID(), expiresAtUtc: new Date(Date.now() + 120000).toISOString(),
  fileCount: 3, inputs: [], outputs: ["result"], unitPriceUsd: "0.001", maxChargeUsd: "0.25", maxDurationSeconds: 100, maxTransferBytes: 1200000, maxCalls: 250, maxOperations: 500 };

test("delegation binds the offer to its task, destination, phase, costs and limits", () => {
  const review = patch => readPythonQuote(request, { status: "ready", quote: { ...quote, ...patch } });
  assert.equal(review({}).unitPriceUsd, "0.001");
  assert.equal(readPythonQuote(request, { status: "canceled" }), null);
  for (const patch of [{ version: 2 }, { target: "mixed" }, { taskId: crypto.randomUUID() },
    { mode: "training" }, { quoteId: "" }, { expiresAtUtc: "2000-01-01T00:00:00Z" }, { expiresAtUtc: "invalid" },
    { maxTransferBytes: 1.2 }, { maxDurationSeconds: -1 }, { maxCalls: 0 }, { maxOperations: 0 },
    { unitPriceUsd: "1e-3" }, { maxChargeUsd: 1 }, { maxChargeUsd: "0" }])
    assert.throws(() => review(patch), /verify the quoted limits/);
  const own = { ...request, target: "personal" };
  const personal = { ...quote, target: "personal" };
  assert.throws(() => readPythonQuote(own, { status: "ready", quote: personal }));
  assert.equal(readPythonQuote(own, { status: "ready", quote: {
    ...personal, unitPriceUsd: "0.0", maxChargeUsd: "0" } }).maxChargeUsd, "0");
});

test("the wizard requires a complete signature and validates every port", () => {
  const image = { name: "image", dtype: "float32", shape: [1, 3, 224, 224], bytes: 602240 };
  const signature = { inputs: [image], outputs: ["prediction"], fileCount: 4 };
  const review = patch => readPythonQuote(request, { status: "ready", quote: { ...quote, ...patch } });
  assert.throws(() => review({ inputs: undefined, outputs: undefined, fileCount: undefined }), /inputs and outputs/);
  assert.deepEqual(review(signature).inputs, [image]);
  assert.deepEqual(review({ ...signature, inputs: [] }).outputs, ["prediction"]);
  for (const patch of [{ outputs: [] }, { inputs: undefined }, { fileCount: 1 }, { outputs: ["a", "a"] },
    { inputs: [image, image] }, { inputs: [{ ...image, bytes: 0 }] }, { inputs: [{ ...image, shape: [1, -3] }] },
    { outputs: ["../untrusted"] }, { inputs: [{ ...image, dtype: "float 32" }] }])
    assert.throws(() => review({ ...signature, ...patch }), /inputs and outputs/);
});

test("session summaries reject duplicated IDs, unsafe messages and overcharged or unfinished results", () => {
  const row = { ...request, state: "running", delegatedOperations: 3, estimatedUsd: "0.001",
    maxChargeUsd: "0.2", canSaveResults: false };
  const sessions = (...rows) => readPythonSessions({ version: 1, sessions: rows });
  assert.equal(sessions(row)[0].delegatedOperations, 3);
  assert.throws(() => sessions(row, row));
  for (const patch of [{ delegatedOperations: -1 }, { estimatedUsd: "0.200000000001" },
    { state: "other" }, { canSaveResults: true }, { target: "personal" }])
    assert.throws(() => sessions({ ...row, ...patch }));
  assert.throws(() => readPythonQuote(request, { status: "untrusted stderr" }), error => !/stderr/.test(error.message));
});

test("only an explicitly capable desktop may prepare and launch, and only with fresh consent", async () => {
  const desktop = { deviceKind: "desktop", operatingSystem: "windows", version: "2.0.0.0", bridgeVersion: 1 };
  configureHost(desktop);
  assert.equal(host.pythonDelegation, false);
  await assert.rejects(preparePython(request), /Windows app/);
  configureHost({ ...desktop, pythonDelegationVersion: 2, deviceKind: "phone", operatingSystem: "android" });
  assert.equal(host.pythonDelegation, false);
  await assert.rejects(preparePython(request), /Windows app/);
  configureHost({ ...desktop, pythonDelegationVersion: 2 });
  await assert.rejects(preparePython({ ...request, mode: "training" }), /Windows app/);
  await assert.rejects(startPython(quote, false), /accept/);
  await assert.rejects(startPython({ ...quote, expiresAtUtc: "2000-01-01T00:00:00Z" }, true), /expired/);
  assert.throws(() => configureHost({ version: "2.0.0.0" }), /Unsupported host/);
  assert.throws(() => configureHost(null), /Unsupported host/);
});
