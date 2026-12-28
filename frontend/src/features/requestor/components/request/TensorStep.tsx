import type { TaskLimits } from "../../taskLimits";
import { useId } from "react";
import { CirclePlus, Trash2 } from "lucide-react";
import { SelectDropdown } from "../../../../shared/components/SelectDropdown";
import { newOutput, newTensor, renameTensor, type Mode, type OnnxDraft, type TensorOutput, type TensorSource } from "../../requestDraft";
import { formats, inputFormats } from "../../requestValidation";
import { acceptsJson } from "../../pythonSession";
import { encodedImage } from "../../../../shared/encodedImage";
import { Field, FileField } from "./Fields";
import { hintStyle, inputStyle, labelStyle, textButton } from "./formStyles";
import { ExecutionSettings } from "./ExecutionSettings";

interface TensorStepProps {
  moduleInputs?: boolean;
  step: 2 | 3;
  limits: TaskLimits["onnx"];
  mode: Mode;
  value: OnnxDraft;
  onChange: (value: OnnxDraft) => void;
}

const outputFormats = ["npy", "npz", "png", "jpg", "webp", "bmp", "tiff"];
const accept = (values: string[]) => values.map(value => "." + value).join(",");

export function TensorStep({ limits, step, mode, value, onChange, moduleInputs }: TensorStepProps) {
  const training = mode === "training";
  const inputs = step === 2;
  const viaApi = !training && value.fillBindingsViaApi;
  const key = inputs ? "inputs" : training ? "targets" : "outputs";
  const rows = value[key];
  const prepared = !!moduleInputs || (training && !!value.trainingSource?.prepared);
  const title = inputs ? "Input" : training ? "Target" : "Output";
  const max = training && !inputs ? 124 : 128;
  const add = () => {
    if (key === "outputs") onChange({ ...value, outputs: [...value.outputs, newOutput()] });
    else onChange({ ...value, [key]: [...value[key], newTensor("", training)] });
  };

  return (
    <section className="space-y-5">
      {inputs && viaApi && <p className={hintStyle}>Each call supplies its inputs. Only explicitly fixed values are saved in the template.</p>}
      {!inputs && !training && !viaApi && value.partition && Number(value.microBatches) > 1 &&
        <p className={hintStyle}>Choose File and NPY to download all microbatches in one NumPy file per output.</p>}
      {training && <p className={hintStyle}>
        {inputs
          ? "Attach an NPY, NPZ or JSON file for each input. Use the same number of examples for each batch input."
          : !rows.length ? "This model calculates its loss directly from your inputs. No separate targets are needed."
          : "Use the graph’s label input names. The training graph returns the loss separately."}
      </p>}
      {rows.map((row, i) => (
        <TensorRow key={row.id} index={i} title={title} row={row}
          training={training} viaApi={viaApi} prepared={prepared} moduleInputs={moduleInputs}
          remove={!prepared && rows.length > 1 ? () => onChange({ ...value, [key]: rows.filter(item => item !== row) }) : undefined}
          update={patch => onChange({ ...value, [key]: rows.map(item => item === row ? { ...item, ...patch } : item) })}
        />
      ))}
      {!prepared && rows.length < max && (
        <button type="button" className={training && !inputs ? `${textButton} me-4` : textButton} onClick={add}>
          <CirclePlus className="h-4 w-4" /> Add {title.toLowerCase()}
        </button>
      )}
      {!prepared && training && !inputs && value.targets.length > 0 &&
        value.inputs.length + value.targets.length <= 128 && value.targets.every(row => row.tensorName.trim()) && (
        <button type="button" className={textButton}
          onClick={() => onChange({ ...value, inputs: [...value.inputs, ...value.targets], targets: [] })}>
          Use all tensors as inputs
        </button>
      )}
      {inputs && !training && !moduleInputs && <ExecutionSettings limits={limits} mode={mode} value={value} onChange={onChange} />}
    </section>
  );
}

interface RowProps {
  moduleInputs?: boolean;
  index: number;
  title: string;
  row: TensorSource | TensorOutput;
  training: boolean;
  viaApi: boolean;
  prepared: boolean;
  remove?: () => void;
  update: (patch: Partial<TensorSource & TensorOutput>) => void;
}

function TensorRow({ index, title, row, training, viaApi, prepared, remove, update, moduleInputs }: RowProps) {
  const kindId = useId();
  const fieldId = useId();
  const label = `${title} ${index + 1}`;
  const image = !training && "file" in row && encodedImage(row);
  const allowed = moduleInputs ? ["npy"] : !training && "file" in row ? inputFormats(row) : undefined;
  return (
    <fieldset className="min-w-0 space-y-3 rounded-xl border border-slate-200 p-4 dark:border-slate-700">
      <legend className="sr-only">{label}</legend>
      <div className="flex items-start gap-3">
        <div className="grid min-w-0 flex-1 gap-3 sm:grid-cols-2">
          <Field label={label + " name"} type="text" value={row.tensorName} maxLength={256} disabled={prepared}
            hint={training && "file" in row && row.shared ? "Shared by every example. Attach one value for the whole dataset." : undefined}
            placeholder="Tensor name" onChange={tensorName => update(renameTensor(row, tensorName))} />
          {training && "file" in row ? (
            <FileField label={label + " file"} file={row.file} accept={accept(formats.training)} onChange={file => update({ file })} />
          ) : (
            <div className="space-y-1.5">
              <label className={labelStyle} htmlFor={kindId}>Data type</label>
              <SelectDropdown<TensorSource["payloadType"]> id={kindId} value={row.payloadType}
                onValueChange={payloadType => update({ payloadType, fixed: false })}
                options={[
                  ...(!moduleInputs || acceptsJson(row.dataType ?? "") ? [{ value: "Json" as const, label: "JSON" }] : []),
                  ...(!allowed || allowed.includes("txt") ? [{ value: "Text" as const, label: "Text" }] : []),
                  { value: "Binary", label: "File" },
                ]} />
            </div>
          )}
        </div>
        {remove && (
          <button type="button" onClick={remove} aria-label={`Remove ${label}`}
            className="mt-6 rounded-lg p-2 text-slate-500 hover:bg-rose-50 hover:text-rose-600 dark:text-slate-400 dark:hover:bg-rose-950/30">
            <Trash2 className="h-4 w-4" />
          </button>
        )}
      </div>
      {(row.dataType || row.shape) && <p className={hintStyle}>
        {row.dataType} {row.shape?.length === 0 ? "scalar" : row.shape && `[${row.shape.map(n => n < 0 ? "?" : n).join(" × ")}]`}
      </p>}
      {image && <p className={hintStyle}>{row.payloadType === "Binary"
        ? "Send an image file or a byte tensor. The model decodes it on the CPU."
        : "Enter the encoded image as a one-dimensional array of bytes."}</p>}
      {"file" in row && viaApi && row.payloadType !== "Binary" && <label className={labelStyle}>
        <input type="checkbox" className="mr-2 accent-indigo-600" checked={!!row.fixed}
          onChange={event => update({ fixed: event.target.checked })} />
        Fix this value in the template
      </label>}
      {!training && row.payloadType === "Text" && (
        <p className={hintStyle}>
          Text uses the built-in tokenizer. {"file" in row && "Inputs are limited to 512 tokens. "}
          For model-specific token IDs or logits, choose JSON or a NumPy file.
        </p>
      )}
      {"fileFormat" in row && row.payloadType === "Binary" && (
        <div className="space-y-1.5">
          <label htmlFor={fieldId} className={labelStyle}>File format</label>
          <SelectDropdown id={fieldId} value={row.fileFormat}
            onValueChange={fileFormat => update({ fileFormat })}
            options={(row.video || row.fileFormat === "mp4"
              ? [...outputFormats, "mp4"] : outputFormats).map(format => ({ value: format, label: format.toUpperCase() }))} />
        </div>
      )}
      {"file" in row && !training && (!viaApi || row.fixed) && (
        row.payloadType === "Binary" ? (
          <FileField label={label + " file"} file={row.file}
            accept={allowed && accept(allowed)} onChange={file => update({ file })} />
        ) : (
          <div className="space-y-1.5">
            <label htmlFor={fieldId} className={labelStyle}>{row.payloadType === "Json" ? "JSON values" : "Text"}</label>
            <textarea id={fieldId} rows={3} className={inputStyle}
              value={row.payload} spellCheck={false} onChange={event => update({ payload: event.target.value })}
              placeholder={row.payloadType === "Json" ? "[[1, 2, 3]]" : "Input text"} />
          </div>
        )
      )}
    </fieldset>
  );
}
