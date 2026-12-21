import { useId } from "react";
import { FileDropzone } from "../../../../shared/components/FileDropzone";
import { SelectDropdown } from "../../../../shared/components/SelectDropdown";
import type { Mode, RequestDraft } from "../../requestDraft";
import { Advanced, Field, FileField } from "./Fields";
import { hintStyle, labelStyle, splitGrid } from "./formStyles";

interface ModelStepProps {
  draft: RequestDraft;
  onChange: (draft: RequestDraft) => void;
}

export function ModelStep({ draft, onChange }: ModelStepProps) {
  const { mode, onnx, language, source } = draft;
  const modeId = useId();
  const fileId = useId();
  const sourceId = useId();
  const training = mode === "training";
  const setMode = (mode: Mode) => {
    if (mode === draft.mode) return;
    onChange({ ...draft, mode, onnx: { ...onnx, inputs: [], targets: [], outputs: [] } });
  };
  return (
    <section className="space-y-5">
      <div className={splitGrid}>
        <Field type="text" label="Name" value={draft.name} maxLength={256}
          placeholder={source === "onnx" ? "Image classifier" : "Next token test"}
          onChange={name => onChange({ ...draft, name })} />
        <div className="space-y-1.5">
          <label htmlFor={modeId} className={labelStyle}>Execution mode</label>
          <SelectDropdown<Mode>
            id={modeId}
            value={mode}
            onValueChange={setMode}
            options={[{ value: "inference", label: "Inference" }, { value: "training", label: "Training" }]}
          />
        </div>
      </div>

      {!language.adapter && (
        <fieldset className="flex flex-wrap gap-1 rounded-lg bg-slate-100 p-1 dark:bg-slate-800">
          <legend className="sr-only">Model source</legend>
          {(["onnx", "language"] as const).map(option => (
            <label key={option} className="grow cursor-pointer rounded-md px-2 py-1.5 text-center text-sm font-medium text-slate-600 has-checked:bg-white has-checked:text-indigo-700 has-checked:shadow-sm has-focus-visible:outline-2 has-focus-visible:outline-indigo-500 dark:text-slate-300 dark:has-checked:bg-slate-700 dark:has-checked:text-indigo-200">
              <input type="radio" name={sourceId} value={option} checked={source === option}
                onChange={() => onChange({ ...draft, source: option })} className="sr-only" />
              {option === "onnx" ? "ONNX file" : "Hugging Face"}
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
              onChange={model => onChange({ ...draft, language: { ...language, model } })}
              hint="Use a public dense Llama or Qwen2 model with standard RoPE, SafeTensors and tokenizer.json." />
            <Advanced label="Model revision">
              <Field label="Commit hash" type="text" value={language.revision}
                placeholder="Latest public revision"
                hint="The selected revision is fixed when you preview the run."
                onChange={revision => onChange({ ...draft, language: { ...language, revision } })} />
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
              helperText="Use a self-contained ONNX graph. Standard devices accept up to 1.5 GiB per model."
              selectedFileName={onnx.model?.name ?? null}
              onFileSelect={model => onChange({ ...draft, onnx: { ...onnx, model, inputs: [], targets: [], outputs: [] } })}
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
