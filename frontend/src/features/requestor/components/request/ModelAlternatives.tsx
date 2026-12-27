import { host } from "../../../../shared/host";
import { useId } from "react";
import { SelectDropdown } from "../../../../shared/components/SelectDropdown";
import { DesktopBridge } from "../../../../shared/services/DesktopBridge";
import { chooseAdapter, chooseCapture, choosePipelineAdapter, chooseGeneration, chooseImport, chooseLibraryComponent, chooseProgram, chooseVariant, type ModelAlternatives } from "../../modelSelection";
import { generationTasks } from "../../generation";
import type { LibraryChoice } from "../../importGraph";
import { changeModelSource, type RequestDraft } from "../../requestDraft";
import { hintStyle, labelStyle } from "./formStyles";
import { ComponentChoices } from "./ComponentChoices";
import { Advanced } from "./Fields";

import type { CaptureDiagnostic } from "../../captureDiagnostic";
import { LibraryFeedback } from "./LibraryFeedback";

export interface ModelProblem {
  code: string;
  alternatives?: ModelAlternatives;
  choices?: LibraryChoice[];
  diagnostic?: CaptureDiagnostic;
}

interface ImportChoiceProps {
  draft: RequestDraft;
  onChange: (draft: RequestDraft) => void;
}

function FileChoices({ label, paths, repository, onSelect }: {
  label: string;
  paths: string[];
  repository?: string;
  onSelect: (path: string) => void;
}) {
  const id = useId();
  return <div className="space-y-1.5">
    <label className={labelStyle} htmlFor={id}>{label}</label>
    <SelectDropdown id={id} value="" placeholder="Choose a file or folder"
      options={paths.map(path => ({ value: path, label: repository ? path.slice(repository.length + 1) : path }))}
      onValueChange={onSelect} />
  </div>;
}

function AdapterChoices({ data, draft, canConvert, onChange }:
    ImportChoiceProps & { data: ModelAlternatives; canConvert: boolean }) {
  const options = <div className="space-y-3">
    {!!data.adapterFiles?.length && <div>
      <button type="button" className="font-medium underline underline-offset-2"
        onClick={() => onChange(choosePipelineAdapter(draft, data))}>
        Apply to a complete pipeline
      </button>
      <p className={hintStyle}>Choose a compatible public base. Each PC loads the adapter for its own layers.</p>
    </div>}
    {canConvert && <div>
      {(data.baseModels.length ? data.baseModels : [""]).map(name => <button key={name}
        type="button" className="block break-all text-left font-medium underline underline-offset-2"
        onClick={() => onChange(chooseAdapter(draft, data, name))}>
        {name ? `Combine with ${name}` : "Choose the base model"}
      </button>)}
      <p className={hintStyle}>Prepare the adapter and its base together on this PC.</p>
    </div>}
  </div>;
  if (!data.programFiles?.length) return options;
  return <Advanced label="Use a file as an adapter">
    <p className={hintStyle}>Only choose this if the author identifies a LoRA file. The next step checks it against your base model.</p>
    {options}
  </Advanced>;
}

export function ImportChoices({ problem, draft, onChange }: ImportChoiceProps & { problem: ModelProblem }) {
  const id = useId();
  const data = problem.alternatives;
  const graph = problem.code === "graph_available" && DesktopBridge.isAvailable();
  const graphChoices = graph && data && data.graphs.length > 1;
  const canConvert = host.localPython && DesktopBridge.isAvailable() && (draft.limits.onnx.maxExternalModelGiB ?? 0) > 0;
  const capture = data?.canCapture && canConvert;
  const definition = canConvert && problem.code === "program_required" && data?.programFiles?.length === 1
    ? data.programFiles[0] : undefined;
  const choices = problem.choices;
  if (problem.diagnostic) return <LibraryFeedback diagnostic={problem.diagnostic}
    parameters={draft.onnx.trainingSource?.parameters} />;
  if (choices) return <div className="mt-2 space-y-1.5">
    <label htmlFor={id} className={labelStyle}>Model task</label>
    <SelectDropdown id={id} value="" placeholder="Choose a task"
      options={choices.map((option, i) => ({ value: String(i), label: option.task.replaceAll("-", " ") +
        (choices.length === 1 || choices.some(other => other !== option && other.task === option.task) ? ` (${option.className})` : "") }))}
      onValueChange={i => onChange({ ...draft, inference: { ...draft.inference, library: choices[Number(i)] } })} />
  </div>;
  return <div className="mt-2 space-y-3">
    {canConvert && !!data?.libraryTasks?.length && <div>
      {data.libraryTasks.map(task => <button key={task} type="button"
        className="block text-left font-medium underline underline-offset-2"
        onClick={() => onChange(chooseGeneration(draft, data, task))}>
        {generationTasks[task]}
      </button>)}
      <p className={hintStyle}>This PC will check whether the installed library can prepare all parts together.</p>
    </div>}
    {!!data?.components?.length && <ComponentChoices data={data} draft={draft} onChange={onChange} />}
    {definition && data && <div>
      <button type="button" className="font-medium underline underline-offset-2"
        onClick={() => onChange(chooseProgram(draft, data, definition))}>
        Connect a local model definition
      </button>
      <p className={hintStyle}>Review your code on this PC and connect it to <span className="break-all">{definition}</span>.
        {" "}The Python files stay on this PC.</p>
    </div>}
    {data?.canCombine && <AdapterChoices data={data} draft={draft} canConvert={canConvert} onChange={onChange} />}
    {data && capture && <div>
      <button type="button" className="font-medium underline underline-offset-2"
        onClick={() => onChange(chooseCapture(draft, data))}>
        Convert on this PC
      </button>
      <p className={hintStyle}>{data.canTokenize && !draft.onnx.fillBindingsViaApi
        ? "Enter text or supply your own tensor inputs."
        : data.canProcessMedia && !draft.onnx.fillBindingsViaApi ? "Choose an image or WAV file, or supply tensors directly."
        : "Use the installed model library to prepare tensor inputs. Only the configuration and weight headers are needed now."}</p>
    </div>}
    {canConvert && !!data?.libraryComponents?.length && <div className="space-y-1.5">
      <label className={labelStyle} htmlFor={id + "-module"}>Convert one component</label>
      <SelectDropdown id={id + "-module"} value="" placeholder="Choose a model component"
        options={data.libraryComponents.map(c => ({ value: c.name, label: c.name + " · " + c.className }))}
        onValueChange={name => onChange(chooseLibraryComponent(draft, data, name))} />
      <p className={hintStyle}>Run this component with tensor inputs. The other parts of the pipeline stay on Hugging Face.</p>
    </div>}
    {graph && !graphChoices && <button type="button" className="font-medium underline underline-offset-2"
      onClick={() => onChange(chooseImport(draft, data, data?.graphs[0]))}>
      Use ONNX inputs
    </button>}
    {data && graphChoices && <FileChoices label="ONNX export" paths={data.graphs}
      onSelect={path => onChange(chooseImport(draft, data, path))} />}
    {!!data?.variants.length && <FileChoices label="Available checkpoints" paths={data.variants} repository={data.repository}
      onSelect={path => onChange(chooseVariant(draft, data, path))} />}
    {!!data?.baseModels.length && <p className={hintStyle}>Base models listed by the author
      {data.baseModels.map(base => <a key={base} target="_blank" rel="noopener noreferrer"
        className="ml-2 inline-block break-all underline" href={`https://huggingface.co/${base}`}>{base}</a>)}</p>}
    {canConvert && !definition && !!data?.programFiles?.length && <Advanced label="Use my own Python architecture">
      <label className={labelStyle} htmlFor={id + "-checkpoint"}>Weights to connect</label>
      <SelectDropdown id={id + "-checkpoint"} value="" placeholder="Choose a file or index"
        options={data.programFiles.map(file => ({ value: file, label: file }))}
        onValueChange={file => onChange(chooseProgram(draft, data, file))} />
      <p className={hintStyle}>Use a local model definition that matches the saved weights. You’ll review it on this PC.</p>
    </Advanced>}
    {!graph && <button type="button" className="font-medium underline underline-offset-2"
      onClick={() => onChange(changeModelSource(draft, "onnx"))}>
      Use a local ONNX export
    </button>}
  </div>;
}
