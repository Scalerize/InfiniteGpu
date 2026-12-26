import { DesktopBridge, type OnnxModelParseResult } from "../../shared/services/DesktopBridge";
import { inferTensors, type RequestDraft } from "./requestDraft";

export function languageGraphAvailable(message: string) {
  return DesktopBridge.isAvailable() && message === "This model includes an ONNX graph. Import the graph to use its tensor inputs.";
}

interface ImportedGraph {
  model: string;
  revision: string;
  file: string;
  signature: OnnxModelParseResult;
}

export async function importGraph(draft: RequestDraft, taskId: string, signal: AbortSignal): Promise<RequestDraft> {
  const { inference, language, onnx } = draft;
  const cancel = () => DesktopBridge.emit("runtime:cancelImport", { taskId });
  signal.throwIfAborted();
  signal.addEventListener("abort", cancel, { once: true });
  try {
    const result = await DesktopBridge.invoke<ImportedGraph | { error: string }>("runtime:importOnnx", {
      taskId, repository: language.model.trim(), revision: language.revision.trim().toLowerCase() || undefined,
      file: inference.graphFile?.trim() || undefined, maxModelMiB: draft.limits.onnx.maxModelMiB,
      maxExternalModelGiB: draft.limits.onnx.maxExternalModelGiB,
      personal: draft.target === "personal",
    });
    signal.throwIfAborted();
    if ("error" in result) throw new Error(result.error);
    return {
      ...draft, source: "onnx",
      onnx: { ...onnx, model: null, ...inferTensors(draft.mode, result.signature) },
      language: { ...language, revision: result.revision },
      inference: { ...inference, signature: undefined, savedDefinition: undefined, values: {},
        storedModel: result.model, graphFile: result.file },
    };
  } finally {
    signal.removeEventListener("abort", cancel);
  }
}
