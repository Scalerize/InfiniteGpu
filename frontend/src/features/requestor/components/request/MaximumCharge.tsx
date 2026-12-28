import type { ReactNode } from "react";
import type { Quote } from "../../../access/contracts";
import type { RunTarget } from "../../runTarget";
import type { TrainingReview } from "../../trainingQuote";
import { trainingPartition } from "../../requestDraft";
import { formatBytes } from "../../../../shared/utils/formatBytes";
import { hintStyle, labelStyle } from "./formStyles";

interface MaximumChargeProps {
  quote: Pick<Quote, "maximumUsd" | "expiresAtUtc">;
  target: RunTarget;
  children: ReactNode;
  expired?: boolean;
}

export function MaximumCharge({ quote, target, children, expired }: MaximumChargeProps) {
  if (target === "personal") return (
    <section className="space-y-2 rounded-xl bg-indigo-50 p-4 dark:bg-indigo-950/60" aria-label="My PCs">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h3 className={labelStyle}>My PCs</h3>
        <strong className="text-sm text-indigo-800 dark:text-indigo-200">No compute charge</strong>
      </div>
      <p className={hintStyle}>{children}</p>
      {expired && <p className={hintStyle}>Refresh the training plan to continue.</p>}
    </section>
  );
  return <section className="space-y-2 rounded-xl bg-indigo-50 p-4 dark:bg-indigo-950/60" aria-label="Quote">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <h3 className={labelStyle}>{expired ? "Expired quote" : target === "mixed" ? "Maximum network charge" : "Maximum charge"}</h3>
      <strong className="text-lg text-indigo-800 tabular-nums dark:text-indigo-200">${quote.maximumUsd}</strong>
    </div>
    <p className={hintStyle}>{children}</p>
    {!expired && quote.expiresAtUtc && <p className={hintStyle}>
      Valid until {new Date(quote.expiresAtUtc).toLocaleTimeString()}. Go back to refresh the quote.
    </p>}
  </section>;
}

export function TrainingCharge({ review, expired }: { review: TrainingReview; expired: boolean }) {
  const { draft, sampleCount, quote } = review;
  const steps = `${quote.units.toLocaleString()} training ${quote.units === 1 ? "step" : "steps"}`;
  if (draft.source === "language") return <MaximumCharge quote={quote} target={draft.target} expired={expired}>
    Up to {steps}. {draft.target === "network" && "You pay only for completed steps. "}If the dataset exceeds your limit, training won’t start.
  </MaximumCharge>;

  const { onnx } = draft;
  const epochs = Number(onnx.epochs);
  const perEpoch = quote.units / epochs;
  const devices = Number(onnx.workerCount);
  const stages = trainingPartition(onnx);
  const trainable = onnx.trainingSource?.prepared?.objective.parameters ?? [];
  const frozen = onnx.trainingSource?.prepared?.frozenBytes;
  return <div className="space-y-4">
    <MaximumCharge quote={quote} target={draft.target} expired={expired}>
      {steps} for the full dataset.{draft.target === "network" && " Splitting the work across more devices won’t raise this price."}
    </MaximumCharge>
    <section className="space-y-2 [overflow-wrap:anywhere]">
      <h3 className={labelStyle}>{onnx.trainingSource?.module ?
        `Python model · ${onnx.trainingSource.prepared?.sourceSha256.slice(0, 10)}` : onnx.trainingSource?.hub ?
        `${draft.language.model} · ${draft.language.revision.slice(0, 10)}` : onnx.model?.name}</h3>
      {onnx.trainingSource?.module && <p className={hintStyle}>
        {onnx.trainingSource.prepared?.objective.kind === "loss" ? "Loss" : "Prediction"} · {onnx.trainingSource.prepared?.objective.output} · {trainable.length} trainable tensors
      </p>}
      {onnx.trainingSource?.checkpoint && <p className={hintStyle}>{onnx.trainingSource.checkpoint}</p>}
      {(onnx.trainingSource?.hub || onnx.trainingSource?.checkpoint) && <p className={hintStyle}>
        {onnx.trainingSource.frozen === "adapter" ? "LoRA" :
          onnx.trainingSource.frozen === "explicit" ? "Selected weights" : "Output layer"} · {trainable.length > 4 ?
          `${trainable.length.toLocaleString()} trainable tensors` : trainable.join(", ")}
      </p>}
      {!!frozen && <p className={hintStyle}>Frozen weights · {formatBytes(frozen)} · FP32 training
        {onnx.trainingSource?.baseModel && " · " + onnx.trainingSource.baseModel}</p>}
      {(onnx.trainingSource?.hub || onnx.trainingSource?.checkpoint) && trainable.length > 4 &&
        <details className={hintStyle}><summary className="cursor-pointer">Review trainable parameters</summary>
          <ul className="mt-2 max-h-36 overflow-auto">{trainable.map(item => <li key={item}>{item}</li>)}</ul>
        </details>}
      <p className={hintStyle}>
        {epochs.toLocaleString()} {epochs === 1 ? "epoch" : "epochs"} · {perEpoch.toLocaleString()} {perEpoch === 1 ? "step" : "steps"} per epoch
        {" · "}{stages ? `CPU · ${stages.microBatchCount} ${stages.microBatchCount === 1 ? "microbatch" : "microbatches"}` :
          `${devices} CPU ${devices === 1 ? "device" : "devices"}`}
      </p>
      <p className={hintStyle}>
        {sampleCount && <>{sampleCount.toLocaleString()} {sampleCount === 1 ? "example" : "examples"} · </>}
        {Number(onnx.batchSize) ? `Batch size ${Number(onnx.batchSize).toLocaleString()}` : "Full batch"}
      </p>
      <p className={hintStyle}>Files upload only when you request execution. Transfers are free.</p>
    </section>
  </div>;
}
