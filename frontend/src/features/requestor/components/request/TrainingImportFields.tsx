import { useId } from "react";
import { useQuery } from "@tanstack/react-query";
import { SelectDropdown } from "../../../../shared/components/SelectDropdown";
import { DesktopUpdateRequired } from "../../../../shared/services/DesktopBridge";
import type { OnnxDraft } from "../../requestDraft";
import { trainingSignature } from "../../trainingImport";
import { Advanced } from "./Fields";
import { hintStyle, inputStyle, labelStyle, splitGrid } from "./formStyles";

type Settings = NonNullable<OnnxDraft["trainingSource"]>;

interface Props {
  file: File;
  value: Settings;
  onChange: (value: Settings) => void;
}

export function TrainingImportFields({ file, value, onChange }: Props) {
  const objective = useId();
  const output = useId();
  const list = useId();
  const { data: graph, isPending, error } = useQuery(trainingSignature(file));
  if (isPending) return <p role="status" className={hintStyle}>Reading outputs and weights…</p>;
  if (error instanceof DesktopUpdateRequired) return <p role="alert" className={hintStyle}>{error.message}</p>;
  if (!graph?.parameters?.length || !graph.outputs.length)
    return <p role="alert" className={hintStyle}>Choose a self-contained model with FP32 weights or use prepared training files.</p>;
  const parameters = graph.parameters;
  const update = (patch: Partial<Settings>) => onChange({ ...value, ...patch, prepared: undefined });

  return (
    <div className="space-y-4">
      <div className={splitGrid}>
        <div className="min-w-0 space-y-1.5">
          <label htmlFor={objective} className={labelStyle}>Training goal</label>
          <SelectDropdown<Settings["kind"]> id={objective} value={value.kind} onValueChange={kind => update({ kind })}
            options={[
              { value: "mse", label: "Predict values" },
              { value: "crossEntropy", label: "Classify examples" },
              { value: "loss", label: "Use a loss from the model" },
            ]} />
          <p className={hintStyle}>
            {value.kind === "mse" ? "Minimize the mean squared error against your target values." :
              value.kind === "crossEntropy" ? "Choose logits and provide a class number for each example." :
                "Choose the scalar loss. Supply all its inputs in the next step."}
          </p>
        </div>
        <div className="min-w-0 space-y-1.5">
          <label htmlFor={output} className={labelStyle}>{value.kind === "loss" ? "Loss output" : "Model output"}</label>
          <SelectDropdown<string> id={output} value={value.output || graph.outputs[0].name}
            options={graph.outputs.map(({ name }) => ({ label: name, value: name }))}
            onValueChange={output => update({ output })} />
        </div>
      </div>
      <Advanced label="Choose which weights to update">
        <div className="space-y-1.5">
          <label htmlFor={list} className={labelStyle}>Weight names (optional)</label>
          <textarea id={list} className={inputStyle} value={value.parameters ?? ""} rows={3}
            placeholder={parameters.slice(0, 3).join("\n")} onChange={event => update({ parameters: event.target.value })}
            aria-describedby={list + "-hint"} spellCheck={false} />
          <p id={list + "-hint"} className={hintStyle}>Enter one name per line. Leave empty to update all {parameters.length} FP32 weights.</p>
          <details>
            <summary className="cursor-pointer text-sm">Available names</summary>
            <pre className="mt-2 max-h-32 overflow-auto text-xs">{parameters.join("\n")}</pre>
          </details>
        </div>
      </Advanced>
      <p className={hintStyle}>Next prepares SGD training on this PC. This can take a few minutes. The training files are uploaded when you start the run.</p>
    </div>
  );
}
