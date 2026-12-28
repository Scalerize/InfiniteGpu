import { useCallback, useEffect, useRef, useState } from "react";
import { cancelPython, preparePython, quotePython, sessionMessage, startPython, type PythonModel, type PythonQuote, type PythonTraining } from "./pythonSession";
import type { TensorSource } from "./requestDraft";
import type { RunTarget } from "./runTarget";

// The native host owns the reviewed file snapshot. Only its short-lived handle
// and public signature belong in the wizard. Never resubmit a consumed handle.
export function usePythonModel(name: string, target: RunTarget, setError: (message: string) => void,
  returnToModel: () => void) {
  const active = useRef<string | null>(null);
  const [reading, setReading] = useState(false);
  const [model, setModel] = useState<PythonModel>();
  const [quote, setQuote] = useState<PythonQuote>();

  const release = useCallback(() => {
    const id = active.current;
    active.current = null;
    if (id) void cancelPython(id).catch(() => undefined);
  }, []);
  useEffect(() => release, [release]);

  const reset = useCallback(() => {
    release();
    setModel(undefined);
    setQuote(undefined);
    setReading(false);
  }, [release]);

  useEffect(() => {
    const handle = quote ?? model;
    if (!handle) return;
    const timer = window.setTimeout(() => {
      if (active.current !== handle.taskId) return;
      reset();
      returnToModel();
      setError(quote ? "The quote expired. Choose your files again." : "Choose the model again to continue.");
    }, Math.max(0, Date.parse(handle.expiresAtUtc) - Date.now()));
    return () => window.clearTimeout(timer);
  }, [model, quote, reset, returnToModel, setError]);

  async function browse() {
    if (reading) return;
    if (!name.trim() || name.trim().length > 128) {
      setError("Enter a request name of up to 128 characters.");
      return;
    }
    const previous = active.current;
    const taskId = crypto.randomUUID();
    active.current = taskId;
    setModel(undefined);
    setQuote(undefined);
    setReading(true);
    setError("");
    try {
      if (previous) await cancelPython(previous);
      if (active.current !== taskId) return;
      const selected = await preparePython({ version: 1, taskId, target, mode: "inference", name: name.trim() });
      if (active.current !== taskId) return;
      if (selected) {
        setModel(selected);
        return selected;
      }
      active.current = null;
    } catch (reason) {
      if (active.current === taskId) {
        release();
        setError(sessionMessage(reason));
      }
    } finally {
      if (active.current === taskId || !active.current) setReading(false);
    }
  }

  function attach(selected: PythonModel) {
    if (active.current || selected.target !== target || selected.mode !== "training")
      throw new Error("Choose your model files again.");
    active.current = selected.taskId;
    setModel(selected);
  }

  async function bind(inputs: TensorSource[], signal: AbortSignal, training?: PythonTraining) {
    if (!model || model.taskId !== active.current || model.target !== target) return false;
    setQuote(undefined);
    const offer = await quotePython(model, inputs, signal, training);
    if (model.taskId !== active.current || signal.aborted) return false;
    setQuote(offer);
    return true;
  }

  async function submit() {
    if (!quote || quote.taskId !== active.current || quote.target !== target)
      throw new Error("Choose your model files again.");
    active.current = null;
    try {
      return await startPython(quote, true);
    } finally {
      setQuote(undefined);
      setModel(undefined);
    }
  }

  return { model, quote, reading, browse, attach, bind, reset, submit };
}
