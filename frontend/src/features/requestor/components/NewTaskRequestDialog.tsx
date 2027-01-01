import { acceptsJson, PythonSessionError, pythonSessionsKey, sessionMessage } from "../pythonSession";
import { usePythonModel } from "../usePythonModel";
import { readModuleResult } from "../localModule";
import { host } from "../../../shared/host";
import { Message } from "../../../shared/components/Message";
import { type FormEvent, useCallback, useEffect, useRef, useState } from "react";
import { Check, Loader2, NotebookPen } from "lucide-react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { useNavigate } from "react-router-dom";
import { saveTemplate } from "../../access/api";
import { accessKey, modelInspection } from "../../access/queries";
import type { TemplateDetails } from "../../access/contracts";
import { DialogShell } from "../../../shared/components/DialogShell";
import { desktopImport, importGraph, LibraryIssue, LibrarySelection } from "../importGraph";
import { inspectedAdapter, pipelineAdapter } from "../adapterLayout";
import { editCapture, readAlternatives, selectRepository } from "../modelSelection";
import { ImportChoices, type ModelProblem } from "./request/ModelAlternatives";
import { DesktopBridge } from "../../../shared/services/DesktopBridge";
import { UnsupportedOnnxPortError } from "../../../shared/onnxPorts";
import { executeModel, planLanguage, quoteModel, quoteTraining, type CreateTaskRequestBody } from "../api";
import { validMaximum } from "../runTarget";
import { checkDataset } from "../checkDataset";
import type { DatasetDigest } from "../dataset";
import { defaultTaskLimits, type TaskLimits } from "../taskLimits";
import { apiRequest, ApiRequestError } from "../../../shared/utils/apiClient";
import { displayMessage } from "../../../shared/utils/displayMessage";
import { dispatchRequest, putFile, submit } from "../dispatchRequest";
import { isTemplate, maximumItems, prepareModel, templateDraft, universal, validateModelStep } from "../modelRequest";
import { inspectedGuidance, validateGuidance } from "../pipelinePartition";
import { invalidateMyTasksQueryKey } from "../queries/useMyTasksQuery";
import { changeModelSource, initialDraft, inferTensors, languageRequest, newTensor, type Mode, type RequestDraft } from "../requestDraft";
import { extension } from "../requestValidation";
import { ExpiredTrainingQuote, trainingBudget, trainingSize, type TrainingReview } from "../trainingQuote";
import { prepareTraining } from "../trainingImport";
import { useTrainingSamples } from "../useTrainingSamples";
import type { AdapterSource } from "../types";
import { useAuthStore } from "../../auth/stores/authStore";
import { LanguageStep } from "./request/LanguageStep";
import { LanguagePreview } from "./request/LanguagePreview";
import { DeliveryStep, ModelStep } from "./request/ModelStep";
import { RunTargetStep } from "./request/RunTargetStep";
import { ModelFields } from "./request/ModelFields";
import { LibraryReview } from "./request/LibraryReview";
import { ModelReview, ModuleReview } from "./request/ModelReview";
import { SignatureFields } from "../../access/components/SignatureFields";
import { TrainingCharge } from "./request/MaximumCharge";
import { ExecutionSettings } from "./request/ExecutionSettings";
import { TensorStep } from "./request/TensorStep";
import { hintStyle, primaryButton, secondaryButton } from "./request/formStyles";

interface NewTaskRequestDialogProps {
  open: boolean;
  onDismiss: () => void;
  adapter?: AdapterSource;
  mode?: Mode;
  template?: boolean;
  studio?: boolean;
  editing?: TemplateDetails;
  studioModel?: { model?: string; pipeline?: string };
}

export function NewTaskRequestDialog({ open, ...props }: NewTaskRequestDialogProps) {
  const account = useAuthStore(state => state.user?.id);
  const allowed = host.canCreate || (props.template === true && !!props.editing?.template.id);
  const limits = useQuery({
    queryKey: ["taskLimits"],
    queryFn: ({ signal }) => apiRequest<TaskLimits>("/api/task-limits", { signal }),
    enabled: allowed && open && !!account, retry: false, staleTime: 0,
  });
  if (!allowed || !open || !account) return null;
  return <RequestWizard key={account} {...props} limits={limits.data ?? defaultTaskLimits} loading={limits.isFetching} />;
}

function RequestWizard({ adapter, mode, onDismiss, template: initialTemplate, studio: initialStudio, editing, studioModel, limits, loading }:
  Omit<NewTaskRequestDialogProps, "open"> & { limits: TaskLimits; loading: boolean }) {
  const navigate = useNavigate();
  const account = useAuthStore(state => state.user?.id);
  const [studio, setStudio] = useState(!!initialStudio);
  const [taskId] = useState(() => crypto.randomUUID());
  const [fields, setDraft] = useState(() => {
    const draft = initialTemplate ? templateDraft(editing) : initialDraft(adapter, mode);
    if (!studioModel?.model) return draft;
    const next = draft.source === "language" ? draft : changeModelSource(draft, "language");
    return selectRepository(next, studioModel.model, studioModel.pipeline);
  });
  const draft = fields.limits === limits ? fields : { ...fields, limits };
  const personal = draft.target === "personal";
  const chooseDelivery = !initialTemplate && !adapter;
  const [step, setStep] = useState<"delivery" | 0 | 1 | 2 | 3>(studioModel ? 1 : chooseDelivery ? "delivery" : 0);
  const [busy, setBusy] = useState("");
  const [pythonSource, setPython] = useState(false);
  const [error, setError] = useState("");
  const returnToModel = useCallback(() => {
    setDraft(old => old.onnx.trainingSource?.module ? { ...old, onnx: { ...old.onnx, inputs: [] } } : old);
    setStep(1);
  }, []);
  const module = usePythonModel(draft.name, draft.target, setError, returnToModel);
  const liveTraining = module.model?.mode === "training" && draft.mode === "training" && !!draft.onnx.trainingSource?.module;
  const python = (pythonSource || liveTraining) && host.pythonDelegation && !isTemplate(draft);
  const [problem, setProblem] = useState<ModelProblem>();
  const [expiredQuote, setExpiredQuote] = useState<TrainingReview>();
  function edit(next: RequestDraft) {
    if (python && (next.name !== draft.name || next.target !== draft.target || next.mode !== draft.mode))
      module.reset();
    setError("");
    setProblem(undefined);
    if (step === 1 || step === 2) {
      review.reset();
      preview.reset();
      trainingReview.reset();
      setExpiredQuote(undefined);
    }
    if (next.onnx.sampleCount && next.onnx.inputs[0]?.file !== draft.onnx.inputs[0]?.file)
      next = { ...next, onnx: { ...next.onnx, sampleCount: "" } };
    setDraft(next);
  }
  const [manualNames, setManualNames] = useState(false);
  const pending = useRef<AbortController | null>(null);
  const checkedFiles = useRef(new WeakMap<File, { jsonLines: boolean; digest: DatasetDigest }>());
  const uploadedDatasets = useRef(new Map<string, string>());
  const preparedGraphs = useRef(new WeakMap<RequestDraft, CreateTaskRequestBody>());
  const staged = useRef(new WeakMap<File, Map<string, string>>());
  const heading = useRef<HTMLDivElement>(null);
  const feedback = useRef<HTMLDivElement>(null);
  const queries = useQueryClient();
  const language = !python && draft.source === "language";
  const training = draft.mode === "training";
  const renewing = step === 3 && training && !!expiredQuote;
  const shared = !python && universal(draft);
  const template = isTemplate(draft);
  const submitLabel = studio ? (editing ? "Save version" : "Create studio") : template ? (editing ? "Save version" : "Save draft") :
    personal ? "Run on my PCs" : "Request execution";
  const action = step !== 3 ? "Next" : renewing ? (personal ? "Refresh plan" : "Refresh quote") : submitLabel;
  const samples = useTrainingSamples(draft);
  const steps = [
    ...(adapter ? [] : ["Request"]), "Run on",
    "Model", shared || (python && !training) ? "Inputs" : training ? language ? "Corpus" : "Data" : "Prompt",
    studio ? "Studio" : template ? "Template" : "Review",
  ];
  const currentStep = step === "delivery" ? 1 : step + (adapter ? 1 : 2);
  const review = useMutation({
    mutationFn: async (signal: AbortSignal) => {
      const prepared = await prepareModel(draft, taskId, async (file, inputName, model) => {
        const key = (model ? "model/" : "input/") + inputName;
        const cached = staged.current.get(file) ?? new Map<string, string>();
        if (cached.has(key)) return cached.get(key)!;
        setBusy(model ? "Uploading ONNX graph…" : `Uploading ${inputName}…`);
        const ref = await putFile(draft.target, file, { taskId, subtaskId: crypto.randomUUID(), fileType: model ? 0 : 1,
          inputName, fileExtension: extension(file) }, signal);
        cached.set(key, ref);
        staged.current.set(file, cached);
        return ref;
      });
      signal.throwIfAborted();
      if (!prepared.request) return { prepared };
      setBusy(personal ? "Checking personal request…" : "Calculating maximum charge…");
      const quote = await quoteModel(draft.target, prepared.request, signal);
      validateGuidance(prepared.definition.partitioning?.guidance, quote.guidance);
      if (!validMaximum(draft.target, quote.maximumUsd))
        throw new Error("The charge doesn’t match your destination. Review the request again.");
      return { prepared, quote };
    },
    retry: false, networkMode: "always", gcTime: 0,
  });

  const preview = useMutation({
    mutationFn: async (signal: AbortSignal) => {
      const { file, jsonLines } = draft.language;
      let digest: DatasetDigest | undefined;
      if (training && file) {
        // A cap edit or renewed quote must not force another pass over a large local corpus.
        const checked = checkedFiles.current.get(file);
        if (checked?.jsonLines === jsonLines) digest = checked.digest;
        else {
          digest = await checkDataset(file, jsonLines, signal, setBusy, limits.language.maxDatasetMiB);
          checkedFiles.current.set(file, { jsonLines, digest });
        }
      }
      const size = training ? trainingSize(draft, undefined, digest?.sequences) : undefined;
      setBusy("Checking compatible devices…");
      const plan = await planLanguage(draft.target, languageRequest(draft, taskId, shared ? draft.inference.signature?.revision : undefined), signal);
      return { digest, plan, size };
    },
    retry: false,
    networkMode: "always",
    gcTime: 0,
  });
  const trainingReview = useMutation({
    mutationFn: async ({ signal, size }: { signal: AbortSignal; size: ReturnType<typeof trainingSize> }) => {
      const { maxTrainingSteps, sampleCount } = size;
      const quote = await quoteTraining(draft.target, { taskId, source: draft.source, maxTrainingSteps }, signal);
      const result: TrainingReview = { draft, taskId, sampleCount, quote };
      trainingBudget(draft, taskId, result);
      return result;
    },
    retry: false, networkMode: "always", gcTime: 0,
  });
  const shownQuote = expiredQuote ?? trainingReview.data;
  const create = useMutation({
    mutationFn: async (signal: AbortSignal) => {
      if (python) {
        signal.throwIfAborted();
        try {
          if (!await module.submit()) throw new PythonSessionError("Request canceled.");
        } finally {
          if (account) void queries.invalidateQueries({ queryKey: pythonSessionsKey(account) });
        }
        return;
      }
      if (!shared) {
        await dispatchRequest({ draft, taskId, preview: preview.data?.plan, digest: preview.data?.digest,
          trainingReview: trainingReview.data,
          uploadedDatasets: uploadedDatasets.current, preparedGraphs: preparedGraphs.current, signal, onProgress: setBusy });
        return;
      }
      if (!review.data) throw new Error("Go back to review the request again.");
      const { prepared, quote } = review.data;
      if (template) {
        const settings = draft.inference;
        const compatible = settings.signature?.supportsTools && prepared.definition.inputs.some(f => f.name === "prompt" && f.fixed == null);
        return saveTemplate(draft.name.trim(), { ...prepared.definition, maxItems: +settings.maxItems,
          toolPolicy: studio && compatible ? settings.toolPolicy : undefined,
          allowTools: !studio && compatible && settings.allowTools ? true : undefined,
          target: personal ? "Personal" : draft.target === "mixed" ? "Mixed" : "Network",
          maxCostUsd: !personal && settings.ceiling ? +settings.ceiling : undefined }, editing || studio ? undefined : settings.keyId || undefined,
          editing?.template, signal, studio);
      }
      if (!prepared.request || !quote?.quoteId || !validMaximum(draft.target, quote.maximumUsd) ||
          !quote.expiresAtUtc || !(Date.parse(quote.expiresAtUtc) > Date.now()))
        throw new Error("Go back and refresh the quote before submitting.");
      const body = { ...prepared.request, run: { ...prepared.request.run, quoteId: quote.quoteId, max_cost_usd: +quote.maximumUsd } };
      await submit(() => executeModel(draft.target, body, signal), signal);
    },
    retry: false,
    networkMode: "always",
    gcTime: 0,
  });

  useEffect(() => () => pending.current?.abort(), []);
  useEffect(() => { heading.current?.focus(); }, [step]);
  useEffect(() => { if (error) feedback.current?.focus(); }, [error]);

  // Saved requests need a portable graph. Only interactive inference owns a live Python session.
  async function browsePython() {
    if (pending.current) return;
    if (python) {
      const selected = await module.browse();
      if (!selected) return;
      setManualNames(false);
      const inputs = selected.inputs.map(({ name, dtype, shape }) => ({
        ...newTensor(name, !acceptsJson(dtype) || shape.reduce((n, size) => n * size, 1) > 1024),
        dataType: dtype, shape,
      }));
      setDraft({ ...draft, onnx: { ...draft.onnx, inputs } });
      return;
    }
    const controller = new AbortController();
    pending.current = controller;
    const empty = changeModelSource(draft, "onnx");
    edit(empty);
    setBusy("Preparing model…");
    try {
      const deadline = AbortSignal.any([controller.signal, AbortSignal.timeout(600_000)]);
      const reply = await desktopImport("runtime:localModule", { taskId: crypto.randomUUID() }, deadline);
      const result = await readModuleResult(reply);
      if (controller.signal.aborted || result.status === "canceled") return;
      if (result.status === "error") setError(result.message);
      if (result.status === "ready") {
        setManualNames(false);
        edit({ ...empty, onnx: { ...empty.onnx, model: result.model, ...inferTensors("inference", result.signature) } });
      }
    } catch {
      if (!controller.signal.aborted) setError("Couldn’t prepare this model. Check the files and try again.");
    } finally {
      pending.current = null;
      if (!controller.signal.aborted) setBusy("");
    }
  }

  const prepareTensors = async (signal: AbortSignal) => {
    if (draft.onnx.inputs.length) return;
    if (training && draft.onnx.trainingSource) {
      setBusy("Preparing training on this PC…");
      const prepared = await prepareTraining(draft, taskId, queries, signal);
      signal.throwIfAborted();
      setManualNames(false);
      if ("live" in prepared) {
        module.attach(prepared.live);
        const inputs = prepared.live.inputs.map(({ name, dtype, shape }) =>
          ({ ...newTensor(name, true), dataType: dtype, shape }));
        setDraft({ ...draft, onnx: { ...draft.onnx, inputs, learningRate: draft.onnx.learningRate || "0.001" } });
      } else setDraft(prepared);
      return;
    }
    if (!draft.onnx.model) return;
    let signature;
    if (DesktopBridge.isAvailable()) {
      setBusy("Reading model…");
      try { signature = await DesktopBridge.parseOnnxModel(draft.onnx.model, signal, false, training); }
      catch (reason) {
        // Manual names can help when the reader is unavailable. They cannot change a tensor type.
        if (reason instanceof UnsupportedOnnxPortError) throw reason;
      }
    }
    signal.throwIfAborted();
    setManualNames(!signature?.inputs.length);
    const tensors = inferTensors(draft.mode, signature);
    setDraft({ ...draft, onnx: { ...draft.onnx, ...tensors } });
  };

  const advance = async (event: FormEvent) => {
    event.preventDefault();
    if (pending.current || samples.loading || loading || module.reading) return;
    if (step === "delivery" || step === 0) {
      setStep(step === "delivery" ? 0 : 1);
      return;
    }
    const missingModule = pythonSource && (python ? !module.model : !draft.onnx.model);
    const message = missingModule ? "Choose your PyTorch files." : python ? "" : validateModelStep(draft, step);
    if (message) {
      setError(message);
      feedback.current?.focus();
      return;
    }
    const controller = new AbortController();
    pending.current = controller;
    setError("");
    setProblem(undefined);
    try {
      if (python && step !== 3) {
        if (step === 1) setStep(2);
        else {
          setBusy("Checking inputs…");
          const settings = liveTraining ? { epochs: Number(draft.onnx.epochs), learningRate: Number(draft.onnx.learningRate) } : undefined;
          if (await module.bind(draft.onnx.inputs, controller.signal, settings)) setStep(3);
        }
      } else if (step === 1) {
        if (!language) await prepareTensors(controller.signal);
        if (language && shared && draft.inference.pipeline === "onnx" && DesktopBridge.isAvailable()) {
          setBusy(draft.inference.capture ? "Converting the model on this PC…" : "Importing ONNX model…");
          const imported = await importGraph(draft, taskId, controller.signal);
          controller.signal.throwIfAborted();
          setManualNames(false);
          setDraft(imported);
        } else if (language && shared) {
          setBusy("Inspecting model inputs and outputs…");
          const settings = draft.language;
          const previous = draft.inference.savedDefinition;
          const signature = await queries.fetchQuery(modelInspection(account ?? "", {
            model: settings.model.trim(), revision: settings.revision.trim().toLowerCase() || undefined,
            pipeline: draft.inference.pipeline.trim() || undefined,
            componentPins: draft.inference.componentPins, adapter: pipelineAdapter(draft.inference.adapter),
            source: previous?.model === settings.model && previous.source !== "onnx" ? previous.source : undefined, studio,
          }, controller.signal));
          controller.signal.throwIfAborted();
          if (studio && signature.pipeline === "any-to-any") throw new Error("Choose a specific modality for Studio.");
          const adapter = inspectedAdapter(draft.inference.adapter, signature);
          setDraft({ ...draft, inference: { ...draft.inference, signature, adapter, componentPins: signature.componentPins,
              guidance: inspectedGuidance(draft.inference, signature) },
            language: { ...settings, maxNewTokens: signature.source === "pipeline" && !draft.inference.signature &&
              !editing && settings.maxNewTokens === "1" ? "128" : settings.maxNewTokens } });
        }
        setStep(2);
      } else if (step === 2 || renewing) {
        let size: ReturnType<typeof trainingSize> | undefined;
        if (renewing) size = preview.data?.size;
        else if (language && (!shared || (!template && draft.inference.signature?.source === "language"))) {
          setBusy("Checking compatible devices…");
          size = (await preview.mutateAsync(controller.signal)).size;
        } else preview.reset();
        if (training) {
          setBusy(personal ? "Checking training limits…" : "Calculating maximum training charge…");
          await trainingReview.mutateAsync({ signal: controller.signal, size: size ?? trainingSize(draft, samples.count) });
          setExpiredQuote(undefined);
          if (renewing) heading.current?.focus();
        } else if (shared) {
          setBusy("Checking model inputs…");
          await review.mutateAsync(controller.signal);
          if (template && maximumItems(draft) === 1) setDraft({ ...draft, inference: { ...draft.inference, maxItems: "1" } });
        }
        controller.signal.throwIfAborted();
        setStep(3);
      } else {
        setBusy(studio ? "Saving studio…" : template ? "Saving template…" : "Preparing request…");
        const saved = await create.mutateAsync(controller.signal);
        if (controller.signal.aborted) return;
        if (account) void queries.invalidateQueries({ queryKey: accessKey(account) });
        if (!template && !personal && account) void queries.invalidateQueries({ queryKey: ["financeSummary", account] });
        if (!template) void queries.invalidateQueries({ queryKey: invalidateMyTasksQueryKey });
        onDismiss();
        if (studio && saved) {
          void queries.invalidateQueries({ queryKey: ["studios", account] });
          navigate("/studio/" + saved.id);
        } else if (template) navigate("/api-access?tab=templates");
      }
    } catch (reason) {
      if (!controller.signal.aborted) {
        if (step === 1 && reason instanceof LibraryIssue) {
          setProblem({ code: "library_issue", diagnostic: reason.diagnostic });
        } else if (step === 1 && reason instanceof LibrarySelection) {
          setProblem({ code: "library_task", choices: reason.options });
        } else if (step === 1 && language && shared && reason instanceof ApiRequestError &&
          reason.status === 422 && reason.code) {
          setProblem({ code: reason.code, alternatives: readAlternatives(reason.alternatives,
            draft.language.model, draft.language.revision) });
        }
        if (step === 3 && training && !renewing && (reason instanceof ExpiredTrainingQuote ||
            (reason instanceof ApiRequestError && reason.status === 409 && /quote/i.test(reason.message))))
          setExpiredQuote(trainingReview.data);
        if (python) {
          if (step !== 2) returnToModel();
          setError(sessionMessage(reason));
        } else setError(displayMessage(reason, step === 3 && !renewing
          ? personal ? "Couldn’t create the personal request. Check your connection and retry."
            : "Couldn’t create the request. Check your connection and account balance, then retry."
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
      badgeIcon={<NotebookPen className="h-3.5 w-3.5" />} badgeLabel={studio ? "Studio" : template ? "Request template" : "New task request"}
      title={step === "delivery" ? "New task request" : step === 0 ? "Where to run" : studio ? editing ? "Edit studio" : "New studio"
        : template ? editing ? "Edit request template" : "New request template" : pythonSource ? "Run a PyTorch model" : modelTitle(draft, !!adapter)}
      containerClassName="!overflow-y-auto overscroll-contain scroll-pb-24 [&>div]:contents"
      contentWrapperClassName="pb-0 max-sm:space-y-5 max-sm:px-4 max-sm:pt-4">
      <form noValidate onSubmit={advance} className="space-y-5" aria-busy={!!busy}>
        <div ref={heading} tabIndex={-1} aria-label={`Step ${currentStep} of ${steps.length}, ${steps[currentStep - 1]}`}
          className="border-b border-slate-200 pb-4 outline-none dark:border-slate-700">
          <StepIndicator step={currentStep} labels={steps} />
        </div>
        <fieldset disabled={!!busy} className="min-w-0 space-y-4">
          {step === "delivery" && <DeliveryStep mode={studio ? "studio" : template ? "template" : "single"} onChange={delivery => {
            setStudio(delivery === "studio");
            const api = delivery !== "single";
            const onnx = training ? { ...draft.onnx, inputs: [], targets: [], outputs: [] } : draft.onnx;
            edit({ ...draft, mode: "inference", onnx: { ...onnx, fillBindingsViaApi: api } });
          }} />}
          {step === 0 && <RunTargetStep target={draft.target} onChange={target => {
            setExpiredQuote(undefined);
            review.reset();
            preview.reset();
            trainingReview.reset();
            edit({ ...draft, target });
          }} />}
          {step === 1 && <ModelStep studio={studio} draft={draft} editing={!!editing} onChange={edit}
            python={pythonSource} selectPython={selected => {
              if (!selected) module.reset();
              setPython(selected);
              setError("");
              setProblem(undefined);
            }}
            onBrowse={() => void browsePython()} readingModule={module.reading}
            selectedModule={python ? module.model && `model.py · ${module.model.fileCount} files`
              : draft.onnx.model ? "model.py" : undefined} />}
          {step === 2 && !language && <LibraryReview inference={draft.inference} template={template}>
            {manualNames && <p className={hintStyle}>Enter the tensor names exactly as they appear in your graph.</p>}
            <TensorStep limits={limits.onnx} step={2} mode={python ? "inference" : draft.mode} value={draft.onnx} moduleInputs={python}
              onChange={onnx => edit({ ...draft, onnx })} />
            {python && module.model
              ? <SignatureFields title="Outputs" fields={module.model.outputs.map(name => ({ name, kind: "binary", format: "NPY" }))} />
              : <TensorStep limits={limits.onnx} step={3} mode={draft.mode} value={draft.onnx} onChange={onnx => edit({ ...draft, onnx })} />}
            {training && <ExecutionSettings limits={limits.onnx} mode={draft.mode} value={draft.onnx} samples={samples} delegated={liveTraining}
              onChange={onnx => edit({ ...draft, onnx })} />}
          </LibraryReview>}
          {step === 2 && language && shared && <ModelFields draft={draft} onChange={edit} />}
          {step === 2 && language && !shared && <LanguageStep limits={limits.language} mode={draft.mode} value={draft.language}
            onChange={language => edit({ ...draft, language })} />}
          {step === 3 && python && module.quote && <ModuleReview name={draft.name} quote={module.quote} />}
          {step === 3 && training && shownQuote && <TrainingCharge review={shownQuote} expired={renewing} />}
          {step === 3 && language && preview.data && !template && (
            <LanguagePreview plan={preview.data.plan} draft={draft.language} mode={draft.mode}
              sequences={preview.data.digest?.sequences} />
          )}
          {step === 3 && shared && review.data && <ModelReview studio={studio} draft={draft} onChange={edit}
            editing={!!editing} prepared={review.data.prepared} quote={review.data.quote} />}
        </fieldset>
        {step === 2 && shared && (!language || draft.inference.signature?.inputs.some(f => f.kind === "image" || f.kind === "audio")) &&
          <p className={hintStyle}>Next uploads the selected files for validation. Transfers are free.</p>}
        {step === 2 && training && <p className={hintStyle}>{personal
          ? "Review the training steps before your files are uploaded."
          : "Next shows the maximum charge before you upload any files."}</p>}
        {step === 3 && <p className={hintStyle}>{personal
          ? "Only your PCs will run this request. It will wait if they’re busy."
          : draft.target === "mixed" ? "Your PCs run for free. You pay only for work done on the network, up to the full quoted amount."
          : "Other providers on the InfiniteGPU network will process your inputs."}</p>}
        {error && <Message variant={problem ? "info" : "danger"} ref={feedback}>
          {error}
          {step === 1 && problem && <ImportChoices problem={problem} draft={draft} onChange={edit}/>}
        </Message>}
        <footer className="sticky bottom-0 z-10 flex flex-wrap justify-between gap-2 border-t border-slate-100 bg-white py-4 dark:border-slate-700 dark:bg-slate-900 max-sm:gap-1 max-sm:[&_button]:px-2 max-sm:[&_button]:text-xs">
          {busy && <p role="status" className="flex basis-full items-center gap-2 text-sm text-indigo-600 [overflow-wrap:anywhere] dark:text-indigo-300">
            <Loader2 className="h-4 w-4 shrink-0 motion-safe:animate-spin" />{busy}
          </p>}
          <button type="button" className={secondaryButton} onClick={onDismiss} disabled={create.isPending}>Cancel</button>
          <div className="flex flex-wrap gap-2 max-sm:gap-1">
            {(step !== "delivery" && (step !== 0 || chooseDelivery)) && (
              <button type="button" className={secondaryButton} disabled={!!busy}
                onClick={() => {
                  if (step === 2 && liveTraining) {
                    module.reset();
                    edit({ ...draft, onnx: { ...draft.onnx, inputs: [] } });
                  }
                  if (step === 1 && pythonSource) {
                    module.reset();
                    edit(changeModelSource(draft, "onnx"));
                  }
                  setError("");
                  setExpiredQuote(undefined);
                  if (!python && step === 2 && (draft.inference.generation || draft.inference.processor || draft.inference.media)) edit(editCapture(draft));
                  setStep(step === 3 ? 2 : step === 2 ? 1 : step === 1 ? 0 : "delivery");
                }}>
                Previous
              </button>
            )}
            <button type="submit" className={primaryButton} disabled={!!busy || samples.loading || loading || module.reading}>
              {action}
            </button>
          </div>
        </footer>
      </form>
    </DialogShell>
  );
}

function modelTitle(draft: RequestDraft, adapter: boolean) {
  const training = draft.mode === "training";
  if (draft.source === "language")
    return training ? "Train a LoRA adapter" : adapter ? "Generate text" : "Run a Hugging Face model";
  if (!training) return "Run an ONNX model";
  const source = draft.onnx.trainingSource;
  if (source?.hub) return source.frozen === "adapter" ? "Train a LoRA adapter" : "Train a Hugging Face model";
  return source?.module ? "Train a Python model" : "Train an ONNX model";
}

function StepIndicator({ step, labels }: { step: number; labels: string[] }) {
  return (
    <ol className="flex">
      {labels.map((label, index) => {
        const current = index + 1;
        const active = current === step;
        const complete = current < step;
        return (
          <li key={label} aria-current={active ? "step" : undefined} className="flex min-w-0 flex-1 flex-col gap-1.5">
            <div className="flex items-center">
              <span className={`h-0.5 flex-1 ${index === 0 ? "invisible" : current <= step ? "bg-indigo-600" : "bg-slate-300 dark:bg-slate-600"}`} />
              <span className={`flex size-8 items-center justify-center rounded-full border-2 text-sm font-semibold ${
                complete ? "border-indigo-600 bg-indigo-600 text-white" : active
                  ? "border-indigo-600 text-indigo-600 dark:border-indigo-400 dark:text-indigo-400"
                  : "border-slate-300 text-slate-500 dark:border-slate-600 dark:text-slate-400"
              }`}>
                {complete ? <Check className="h-4 w-4" /> : current}
              </span>
              <span className={`h-0.5 flex-1 ${current === labels.length ? "invisible" : complete ? "bg-indigo-600" : "bg-slate-300 dark:bg-slate-600"}`} />
            </div>
            <span className={`text-center text-xs font-semibold ${
              active ? "text-indigo-600 dark:text-indigo-400" : "text-slate-500 dark:text-slate-400"
            }`}>{label}</span>
          </li>
        );
      })}
    </ol>
  );
}
