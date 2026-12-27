import { useId } from "react";
import { Cpu, Network } from "lucide-react";
import { SignatureFields } from "../../../access/components/SignatureFields";
import { SelectDropdown } from "../../../../shared/components/SelectDropdown";
import { selectOperation } from "../../modelSelection";
import { fieldDescription } from "../../../access/presentation";
import { acceptsImageOrPrompt, pipelineJsonExample } from "../../../access/inputExamples";
import type { ModelField } from "../../../access/contracts";
import { formatBytes } from "../../../../shared/utils/formatBytes";
import { generative, isTemplate, singlePcCapacity } from "../../modelRequest";
import { supportsGuidance } from "../../pipelinePartition";
import { GuidancePair } from "./GuidancePair";
import type { RequestDraft, FieldValue } from "../../requestDraft";
import { Advanced, Field, FileField } from "./Fields";
import { generationLimit, type TaskLimits } from "../../taskLimits";
import { LanguageStep } from "./LanguageStep";
import { hintStyle, inputStyle, labelStyle, splitGrid } from "./formStyles";

function inputHint(field: ModelField, limits: TaskLimits["pipelines"]) {
  if (field.kind !== "json") return;
  if (field.name === "labels") return `List 1 to ${limits.maxLabels} labels as JSON strings, up to ${limits.maxLabelCharacters} characters each.`;
  if (field.name === "word_boxes") return `List 1 to ${limits.maxWordBoxes} words in reading order. Pair each word (up to ${limits.maxWordBytes} UTF-8 bytes) with [left, top, right, bottom] using whole numbers from 0 to 1,000.`;
}

function ValueField({ field, value, template, onChange, limits }: {
  limits: TaskLimits["pipelines"];
  field: ModelField; value?: FieldValue; template: boolean; onChange: (entry: FieldValue) => void;
}) {
  const id = useId();
  const inline = field.kind === "json" || field.kind === "text";
  const label = field.name[0].toUpperCase() + field.name.slice(1).replaceAll("_", " ");
  const name = label + (field.optional ? " (optional)" : "");
  const hint = inputHint(field, limits);
  const change = (patch: Partial<FieldValue>) => onChange({ text: "", ...value, ...patch });
  return <div className="min-w-0 space-y-2 rounded-xl border border-slate-200 p-4 dark:border-slate-700">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <code className="text-sm font-semibold text-slate-800 [overflow-wrap:anywhere] dark:text-slate-100">{field.name}</code>
      <span className={hintStyle}>{fieldDescription(field)}{field.optional && " · Optional"}</span>
    </div>
    {template && (inline ? <label className={labelStyle}>
      <input type="checkbox" className="mr-2 accent-indigo-600" checked={!!value?.fixed}
        onChange={event => change({ fixed: event.target.checked })} />
      Fix this value in the template
    </label> : <p className={hintStyle}>Upload a file for each run.</p>)}
    {hint && <p id={id + "-hint"} className={hintStyle}>{hint}</p>}
    {(!template || value?.fixed) && (inline ? <>
      <label htmlFor={id} className="sr-only">{name}</label>
      <textarea id={id} rows={field.kind === "text" ? 4 : 3} spellCheck={false} value={value?.text ?? ""}
        aria-describedby={hint ? id + "-hint" : undefined}
        placeholder={field.kind === "json" ? JSON.stringify(pipelineJsonExample(field.name)) : "Enter " + name.toLowerCase()}
        className={inputStyle} onChange={e => change({ text: e.target.value })}/>
    </> : <FileField label={name} file={value?.file ?? null} optional
      accept={field.format?.split(",").map(value => "." + value).join(",")} onChange={file => change({ file })}/>)}
  </div>;
}

export function ModelFields({ draft, onChange }: { draft: RequestDraft; onChange: (value: RequestDraft) => void }) {
  const taskId = useId();
  const { inference, language } = draft;
  const signature = inference.signature!;
  const template = isTemplate(draft);
  const native = signature.source === "language";
  const capacity = singlePcCapacity(signature, template ? {} : inference.values);
  const Icon = signature.distributed ? Network : Cpu;
  const setSettings = (patch: Partial<RequestDraft["language"]>) =>
    onChange({ ...draft, language: { ...language, ...patch } });
  return <div className="space-y-5">
    {signature.operations && signature.operations.length > 1 && <div className="space-y-1.5">
      <label className={labelStyle} htmlFor={taskId}>What would you like to do?</label>
      <SelectDropdown id={taskId} value={signature.pipeline ?? ""}
        onValueChange={task => onChange(selectOperation(draft, task))}
        options={signature.operations.map(({ pipeline }) => ({
          value: pipeline, label: pipeline[0].toUpperCase() + pipeline.slice(1).replaceAll("-", " "),
        }))} />
    </div>}
    <div className="flex items-start gap-3 rounded-xl bg-slate-50 p-4 dark:bg-slate-800/60">
      <Icon aria-hidden size={18} className="mt-0.5 shrink-0 text-indigo-600 dark:text-indigo-300" />
      <div className="min-w-0 space-y-1 [overflow-wrap:anywhere]">
        <h3 className={labelStyle}>{signature.pipeline} · {signature.distributed ? "Distributed" : "Single PC per item"}</h3>
        <p className={hintStyle}>{signature.model} · <code title={signature.revision}>{signature.revision?.slice(0, 10)}</code>
          {!!signature.modelBytes && " · " + formatBytes(signature.modelBytes) + " of model files"}{signature.license && " · " + signature.license}</p>
        {capacity && (capacity.ramGiB > 4 || capacity.diskGiB > 32) &&
          <p className={hintStyle}>
            One PC needs to share at least <strong>{capacity.ramGiB} GiB of RAM</strong> and <strong>{capacity.diskGiB} GiB of disk</strong>.
            {" "}Actual sharing limits depend on installed and available memory.
          </p>}
      </div>
    </div>
    {native && !template ? <LanguageStep limits={draft.limits.language} mode="inference" value={language} onChange={setSettings} /> : <>
      {template && <p className={hintStyle}>The caller supplies each input unless you explicitly set a fixed value.</p>}
      {acceptsImageOrPrompt(signature) && <p className={hintStyle}>Each run needs a prompt, an image or both.</p>}
      {signature.inputs.map(field => <ValueField limits={draft.limits.pipelines} key={field.name} field={field} template={template}
        value={inference.values[field.name]} onChange={value => onChange({ ...draft, inference: { ...inference,
          values: { ...inference.values, [field.name]: value } } })} />)}
      {generative(signature) && <div className={splitGrid}>
        <Field label="New tokens" min={1} max={generationLimit(draft.limits, native)} value={language.maxNewTokens} onChange={maxNewTokens => setSettings({ maxNewTokens })}/>
        {native && <>
          <Field label="Devices" min={0} max={draft.limits.language.maxWorkers} placeholder="Automatic" value={language.workerCount} onChange={workerCount => setSettings({ workerCount })}/>
          <Field label="Context tokens" min={0} max={draft.limits.language.maxContext} placeholder="Automatic" value={language.contextTokens} onChange={contextTokens => setSettings({ contextTokens })}/>
        </>}
      </div>}
      {!native && signature.distributed && <Advanced label="Distribute this model">
        <Field label={signature.pipeline === "text-to-audio" ? "Parallel passages" : "Model partitions"}
          min={0} max={draft.limits.pipelines.maxStages} placeholder="Automatic" value={language.workerCount}
          hint={signature.pipeline === "text-to-audio" ? "Long passages can run on separate PCs. The audio is joined in order."
            : "Leave blank to choose automatically. Each PC can run part of the model."}
          onChange={workerCount => setSettings({ workerCount })} />
        {supportsGuidance(signature) && <GuidancePair value={inference.guidance}
          onChange={guidance => onChange({ ...draft, inference: { ...inference, guidance } })} />}
      </Advanced>}
    </>}
    <SignatureFields title="Outputs" fields={signature.outputs}/>
  </div>;
}
