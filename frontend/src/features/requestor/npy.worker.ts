import { storageUrl } from "./artifacts";
import { assembleNpy, NpyError } from "./npyAssembly";

type Start = { type: "start"; target?: FileSystemFileHandle; digests: string[] };
type Command = Start | { type: "abort" } | { type: "read"; url: string };
const controller = new AbortController();
let next: ((source: string) => void) | undefined;

async function assemble({ target, digests }: Start) {
  const signal = controller.signal;
  try {
    const blob = await assembleNpy(digests.length, async index => {
      // Resolve just in time. Later microbatches may be reached after an earlier URL has expired.
      const source = await new Promise<string>(resolve => {
        next = resolve;
        self.postMessage({ type: "request", index });
      });
      next = undefined;
      signal.throwIfAborted();
      const url = storageUrl(source, import.meta.env.DEV);
      if (!url) throw new NpyError("Unrecognized result location.");
      const response = await fetch(url, {
        credentials: "omit", redirect: "error", referrerPolicy: "no-referrer", cache: "no-store", signal,
      });
      return { digest: digests[index], response };
    }, target, signal);
    self.postMessage({ type: "done", blob });
  } catch (reason) {
    self.postMessage({
      type: "error",
      message: reason instanceof NpyError ? reason.message : "Couldn’t combine these files. You can still download each microbatch.",
    });
  }
}

self.onmessage = ({ data }: MessageEvent<Command>) => {
  if (data.type === "start") void assemble(data);
  else if (data.type === "read") next?.(data.url);
  else {
    controller.abort();
    next?.("");
  }
};
