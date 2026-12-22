import type { DatasetDigest } from "./dataset";

export function checkDataset(
  file: File, jsonLines: boolean, signal: AbortSignal, report: (message: string) => void, maxDatasetMiB: number
) {
  return new Promise<DatasetDigest>((resolve, reject) => {
    signal.throwIfAborted();
    const worker = new Worker(new URL("./dataset.worker.ts", import.meta.url), { type: "module" });
    const close = () => {
      signal.removeEventListener("abort", cancel);
      worker.terminate();
    };
    const cancel = () => { close(); reject(signal.reason); };
    signal.addEventListener("abort", cancel, { once: true });
    worker.onmessage = (event: MessageEvent<{ digest?: DatasetDigest; percent?: number; error?: string }>) => {
      if (event.data.percent != null) {
        report(`Checking dataset… ${event.data.percent}%`);
        return;
      }
      close();
      if (event.data.digest) resolve(event.data.digest);
      else reject(new Error(event.data.error || "Couldn’t check the dataset."));
    };
    worker.onerror = event => {
      event.preventDefault();
      close();
      reject(new Error("Couldn’t check the dataset. Reselect the file and try again."));
    };
    try { worker.postMessage({ file, jsonLines, maxDatasetMiB }); }
    catch (error) { close(); reject(error); }
  });
}
