import { useId } from "react";
import { SelectDropdown } from "../../../../shared/components/SelectDropdown";
import { changeModelSource, type OnnxDraft, type RequestDraft } from "../../requestDraft";
import { Advanced, Field } from "./Fields";
import { CallFields } from "./CallFields";
import { hintStyle, inputStyle, labelStyle } from "./formStyles";

type Settings = NonNullable<OnnxDraft["trainingSource"]>;

export function HubTrainingSelect({ draft, onChange }: { draft: RequestDraft; onChange: (draft: RequestDraft) => void }) {
  const id = useId();
  const { onnx, inference, limits } = draft;
  const settings = onnx.trainingSource;
  const hub = !!settings?.hub;
  const staged = limits.onnx.maxExternalModelGiB > 0;
  const custom = settings?.frozen === "explicit" || settings?.frozen === "adapter";
  const change = (next?: Settings) => {
    const updated = changeModelSource(draft, next ? "onnx" : "language");
    onChange({ ...updated,
      onnx: { ...updated.onnx, microBatches: "1", stageCount: "", stageMiB: "",
        trainingSource: next && { ...next, hub: true, prepared: undefined, split: undefined } } });
  };
  return <div className="space-y-3">
    <label className="flex items-center gap-2">
      <input type="checkbox" className="accent-indigo-600" checked={hub}
        onChange={event => change(event.target.checked ? { kind: "crossEntropy" } : undefined)} />
      <span className={labelStyle}>{staged ? "Train a prediction head or LoRA" : "Train a prediction head on a small model"}</span>
    </label>
    {hub && <div className="space-y-3 rounded-xl bg-slate-50 p-4 dark:bg-slate-800/60">
      <div className="space-y-1.5">
        <label className={labelStyle} htmlFor={id}>Training goal</label>
        <SelectDropdown<Settings["kind"]> id={id} value={settings.kind}
          options={[{ value: "crossEntropy", label: "Predict a class" }, { value: "mse", label: "Predict numerical values" },
            ...(custom ? [{ value: "loss" as const, label: "Use the model’s own loss" }] : [])]}
          onValueChange={kind => change({ ...settings, kind, output: undefined, target: undefined })} />
      </div>
      {inference.library && <p className={hintStyle}>{inference.library.task.replaceAll("-", " ")}</p>}
      <p className={hintStyle}>Next downloads up to {Math.min(128, limits.onnx.maxModelMiB)} MiB of public weights
        {" "}to prepare training on this PC. {staged && "For larger models, each stage loads the frozen weights it needs during training."}</p>
      {staged && <Advanced label="Choose which weights to update">
        <div className="space-y-1.5">
          <label className={labelStyle} htmlFor={id + "-weights"}>Trainable weights</label>
          <SelectDropdown<"default" | NonNullable<Settings["frozen"]>> id={id + "-weights"} value={settings.frozen ?? "default"}
            options={[
              { value: "default", label: "Prediction head" },
              { value: "adapter", label: "Existing LoRA adapter" },
              { value: "automatic", label: "Prediction head with a frozen base" },
              { value: "explicit", label: "Named parameters" },
            ]}
            onValueChange={option => change({ kind: settings.kind === "loss" ? "crossEntropy" : settings.kind,
              frozen: option === "default" ? undefined : option })} />
        </div>
        {settings.frozen === "adapter" && <><Field type="text" label="LoRA base model ID" placeholder="owner/model"
          value={settings.baseModel ?? ""} onChange={baseModel => change({ ...settings, baseModel })} maxLength={1024}
          hint="Enter the PEFT adapter above and its public base here. Add @ followed by the commit to choose a revision." />
          <Field label="LoRA strength" step="any" value={settings.adapterScale ?? "1"}
            onChange={adapterScale => change({ ...settings, adapterScale })} /></>}
        {settings.frozen === "explicit" && <div className="space-y-1.5">
          <label className={labelStyle} htmlFor={id + "-names"}>Parameter names</label>
          <textarea id={id + "-names"} className={inputStyle} value={settings.parameters ?? ""} rows={3}
            placeholder={"classifier.weight\nclassifier.bias"}
            onChange={event => change({ ...settings, parameters: event.target.value })} />
          <p className={hintStyle}>Use one model parameter per line. The remaining weights stay frozen.</p>
        </div>}
      </Advanced>}
      {custom && <>
        <CallFields value={settings.call} onChange={call => change({ ...settings, call })} />
        {(settings.call?.trim() || settings.kind === "loss") && <>
          <Field label={settings.kind === "loss" ? "Loss output" : "Prediction output"} type="text"
            placeholder={settings.kind === "loss" ? "loss" : "logits"} value={settings.output ?? ""} maxLength={96}
            onChange={output => change({ ...settings, output })} />
          {settings.kind === "loss" ? <p className={hintStyle}>
            Include the model’s scalar loss and any labels it takes in the model signature.
          </p> : <Field label="Label tensor" type="text" placeholder="labels" value={settings.target ?? ""} maxLength={96}
            onChange={target => change({ ...settings, target })} hint="The labels are added separately to the model inputs." />}
        </>}
      </>}
    </div>}
  </div>;
}
