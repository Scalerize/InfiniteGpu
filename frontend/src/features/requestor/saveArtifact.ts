import { DesktopBridge } from "../../shared/services/DesktopBridge";
import { readArtifact } from "./artifacts";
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

export async function saveArtifact(reference: string, update: (value: Transfer) => void): Promise<Outcome> {
  if (readArtifact(reference) && DesktopBridge.isAvailable()) {
    const info = await DesktopBridge.invoke<{ nativeFileSave?: boolean }>("app:getVersion").catch(() => null);
    if (info?.nativeFileSave) return saveNative(reference, update);
  }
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
