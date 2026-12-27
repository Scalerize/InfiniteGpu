import { useId } from "react";
import type { TextDraft } from "../../textProcessor";
import { Advanced, Field } from "./Fields";
import { hintStyle, inputStyle, labelStyle } from "./formStyles";

export function TextProcessorFields({ value, withMedia, onChange }: {
  value: TextDraft;
  withMedia?: boolean;
  onChange: (value: TextDraft) => void;
}) {
  const id = useId();
  const generate = value.maxNewTokens !== undefined;
  return <div className="space-y-3">
    {!(withMedia && generate) && <div className="space-y-1.5">
      <label htmlFor={id} className={labelStyle}>{withMedia ? "Text to send with this file (optional)" : "Text for the model"}</label>
      <textarea id={id} className={inputStyle} value={value.text} placeholder="Enter a sentence or a question"
        rows={3} maxLength={65536} onChange={event => onChange({ ...value, text: event.target.value })} />
      <p className={hintStyle}>This PC turns your text into numbers using the model’s vocabulary.
        The PCs running the task receive those numbers and may be able to recover the text.
        {!generate && !withMedia && "Leave this blank to supply your own tensors."}</p>
    </div>}
    {(!withMedia || !value.text) && !value.textPair && <label className="flex items-center gap-2 text-sm font-medium">
      <input type="checkbox" className="accent-indigo-600" checked={generate}
        onChange={event => onChange({ ...value, maxNewTokens: event.target.checked ? "32" : undefined })} />
      {withMedia ? "Generate text from this file" : "Generate text"}
    </label>}
    {generate && <Field label="Maximum new tokens" value={value.maxNewTokens ?? ""} min={1} max={128}
      hint={withMedia ? "For compatible captioning, text recognition or speech models. Each step picks the most likely token."
        : "For language models that write or translate text. Each step picks the most likely token."}
      onChange={maxNewTokens => onChange({ ...value, maxNewTokens })} />}
    {!(withMedia && generate) && <Advanced label={generate || withMedia ? "Prompt length" : "Text pair and length"}>
      {!generate && !withMedia && <Field label="Second text (optional)" type="text" maxLength={65536} value={value.textPair}
        hint="Use this for models that compare two texts." onChange={textPair => onChange({ ...value, textPair })} />}
      <Field label="Maximum tokens" min={1} max={4096} value={value.maxLength}
        hint="The model may have a shorter limit." onChange={maxLength => onChange({ ...value, maxLength })} />
    </Advanced>}
  </div>;
}
