import { getAuthToken } from "../auth/stores/authStore";
import { getTaskSubtasks } from "./api";
import { collectParts, type BatchOutput, type BatchPart } from "./npyOutputs";
import { resolveArtifact } from "./resolveArtifact";
import type { SubtaskDto } from "./types";

type SaveWindow = Window & {
  showSaveFilePicker?: (options: { suggestedName: string }) => Promise<FileSystemFileHandle>;
};

async function destination(filename: string) {
  const browser = window as SaveWindow;
  try {
    return await browser.showSaveFilePicker?.({ suggestedName: filename });
  } catch (reason) {
    if (reason instanceof DOMException && ["NotAllowedError", "SecurityError", "NotSupportedError"].includes(reason.name))
      return undefined;
    throw reason;
  }
}

type Message = { type: "request"; index: number } | { type: "done"; blob?: Blob } | { type: "error"; message: string };

function assemble(parts: BatchPart[], target: FileSystemFileHandle | undefined, signal: AbortSignal,
  progress: (index: number) => void) {
  return new Promise<Blob | undefined>((resolve, reject) => {
    signal.throwIfAborted();
    const worker = new Worker(new URL("./npy.worker.ts", import.meta.url), { type: "module" });
    const cleanup = () => {
      signal.removeEventListener("abort", cancel);
      worker.terminate();
    };
    const cancel = () => {
      // Let the worker abort an uncommitted file write before terminating the thread.
      worker.postMessage({ type: "abort" });
      window.setTimeout(cleanup, 3000);
      reject(signal.reason ?? new Error("Unable to retrieve a microbatch."));
    };
    signal.addEventListener("abort", cancel, { once: true });
    worker.onerror = event => {
      event.preventDefault();
      cleanup();
      reject(new Error("Unable to start the NumPy download."));
    };
    worker.onmessage = async ({ data }: MessageEvent<Message>) => {
      if (data.type === "request") {
        try {
          signal.throwIfAborted();
          progress(data.index + 1);
          const url = await resolveArtifact(parts[data.index].reference, signal);
          if (!signal.aborted) worker.postMessage({ type: "read", url: url.href });
        } catch { if (!signal.aborted) cancel(); }
        return;
      }
      cleanup();
      if (data.type === "error") reject(new Error(data.message));
      else resolve(data.blob);
    };
    try { worker.postMessage({ type: "start", target, digests: parts.map(p => p.sha256) }); }
    catch {
      cleanup();
      reject(new Error("This browser cannot save combined results. Download individual microbatches instead."));
    }
  });
}

export async function downloadNpy(output: BatchOutput, rows: SubtaskDto[], signal: AbortSignal,
  progress: (index: number) => void) {
  const owner = getAuthToken();
  const filename = `result-${output.name.replace(/[^\w.-]+/g, "_").slice(0, 100)}.npy`;
  // Browsers require a direct user gesture for the save dialog, before any network call.
  const target = await destination(filename);
  signal.throwIfAborted();
  if (!owner || getAuthToken() !== owner) throw new Error("Sign in again to download these results.");
  const parts = await collectParts(output, rows, skip => getTaskSubtasks(output.taskId, signal, skip));
  const blob = await assemble(parts, target, signal, index => {
    if (getAuthToken() !== owner) throw new Error("The current session changed.");
    progress(index);
  });
  signal.throwIfAborted();
  if (!blob) return;
  const link = document.createElement("a");
  link.download = filename;
  link.href = URL.createObjectURL(blob);
  link.click();
  window.setTimeout(() => URL.revokeObjectURL(link.href), 30000);
}
