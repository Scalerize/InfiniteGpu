import { host } from "../../../../shared/host";
import { Boxes, FileBox } from "lucide-react";
import { tabListStyle, tabStyle } from "../../../../shared/components/tabStyles";
import { DesktopBridge } from "../../../../shared/services/DesktopBridge";
import { formatBytes } from "../../../../shared/utils/formatBytes";
import { useId } from "react";
import { FileDropzone } from "../../../../shared/components/FileDropzone";
import { SelectDropdown } from "../../../../shared/components/SelectDropdown";
import type { Mode, RequestDraft } from "../../requestDraft";
import { changeModelSource, clearBindings, inferTensors, newModelSelection } from "../../requestDraft";
import { LocalModule } from "./LocalModule";
import { ModuleTrainingFields } from "./ModuleTrainingFields";
import { Advanced, Field, FileField } from "./Fields";
import { TrainingImportFields } from "./TrainingImportFields";
import { HubTrainingSelect } from "./HubTrainingSelect";
import { AdapterFields } from "./AdapterFields";
import { TextProcessorFields } from "./TextProcessorFields";
import { GenerationFields } from "./GenerationFields";
import { CallFields } from "./CallFields";
import { generationTasks } from "../../generation";
import { hintStyle, labelStyle, splitGrid, textButton } from "./formStyles";

const sources = [
  { id: "language", label: "Hugging Face", Icon: Boxes },
  { id: "onnx", label: "ONNX file", Icon: FileBox },
] as const;

const examples = [
  ["Chat", "Qwen/Qwen2.5-0.5B-Instruct"],
  ["Qwen4", "Qwen/Qwen4-35B-A3B"],
  ["Video to text", "HuggingFaceTB/SmolVLM2-256M-Video-Instruct", "video-text-to-text"],
  ["Image to text", "HuggingFaceTB/SmolVLM-256M-Instruct"],
  ["Text to video", "Wan-AI/Wan2.2-TI2V-5B"],
  ["Text to audio", "kakao-enterprise/vits-ljs"],
  ["Speech to text", "openai/whisper-tiny"],
  ["Similarity", "sentence-transformers/all-MiniLM-L6-v2", "sentence-similarity"],
];

interface ModelStepProps {
  draft: RequestDraft;
  onChange: (draft: RequestDraft) => void;
  editing?: boolean;
  studio?: boolean;
}

export function ModelStep({ draft, onChange, editing, studio }: ModelStepProps) {
  const { mode, onnx, language, inference } = draft;
  const hub = mode === "training" && onnx.trainingSource?.hub;
  const source = hub ? "language" : draft.source;
  const modeId = useId();
  const fileId = useId();
  const sourceId = useId();
  const training = mode === "training";
  const converting = training && !!onnx.trainingSource;
  const moduleTraining = converting && onnx.trainingSource?.module;
  const prepare = (trainingSource?: typeof onnx.trainingSource) =>
    onChange({ ...draft, onnx: { ...clearBindings(onnx), trainingSource } });
  const template = !training && onnx.fillBindingsViaApi;
  const graph = !training && DesktopBridge.isAvailable() && inference.pipeline === "onnx";
  const changeRepo = (model: string, pipeline = "") => onChange({
    ...draft, onnx: clearBindings(onnx), language: { ...language, model, revision: "" },
    inference: newModelSelection(inference, pipeline),
  });
  const setMode = (mode: Mode) => {
    if (mode === draft.mode) return;
    onChange({ ...draft, source, mode, inference: newModelSelection(inference),
      onnx: { ...clearBindings(onnx), trainingSource: undefined, fillBindingsViaApi: false } });
  };
  return (
    <section className="space-y-5">
      <div className={splitGrid}>
        <Field type="text" label={studio ? "Studio name" : template ? "Template name" : "Name"} value={draft.name} maxLength={training ? 256 : 128}
          placeholder={source === "onnx" ? "Image classifier" : "Next token test"}
          onChange={name => onChange({ ...draft, name })} />
        <div className="space-y-1.5">
          <label htmlFor={modeId} className={labelStyle}>Execution mode</label>
          <SelectDropdown<Mode>
            disabled={editing || template}
            id={modeId}
            value={mode}
            onValueChange={setMode}
            options={[{ value: "inference", label: "Inference" }, { value: "training", label: "Training" }]}
          />
        </div>
      </div>

      {!language.adapter && (
        <fieldset className={tabListStyle}>
          <legend className="sr-only">Model source</legend>
          {sources.map(({ id, label, Icon }) => (
            <label key={id} className={`${tabStyle(source === id)} cursor-pointer has-focus-visible:outline-2 has-focus-visible:outline-indigo-500`}>
              <input type="radio" name={sourceId} value={id} checked={source === id}
                onChange={() => onChange(changeModelSource(draft, id))} className="sr-only" />
              <Icon size={16} aria-hidden="true" className="max-sm:hidden" />{label}
            </label>
          ))}
        </fieldset>
      )}

      {source === "language" ? (
        language.adapter ? (
          <div className="space-y-1 [overflow-wrap:anywhere]">
            <p className={labelStyle}>LoRA adapter from {language.adapter.name}</p>
            <p className={hintStyle}>{language.model} at {language.revision.slice(0, 8)} · rank {language.adapterRank}</p>
          </div>
        ) : (
          <>
            <Field label="Hugging Face model ID" type="text" value={language.model}
              onChange={changeRepo}
              hint={hub ? "Choose a text, vision or audio model for your training goal." :
                training ? "Choose a public model. We’ll check whether it supports LoRA training."
                : "Choose a public model. We’ll check which tasks and inputs it supports."} />
            {training && DesktopBridge.isAvailable() && <HubTrainingSelect draft={draft} onChange={onChange} />}
            {!training && <div className="flex flex-wrap gap-1.5" role="group" aria-label="Model examples">
              {examples.map(([label, model, pipeline]) => <button key={model} type="button" onClick={() => changeRepo(model, pipeline)}
                title={model} aria-pressed={language.model === model}
                className="rounded-full border border-slate-200 px-2.5 py-1 text-xs font-medium text-slate-600 hover:bg-slate-50 aria-pressed:border-indigo-400 aria-pressed:bg-indigo-50 aria-pressed:text-indigo-700 dark:border-slate-700 dark:text-slate-300 dark:hover:bg-slate-800 dark:aria-pressed:bg-indigo-950 dark:aria-pressed:text-indigo-200">
                {label}
              </button>)}
            </div>}
            {!training && !inference.capture && inference.adapter ? <div className="space-y-3 rounded-xl bg-slate-50 p-4 dark:bg-slate-800/60">
              <p className={labelStyle}>Apply to a complete pipeline · <code>{language.revision.slice(0, 10)}</code></p>
              <AdapterFields pipeline adapter={inference.adapter} onChange={adapter => onChange({ ...draft, inference: {
                ...inference, signature: undefined, componentPins: undefined, savedDefinition: undefined, adapter,
              } })} />
              <button type="button" className={textButton} onClick={() => changeRepo(language.model)}>Return to model selection</button>
            </div> : graph && inference.capture ? <div className="space-y-2 rounded-xl bg-slate-50 p-4 dark:bg-slate-800/60">
              <p className={labelStyle}>{inference.generation ? generationTasks[inference.generation.task] : "Convert on this PC"} · <code>{language.revision.slice(0, 10)}</code></p>
              {!inference.call?.trim() && inference.media && !template && !inference.processor?.textPair &&
                (!!inference.media.file || inference.processor?.maxNewTokens === undefined) &&
                <div className="space-y-1.5">
                  <FileField label="Image or audio for the model" optional file={inference.media.file}
                    accept=".png,.jpeg,.jpg,.bmp,.webp,.wav" onChange={file =>
                      onChange({ ...draft, inference: { ...inference, media: { file },
                        processor: !file && inference.processor ? { ...inference.processor, maxNewTokens: undefined } : inference.processor } })} />
                  <p className={hintStyle}>Choose one image or a PCM WAV recording up to 16 MiB. Use the model’s sample rate.
                    This PC prepares the file. The PCs running the task receive its processed contents.</p>
                </div>}
              {!inference.call?.trim() && inference.processor && !template &&
                <TextProcessorFields value={inference.processor} withMedia={!!inference.media?.file}
                onChange={processor => onChange({ ...draft, inference: { ...inference, processor,
                  library: processor.maxNewTokens == null ? inference.library : undefined } })} />}
              {inference.generation && <GenerationFields settings={inference.generation} template={template}
                onChange={generation => onChange({ ...draft, inference: { ...inference, generation } })} />}
              {inference.library && <p className={hintStyle}>Task · {inference.library.task.replaceAll("-", " ")}</p>}
              {inference.programFile && <p className={hintStyle}>
                Connect <code className="break-all">{inference.programFile}</code> to your local architecture.
                Select <code>model.py</code>, <code>request.json</code> and any example arrays together in the next window.
                Review the code before approving it.
              </p>}
              {inference.adapter && <AdapterFields adapter={inference.adapter}
                onChange={adapter => onChange({ ...draft, inference: { ...inference, library: undefined, adapter } })} />}
              {!inference.programFile && !inference.adapter && !inference.library && !inference.generation && !inference.processor && !inference.media &&
                <Advanced label="Autoencoder settings">
                  <label htmlFor={sourceId + "-operation"} className={labelStyle}>Model operation</label>
                  <SelectDropdown<"forward" | "encode" | "decode"> id={sourceId + "-operation"}
                    value={inference.operation ?? "forward"}
                    onValueChange={value => onChange({ ...draft, inference: { ...inference,
                      operation: value === "forward" ? undefined : value } })}
                    options={[{ value: "forward", label: "Default" }, { value: "encode", label: "Encode media tensors" },
                      { value: "decode", label: "Decode latent tensors" }]} />
                  <p className={hintStyle}>Use encode or decode only with a Diffusers autoencoder.</p>
                </Advanced>}
              {!inference.generation && !inference.programFile && !inference.processor?.text && !inference.processor?.textPair &&
                inference.processor?.maxNewTokens === undefined && !inference.media?.file &&
                <CallFields value={inference.call}
                  decoder={!inference.operation && !inference.adapter && (!inference.library || inference.library.task === "text-generation")}
                  onChange={call => onChange({ ...draft, inference: { ...inference, call } })} />}
              <p className={hintStyle}>Next prepares a graph in an isolated process and saves it to your account.
                {inference.generation ? " The prompt is encoded locally." : inference.processor?.text || inference.processor?.maxNewTokens
                  ? " The vocabulary and weight headers will be downloaded."
                  : " Only configuration, weight headers and any scaling values are needed now."}
                {" "}This may take a few minutes.</p>
              <button type="button" className="text-sm font-medium underline underline-offset-2"
                onClick={() => changeRepo(language.model)}>Return to model selection</button>
            </div> : <Advanced label="Model revision" expanded={graph || undefined}>
              <Field label="Commit hash" type="text" value={language.revision}
                placeholder="Latest public revision"
                hint="The selected revision is fixed when you preview the run."
                onChange={revision => onChange({ ...draft, onnx: clearBindings(onnx), language: { ...language, revision },
                  inference: { ...newModelSelection(inference, inference.pipeline), graphFile: inference.graphFile } })} />
              {!training && DesktopBridge.isAvailable() && <label className="flex items-center gap-2">
                <input type="checkbox" className="accent-indigo-600" checked={graph}
                  onChange={event => onChange({ ...draft, onnx: clearBindings(onnx),
                    inference: newModelSelection(inference, event.target.checked ? "onnx" : "") })} />
                <span className={labelStyle}>Import an ONNX export</span>
              </label>}
              {graph && <Field type="text" label="ONNX path (optional)" value={inference.graphFile ?? ""}
                placeholder="onnx/model.onnx"
                hint="Choose a self-contained export. Next copies the graph to your account so you can set up its tensor inputs."
                onChange={graphFile => onChange({ ...draft, onnx: clearBindings(onnx),
                  inference: { ...newModelSelection(inference, "onnx"), graphFile } })} />}
              {!training && !graph && <Field type="text" label="Pipeline override (optional)" value={inference.pipeline}
                placeholder="Use the repository task" maxLength={80}
                hint="For models with multiple tasks, specify a compatible pipeline such as sentence-similarity."
                onChange={pipeline => onChange({ ...draft, inference: newModelSelection(inference, pipeline) })} />}
            </Advanced>}
          </>
        )
      ) : moduleTraining ? (
        <ModuleTrainingFields value={onnx.trainingSource!} staged={draft.limits.onnx.maxExternalModelGiB > 0}
          onChange={prepare} />
      ) : (
        <>
          <div className="space-y-2">
            {training && DesktopBridge.isAvailable() && <label className="mb-4 flex items-center gap-2">
              <input type="checkbox" className="accent-indigo-600" checked={converting}
                onChange={event => prepare(event.target.checked ? { kind: "mse" } : undefined)} />
              <span className={labelStyle}>Prepare training from an inference model</span>
            </label>}
            <label htmlFor={fileId} className={labelStyle}>{training && !converting ? "Training model" : "ONNX model"}</label>
            <FileDropzone
              inputId={fileId}
              name="modelFile"
              accept=".onnx"
              emptyState={<>Drop your .onnx file here or <span className="text-indigo-600 dark:text-indigo-400">browse</span></>}
              helperText={converting ? "Use one ONNX file with FP32 weights, up to 128 MiB." :
                training ? "Use a self-contained ONNX graph." :
                `Use a self-contained ONNX graph up to ${formatBytes(draft.limits.onnx.maxModelMiB * 1048576)}.`}
              selectedFileName={onnx.model?.name ?? (!training && inference.storedModel ? inference.graphFile ?? "Saved ONNX graph" : null)}
              onFileSelect={model => onChange({ ...draft, inference: newModelSelection(inference),
                onnx: { ...clearBindings(onnx), model,
                  trainingSource: converting ? { kind: onnx.trainingSource!.kind } : undefined } })}
            />
            {!training && host.localPython && DesktopBridge.isAvailable() && <LocalModule onImport={(model, signature) =>
              onChange({ ...draft, inference: newModelSelection(inference),
                onnx: { ...clearBindings(onnx), model, ...inferTensors("inference", signature) } })} />}
            {training && host.localPython && DesktopBridge.isAvailable() && <button type="button" className={textButton}
              onClick={() => onChange(changeModelSource(draft, "onnx", { kind: "loss", module: true }))}>
              Train a local Python model
            </button>}
          </div>
          {training && onnx.trainingSource ? onnx.model &&
            <TrainingImportFields file={onnx.model} value={onnx.trainingSource} onChange={prepare} /> : training ? (
            <div className={splitGrid}>
              <FileField label="Optimizer model" accept=".onnx" file={onnx.optimizer}
                onChange={optimizer => onChange({ ...draft, onnx: { ...onnx, optimizer } })} />
              <FileField label="Initial checkpoint" file={onnx.checkpoint}
                onChange={checkpoint => onChange({ ...draft, onnx: { ...onnx, checkpoint } })} />
              <FileField label="Evaluation model (optional)" accept=".onnx" file={onnx.evalModel} optional
                onChange={evalModel => onChange({ ...draft, onnx: { ...onnx, evalModel } })} />
            </div>
          ) : (
            <p className={hintStyle}>
              Browse <a className="underline" target="_blank" rel="noopener noreferrer" href="https://github.com/onnx/models">ONNX models</a>
              {" "}or <a className="underline" target="_blank" rel="noopener noreferrer" href="https://huggingface.co/docs/optimum-onnx/installation">export a model using Optimum</a>.
            </p>
          )}
        </>
      )}
    </section>
  );
}

type DeliveryMode = "single" | "template" | "studio";
export function DeliveryStep({ mode, onChange }: { mode: DeliveryMode; onChange: (mode: DeliveryMode) => void }) {
  return <fieldset className="space-y-2">
    <legend className={labelStyle}>How will you run this model?</legend>
    <div className={splitGrid}>
      {([{ api: "single", label: "Run now", help: "Run inference or training once." },
        { api: "template", label: "Request template", help: "Save a model for repeated inference via API." },
        { api: "studio", label: "Studio", help: "Chat, create and explore with this model anytime." }] as const).map(({ api, label, help }) =>
        <label key={label} className="flex cursor-pointer items-start gap-2 rounded-xl border border-slate-200 p-3 has-focus-visible:outline-2 has-focus-visible:outline-indigo-500 has-checked:border-indigo-400 has-checked:bg-indigo-50/60 dark:border-slate-700 dark:has-checked:border-indigo-500 dark:has-checked:bg-indigo-950">
          <input type="radio" name="delivery" checked={mode === api} className="mt-1 accent-indigo-600"
            onChange={() => onChange(api)} />
          <span><span className={labelStyle}>{label}</span><span className={`block ${hintStyle}`}>{help}</span></span>
        </label>)}
    </div>
  </fieldset>;
}
