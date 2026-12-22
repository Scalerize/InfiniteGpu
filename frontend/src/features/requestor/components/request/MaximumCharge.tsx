import type { ReactNode } from "react";
import type { Quote } from "../../../access/contracts";
import type { TrainingReview } from "../../trainingQuote";
import { hintStyle, labelStyle } from "./formStyles";

export function MaximumCharge({ quote, children, expired }: { quote: Quote; children: ReactNode; expired?: boolean }) {
  return <section className="space-y-2 rounded-xl bg-indigo-50 p-4 dark:bg-indigo-950/60" aria-label="Quote">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <h3 className={labelStyle}>{expired ? "Expired quote" : "Maximum charge"}</h3>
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
  if (draft.source === "language") return <MaximumCharge quote={quote} expired={expired}>
    Up to {steps}. You pay only for completed steps. If the dataset exceeds your limit, training won’t start.
  </MaximumCharge>;

  const { onnx } = draft;
  const epochs = Number(onnx.epochs);
  const perEpoch = quote.units / epochs;
  const devices = Number(onnx.workerCount);
  return <div className="space-y-4">
    <MaximumCharge quote={quote} expired={expired}>
      {steps} for the full dataset. Splitting the work across more devices won’t raise this price.
    </MaximumCharge>
    <section className="space-y-2 [overflow-wrap:anywhere]">
      <h3 className={labelStyle}>{onnx.model?.name}</h3>
      <p className={hintStyle}>
        {epochs.toLocaleString()} {epochs === 1 ? "epoch" : "epochs"} · {perEpoch.toLocaleString()} {perEpoch === 1 ? "step" : "steps"} per epoch
        {" · "}{devices} CPU {devices === 1 ? "device" : "devices"}
      </p>
      <p className={hintStyle}>
        {sampleCount && <>{sampleCount.toLocaleString()} {sampleCount === 1 ? "example" : "examples"} · </>}
        {Number(onnx.batchSize) ? `Batch size ${Number(onnx.batchSize).toLocaleString()}` : "Full batch"}
      </p>
      <p className={hintStyle}>Files upload only when you request execution. Transfers are free.</p>
    </section>
  </div>;
}
