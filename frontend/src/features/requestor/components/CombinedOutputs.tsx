import { Message } from "../../../shared/components/Message";
import { useEffect, useRef, useState } from "react";
import { Download, Loader2 } from "lucide-react";
import { displayMessage } from "../../../shared/utils/displayMessage";
import { downloadNpy } from "../npyDownload";
import { batchOutputs, type BatchOutput } from "../npyOutputs";
import type { SubtaskDto } from "../types";
import { hintStyle, secondaryButton } from "./request/formStyles";

export function CombinedOutputs({ taskId, rows }: { taskId: string; rows: SubtaskDto[] }) {
  const outputs = batchOutputs(taskId, rows);
  const current = useRef<AbortController | null>(null);
  const [active, setActive] = useState<string>();
  const [status, setStatus] = useState("");
  const [error, setError] = useState("");
  useEffect(() => () => { current.current?.abort(); }, []);
  if (!outputs.length) return null;

  const save = async (item: BatchOutput) => {
    if (current.current) return;
    const job = new AbortController();
    current.current = job;
    setActive(item.name);
    setError("");
    setStatus("Preparing download…");
    try {
      await downloadNpy(item, rows, job.signal, index => setStatus(`Verifying microbatch ${index} of ${item.count}…`));
      setStatus(`Verified all ${item.count} microbatches.`);
    } catch (reason) {
      setStatus("");
      if (!job.signal.aborted && !(reason instanceof DOMException && reason.name === "AbortError"))
        setError(displayMessage(reason, "Couldn’t combine these files. You can still download each microbatch."));
    } finally {
      current.current = null;
      setActive(undefined);
    }
  };

  return (
    <section aria-label="Combined results" className="space-y-2 rounded-xl bg-indigo-50/70 px-4 py-3 dark:bg-indigo-950/30">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h3 className="text-sm font-semibold text-slate-800 dark:text-slate-100">Combined results</h3>
          <p className={hintStyle}>Each NumPy file contains all {outputs[0].count} microbatches in input order.</p>
        </div>
        <div className="flex max-w-full flex-wrap gap-2">
          {outputs.map(item => (
            <button type="button" className={`${secondaryButton} inline-flex min-w-0 items-center gap-2 bg-white dark:bg-slate-900`}
              key={item.name} disabled={active !== undefined}
              onClick={() => void save(item)}>
              {active === item.name ? <Loader2 className="h-4 w-4 shrink-0 motion-safe:animate-spin" /> :
                <Download className="h-4 w-4 shrink-0" />}
              <span className="whitespace-normal [overflow-wrap:anywhere]">{item.name}.npy</span>
            </button>
          ))}
        </div>
      </div>
      {status && <div className="flex flex-wrap items-center gap-2">
        <p role="status" className={hintStyle}>{status}</p>
        {active !== undefined && <button type="button" onClick={() => current.current?.abort()}
          className="text-xs font-medium text-indigo-700 hover:underline dark:text-indigo-300">Cancel download</button>}
      </div>}
      {error && <Message variant="danger" compact>{error}</Message>}
    </section>
  );
}
