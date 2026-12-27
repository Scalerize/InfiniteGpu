import { DesktopBridge, type OnnxModelParseResult } from "../../shared/services/DesktopBridge";
import { readDiagnostic, readLibraryChoices, type CaptureDiagnostic, type LibraryChoice } from "./captureDiagnostic";
import { inferTensors, type RequestDraft } from "./requestDraft";
import { encodeLayout } from "./adapterLayout";
import { mediaInputs, type MediaReport } from "./mediaProcessor";
import { textOptions, textInputs, type ProcessedText } from "./textProcessor";
import { generationOptions } from "./generation";
import { generationImage, generationInputs } from "./generationInputs";

interface ImportedGraph {
  model: string;
  revision: string;
  file: string;
  repository?: string;
  signature: OnnxModelParseResult;
  tokens?: Record<string, number[]>;
  processor?: ProcessedText;
  media?: MediaReport;
}

export type { LibraryChoice } from "./captureDiagnostic";
export interface CaptureError { error: string; choices?: LibraryChoice[]; diagnostic?: unknown }
export class LibraryIssue extends Error {
  readonly diagnostic: CaptureDiagnostic;
  constructor(diagnostic: CaptureDiagnostic, message: string) { super(message); this.diagnostic = diagnostic; }
}
export class LibrarySelection extends Error {
  readonly options: LibraryChoice[];
  constructor(options: LibraryChoice[], message: string) { super(message); this.options = options; }
}

export function captureError(result: CaptureError): Error {
  const choices = readLibraryChoices(result.choices);
  if (choices) return new LibrarySelection(choices, result.error);
  const diagnostic = readDiagnostic(result.diagnostic);
  return diagnostic ? new LibraryIssue(diagnostic, result.error) : new Error(result.error);
}

export async function desktopImport<T extends object>(method: string, payload: { taskId: string } & Record<string, unknown>, signal: AbortSignal) {
  const { taskId } = payload;
  const cancel = () => DesktopBridge.emit("runtime:cancelImport", { taskId });
  signal.throwIfAborted();
  signal.addEventListener("abort", cancel, { once: true });
  try {
    const result = await DesktopBridge.invoke<T | CaptureError>(method, payload, signal);
    signal.throwIfAborted();
    if ("error" in result) throw captureError(result as CaptureError);
    return result;
  } finally {
    signal.removeEventListener("abort", cancel);
  }
}

export async function importGraph(draft: RequestDraft, taskId: string, signal: AbortSignal): Promise<RequestDraft> {
  const { inference, language, onnx } = draft;
  const generation = inference.capture && inference.generation;
  const mediaFile = inference.capture && !onnx.fillBindingsViaApi && inference.media?.file;
  const processor = inference.capture && !onnx.fillBindingsViaApi ? textOptions(inference.processor, !!mediaFile) : undefined;
  const mediaGeneration = mediaFile && inference.processor?.maxNewTokens
    ? { maxNewTokens: Number(inference.processor.maxNewTokens) } : undefined;
  const limit = draft.limits.onnx.maxInputMiB * 1048576;
  const image = generation && !onnx.fillBindingsViaApi ? await generationImage(generation, limit, signal) : null;
  const request = {
    taskId, repository: language.model.trim(), revision: language.revision.trim().toLowerCase() || undefined,
    file: inference.capture ? undefined : inference.graphFile?.trim() || undefined,
    capture: inference.capture || undefined, maxModelMiB: draft.limits.onnx.maxModelMiB,
    ...(inference.capture && inference.call?.trim() && { call: inference.call.trim() }),
    ...(processor && { processor }),
    ...(mediaGeneration && { mediaGeneration }),
    ...(generation && { generation: generationOptions(generation) }),
    ...(inference.capture && inference.programFile && { programFile: inference.programFile }),
    ...(inference.capture && inference.operation && { operation: inference.operation }),
    ...(inference.capture && inference.adapter && { baseModel: inference.adapter.baseModel.trim(),
      adapterScale: Number(inference.adapter.scale), adapterLayout: encodeLayout(inference.adapter.layout) }),
    ...(inference.capture && inference.library && !processor?.generation && !mediaGeneration &&
      { libraryTask: inference.library.task, className: inference.library.className }),
    maxExternalModelGiB: draft.limits.onnx.maxExternalModelGiB,
    personal: draft.target === "personal",
  };
  const result = mediaFile
    ? await DesktopBridge.importMediaGraph<ImportedGraph | CaptureError>(mediaFile, request, signal)
    : await desktopImport<ImportedGraph>("runtime:importOnnx", request, signal);
  signal.throwIfAborted();
  if ("error" in result) throw captureError(result);
  const fields = inferTensors(draft.mode, result.signature);
  return {
    ...draft, source: "onnx",
    onnx: { ...onnx, model: null, kernelProfile: fields.kernelProfile, ...(generation ?
      generationInputs(generation, fields, result.tokens, image, onnx.fillBindingsViaApi, limit) :
      mediaFile ? mediaInputs(fields, result.media, limit, processor?.maxLength, mediaGeneration?.maxNewTokens) :
      processor ? textInputs(processor.maxLength, fields, result.tokens, result.processor, processor.generation?.maxNewTokens) : fields) },
    language: { ...language, model: inference.adapter ? result.repository ?? language.model : language.model, revision: result.revision },
    inference: { ...inference, signature: undefined, savedDefinition: undefined, values: {},
      storedModel: result.model, graphFile: result.file, capture: false, operation: undefined, programFile: undefined,
      processor: inference.processor && { ...inference.processor, report: !mediaFile && processor ? result.processor : undefined },
      media: inference.media && { ...inference.media, className: mediaFile ? result.media?.className : undefined,
        decoder: mediaFile ? result.media?.decoder : undefined,
        textLength: mediaFile ? result.media?.textLength : undefined },
      adapter: undefined, library: inference.processor || inference.media ? inference.library : undefined },
  };
}
