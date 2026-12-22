import { Message } from "../../../../shared/components/Message";
import { useId, useState } from "react";
import type { LanguageDraft, Mode } from "../../requestDraft";
import { formatBytes } from "../../../../shared/utils/formatBytes";
import type { TaskLimits } from "../../taskLimits";
import { Advanced, Field } from "./Fields";
import { hintStyle, inputStyle, labelStyle, splitGrid, textButton } from "./formStyles";

interface LanguageStepProps {
  limits: TaskLimits["language"];
  mode: Mode;
  value: LanguageDraft;
  onChange: (value: LanguageDraft) => void;
}

export function LanguageStep({ limits, mode, value, onChange }: LanguageStepProps) {
  const id = useId();
  const training = mode === "training";
  const promptByteLimit = limits.maxPromptBytes;
  const datasetLimit = limits.maxDatasetMiB * 1048576;
  const promptSize = formatBytes(promptByteLimit);
  const datasetSize = formatBytes(datasetLimit);
  const [fileError, setFileError] = useState("");
  const bytes = new TextEncoder().encode(value.prompt).byteLength;
  const update = (patch: Partial<LanguageDraft>) => onChange({ ...value, ...patch });
  const importFile = async (file: File) => {
    setFileError("");
    if (!file.size || file.size > (training ? datasetLimit : promptByteLimit)) {
      setFileError(`Choose a non-empty UTF-8 file up to ${training ? datasetSize : promptSize}.`);
      return;
    }
    const jsonLines = /\.jsonl$/i.test(file.name);
    if (file.size > promptByteLimit) {
      update({ file, jsonLines, prompt: "" });
      return;
    }
    try {
      const prompt = new TextDecoder("utf-8", { fatal: true }).decode(await file.arrayBuffer());
      update({ file: undefined, jsonLines, prompt });
    } catch { setFileError("Save the file as UTF-8 and try again."); }
  };
  return (
    <section className="space-y-5">
      <div className="space-y-1.5">
        <div className="flex items-center justify-between gap-2">
          {training && value.file ? <span className={labelStyle}>Training text</span>
            : <label htmlFor={id} className={labelStyle}>{training ? "Training text" : "Prompt"}</label>}
          <label className={`relative cursor-pointer rounded focus-within:ring-2 focus-within:ring-indigo-500 ${textButton}`}>
            Import text
            <input type="file" accept=".txt,.jsonl" aria-label="Import text" className="absolute inset-0 w-full cursor-pointer opacity-0"
              onChange={event => {
                const file = event.target.files?.[0];
                if (file) void importFile(file);
                event.target.value = "";
              }} />
          </label>
        </div>
        {fileError && <Message variant="danger" compact>{fileError}</Message>}
        {training && value.file ? (
          <div className="space-y-2 rounded-lg border border-slate-200 p-3 dark:border-slate-700">
            <span className={`${labelStyle} [overflow-wrap:anywhere]`}>{value.file.name}</span>
            <p className={hintStyle}>Each non-empty line is a separate sequence. Use UTF-8 and up to 128 KiB per line.</p>
            <button type="button" className={textButton} onClick={() => update({ file: undefined, jsonLines: false })}>
              Remove file
            </button>
          </div>
        ) : <>
        <textarea id={id} rows={training ? 7 : 4} className={inputStyle}
          value={value.prompt} spellCheck={false} aria-describedby={id + "-hint"}
          placeholder={value.jsonLines ? '"Once upon a"\n"The capital of France is"' : training ? "Paste the text to learn from" : "Once upon a"}
          aria-invalid={bytes > promptByteLimit} onChange={event => { setFileError(""); update({ prompt: event.target.value }); }} />
        <div className="flex items-start justify-between gap-3">
          <p id={id + "-hint"} className={hintStyle}>
            {training ? `Paste up to ${promptSize} or import a TXT or JSONL file up to ${datasetSize}.` : value.jsonLines
              ? `Use up to ${limits.maxInferenceSequences} prompts. Responses follow the original order.`
              : "Choose one new token for a next-token prediction. Import JSONL for multiple prompts."}
          </p>
          <span className={`whitespace-nowrap ${hintStyle}`}>{formatBytes(bytes)} / {promptSize}</span>
        </div>
        {bytes > promptByteLimit && <Message variant="danger" compact>
          Shorten the text to {promptSize}{training ? " or import a TXT or JSONL file" : ""}.
        </Message>}
        </>}
      </div>
      <div className={splitGrid}>
        {training ?
          <Field label="Epochs" min={1} max={limits.maxTrainingSteps} value={value.epochs} onChange={epochs => update({ epochs })} /> :
          <Field label="New tokens" min={1} max={limits.maxNewTokens} value={value.maxNewTokens} onChange={maxNewTokens => update({ maxNewTokens })} />}
        <Field label="Devices" min={0} max={limits.maxWorkers} placeholder="Automatic"
          value={value.workerCount} onChange={workerCount => update({ workerCount })}
          hint="Leave blank to choose based on memory and transfer speed." />
      </div>
      {training && <Field label="Maximum training steps" min={Number(value.epochs) || 1} max={limits.maxTrainingSteps}
        value={value.maxTrainingSteps} onChange={maxTrainingSteps => update({ maxTrainingSteps })}
        hint="Set a limit for the whole run. You pay only for completed steps. Long examples may take several steps." />}
      <Advanced>
        <div className="space-y-1">
          <label className={labelStyle}>
            <input type="checkbox" className="mr-2 accent-indigo-600" checked={value.jsonLines}
              onChange={event => update({ jsonLines: event.target.checked })} />
            Read JSON Lines
          </label>
          <p className={hintStyle}>Each non-empty line is a JSON string or an object with a text field.</p>
        </div>
        <div className={splitGrid}>
          <Field label="Context tokens" min={0} max={limits.maxContext} placeholder="Automatic"
            value={value.contextTokens} onChange={contextTokens => update({ contextTokens })} />
          {training && <>
            <Field label="Sequences per step" min={1} max={limits.maxSequencesPerStep}
              hint="Try 4 to process more sequences before each update."
              value={value.sequencesPerStep} onChange={sequencesPerStep => update({ sequencesPerStep })} />
            <Field label="Learning rate" min={0} max={1} step="any"
              value={value.learningRate} onChange={learningRate => update({ learningRate })} />
            <Field label="LoRA rank" min={1} max={limits.maxAdapterRank} disabled={!!value.adapter}
              value={value.adapterRank} onChange={adapterRank => update({ adapterRank })} />
          </>}
        </div>
      </Advanced>
    </section>
  );
}
