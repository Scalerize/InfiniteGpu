import { DesktopBridge } from "../../shared/services/DesktopBridge";
import { getAuthToken } from "../auth/stores/authStore";
import { readArtifact, type ArtifactReference } from "./artifacts";
import { fileDestination } from "./fileDestination";
import { resolveArtifact } from "./resolveArtifact";

type DownloadEvent = {
  id: string;
  phase: "downloading" | "saved" | "failed" | "canceled";
  received?: number;
  total?: number;
};
type StartResult = "started" | "busy" | "invalid" | "exists" | "failed" | "canceled" | "unsupported";
type Outcome = "saved" | "canceled" | "browser";
export type Transfer = { percent?: number; cancel: () => void };
const failures: Partial<Record<StartResult, string>> = {
  exists: "This file already exists. Choose a new name.",
  busy: "Finish the other download first.",
  invalid: "Choose a local file with the suggested extension.",
};
export const saveError = "Couldn’t save the file. Try again.";
export function downloadFailure(error: unknown) {
  return error instanceof Error && Object.values(failures).includes(error.message) ? error.message : saveError;
}

async function saveNative(reference: string, update: (value: Transfer) => void): Promise<Outcome> {
  const id = crypto.randomUUID();
  const cancel = () => { void DesktopBridge.invoke("files:cancel", { id }).catch(() => undefined); };
  return new Promise<Outcome>((resolve, reject) => {
    const timeout = window.setTimeout(() => {
      cancel();
      complete("failed");
    }, 7_260_000);
    let received = false;
    const off = DesktopBridge.on<DownloadEvent>("files:progress", (event) => {
      if (event?.id !== id) return;
      if (event.phase === "downloading") {
        received = true;
        const percent = event.total && event.received != null
          ? Math.max(0, Math.min(100, Math.floor(100 * event.received / event.total))) : undefined;
        update({ percent, cancel });
      } else complete(event.phase);
    });
    let finished = false;
    function complete(result: Exclude<StartResult, "started"> | "saved") {
      if (finished) return;
      finished = true;
      window.clearTimeout(timeout);
      off();
      if (result === "saved" || result === "canceled") resolve(result);
      else reject(new Error(failures[result] ?? saveError));
    }
    void DesktopBridge.invoke<StartResult>("files:save", { id, reference })
      .then(result => {
        if (result !== "started") complete(result);
        else if (!finished && !received) update({ cancel });
      })
      .catch(() => complete("failed"));
  });
}

// The Windows App SDK 1.8 picker creates an empty file before the host's no-overwrite check.
// Use the same WebView file handles as combined results for individual subtask outputs.
async function saveOutput(reference: string, file: ArtifactReference, update: (value: Transfer) => void): Promise<Outcome> {
  const owner = getAuthToken();
  const name = file.inputName.slice(0, 72).replace(/[^a-z0-9_-]/gi, "_");
  const allowed = /^(onnx|npy|npz|jsonl?|txt|csv|safetensors|bin|ckpt|igt|png|jpe?g|webp|mp4|wav)$/i;
  const extension = allowed.test(file.fileExtension) ? file.fileExtension.toLowerCase() : "bin";
  let target: FileSystemFileHandle | undefined;
  try {
    target = await fileDestination(`tensor-${name}.${extension}`);
  } catch (error) {
    if (error instanceof DOMException && error.name === "AbortError") return "canceled";
    throw error;
  }
  if (!owner || owner !== getAuthToken()) throw new Error(saveError);
  if (!target) return saveInBrowser(reference);
  if (!target.name.toLowerCase().endsWith("." + extension)) throw new Error(failures.invalid);
  const initial = await target.getFile();
  if (initial.size) throw new Error(failures.exists);

  const controller = new AbortController();
  const { signal } = controller;
  const cancel = () => controller.abort();
  try {
    update({ cancel });
    const url = await resolveArtifact(reference, signal);
    const response = await fetch(url, {
      signal, credentials: "omit", redirect: "error", referrerPolicy: "no-referrer", cache: "no-store",
    });
    const length = response.headers.get("content-length");
    const total = length === null ? undefined : Number(length);
    const limit = 2147483647;
    if (response.status !== 200 || !response.body || (total !== undefined && (!total || total > limit)))
      throw new Error(saveError);
    let received = 0;
    let percent = -1;
    const progress = new TransformStream<Uint8Array, Uint8Array>({
      transform(chunk, stream) {
        received += chunk.byteLength;
        if (received > (total ?? limit)) throw new Error(saveError);
        const next = total && Math.floor(100 * received / total);
        if (next !== undefined && next !== percent) {
          percent = next;
          update({ percent, cancel });
        }
        stream.enqueue(chunk);
      },
      async flush() {
        if (!received || (total !== undefined && received !== total) || owner !== getAuthToken())
          throw new Error(saveError);
        const current = await target.getFile();
        if (current.size || current.lastModified !== initial.lastModified) throw new Error(failures.exists);
      },
    });
    // pipeTo aborts the staged write on cancellation or failure and commits only after flush.
    const writer = await target.createWritable();
    await response.body.pipeThrough(progress).pipeTo(writer, { signal });
    return "saved";
  } catch (error) {
    if (signal.aborted) return "canceled";
    controller.abort();
    throw error;
  }
}

export async function saveArtifact(reference: string, update: (value: Transfer) => void): Promise<Outcome> {
  const file = readArtifact(reference);
  if (file && DesktopBridge.isAvailable()) {
    // Output, plan stage and checkpoint shard. Models and input files keep their existing flow.
    if (file.fileType >= 2) return saveOutput(reference, file, update);
    const info = await DesktopBridge.invoke<{ nativeFileSave?: boolean }>("app:getVersion").catch(() => null);
    if (info?.nativeFileSave) return saveNative(reference, update);
  }
  return saveInBrowser(reference);
}

async function saveInBrowser(reference: string): Promise<Outcome> {
  const url = await resolveArtifact(reference);
  const anchor = document.createElement("a");
  anchor.href = url.href;
  anchor.rel = "noopener noreferrer";
  anchor.referrerPolicy = "no-referrer";
  anchor.download = "";
  anchor.target = "_blank";
  anchor.click();
  return "browser";
}
