import type { TaskLimits } from "../../taskLimits";
import { useId } from "react";
import { SelectDropdown } from "../../../../shared/components/SelectDropdown";
import { trainingPartition, type Mode, type OnnxDraft } from "../../requestDraft";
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
  const splitId = useId();
  const partitioned = !!trainingPartition(value);
  const tensor = value.trainingSource?.split === "tensor";
  const replicas = partitioned && value.trainingSource?.split === "inputs";
  const usingMany = Number(value.workerCount) > 1;
  const sync = usingMany && value.strategy === "synchronous-sgd";
  if (mode === "inference") {
    const cpuOnly = value.kernelProfile?.cpuOnly;
    return (
      <Advanced label={value.partition ? "Pipeline settings" : "Execution settings"}>
        <div className="space-y-1.5">
          <label htmlFor={strategyId} className={labelStyle}>Inference hardware</label>
          <SelectDropdown<"cpu" | "gpu" | "npu"> id={strategyId}
            value={value.requiresGpu ? "gpu" : value.requiresNpu ? "npu" : "cpu"}
            onValueChange={device => update({ requiresGpu: device === "gpu", requiresNpu: device === "npu" })}
            options={[
              { value: "cpu", label: "CPU" },
              { value: "gpu", label: "GPU (DirectML)", disabled: cpuOnly },
              { value: "npu", label: "NPU (Windows ML)", disabled: cpuOnly },
            ]} />
          {cpuOnly ? <p className={hintStyle}>This graph uses operations available on CPU only. You can still split it across PCs.</p>
            : value.requiresNpu && <p className={hintStyle}>Requires a verified NPU and a compatible ONNX graph.</p>}
        </div>
        <>
          <label className={labelStyle}>
            <input type="checkbox" className="mr-2 accent-indigo-600" checked={value.partition}
              onChange={event => update({ partition: event.target.checked })} />
            Split the graph into stages
          </label>
          {value.partition && <>
            <div className="space-y-1.5">
              <label htmlFor={splitId} className={labelStyle}>Split the calculation by</label>
              <SelectDropdown<"layers" | "tensor"> id={splitId} value={value.tensorParallel ? "tensor" : "layers"}
                options={[{ value: "layers", label: "Layers" }, { value: "tensor", label: "A matrix operation" }]}
                onValueChange={choice => update({ tensorParallel: choice === "tensor", stageCount: "" })} />
              {value.tensorParallel && <p className={hintStyle}>
                Devices calculate parts of a supported matrix operation in parallel. The last stage combines their results.
              </p>}
            </div>
            <div className="grid gap-4 sm:grid-cols-3">
              <Field label={value.tensorParallel ? "Parallel branches" : "Stages"} min={value.tensorParallel ? 2 : 0}
                max={value.tensorParallel ? 4 : limits.maxStages} placeholder="Automatic"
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
      {value.trainingSource?.prepared && <div className="space-y-1.5">
        <label htmlFor={splitId} className={labelStyle}>How to share the work</label>
        <SelectDropdown<"inputs" | "layers" | "tensor"> id={splitId} value={value.trainingSource.split ?? "inputs"}
          onValueChange={split => update({
            trainingSource: { ...value.trainingSource!, split }, workerCount: "1",
            batchSize: "", accumulation: "1", stageCount: "", stageMiB: "",
            microBatches: split === "inputs" && value.trainingSource?.frozen ? "2" : "1",
            learningRate: value.learningRate || "0.001",
          })}
          options={[
            { value: "inputs", label: "Split the examples" },
            { value: "layers", label: "Split the model by layers" },
            { value: "tensor", label: "Split a matrix calculation" },
          ]} />
        {partitioned && <p className={hintStyle}>
          {replicas ? "Each CPU device loads the model and processes a share of the examples." :
            tensor ? "Compatible matrix operations can run on separate CPU devices." :
            "Each CPU device runs part of the model and passes its output to the next stage."}
          {" "}All examples contribute to one weight update per epoch.
        </p>}
      </div>}
      <div className={splitGrid}>
        <Field label="Epochs" min={1} max={limits.maxEpochs} value={value.epochs}
          onChange={epochs => update({ epochs })} />
        {partitioned ? <Field label="Learning rate" step="any" min={1e-10} max={1} value={value.learningRate}
          onChange={learningRate => update({ learningRate })} /> :
          <Field label="CPU devices" min={1} max={limits.maxTrainingWorkers} value={value.workerCount}
            onChange={workerCount => update({ workerCount })} />}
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
      {partitioned ? <Advanced label="Partition settings" expanded={replicas || undefined}>
        {!replicas && <div className={splitGrid}>
          <Field label={tensor ? "Parallel branches" : "Stages"} min={2} max={tensor ? 4 : limits.maxStages}
            placeholder="Automatic" value={value.stageCount} onChange={stageCount => update({ stageCount })} />
          <Field label="Memory per stage (MiB)" min={0} placeholder="Automatic" value={value.stageMiB}
            onChange={stageMiB => update({ stageMiB })} />
        </div>}
        <Field label="Training microbatches" min={replicas ? 2 : 1}
          max={Math.min(limits.maxMicroBatches, samples?.count ?? Infinity)}
          value={value.microBatches} onChange={microBatches => update({ microBatches })}
          hint="Split independent examples into smaller groups. Gradients are weighted by group size before one update." />
      </Advanced> : <Advanced label="Batch and optimizer settings">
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
      </Advanced>}
      {samples?.loading ? <p className={hintStyle} role="status">Reading sample count…</p> :
        samples?.count ? <p className={`${hintStyle} [overflow-wrap:anywhere]`}>
          Detected {samples.count.toLocaleString()} {samples.count === 1 ? "example" : "examples"} in {samples.name}.
        </p> : (Number(value.batchSize) > 0 || partitioned) && (
          <Field label="Examples in dataset" min={1} max={2147483647}
            value={value.sampleCount} onChange={sampleCount => update({ sampleCount })}
            hint="Use the first dimension of your input and target tensors. All files must have the same number of examples." />
        )}
    </div>
  );
}
