import { useId } from "react";
import type { GenerationDraft } from "../../generation";
import { Advanced, Field, FileField } from "./Fields";
import { hintStyle, inputStyle, labelStyle, splitGrid } from "./formStyles";

interface Props {
  settings: GenerationDraft;
  template: boolean;
  onChange: (value: GenerationDraft) => void;
}

export function GenerationFields({ settings, template, onChange }: Props) {
  const update = (patch: Partial<GenerationDraft>) => onChange({ ...settings, ...patch });
  const id = useId();
  return <div className="space-y-4">
    <div className="space-y-1.5">
      <label htmlFor={id} className={labelStyle}>{template ? "Example prompt" : "Prompt"}</label>
      <textarea id={id} className={inputStyle} value={settings.prompt} rows={3} maxLength={4096}
        placeholder="Sunlight moves across a quiet mountain lake"
        onChange={event => update({ prompt: event.target.value })} />
      {template && <p className={hintStyle}>Use an example to check the model. Your application will supply the token IDs and noise for each run.</p>}
    </div>
    {!template && settings.task === "image-to-video" && <div className="space-y-1.5">
      <FileField label="Starting image" accept=".png,.jpeg,.jpg,.webp" file={settings.image} onChange={image => update({ image })} />
      <p className={hintStyle}>The image will be cropped from the center to fit the video.</p>
    </div>}
    <Advanced label="Generation settings">
      <div className={splitGrid}>
        <Field label="Width in pixels" value={settings.width} onChange={width => update({ width })} min={16} max={2048} step={16} />
        <Field label="Height in pixels" value={settings.height} onChange={height => update({ height })} min={16} max={2048} step={16} />
        {settings.task !== "text-to-image" && <Field label="Frames" hint="Try 5, 9 or 17 frames for a short clip."
          value={settings.frames} onChange={frames => update({ frames })} min={1} max={129} />}
        {!template && <Field label="Seed" hint="Reuse a seed to start from the same noise."
          value={settings.seed} onChange={seed => update({ seed })} min={0} max={4294967295} />}
        <Field label="Generation steps" hint="More steps increase time and memory use."
          value={settings.steps} onChange={steps => update({ steps })} min={1} max={16} />
        <Field label="Guidance" value={settings.guidance} onChange={guidance => update({ guidance })} min={1} max={30} step="any" />
        {settings.task !== "text-to-image" && <Field label="Token limit" value={settings.sequenceLength}
          onChange={sequenceLength => update({ sequenceLength })} min={1} max={512} />}
      </div>
      <Field label="Negative prompt (optional)" type="text" maxLength={4096} hint="Use guidance above 1 to describe what to avoid."
        value={settings.negativePrompt} onChange={negativePrompt => update({ negativePrompt })} />
    </Advanced>
  </div>;
}
