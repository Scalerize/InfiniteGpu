import type { OnnxDraft } from "../../requestDraft";
import { Advanced, Field } from "./Fields";
import { hintStyle, labelStyle, textButton } from "./formStyles";

type Settings = NonNullable<OnnxDraft["trainingSource"]>;

export function ModuleTrainingFields({ value, staged, onChange }: {
  value: Settings;
  staged: boolean;
  onChange: (value?: Settings) => void;
}) {
  const withFile = value.checkpoint !== undefined;
  const choose = (checkpoint?: string) => onChange({ kind: "loss", module: true, checkpoint });
  return (
    <div className="space-y-3 [overflow-wrap:anywhere]">
      <h3 className={labelStyle}>Train a local Python model</h3>
      <p className={hintStyle}>
        Choose Next to select <code>model.py</code>, <code>request.json</code> and the files it uses.
        Review the code in the desktop app. Python runs only on this PC.
        Submitting shares the training graph, model details and training data with the PCs that run the task.
      </p>
      <p className={hintStyle}>
        Set <code>training.artifacts</code> to <code>sgd</code> in <code>request.json</code>.
        {withFile ? " Define the loss or prediction to optimize." :
          <> Set <code>training.loss</code> to a scalar output.</>}
        {" "}Attach your training data in the next step.
      </p>
      {staged && <Advanced label="Use weights from Hugging Face" expanded={withFile || undefined}>
        <label className="flex items-center gap-2">
          <input type="checkbox" className="accent-indigo-600" checked={withFile}
            onChange={event => choose(event.currentTarget.checked ? "" : undefined)} />
          <span className={labelStyle}>Train selected weights from a public checkpoint</span>
        </label>
        {withFile && <>
          <Field label="Checkpoint file or index" type="text" placeholder="owner/model/folder/weights.safetensors"
            maxLength={624} value={value.checkpoint!} onChange={choose}
            hint="Add @ and the full commit to choose a revision. The desktop app will show the exact version for review." />
          <p className={hintStyle}>
            List the parameters in <code>training.parameters</code> and set <code>training.frozen</code> to{" "}
            <code>{'{"version":1,"selection":"explicit"}'}</code>. Your code runs twice to identify and prepare these weights.
            The rest stay frozen.
          </p>
        </>}
      </Advanced>}
      {value.prepared && <button type="button" className={textButton}
        onClick={() => choose(value.checkpoint)}>Choose another Python model</button>}
      <button type="button" className={textButton} onClick={() => onChange()}>Use ONNX files</button>
    </div>
  );
}
