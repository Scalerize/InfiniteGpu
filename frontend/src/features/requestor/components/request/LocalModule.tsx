import { useEffect, useLayoutEffect, useRef, useState } from "react";
import { DesktopBridge, DesktopUpdateRequired, type OnnxModelParseResult } from "../../../../shared/services/DesktopBridge";
import { readModuleResult, type ModuleMode } from "../../localModule";
import { Advanced } from "./Fields";
import { hintStyle, secondaryButton, textButton } from "./formStyles";

interface LocalModuleProps {
  onImport: (model: File, signature: OnnxModelParseResult) => void;
}

interface Pending {
  taskId: string;
  controller: AbortController;
  timer: ReturnType<typeof setTimeout>;
}

function cancel(pending: Pending) {
  clearTimeout(pending.timer);
  pending.controller.abort();
  DesktopBridge.emit("runtime:cancelImport", { taskId: pending.taskId });
}

export function LocalModule({ onImport }: LocalModuleProps) {
  const request = useRef<Pending | null>(null);
  const latestImport = useRef(onImport);
  const [busy, setBusy] = useState<ModuleMode>();
  const [feedback, setFeedback] = useState<{ message: string; error?: boolean }>();

  useLayoutEffect(() => { latestImport.current = onImport; }, [onImport]);
  useEffect(() => () => {
    const pending = request.current;
    request.current = null;
    if (pending) cancel(pending);
  }, []);

  const stop = (timeout: boolean) => {
    const pending = request.current;
    if (!pending) return;
    request.current = null;
    setBusy(undefined);
    setFeedback(timeout ? { message: "The desktop did not respond in time.", error: true } : undefined);
    cancel(pending);
  };

  const start = async (mode: ModuleMode) => {
    if (request.current || !DesktopBridge.isAvailable()) return;
    setBusy(mode);
    setFeedback(undefined);
    const taskId = crypto.randomUUID();
    const controller = new AbortController();
    const timer = setTimeout(() => stop(true), 10 * 60 * 1000);
    request.current = { taskId, controller, timer };
    try {
      const response = await DesktopBridge.invoke("runtime:localModule", { taskId, mode }, controller.signal);
      if (request.current?.taskId !== taskId) return;
      const result = await readModuleResult(mode, response);
      if (request.current?.taskId !== taskId) return;
      if (result.status === "ready") {
        latestImport.current(result.model, result.signature);
        setFeedback({ message: "ONNX model added. Check the inputs before submitting." });
      } else if (result.status === "saved") {
        setFeedback({ message: "Results saved on this PC. Your request is unchanged." });
      } else if (result.status === "error") {
        setFeedback({ message: result.message, error: true });
      }
    } catch (reason) {
      if (request.current?.taskId === taskId) {
        const message = reason instanceof DesktopUpdateRequired
          ? reason.message : "Could not reach the desktop app. Check for an update and try again.";
        setFeedback({ message, error: true });
      }
    } finally {
      clearTimeout(timer);
      if (request.current?.taskId === taskId) {
        request.current = null;
        setBusy(undefined);
      }
    }
  };

  return (
    <Advanced label="Use a local Python model">
      <div className="space-y-3">
        <p className={hintStyle}>
          Select <code>model.py</code>, <code>request.json</code> and the data files listed in it together.
          Review the code in the desktop app before approving it.
        </p>
        <div className="flex flex-wrap gap-2">
          <button type="button" className={secondaryButton} disabled={!!busy}
            onClick={() => void start("export")}>Export to ONNX</button>
          <button type="button" className={secondaryButton} disabled={!!busy}
            onClick={() => void start("run")}>Run locally</button>
          {busy && <button type="button" className={textButton} onClick={() => stop(false)}>Cancel</button>}
        </div>
        <p className={hintStyle}>
          Python runs only on this PC. Run locally saves your results here without uploading files.
          Export adds an ONNX file up to 8 MiB. Submitting shares the graph, any embedded weights and
          your inputs with the PCs that run the task.
        </p>
        {busy && <p role="status" className={hintStyle}>
          {busy === "export" ? "Preparing your ONNX file…" : "Preparing a local run…"}
        </p>}
        {feedback && <p role={feedback.error ? "alert" : "status"} className={hintStyle}>{feedback.message}</p>}
      </div>
    </Advanced>
  );
}
