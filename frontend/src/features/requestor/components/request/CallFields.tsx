import { useId, useRef } from "react";
import { argumentExamples } from "../../callExamples";
import { Advanced } from "./Fields";
import { hintStyle, inputStyle, labelStyle } from "./formStyles";

interface Props {
  value?: string;
  decoder?: boolean;
  onChange: (call: string | undefined) => void;
}

const example = JSON.stringify({ inputs: [{ name: "input_ids", dtype: "int64", shape: ["batch", 64] }],
  dimensions: { batch: { min: 1, max: 32 } }, outputs: ["logits"] }, null, 2);

export function CallFields({ value, onChange, decoder }: Props) {
  const id = useId();
  const field = useRef<HTMLTextAreaElement>(null);
  return <Advanced label={value?.trim() ? "Edit model signature" : "Define inputs and outputs"}>
    <label htmlFor={id} className={labelStyle}>Model signature (JSON)</label>
    <textarea ref={field} id={id} className={inputStyle + " font-mono"} value={value ?? ""} rows={6}
      maxLength={262144} spellCheck={false} aria-describedby={id + "-help"}
      placeholder={example} onChange={event => onChange(event.target.value || undefined)} />
    <p id={id + "-help"} className={hintStyle}>
      Leave blank for automatic detection. Use the model’s input names, types and shapes.
      You’ll supply the data in the next step. Any constants become part of the shared graph.
    </p>
    {!value?.trim() && <div className="flex flex-wrap gap-x-3 gap-y-1 text-xs">
      <span className={hintStyle}>Start with an example</span>
      {Object.entries(argumentExamples).map(([label, sample]) =>
        (!("outputPaths" in sample) || decoder) && <button type="button" key={label}
          className="font-medium underline underline-offset-2"
          onClick={() => {
            onChange(JSON.stringify(sample, null, 2));
            field.current?.focus();
          }}>{label}</button>)}
    </div>}
  </Advanced>;
}
