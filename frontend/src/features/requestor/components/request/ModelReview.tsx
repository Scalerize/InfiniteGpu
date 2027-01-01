import { KeyPicker } from "../../../access/components/KeyPicker";
import { StudioTools } from "../../../tools/ToolPicker";
import { SignatureFields } from "../../../access/components/SignatureFields";
import type { Quote } from "../../../access/contracts";
import { maximumItems, type Prepared } from "../../modelRequest";
import type { RequestDraft } from "../../requestDraft";
import { Advanced, Field } from "./Fields";
import type { PythonQuote } from "../../pythonSession";
import { formatBytes } from "../../../../shared/utils/formatBytes";
import { MaximumCharge } from "./MaximumCharge";
import { GuidanceQuote } from "./GuidancePair";
import { hintStyle, labelStyle, splitGrid } from "./formStyles";

export function ModuleReview({ name, quote }: { name: string; quote: PythonQuote }) {
  return <div className="space-y-5">
    <div className="space-y-1 [overflow-wrap:anywhere]">
      <h3 className={labelStyle}>{name.trim()}</h3>
      <p className={hintStyle}>PyTorch {quote.mode} · model.py</p>
      <p className="text-sm text-slate-700 dark:text-slate-200">Keep this PC on until the task finishes.</p>
    </div>
    <MaximumCharge quote={{ maximumUsd: quote.maxChargeUsd, expiresAtUtc: quote.expiresAtUtc }} target={quote.target}>
      Up to {quote.maxDurationSeconds.toLocaleString()} seconds.
    </MaximumCharge>
    <Advanced label="Details">
      <dl className={`${splitGrid} text-sm`}>
        {quote.training && <>
          <div><dt className={hintStyle}>Epochs</dt><dd>{quote.training.epochs}</dd></div>
          <div><dt className={hintStyle}>Learning rate</dt><dd>{quote.training.learningRate}</dd></div>
        </>}
        {quote.target !== "personal" && <div><dt className={hintStyle}>Maximum per call</dt><dd>${quote.unitPriceUsd}</dd></div>}
        <div><dt className={hintStyle}>Transfer limit</dt><dd>{formatBytes(quote.maxTransferBytes)}</dd></div>
        <div><dt className={hintStyle}>Calls</dt><dd>{quote.maxCalls.toLocaleString()}</dd></div>
        <div><dt className={hintStyle}>Operations</dt><dd>{quote.maxOperations.toLocaleString()}</dd></div>
      </dl>
    </Advanced>
  </div>;
}

export function ModelReview({ draft, prepared, quote, editing, studio, onChange }: {
  draft: RequestDraft; prepared: Prepared; quote?: Quote; editing?: boolean; studio?: boolean; onChange: (draft: RequestDraft) => void;
}) {
  const { definition: model } = prepared;
  const { inference } = draft;
  const template = !prepared.request;
  const maxItems = inference.toolPolicy ? 1 : maximumItems(draft);
  const change = (patch: Partial<RequestDraft["inference"]>) =>
    onChange({ ...draft, inference: { ...inference, ...patch } });
  return <div className="space-y-5">
    {(template || model.source !== "language") && <>
      <div className="space-y-1 [overflow-wrap:anywhere]">
        <h3 className={labelStyle}>{model.source === "onnx" ? draft.onnx.model?.name ?? "Saved ONNX graph" : model.model}</h3>
        <p className={hintStyle}>{model.pipeline ?? "ONNX inference"}
          {model.revision && " · " + model.revision.slice(0, 10)}
          {model.source === "onnx" && model.partitioning && ` · ${model.partitioning.requestedStageCount || "Automatic"} ${model.partitioning.tensorParallel ? "parallel branches" : "stages"} · ${model.partitioning.microBatchCount} microbatches`}
          {model.partitioning?.guidance === 1 && " · Two PCs when faster"}
          {model.partitioning?.guidance === 2 && " · Two PCs required for prompt guidance"}
        </p>
      </div>
      <div className={splitGrid}>
        <SignatureFields title="Inputs" fields={model.inputs} />
        <SignatureFields title="Outputs" fields={model.outputs} />
      </div>
    </>}
    {template ? <>
      {inference.signature?.supportsTools && model.inputs.some(field => field.name === "prompt" && field.fixed == null) &&
        (studio ? <StudioTools policy={inference.toolPolicy} onChange={toolPolicy => change({ toolPolicy, ...(toolPolicy && {maxItems:"1"}) })} /> :
          <label className="flex min-h-11 cursor-pointer items-start gap-3">
            <input type="checkbox" className="mt-0.5 size-4 shrink-0 accent-indigo-600"
              checked={!!inference.allowTools} onChange={event => change({allowTools:event.target.checked})} />
            <span className="min-w-0">
              <span className={labelStyle}>Allow tools</span>
              <span className={hintStyle+" mt-1 block"}>The requester supplies and runs tools for each request. Each inference has its own cost limit.</span>
            </span>
          </label>)}
      <div className={splitGrid}>
        <Field label="Max items per call" min={1} max={maxItems} disabled={maxItems === 1}
          value={inference.maxItems} onChange={maxItems => change({ maxItems })}
          hint={inference.toolPolicy ? "Tools use one prompt per call." : maxItems === 1 ? "One input batch per call." : `Up to ${maxItems} items in one task.`} />
        {draft.target !== "personal" && <Field label="Max cost per call (USD)" min={1e-12} max={100000} step="any" placeholder="Use the quoted maximum"
          value={inference.ceiling} onChange={ceiling => change({ ceiling })} />}
      </div>
      {!studio && !editing && <KeyPicker optional value={inference.keyId} onChange={keyId => change({ keyId })}/>}
      <p className={hintStyle}>{studio ? inference.toolPolicy ? "A message can start several inferences." : "Each send creates one task using these settings." : editing ? "The published version and its key stay active until you publish this revision." :
        "Save a draft, then publish it with an active key from API access."} Saving does not launch a task or reserve funds.</p>
    </> : quote && <MaximumCharge quote={quote} target={draft.target}>
      {quote.unit === "token" ?
        `Up to ${quote.units.toLocaleString()} input and ${quote.outputUnits.toLocaleString()} output tokens.` :
        `${quote.units.toLocaleString()} ${quote.unit}${quote.units === 1 ? "" : "s"} · ${quote.profile.toUpperCase()}.`}
      {draft.target === "network" && " Uploads and downloads are free. Only useful computation is charged."}
    </MaximumCharge>}
    {model.partitioning?.guidance && quote?.guidance && <GuidanceQuote guidance={quote.guidance} />}
  </div>;
}
