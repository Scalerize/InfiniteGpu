import { Message } from "../../../../shared/components/Message";
import type { LanguageDraft, Mode } from "../../requestDraft";
import type { LanguagePlan } from "../../types";
import { hintStyle, labelStyle } from "./formStyles";
import { formatBytes as bytes } from "../../../../shared/utils/formatBytes";

const stageTone = ["bg-indigo-600", "bg-sky-600", "bg-violet-500", "bg-teal-600"];

interface LanguagePreviewProps {
  plan: LanguagePlan;
  draft: LanguageDraft;
  mode: Mode;
  sequences?: number;
}

export function LanguagePreview({ plan, draft, mode, sequences }: LanguagePreviewProps) {
  const stages = plan.stages;
  const count = stages.length;
  const training = mode === "training";
  const shared = !training && count > 1 && stages.every(stage =>
    stage.firstLayer === 0 && stage.layerCount === stage.totalLayers);
  const quantity = training ? draft.epochs : draft.maxNewTokens;
  const unit = training ? "epoch" : "new token";
  return (
    <section className="space-y-5">
      <div className="space-y-1 [overflow-wrap:anywhere]">
        <h3 className="font-semibold text-slate-900 dark:text-slate-100">{plan.model}</h3>
        <p className={hintStyle}>Revision <code className="select-text" title={plan.revision}>{plan.revision.slice(0, 8)}</code>
          {" · "}{training ? `LoRA rank ${draft.adapterRank} · ` : ""}{quantity} {unit}{Number(quantity) === 1 ? "" : "s"}
          {" · "}{plan.contextTokens.toLocaleString()} context tokens
          {plan.precision && (plan.precision === "bfloat16" ? " · BF16" : " · FP32")}
        </p>
        {!training && draft.jsonLines && plan.sequenceCount != null && <p className={hintStyle}>
          {plan.sequenceCount} {plan.sequenceCount === 1 ? "prompt" : "prompts"} · {plan.concurrentSequences} in parallel
        </p>}
        {draft.adapter && <p className={hintStyle}>Using adapter from {draft.adapter.name}</p>}
        {training && draft.file && <p className={hintStyle}>
          {draft.file.name} · {bytes(draft.file.size)} · {sequences?.toLocaleString()} sequences
        </p>}
        {training && plan.sequencesPerStep != null && <p className={hintStyle}>
          {plan.sequencesPerStep} {plan.sequencesPerStep === 1 ? "sequence" : "sequences"} per step · {plan.concurrentSequences} in parallel
          {!!plan.chunkTokens && ` · ${plan.chunkTokens} tokens per chunk`}
        </p>}
      </div>
      <div className="space-y-3">
        <div className="flex flex-wrap items-baseline justify-between gap-x-3">
          <h4 className={labelStyle}>
            {stages[0]?.totalLayers} {stages[0]?.totalLayers === 1 ? "layer" : "layers"} on {count} {count === 1 ? "device" : "devices"}
          </h4>
          <span className={hintStyle}>{bytes(plan.totalModelBytes)} of weights</span>
        </div>
        {shared ? <p className={hintStyle}>Each device works on a different part of the same layers in parallel.</p> :
          <div aria-hidden className="flex h-3 gap-0.5 overflow-hidden rounded-md">
            {stages.map(stage => <span key={stage.index}
              className={stageTone[stage.index % stageTone.length]}
              style={{ flex: stage.layerCount }} />)}
          </div>}
        <div className="max-h-48 overflow-y-auto">
          <table className="w-full text-left text-xs text-slate-700 dark:text-slate-300">
            <thead className="sticky top-0 bg-white dark:bg-slate-900">
              <tr><th className="pb-2">Device</th><th className="pb-2">{shared ? "Part" : "Layers"}</th>
                <th className="pb-2 text-right">Peak RAM</th><th className="pb-2 text-right">Disk</th></tr>
            </thead>
            <tbody className="divide-y divide-slate-100 dark:divide-slate-800">
              {stages.map(stage => (
                <tr key={stage.index}>
                  <th scope="row" className="py-2 font-medium">
                    <span aria-hidden className={`mr-2 inline-block h-2 w-2 rounded-full ${stageTone[stage.index % stageTone.length]}`} />
                    {stage.index + 1}
                  </th>
                  <td>{shared ? `${stage.index + 1} of ${count}` : stage.layerCount > 1
                    ? `${stage.firstLayer + 1}–${stage.firstLayer + stage.layerCount}` : stage.firstLayer + 1}</td>
                  <td className="text-right tabular-nums">{bytes(stage.peakBytes)}</td>
                  <td className="text-right tabular-nums">{bytes(stage.diskBytes)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
        {plan.queued ? <Message variant="warning">
          This run will wait in the queue until enough compatible devices are available.
        </Message> : <p className={hintStyle}>This estimate can change with device availability.</p>}
      </div>
    </section>
  );
}
