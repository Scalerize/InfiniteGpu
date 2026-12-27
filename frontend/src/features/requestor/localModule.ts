import type { OnnxModelParseResult, OnnxPort } from "../../shared/services/DesktopBridge";
import { isKernelProfile } from "../../shared/kernelProfile.ts";

export type ModuleMode = "export" | "run";
export type ModuleResult =
  | { status: "ready"; model: File; signature: OnnxModelParseResult }
  | { status: "saved" | "canceled" }
  | { status: "error"; message: string };

const maxBytes = 8 * 1024 * 1024;
const invalid = "Check model.py, request.json and the exact set of files listed in the request.";
const failed = "Could not finish on this PC. Check the files and try again.";
const errors = new Map([
  ["invalid", invalid],
  ["failed", failed],
  ["timeout", "This model took too long to prepare. Try a smaller example."],
  ["busy", "Finish the open desktop dialog and try again."],
  ["exists", "That file already exists. Choose a new name when saving."],
  ["unsupported", "The model could not run in the installed Python environment."],
]);

function validPorts(ports: unknown, names: Set<string>): ports is OnnxPort[] {
  return Array.isArray(ports) && ports.length <= 128 && ports.every((port: Partial<OnnxPort> | null) => {
    if (typeof port?.name !== "string" || !/^[a-zA-Z][a-zA-Z0-9_]{0,95}$/.test(port.name) ||
      names.has(port.name) || port.encodedImage !== undefined ||
      typeof port.dataType !== "string" || !/^[a-z][a-z0-9_]{0,31}$/.test(port.dataType) ||
      !Array.isArray(port.shape) || port.shape.length > 16 ||
      !port.shape.every(size => Number.isSafeInteger(size) && size >= -1)) return false;
    names.add(port.name);
    return true;
  });
}

/** Only an explicitly requested, validated export can become a file in the request form. */
export async function readModuleResult(mode: ModuleMode, value: unknown): Promise<ModuleResult> {
  const reply = value as { status?: unknown; graph?: unknown; signature?: Partial<OnnxModelParseResult>; sha256?: unknown } | null;
  const error = (message = failed): ModuleResult => ({ status: "error", message });
  if (typeof reply?.status !== "string") return error();
  if (reply.status === "canceled") return { status: "canceled" };
  if (mode === "run" && reply.status === "saved" && reply.graph == null && reply.signature == null)
    return { status: "saved" };
  if (reply.status === "unsupported" && mode === "export")
    return error("Could not export a self-contained inference model. To save results on this PC, choose Run locally.");
  if (mode !== "export" || reply.status !== "ready") return error(errors.get(reply.status));
  const names = new Set<string>();
  const { graph, sha256, signature } = reply;
  if (typeof graph !== "string" || graph.length === 0 || graph.length > 4 * Math.ceil(maxBytes / 3) ||
    graph.length % 4 !== 0 || typeof sha256 !== "string" || !/^[0-9a-f]{64}$/.test(sha256) ||
    (signature?.kernelProfile !== undefined && !isKernelProfile(signature.kernelProfile)) ||
    !validPorts(signature?.inputs, names) || !validPorts(signature?.outputs, names) || !signature.outputs.length)
    return error(invalid);

  try {
    const binary = atob(graph);
    if (!binary.length || binary.length > maxBytes) return error(invalid);
    const bytes = new Uint8Array(binary.length);
    for (let index = 0; index < binary.length; index++) bytes[index] = binary.charCodeAt(index);
    const digest = new Uint8Array(await crypto.subtle.digest("SHA-256", bytes));
    if (Array.from(digest, byte => byte.toString(16).padStart(2, "0")).join("") !== sha256) return error();
    const model = new File([bytes], "model.onnx", { type: "application/octet-stream" });
    return { status: "ready", model, signature: { inputs: signature.inputs, outputs: signature.outputs,
      ...(signature.kernelProfile && { kernelProfile: signature.kernelProfile }) } };
  } catch {
    return error();
  }
}
