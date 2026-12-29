import { Check, ChevronDown, Plus } from "lucide-react";
import type { TemplateDefinition } from "../access/contracts";
import { modelExamples } from "../requestor/modelSelection";
import { OverlayMenu, OverlayMenuItem } from "../../shared/components/OverlayMenu";
import { modality, modelName } from "./api";

type Props = {
  studio: string;
  displayed: TemplateDefinition;
  configured: TemplateDefinition;
  onChange: (selection: { model?: string; pipeline?: string }) => void;
};

export function StudioModelMenu({ studio, displayed, configured, onChange }: Props) {
  const label = modelName(displayed);
  const ModelIcon = modality(displayed.pipeline);
  return (
    <OverlayMenu trigger={
      <button type="button" aria-label={`Change model for ${studio} (${label})`}
        className="flex min-w-0 max-w-full items-center gap-2 rounded-lg px-2 py-1 text-left hover:bg-slate-50 focus-visible:outline-2 focus-visible:outline-indigo-500 data-[state=open]:bg-indigo-50 dark:hover:bg-slate-900 dark:data-[state=open]:bg-indigo-950">
        <span className="flex min-w-0 flex-col items-start sm:flex-row sm:items-center sm:gap-3">
          <span className="max-w-full truncate text-base font-semibold tracking-tight sm:max-w-[45%]" title={studio}>{studio}</span>
          <span className="flex min-w-0 max-w-full items-center gap-2 text-xs text-slate-600 sm:border-l sm:border-slate-200 sm:pl-3 sm:text-sm dark:text-slate-300 dark:sm:border-slate-700">
            <ModelIcon size={16} aria-hidden className="shrink-0 text-indigo-600 max-sm:hidden dark:text-indigo-400" />
            <span className="truncate" title={label}>{label}</span>
          </span>
        </span>
        <ChevronDown size={16} aria-hidden className="shrink-0 text-slate-500 dark:text-slate-400" />
      </button>
    }>
      <div className="mb-1 flex min-w-0 items-center gap-2.5 rounded-lg bg-indigo-50 px-2.5 py-2 text-indigo-800 dark:bg-indigo-950 dark:text-indigo-200">
        <Check size={16} aria-hidden className="shrink-0" />
        <div className="min-w-0">
          <div className="text-xs">Current studio model</div>
          <div className="truncate text-sm font-medium" title={modelName(configured)}>{modelName(configured)}</div>
        </div>
      </div>
      {modelExamples.filter(([, model]) => model !== configured.model).map(([name, model, pipeline]) => {
        const Icon = modality(pipeline ?? name.toLowerCase());
        return (
          <OverlayMenuItem key={model} textValue={name} onSelect={() => onChange({ model, pipeline })}>
            <Icon size={16} aria-hidden className="shrink-0 text-indigo-600 dark:text-indigo-400" />
            <span className="min-w-0">
              <span className="block font-medium">{name}</span>
              <span className="block truncate text-xs text-slate-500 dark:text-slate-400" title={model}>{model}</span>
            </span>
          </OverlayMenuItem>
        );
      })}
      <div role="separator" className="my-1 border-t border-slate-200 dark:border-slate-700" />
      <OverlayMenuItem onSelect={() => onChange({})}>
        <Plus size={16} aria-hidden className="shrink-0 text-indigo-600 dark:text-indigo-400" /> Choose another model
      </OverlayMenuItem>
    </OverlayMenu>
  );
}
