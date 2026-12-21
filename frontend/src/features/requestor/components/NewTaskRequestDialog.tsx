import { Message } from "../../../shared/components/Message";
import { type FormEvent, useEffect, useRef, useState } from "react";
import { Check, Loader2, NotebookPen } from "lucide-react";
import { useMutation, useQueryClient } from "@tanstack/react-query";
import { DialogShell } from "../../../shared/components/DialogShell";
import { DesktopBridge } from "../../../shared/services/DesktopBridge";
import { planLanguage, type CreateTaskRequestBody } from "../api";
import { checkDataset } from "../checkDataset";
import { displayMessage } from "../../../shared/utils/displayMessage";
import { dispatchRequest } from "../dispatchRequest";
import { invalidateMyTasksQueryKey } from "../queries/useMyTasksQuery";
import { initialDraft, inferTensors, languageRequest, type Mode, type RequestDraft } from "../requestDraft";
import { validateStep } from "../requestValidation";
import type { AdapterSource } from "../types";
import { useAuthStore } from "../../auth/stores/authStore";
import { LanguageStep } from "./request/LanguageStep";
import { LanguagePreview } from "./request/LanguagePreview";
import { ModelStep } from "./request/ModelStep";
import { TensorStep } from "./request/TensorStep";
import { hintStyle, primaryButton, secondaryButton } from "./request/formStyles";

interface NewTaskRequestDialogProps {
  open: boolean;
  onDismiss: () => void;
  adapter?: AdapterSource;
  mode?: Mode;
}

export function NewTaskRequestDialog({ open, ...props }: NewTaskRequestDialogProps) {
  const account = useAuthStore(state => state.user?.id);
  if (!open || !account) return null;
  return <RequestWizard key={account} {...props} />;
}

function RequestWizard({ adapter, mode, onDismiss }: Omit<NewTaskRequestDialogProps, "open">) {
  const [taskId] = useState(() => crypto.randomUUID());
  const [draft, setDraft] = useState(() => initialDraft(adapter, mode));
  const [step, setStep] = useState<1 | 2 | 3>(1);
  const [busy, setBusy] = useState("");
  const [error, setError] = useState("");
  function edit(next: RequestDraft) {
    setError("");
    setDraft(next);
  }
  const [manualNames, setManualNames] = useState(false);
  const pending = useRef<AbortController | null>(null);
  const uploadedDatasets = useRef(new Map<string, string>());
  const preparedGraphs = useRef(new WeakMap<RequestDraft, CreateTaskRequestBody>());
  const heading = useRef<HTMLDivElement>(null);
  const feedback = useRef<HTMLDivElement>(null);
  const queries = useQueryClient();
  const language = draft.source === "language";
  const training = draft.mode === "training";
  const steps = ["Model", language ? (training ? "Corpus" : "Prompt") : "Inputs", language ? "Preview" : training ? "Targets" : "Outputs"];

  const preview = useMutation({
    mutationFn: async (signal: AbortSignal) => {
      const file = draft.mode === "training" && draft.language.file;
      const digest = file ? await checkDataset(file, draft.language.jsonLines, signal, setBusy) : undefined;
      setBusy("Checking compatible devices…");
      const plan = await planLanguage(languageRequest(draft, taskId), signal);
      return { digest, plan };
    },
    retry: false,
    networkMode: "always",
    gcTime: 0,
  });
  const create = useMutation({
    mutationFn: (signal: AbortSignal) => dispatchRequest({
      draft, taskId, preview: preview.data?.plan, digest: preview.data?.digest,
      uploadedDatasets: uploadedDatasets.current, preparedGraphs: preparedGraphs.current, signal, onProgress: setBusy,
    }),
    retry: false,
    networkMode: "always",
    gcTime: 0,
  });

  useEffect(() => () => pending.current?.abort(), []);
  useEffect(() => { heading.current?.focus(); }, [step]);
  useEffect(() => { if (error) feedback.current?.focus(); }, [error]);

  const prepareTensors = async (signal: AbortSignal) => {
    if (draft.onnx.inputs.length || !draft.onnx.model) return;
    let signature;
    if (DesktopBridge.isAvailable()) {
      setBusy("Reading model…");
      try { signature = await DesktopBridge.parseOnnxModel(draft.onnx.model, signal); }
      catch { /* The same form also supports manual graph names in a browser. */ }
    }
    signal.throwIfAborted();
    setManualNames(!signature?.inputs.length);
    const tensors = inferTensors(draft.mode, signature);
    setDraft({ ...draft, onnx: { ...draft.onnx, ...tensors } });
  };

  const advance = async (event: FormEvent) => {
    event.preventDefault();
    if (pending.current) return;
    const message = validateStep(draft, step);
    if (message) {
      setError(message);
      feedback.current?.focus();
      return;
    }
    const controller = new AbortController();
    pending.current = controller;
    setError("");
    try {
      if (step === 1) {
        if (!language) await prepareTensors(controller.signal);
        setStep(2);
      } else if (step === 2) {
        if (language) {
          setBusy("Checking compatible devices…");
          await preview.mutateAsync(controller.signal);
        }
        setStep(3);
      } else {
        setBusy("Preparing request…");
        await create.mutateAsync(controller.signal);
        void queries.invalidateQueries({ queryKey: invalidateMyTasksQueryKey });
        onDismiss();
      }
    } catch (reason) {
      if (!controller.signal.aborted) {
        setError(displayMessage(reason, step === 3
          ? "Couldn’t create the request. Check your connection and account balance, then retry."
          : "Couldn’t prepare this model. Check the model, settings and connection, then retry."));
      }
    } finally {
      pending.current = null;
      setBusy("");
    }
  };

  return (
    <DialogShell open managedFocus onDismiss={onDismiss} dismissDisabled={create.isPending}
      closeLabel="Close new task request dialog"
      badgeIcon={<NotebookPen className="h-3.5 w-3.5" />} badgeLabel="New task request"
      title={language ? (training ? "Train a LoRA adapter" : "Generate text") : training ? "Train an ONNX model" : "Run an ONNX model"}
      containerClassName="[&>div]:scroll-pb-24"
      contentWrapperClassName="pb-0 max-sm:space-y-5 max-sm:px-4 max-sm:pt-4">
      <form noValidate onSubmit={advance} className="space-y-5" aria-busy={!!busy}>
        <div ref={heading} tabIndex={-1} aria-label={`Step ${step} of 3, ${steps[step - 1]}`}
          className="border-b border-slate-200 pb-4 outline-none dark:border-slate-700">
          <StepIndicator step={step} labels={steps} />
        </div>
        <fieldset disabled={!!busy} className="min-w-0 space-y-4">
          {step === 1 && <ModelStep draft={draft} onChange={edit} />}
          {step > 1 && !language && <>
            {step === 2 && manualNames && <p className={hintStyle}>Enter the tensor names exactly as they appear in your graph.</p>}
            <TensorStep step={step === 2 ? 2 : 3} mode={draft.mode} value={draft.onnx}
              onChange={onnx => edit({ ...draft, onnx })} />
          </>}
          {step === 2 && language && <LanguageStep mode={draft.mode} value={draft.language}
            onChange={language => edit({ ...draft, language })} />}
          {step === 3 && language && preview.data && (
            <LanguagePreview plan={preview.data.plan} draft={draft.language} mode={draft.mode}
              sequences={preview.data.digest?.sequences} />
          )}
        </fieldset>
        {step === 3 && <p className={hintStyle}>Participating devices process your inputs. Only send data you can share with providers.</p>}
        {error && <Message variant="danger" ref={feedback}>{error}</Message>}
        <footer className="sticky bottom-0 z-10 flex flex-wrap justify-between gap-2 border-t border-slate-100 bg-white py-4 dark:border-slate-700 dark:bg-slate-900 max-sm:gap-1 max-sm:[&_button]:px-2 max-sm:[&_button]:text-xs">
          {busy && <p role="status" className="flex basis-full items-center gap-2 text-sm text-indigo-600 [overflow-wrap:anywhere] dark:text-indigo-300">
            <Loader2 className="h-4 w-4 shrink-0 motion-safe:animate-spin" />{busy}
          </p>}
          <button type="button" className={secondaryButton} onClick={onDismiss} disabled={create.isPending}>Cancel</button>
          <div className="flex flex-wrap gap-2 max-sm:gap-1">
            {step > 1 && (
              <button type="button" className={secondaryButton} disabled={!!busy}
                onClick={() => { setError(""); setStep(step === 3 ? 2 : 1); }}>
                Previous
              </button>
            )}
            <button type="submit" className={primaryButton} disabled={!!busy}>
              {step === 3 ? "Request execution" : "Next"}
            </button>
          </div>
        </footer>
      </form>
    </DialogShell>
  );
}

function StepIndicator({ step, labels }: { step: number; labels: string[] }) {
  return (
    <ol className="flex justify-between">
      {labels.map((label, index) => {
        const current = index + 1;
        const active = current === step;
        const complete = current < step;
        return (
          <li key={label} aria-current={active ? "step" : undefined} className="flex flex-1 flex-col gap-2">
            <div className="flex items-center">
              {index > 0 && <span className={`h-0.5 flex-1 ${current <= step ? "bg-indigo-600" : "bg-slate-300 dark:bg-slate-600"}`} />}
              <span className={`flex h-9 w-9 items-center justify-center rounded-full border-2 font-semibold ${
                complete ? "border-indigo-600 bg-indigo-600 text-white" : active
                  ? "border-indigo-600 text-indigo-600 dark:border-indigo-400 dark:text-indigo-400"
                  : "border-slate-300 text-slate-500 dark:border-slate-600 dark:text-slate-400"
              }`}>
                {complete ? <Check className="h-4 w-4" /> : current}
              </span>
              {index < 2 && <span className={`h-0.5 flex-1 ${complete ? "bg-indigo-600" : "bg-slate-300 dark:bg-slate-600"}`} />}
            </div>
            <span className={`text-xs font-semibold ${index === 1 ? "text-center" : index === 2 ? "text-right" : ""} ${
              active ? "text-indigo-600 dark:text-indigo-400" : "text-slate-500 dark:text-slate-400"
            }`}>{label}</span>
          </li>
        );
      })}
    </ol>
  );
}
