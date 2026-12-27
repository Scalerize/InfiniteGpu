import { useId } from "react";
import { SelectDropdown } from "../../../../shared/components/SelectDropdown";
import type { AdapterDraft, LayoutDraft } from "../../adapterLayout";
import { Advanced, Field } from "./Fields";
import { hintStyle, inputStyle, labelStyle } from "./formStyles";

const scalingRules = [
  { value: "layers", label: "Read alpha from each layer" },
  { value: "global", label: "Specify alpha for layers without it" },
  { value: "baked", label: "Weights already include scaling" },
] as const;

export function AdapterFields({ adapter, onChange, pipeline }: {
  adapter: AdapterDraft; pipeline?: boolean; onChange: (adapter: AdapterDraft) => void;
}) {
  const id = useId();
  const { layout } = adapter;
  const change = (patch: Partial<LayoutDraft>) => {
    if (layout) onChange({ ...adapter, layout: { ...layout, ...patch } });
  };
  return <>
    <Field label="Base model" type="text" value={adapter.baseModel} placeholder="owner/model"
      hint={pipeline ? "Choose a pipeline or add a file such as /model.gguf. Next checks compatibility. Add @ and a commit hash to fix a revision."
        : "Include a component folder if needed. Add @ and its commit hash to use a specific revision."}
      onChange={baseModel => onChange({ ...adapter, baseModel })} />
    {layout && <div className="min-w-0 space-y-2">
      <label className={labelStyle} htmlFor={id + "-file"}>Adapter file</label>
      <SelectDropdown id={id + "-file"} value={layout.file} placeholder="Choose a LoRA file"
        options={layout.files.map(file => ({ value: file, label: file }))}
        onValueChange={file => change({ file, scaling: "", alpha: "", prefix: "", projections: "" })} />
      <label className={labelStyle} htmlFor={id + "-scale"}>Weight scaling</label>
      <SelectDropdown id={id + "-scale"} value={layout.scaling} placeholder="Use the author’s scaling rule"
        options={[...scalingRules]} onValueChange={scaling => change({ scaling: scaling as LayoutDraft["scaling"] })} />
      {layout.scaling === "global" && <Field label="Alpha" value={layout.alpha} step="any"
        onChange={alpha => change({ alpha })} />}
      <p className={hintStyle}>This file has no standard adapter settings. Only use values confirmed by its author.</p>
    </div>}
    <Advanced label="Adapter settings">
      <Field label="Adapter strength" value={adapter.scale} step="any"
        hint="1 uses the strength chosen by the author."
        onChange={scale => onChange({ ...adapter, scale })} />
      {layout && !pipeline && <>
        <Field label="Layer prefix to remove" type="text" value={layout.prefix} placeholder="Optional"
          maxLength={256} onChange={prefix => change({ prefix })} />
        <label className={labelStyle} htmlFor={id + "-map"}>Layer mapping (optional JSON)</label>
        <textarea id={id + "-map"} rows={3} className={inputStyle} value={layout.projections}
          maxLength={1 << 20} onChange={event => change({ projections: event.target.value })} />
        <p className={hintStyle}>Leave blank when the adapter and the base use the same layer names and shapes.</p>
      </>}
    </Advanced>
  </>;
}
