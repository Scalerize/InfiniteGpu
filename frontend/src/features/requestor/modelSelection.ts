import { clearBindings, newModelSelection, type RequestDraft, type FieldValue } from "./requestDraft.ts";
import { newTextDraft } from "./textProcessor.ts";
import { newLayout, pipelineBasis } from "./adapterLayout.ts";
import { programFile, validHubSelector } from "./hubSelector.ts";
import { generationTasks, newGeneration, type GenerationTask } from "./generation.ts";

export interface ComponentRequirement {
  role: string;
  library: string;
  candidates: string[];
  optional?: boolean;
  allowCompatibleSource?: boolean;
}

export interface ModelAlternatives {
  repository: string;
  revision: string;
  graphs: string[];
  variants: string[];
  baseModels: string[];
  canCapture: boolean;
  canTokenize?: boolean;
  canProcessMedia?: boolean;
  canCombine?: boolean;
  adapterFiles?: string[];
  programFiles?: string[];
  libraryTasks?: GenerationTask[];
  libraryComponents?: Array<{ name: string; library: "diffusers" | "transformers"; className: string }>;
  components?: ComponentRequirement[];
  componentPins?: Record<string, string>;
}

const safePath = (value: string) => value.length <= 640 && value.split("/")
  .every(part => !!part && part !== "." && part !== ".." && /^[\w.-]+$/.test(part));

const validList = (value: unknown): value is string[] => Array.isArray(value) && value.length <= 32 &&
  value.every(entry => typeof entry === "string" && safePath(entry));

/** Recovery options never change the selected revision or repository implicitly. */
export function readAlternatives(value: unknown, model: string, revision: string): ModelAlternatives | undefined {
  if (!value || typeof value !== "object") return;
  const { repository, revision: pin, graphs, variants, baseModels, canCapture } = value as Partial<ModelAlternatives>;
  if (!repository || model.trim().split("/").slice(0, 2).join("/") !== repository ||
    !pin || !/^[a-f0-9]{40}$/i.test(pin) || (revision.trim() && revision.trim().toLowerCase() !== pin.toLowerCase()) ||
    !validList(graphs) || !graphs.every(path => /\.onnx$/i.test(path)) ||
    !validList(variants) || !variants.every(path => path.startsWith(repository + "/")) ||
    !validList(baseModels) || !baseModels.every(path => path.split("/").length === 2) ||
    typeof canCapture !== "boolean") return;
  const { components, componentPins, canTokenize, canProcessMedia, canCombine, adapterFiles, programFiles, libraryComponents, libraryTasks } = value as ModelAlternatives;
  if ([canTokenize, canProcessMedia].some(enabled => enabled != null &&
      (typeof enabled !== "boolean" || enabled && !canCapture))) return;
  if (libraryTasks != null && (!validList(libraryTasks) || new Set(libraryTasks).size !== libraryTasks.length ||
    !libraryTasks.every(task => Object.hasOwn(generationTasks, task)))) return;
  if (programFiles != null && (!validList(programFiles) || !programFiles.length ||
    !programFiles.every(programFile))) return;
  const identifier = (name: string) => typeof name === "string" && /^[A-Za-z]\w{0,95}$/.test(name);
  if (libraryComponents != null && (!Array.isArray(libraryComponents) || libraryComponents.length > 32 ||
    !libraryComponents.every(c => c && identifier(c.name) && identifier(c.className) &&
      (c.library === "transformers" || c.library === "diffusers")) ||
    new Set(libraryComponents.map(c => c.name)).size !== libraryComponents.length)) return;
  if (adapterFiles != null && (canCombine !== true || !validList(adapterFiles) || !adapterFiles.length ||
    !adapterFiles.every(file => file.length <= 384 && file.endsWith(".safetensors")))) return;
  if (components != null && (!Array.isArray(components) || components.length > 32 ||
    !components.every(item => item && typeof item.role === "string" && item.role.length <= 96 &&
      typeof item.library === "string" && item.library.length <= 96 && validList(item.candidates) &&
      (item.allowCompatibleSource == null || typeof item.allowCompatibleSource === "boolean") &&
      (item.optional == null || typeof item.optional === "boolean") &&
      item.candidates.every(x => x.split("/").length >= 2 && x.length <= 384)) ||
    components.filter(item => item.allowCompatibleSource).length > 1 ||
    new Set(components.map(c => c.role)).size !== components.length)) return;
  if (componentPins != null && (typeof componentPins !== "object" || Array.isArray(componentPins) ||
      Object.entries(componentPins).some(([candidate, target]) => !components?.some(c => c.candidates.includes(candidate)) ||
        typeof target !== "string" || target.slice(0, -41) !== candidate.split("/").slice(0, 2).join("/") ||
        !/@[a-f0-9]{40}$/i.test(target)))) return;
  return { repository, revision: pin, graphs, variants, baseModels, canCapture,
    ...(canTokenize === true && { canTokenize }), ...(canProcessMedia === true && { canProcessMedia }),
    ...(canCombine === true && { canCombine: true }), ...(adapterFiles && { adapterFiles }),
    ...(libraryComponents && { libraryComponents }),
    ...(libraryTasks && { libraryTasks }),
    ...(programFiles && { programFiles }),
    ...(components && { components }), ...(componentPins && { componentPins }) };
}

// The last request can name an unresolved source. Only the catalog may pin its revision.
export function initialComponent(item: ComponentRequirement, resolved?: Record<string, string>, requested?: Record<string, string>) {
  const confirmed = item.candidates.find(candidate => resolved?.[candidate]);
  if (confirmed) return confirmed;
  const previous = requested ? item.candidates.filter(candidate => Object.hasOwn(requested, candidate)) : [];
  if (previous.length === 1) return previous[0];
  return item.candidates.length === 1 && !item.optional ? item.candidates[0] : "";
}

export function validComponentChoice(item: ComponentRequirement, value?: string) {
  if (!value) return !!item.optional;
  return item.candidates.includes(value) || (item.allowCompatibleSource === true && value.length <= 384 &&
    validHubSelector(value) && !/\.(?:safetensors|ckpt|gguf)$/i.test(value));
}

export function chooseComponents(draft: RequestDraft, options: ModelAlternatives, choices: Record<string, string>): RequestDraft {
  const checked = readAlternatives(options, draft.language.model, draft.language.revision);
  if (!checked?.components?.length) return draft;
  const componentPins: Record<string, string> = {};
  let adapter = draft.inference.adapter;
  for (const requirement of checked.components) {
    const candidate = choices[requirement.role]?.trim();
    if (!candidate && requirement.optional) continue;
    if (!validComponentChoice(requirement, candidate)) return draft;
    componentPins[candidate] = checked.componentPins?.[candidate] ?? "";
    if (requirement.role === "adapter_basis") {
      const basis = adapter && pipelineBasis(adapter.baseModel);
      const pin = componentPins[candidate];
      if (!basis || !adapter || !pin || candidate !== basis.basis.split("@")[0]) return draft;
      const [path, revision] = adapter.baseModel.trim().split("@");
      if (revision && revision.toLowerCase() !== pin.slice(-40).toLowerCase()) return draft;
      adapter = { ...adapter, baseModel: path + pin.slice(-41).toLowerCase() };
    }
  }
  return {
    ...draft, language: { ...draft.language, revision: checked.revision },
    inference: { ...draft.inference, componentPins, adapter, signature: undefined, savedDefinition: undefined, values: {} },
  };
}

export function selectOperation(draft: RequestDraft, pipeline: string): RequestDraft {
  const { inference, language } = draft;
  const previous = inference.signature;
  const operation = previous?.operations?.find(choice => choice.pipeline === pipeline);
  if (!previous || !operation || previous.pipeline === pipeline) return draft;
  const values: Record<string, FieldValue> = Object.create(null);
  for (const field of operation.inputs) {
    const source = previous.inputs.find(input => input.name === field.name &&
      input.kind === field.kind && input.format === field.format && input.dataType === field.dataType &&
      JSON.stringify(input.shape) === JSON.stringify(field.shape));
    if (source && Object.hasOwn(inference.values, field.name)) values[field.name] = inference.values[field.name];
  }
  const editingPrompt = !draft.onnx.fillBindingsViaApi && previous.source === "language";
  if (editingPrompt && operation.inputs.some(field => field.name === "prompt" && field.kind === "text"))
    values.prompt = { text: language.prompt };
  const signature = { ...previous, ...operation, supportsGuidancePair: operation.supportsGuidancePair,
    supportsTools: operation.supportsTools };
  return {
    ...draft,
    language: { ...language, revision: previous.revision ?? language.revision, workerCount: "0",
      prompt: operation.source === "language" ? values.prompt?.text ?? "" : language.prompt },
    inference: { ...inference, pipeline, signature, values, savedDefinition: undefined, guidance: undefined,
      allowTools: operation.supportsTools ? inference.allowTools : undefined,
      toolPolicy: operation.supportsTools ? inference.toolPolicy : undefined },
  };
}

export function chooseImport(draft: RequestDraft, options?: ModelAlternatives, graph?: string): RequestDraft {
  if (options && !readAlternatives(options, draft.language.model, draft.language.revision)) return draft;
  if (graph && !options?.graphs.includes(graph)) return draft;
  return {
    ...draft, source: "language",
    language: { ...draft.language, model: options?.repository ?? draft.language.model,
      revision: options?.revision ?? draft.language.revision },
    onnx: clearBindings(draft.onnx),
    inference: { ...newModelSelection(draft.inference, "onnx"), graphFile: graph },
  };
}

export function chooseAdapter(draft: RequestDraft, options: ModelAlternatives, baseModel: string): RequestDraft {
  if (!options.canCombine || !readAlternatives(options, draft.language.model, draft.language.revision) ||
      (options.baseModels.length ? !options.baseModels.includes(baseModel) : !!baseModel)) return draft;
  const selected = chooseImport(draft, options);
  return {
    ...selected,
    language: { ...selected.language, model: draft.language.model.trim() },
    inference: { ...selected.inference, capture: true, adapter: { baseModel, scale: "1",
      ...(options.adapterFiles && { layout: newLayout(options.adapterFiles) }) } },
  };
}

export function choosePipelineAdapter(draft: RequestDraft, options: ModelAlternatives): RequestDraft {
  const checked = readAlternatives(options, draft.language.model, draft.language.revision);
  if (!checked?.adapterFiles || draft.mode !== "inference") return draft;
  const selected = chooseAdapter(draft, checked, checked.baseModels[0] ?? "");
  if (selected === draft || !selected.inference.adapter) return draft;
  return { ...selected, inference: { ...selected.inference, pipeline: "", capture: false,
    adapter: { ...selected.inference.adapter, baseModel: checked.baseModels.length === 1 ? checked.baseModels[0] : "" } } };
}

export function chooseCapture(draft: RequestDraft, options: ModelAlternatives): RequestDraft {
  if (!options.canCapture || !readAlternatives(options, draft.language.model, draft.language.revision)) return draft;
  const selected = chooseImport(draft, options);
  return {
    ...selected,
    language: { ...selected.language, model: draft.language.model.trim() },
    inference: { ...selected.inference, capture: true,
      ...(options.canTokenize && !draft.onnx.fillBindingsViaApi && { processor: newTextDraft() }),
      ...(options.canProcessMedia && !draft.onnx.fillBindingsViaApi && { media: { file: null } }) },
  };
}

export function chooseGeneration(draft: RequestDraft, options: ModelAlternatives, task: GenerationTask): RequestDraft {
  const checked = readAlternatives(options, draft.language.model, draft.language.revision);
  if (!checked?.libraryTasks?.includes(task) || draft.mode !== "inference") return draft;
  const next = chooseImport(draft, checked);
  return {
    ...next,
    language: { ...next.language, model: draft.language.model.trim() },
    inference: { ...next.inference, capture: true, generation: newGeneration(task) },
  };
}

export function editCapture(draft: RequestDraft): RequestDraft {
  const { processor, media, generation, library } = draft.inference;
  if (!generation && !processor && !media) return draft;
  const next = chooseImport(draft);
  return {
    ...next,
    inference: { ...next.inference, capture: true, generation, library, call: draft.inference.call, media: media && { file: media.file },
      processor: processor && { ...processor, report: undefined } },
  };
}

export function chooseLibraryComponent(draft: RequestDraft, options: ModelAlternatives, name: string): RequestDraft {
  const checked = readAlternatives(options, draft.language.model, draft.language.revision);
  if (!checked?.libraryComponents?.some(c => c.name === name)) return draft;
  const next = chooseImport(draft, checked);
  return {
    ...next,
    language: { ...next.language, model: draft.language.model.trim() + "/" + name },
    inference: { ...next.inference, capture: true },
  };
}

export function chooseProgram(draft: RequestDraft, options: ModelAlternatives, file: string): RequestDraft {
  const checked = readAlternatives(options, draft.language.model, draft.language.revision);
  if (!checked?.programFiles?.includes(file)) return draft;
  const next = chooseImport(draft, checked);
  const path = draft.language.model.trim();
  const model = path.startsWith(checked.repository + "/") && path.endsWith("/" + file)
    ? path.slice(0, -file.length - 1) : path;
  return {
    ...next,
    language: { ...next.language, model },
    inference: { ...next.inference, capture: true, programFile: file },
  };
}

export function chooseVariant(draft: RequestDraft, options: ModelAlternatives, variant: string): RequestDraft {
  if (!readAlternatives(options, draft.language.model, draft.language.revision)?.variants.includes(variant)) return draft;
  return {
    ...draft,
    language: { ...draft.language, model: variant, revision: options.revision },
    onnx: clearBindings(draft.onnx), inference: newModelSelection(draft.inference),
  };
}
export const modelExamples = [
  ["Chat", "Qwen/Qwen2.5-0.5B-Instruct"],
  ["Qwen4", "Qwen/Qwen4-35B-A3B"],
  ["Video to text", "HuggingFaceTB/SmolVLM2-256M-Video-Instruct", "video-text-to-text"],
  ["Image to text", "HuggingFaceTB/SmolVLM-256M-Instruct"],
  ["Text to video", "Wan-AI/Wan2.2-TI2V-5B"],
  ["Text to audio", "kakao-enterprise/vits-ljs"],
  ["Speech to text", "openai/whisper-tiny"],
  ["Similarity", "sentence-transformers/all-MiniLM-L6-v2", "sentence-similarity"],
] as const;

export function selectRepository(draft: RequestDraft, model: string, pipeline = ""): RequestDraft {
  return {
    ...draft,
    onnx: clearBindings(draft.onnx),
    language: { ...draft.language, model, revision: "" },
    inference: newModelSelection(draft.inference, pipeline),
  };
}
