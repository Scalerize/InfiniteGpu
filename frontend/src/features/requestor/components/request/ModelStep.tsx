import { Boxes, FileBox } from "lucide-react";
import { tabListStyle, tabStyle } from "../../../../shared/components/tabStyles";
import { DesktopBridge } from "../../../../shared/services/DesktopBridge";
import { formatBytes } from "../../../../shared/utils/formatBytes";
import { useId } from "react";
import { FileDropzone } from "../../../../shared/components/FileDropzone";
import { SelectDropdown } from "../../../../shared/components/SelectDropdown";
import type { Mode, RequestDraft } from "../../requestDraft";
import { Advanced, Field, FileField } from "./Fields";
import { hintStyle, labelStyle, splitGrid } from "./formStyles";

const sources = [
  { id: "language", label: "Hugging Face", Icon: Boxes },
  { id: "onnx", label: "ONNX file", Icon: FileBox },
] as const;

const examples = [
  ["Chat", "Qwen/Qwen2.5-0.5B-Instruct"],
  ["Qwen4", "Qwen/Qwen4-35B-A3B"],
  ["Video to text", "HuggingFaceTB/SmolVLM2-256M-Video-Instruct", "video-text-to-text"],
  ["Image to text", "HuggingFaceTB/SmolVLM-256M-Instruct"],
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
  const { mode, onnx, language, source, inference } = draft;
  const modeId = useId();
  const fileId = useId();
  const sourceId = useId();
  const training = mode === "training";
  const template = !training && onnx.fillBindingsViaApi;
  const graph = !training && DesktopBridge.isAvailable() && inference.pipeline === "onnx";
  const changeRepo = (model: string, pipeline = "") => onChange({ ...draft, language: { ...language, model, revision: "" },
    inference: { ...inference, signature: undefined, pipeline, values: {}, savedDefinition: undefined, graphFile: undefined, storedModel: undefined } });
  const setMode = (mode: Mode) => {
    if (mode === draft.mode) return;
    onChange({ ...draft, mode, onnx: { ...onnx, fillBindingsViaApi: false, inputs: [], targets: [], outputs: [] } });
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
                onChange={() => onChange({ ...draft, source: id })} className="sr-only" />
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
              hint={training ? "Choose a public model. We’ll check whether it supports LoRA training."
                : "Choose a public model. We’ll check which tasks and inputs it supports."} />
            {!training && <div className="flex flex-wrap gap-1.5" role="group" aria-label="Model examples">
              {examples.map(([label, model, pipeline]) => <button key={model} type="button" onClick={() => changeRepo(model, pipeline)}
                title={model} aria-pressed={language.model === model}
                className="rounded-full border border-slate-200 px-2.5 py-1 text-xs font-medium text-slate-600 hover:bg-slate-50 aria-pressed:border-indigo-400 aria-pressed:bg-indigo-50 aria-pressed:text-indigo-700 dark:border-slate-700 dark:text-slate-300 dark:hover:bg-slate-800 dark:aria-pressed:bg-indigo-950 dark:aria-pressed:text-indigo-200">
                {label}
              </button>)}
            </div>}
            <Advanced label="Model revision" expanded={graph || undefined}>
              <Field label="Commit hash" type="text" value={language.revision}
                placeholder="Latest public revision"
                hint="The selected revision is fixed when you preview the run."
                onChange={revision => onChange({ ...draft, language: { ...language, revision },
                  inference: { ...inference, signature: undefined, values: {} } })} />
              {!training && DesktopBridge.isAvailable() && <label className="flex items-center gap-2">
                <input type="checkbox" className="accent-indigo-600" checked={graph}
                  onChange={event => onChange({ ...draft, inference: { ...inference,
                    pipeline: event.target.checked ? "onnx" : "", graphFile: undefined, storedModel: undefined,
                    signature: undefined, savedDefinition: undefined, values: {} } })} />
                <span className={labelStyle}>Import an ONNX export</span>
              </label>}
              {graph && <Field type="text" label="ONNX path (optional)" value={inference.graphFile ?? ""}
                placeholder="onnx/model.onnx"
                hint="Choose a self-contained export. Next copies the graph to your account so you can set up its tensor inputs."
                onChange={graphFile => onChange({ ...draft, inference: { ...inference, graphFile, storedModel: undefined } })}/>}
              {!training && !graph && <Field type="text" label="Pipeline override (optional)" value={inference.pipeline}
                placeholder="Use the repository task" maxLength={80}
                hint="For models with multiple tasks, specify a compatible pipeline such as sentence-similarity."
                onChange={pipeline => onChange({ ...draft, inference: { ...inference, pipeline, signature: undefined, values: {} } })}/>}
            </Advanced>
          </>
        )
      ) : (
        <>
          <div className="space-y-2">
            <label htmlFor={fileId} className={labelStyle}>{training ? "Training model" : "ONNX model"}</label>
            <FileDropzone
              inputId={fileId}
              name="modelFile"
              accept=".onnx"
              emptyState={<>Drop your .onnx file here or <span className="text-indigo-600 dark:text-indigo-400">browse</span></>}
              helperText={training ? "Use a self-contained ONNX graph." :
                `Use a self-contained ONNX graph up to ${formatBytes(draft.limits.onnx.maxModelMiB * 1048576)}.`}
              selectedFileName={onnx.model?.name ?? (!training && inference.storedModel ? inference.graphFile ?? "Saved ONNX graph" : null)}
              onFileSelect={model => onChange({ ...draft, inference: { ...inference, storedModel: undefined, graphFile: undefined }, onnx: { ...onnx, model, inputs: [], targets: [], outputs: [] } })}
            />
          </div>
          {training ? (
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
