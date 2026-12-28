import { host } from "../../shared/host";
import { API_BASE_URL } from "../../shared/utils/apiClient";
import type { TaskDownload } from "./taskResults";
import { DesktopBridge } from "../../shared/services/DesktopBridge";
import { getAuthToken } from "../auth/stores/authStore";
import { readArtifact } from "./artifacts";
import { downloadExtension } from "./downloadExtension";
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

// Ask for a destination while the click is still active, and commit only a complete transfer.
interface TransferSource {
  name: string;
  extension: string;
  reference?: string;
  payload?: string;
  path?: string;
}

async function saveOutput(file: TransferSource, update: (value: Transfer) => void): Promise<Outcome> {
  const owner = getAuthToken();
  const name = file.name.slice(0, 96).replace(/[^a-z0-9_-]/gi, "_");
  const extension = downloadExtension(file.extension);
  const filename = `tensor-${name}.${extension}`;
  let target: FileSystemFileHandle | undefined;
  try {
    target = await fileDestination(filename);
  } catch (error) {
    if (error instanceof DOMException && error.name === "AbortError") return "canceled";
    throw error;
  }
  if (!owner || owner !== getAuthToken()) throw new Error(saveError);
  if (!target && file.reference) return saveInBrowser(file.reference);
  if (target && !target.name.toLowerCase().endsWith("." + extension)) throw new Error(failures.invalid);
  const initial = await target?.getFile();
  if (initial?.size) throw new Error(failures.exists);

  const controller = new AbortController();
  const { signal } = controller;
  const cancel = () => controller.abort();
  try {
    update({ cancel });
    const options = { signal, credentials: "omit", redirect: "error", referrerPolicy: "no-referrer", cache: "no-store" } as const;
    const response = file.payload != null ? new Response(file.payload) :
      file.path ? await fetch(API_BASE_URL + file.path, { ...options, headers: { Authorization: `Bearer ${owner}` } }) :
        await fetch(await resolveArtifact(file.reference!, signal), options);
    const length = response.headers.get("content-length");
    const total = length === null ? undefined : Number(length);
    if (response.status !== 200 || !response.body ||
      (total !== undefined && (!Number.isSafeInteger(total) || total < 0 || (total === 0 && file.payload == null))))
      throw new Error(saveError);
    let received = 0;
    let percent = -1;
    const progress = new TransformStream<Uint8Array, Uint8Array>({
      transform(chunk, stream) {
        received += chunk.byteLength;
        if (received > (total ?? Number.MAX_SAFE_INTEGER)) throw new Error(saveError);
        const next = total && Math.floor(100 * received / total);
        if (next !== undefined && next !== percent) {
          percent = next;
          update({ percent, cancel });
        }
        stream.enqueue(chunk);
      },
      async flush() {
        if ((!received && file.payload == null) || (total !== undefined && received !== total) || owner !== getAuthToken())
          throw new Error(saveError);
        if (target) {
          const current = await target.getFile();
          if (current.size || current.lastModified !== initial?.lastModified) throw new Error(failures.exists);
        }
      },
    });
    const stream = response.body.pipeThrough(progress);
    if (!target) {
      const blob = await new Response(stream).blob();
      signal.throwIfAborted();
      if (owner !== getAuthToken()) throw new Error(saveError);
      const link = document.createElement("a");
      link.download = filename;
      link.href = URL.createObjectURL(blob);
      link.click();
      window.setTimeout(() => URL.revokeObjectURL(link.href), 30000);
      return "browser";
    }
    // pipeTo aborts the staged write on cancellation or failure and commits only after flush.
    const writer = await target.createWritable();
    await stream.pipeTo(writer, { signal });
    return "saved";
  } catch (error) {
    if (signal.aborted) return "canceled";
    controller.abort();
    throw error;
  }
}

export async function saveTaskResult({ taskId, index, file }: TaskDownload, update: (value: Transfer) => void): Promise<Outcome> {
  if (file.fileUrl) {
    const source = readArtifact(file.fileUrl);
    if (!source || source.taskId !== taskId || ![2, 4].includes(source.fileType)) throw new Error(saveError);
    if (host.mobile) return saveArtifact(file.fileUrl, update);
    if (!DesktopBridge.isAvailable()) return saveInBrowser(file.fileUrl);
    return saveOutput({ name: file.name, extension: source.fileExtension, reference: file.fileUrl }, update);
  }
  if (file.payload != null)
    return saveOutput({ name: file.name, extension: file.format, payload: file.payload }, update);
  if (file.generated && Number.isSafeInteger(index) && index >= 0)
    return saveOutput({ name: file.name, extension: file.format, path: `/api/tasks/${encodeURIComponent(taskId)}/results/${index}` }, update);
  throw new Error(saveError);
}

export async function saveArtifact(reference: string, update: (value: Transfer) => void): Promise<Outcome> {
  const file = readArtifact(reference);
  if (host.mobile) {
    if (!file || !DesktopBridge.isAvailable() || !host.acceptsMethod("files:save")) throw new Error(saveError);
    return saveNative(reference, update);
  }
  if (file && DesktopBridge.isAvailable()) {
    // Output, plan stage and checkpoint shard. Models and input files keep their existing flow.
    if (file.fileType >= 2) return saveOutput({ reference, name: file.inputName, extension: file.fileExtension }, update);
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
