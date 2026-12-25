import type { TaskLimits } from "../../taskLimits";
import { useId } from "react";
import { SelectDropdown } from "../../../../shared/components/SelectDropdown";
import type { Mode, OnnxDraft } from "../../requestDraft";
import type { useTrainingSamples } from "../../useTrainingSamples";
import { Advanced, Field } from "./Fields";
import { hintStyle, labelStyle, splitGrid } from "./formStyles";

interface SettingsProps {
  limits: TaskLimits["onnx"];
  mode: Mode;
  value: OnnxDraft;
  onChange: (value: OnnxDraft) => void;
  samples?: ReturnType<typeof useTrainingSamples>;
}

export function ExecutionSettings({ limits, mode, value, onChange, samples }: SettingsProps) {
  const update = (patch: Partial<OnnxDraft>) => onChange({ ...value, ...patch });
  const strategyId = useId();
  const usingMany = Number(value.workerCount) > 1;
  const sync = usingMany && value.strategy === "synchronous-sgd";
  if (mode === "inference") {
    return (
      <Advanced label={value.partition ? "Pipeline settings" : "Execution settings"}>
        <div className="space-y-1.5">
          <label htmlFor={strategyId} className={labelStyle}>Inference hardware</label>
          <SelectDropdown<"cpu" | "gpu" | "npu"> id={strategyId}
            value={value.requiresGpu ? "gpu" : value.requiresNpu ? "npu" : "cpu"}
            onValueChange={device => update({ requiresGpu: device === "gpu", requiresNpu: device === "npu" })}
            options={[
              { value: "cpu", label: "CPU" },
              { value: "gpu", label: "GPU (DirectML)" },
              { value: "npu", label: "NPU (Windows ML)" },
            ]} />
          {value.requiresNpu && <p className={hintStyle}>Requires a verified NPU and a compatible ONNX graph.</p>}
        </div>
        <>
          <label className={labelStyle}>
            <input type="checkbox" className="mr-2 accent-indigo-600" checked={value.partition}
              onChange={event => update({ partition: event.target.checked })} />
            Split the graph into stages
          </label>
          {value.partition && <>
            <div className="grid gap-4 sm:grid-cols-3">
              <Field label="Stages" min={0} max={limits.maxStages} placeholder="Automatic"
                value={value.stageCount} onChange={stageCount => update({ stageCount })} />
              <Field label="Memory per stage (MiB)" min={0} placeholder="Automatic"
                value={value.stageMiB} onChange={stageMiB => update({ stageMiB })} />
              <Field label="Microbatches" min={1} max={limits.maxMicroBatches}
                value={value.microBatches} onChange={microBatches => update({ microBatches })} />
            </div>
            <p className={hintStyle}>
              Leave memory blank to fit each stage to the available devices. Enter a value to set an upper limit.
              Split a batch only when its rows are independent.
            </p>
          </>}
        </>
      </Advanced>
    );
  }
  return (
    <div className="space-y-4">
      <div className={splitGrid}>
        <Field label="Epochs" min={1} max={limits.maxEpochs} value={value.epochs}
          onChange={epochs => update({ epochs })} />
        <Field label="CPU devices" min={1} max={limits.maxTrainingWorkers} value={value.workerCount}
          onChange={workerCount => update({ workerCount })} />
      </div>
      {usingMany && <>
        <div className="space-y-1.5">
          <label htmlFor={strategyId} className={labelStyle}>Synchronize weights</label>
          <SelectDropdown<OnnxDraft["strategy"]> id={strategyId} value={value.strategy}
            onValueChange={strategy => update({ strategy })}
            options={[
              { value: "local-sgd", label: "After local epochs (Local SGD)" },
              { value: "synchronous-sgd", label: "After each global batch (Synchronous SGD)" },
            ]} />
          <p className={hintStyle}>Each device trains a full copy of the graph on its share of examples.</p>
        </div>
        {!sync && <Field label="Epochs between synchronizations" min={1} max={limits.maxLocalEpochs}
          value={value.localEpochs} onChange={localEpochs => update({ localEpochs })} />}
      </>}
      {sync && <Field label="Learning rate" step="any" min={1e-10} max={1} value={value.learningRate}
        placeholder="0.001" onChange={learningRate => update({ learningRate })} />}
      <Advanced label="Batch and optimizer settings">
        <div className={splitGrid}>
          <Field label={sync ? "Global batch size" : "Local batch size"} min={0}
            placeholder={sync ? "All examples" : "All local examples"} value={value.batchSize}
            onChange={batchSize => update({ batchSize })} />
          {!sync && <>
            <Field label="Learning rate" min={1e-10} max={1} step="any" value={value.learningRate}
              placeholder="Optimizer default" onChange={learningRate => update({ learningRate })} />
            <Field label="Gradient accumulation steps" min={1} max={limits.maxGradientAccumulationSteps}
              value={value.accumulation} onChange={accumulation => update({ accumulation })} />
          </>}
        </div>
      </Advanced>
      {samples?.loading ? <p className={hintStyle} role="status">Reading sample count…</p> :
        samples?.count ? <p className={`${hintStyle} [overflow-wrap:anywhere]`}>
          Detected {samples.count.toLocaleString()} {samples.count === 1 ? "example" : "examples"} in {samples.name}.
        </p> : Number(value.batchSize) > 0 && (
          <Field label="Examples in dataset" min={1} max={2147483647}
            value={value.sampleCount} onChange={sampleCount => update({ sampleCount })}
            hint="Use the first dimension of your input and target tensors. All files must have the same number of examples." />
        )}
    </div>
  );
}
