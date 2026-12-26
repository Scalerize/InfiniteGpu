import { createHash } from "node:crypto";
import { readArtifact } from "../../frontend/src/features/requestor/artifacts.ts";
import { verifyParts } from "../../frontend/src/features/requestor/npyOutputs.ts";
import { assembleNpy } from "../../frontend/src/features/requestor/npyAssembly.ts";

function check(valid, reason) {
  if (!valid) throw new Error(reason);
}

async function run() {
  let input = "";
  for await (const chunk of process.stdin) {
    input += chunk;
    check(input.length <= 64 * 1024, "oversized control message");
  }
  const { api, storagePort, token, taskId, batches, expected } = JSON.parse(input);
  const host = new URL(api);
  check(host.protocol === "http:" && host.hostname === "127.0.0.1" &&
    !host.username && !host.password && host.port && Number(host.port) !== storagePort, "expected local API");
  const signal = AbortSignal.timeout(45_000);
  const get = async ref => {
    const url = new URL(ref, host);
    check(url.origin === host.origin && url.pathname.startsWith("/api/tasks/"), "invalid task address");
    const response = await fetch(url, {
      headers: { Authorization: "Bearer " + token, Accept: "application/json" }, redirect: "error", signal,
    });
    check(response.ok, "the owner could not read this artifact");
    return response.json();
  };
  const outputs = await get(`/api/tasks/${taskId}/results`);
  check(outputs.length === expected.length && outputs.length > 0, "missing aggregate results");
  for (const output of outputs) {
    const reference = expected.find(result => result.name === output.name);
    check(!!reference, "unknown output");
    const parts = output.numpyParts ?? [{ reference: output.fileUrl, sha256: output.sha256 }];
    if (batches === 1) {
      const file = readArtifact(output.fileUrl);
      check(file?.taskId === taskId && file.inputName === output.name &&
        file.fileType === 2 && file.fileExtension === "npy", "invalid terminal artifact");
    } else verifyParts(taskId, output.name, parts);
    check(parts.length === batches, "unexpected batch count");
    const fetchPart = async index => {
      const { downloadUrl } = await get(parts[index].reference);
      const url = new URL(downloadUrl);
      check(url.origin === `http://127.0.0.1:${storagePort}` && url.pathname.startsWith("/devstoreaccount1/") &&
        url.searchParams.has("sig") && !url.username && !url.password, "expected local signed blob");
      const response = await fetch(url, { credentials: "omit", redirect: "error", signal });
      return { digest: parts[index].sha256, response };
    };
    const blob = batches === 1 ? (await fetchPart(0)).response : await assembleNpy(parts.length, fetchPart, undefined, signal);
    const bytes = Buffer.from(await blob.arrayBuffer());
    if (batches === 1) check(createHash("sha256").update(bytes).digest("hex") === parts[0].sha256.toLowerCase(),
      "invalid terminal digest");
    const start = 10 + bytes.readUInt16LE(8);
    const header = bytes.subarray(10, start).toString("ascii");
    check(header.includes("'descr': '<f4'") && header.includes(`'shape': (${reference.shape.join(", ")})`),
      "different dtype or shape");
    check(createHash("sha256").update(bytes.subarray(start)).digest("hex") === reference.sha256,
      "assembled bytes differ from the independently checked CPU results");
  }
  console.log(`PASS TypeScript verification of ${outputs.length} NPY output(s) via JWT task results and real Azurite links.`);
}

try { await run(); }
catch (error) {
  // Never emit response bodies, credentials or Blob query strings on failure.
  console.error("Local TypeScript result verification failed:", error?.name ?? "unknown error");
  process.exitCode = 1;
}
