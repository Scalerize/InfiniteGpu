import { useState } from "react";
import { ChevronRight, ReceiptText } from "lucide-react";
import type { TaskReceipt } from "../api/taskEvidence";
import type { GraphLayout } from "../subtaskGraph";
import { taskCost, formatDuration } from "../../../shared/utils/taskDisplay";
import { DialogShell } from "../../../shared/components/DialogShell";
import { hintStyle, textButton } from "./request/formStyles";

const memory = (bytes?: number) => !bytes ? "—" : bytes >= 1024 ** 3
  ? `${(bytes / 1024 ** 3).toFixed(2)} GiB` : `${(bytes / 1024 ** 2).toFixed(1)} MiB`;

interface ReceiptProps {
  receipt: TaskReceipt;
  plan: GraphLayout;
  personal?: boolean;
  mixed?: boolean;
}

export function TaskReceiptPanel({ receipt, plan, personal, mixed }: ReceiptProps) {
  const [open, setOpen] = useState(false);
  const pending = Number(receipt.reservedUsd) > 0;
  const { maxTrainingSteps, billedTrainingSteps } = receipt;
  const training = maxTrainingSteps != null && <span className="tabular-nums">
    {billedTrainingSteps == null
      ? `Training step limit · ${maxTrainingSteps.toLocaleString()}`
      : `Training steps ${personal || mixed ? "completed" : "billed"} · ${billedTrainingSteps.toLocaleString()} of ${maxTrainingSteps.toLocaleString()}`}
  </span>;
  return <div className="flex flex-wrap items-center justify-between gap-3 rounded-xl bg-slate-50 p-4 text-sm dark:bg-slate-800/60">
    <div className="flex flex-wrap items-center gap-x-6 gap-y-2 text-slate-600 dark:text-slate-300">
      {personal ? <span>My PCs · <strong>No charge</strong></span> : <>
        <span>{pending ? "Reserved" : "Charged"} <strong className="tabular-nums text-slate-900 dark:text-slate-100">
          {taskCost(Number(pending ? receipt.reservedUsd : receipt.chargedUsd))}</strong></span>
        {receipt.rateVersion && <span>Maximum {taskCost(Number(receipt.maximumUsd))}</span>}
      </>}
      {training}
      {receipt.templateId && <span>Template · v{receipt.version}</span>}
      {receipt.synthetic && <span className="text-xs font-semibold text-amber-700 dark:text-amber-300">Synthetic run</span>}
    </div>
    <button type="button" className={textButton} onClick={() => setOpen(true)}>
      <ReceiptText size={15} /> {personal ? "Compute details" : "View receipt"} <ChevronRight size={14} />
    </button>
    {open && <DialogShell open managedFocus onDismiss={() => setOpen(false)} closeLabel="Close receipt"
      title={personal ? "Compute details" : "Compute receipt"}
      badgeLabel={personal ? "My PCs" : receipt.rateVersion ? `Rates · ${receipt.rateVersion}` : "Legacy rates"}
      helperText={personal ? "Only PCs on your account can run this request. There are no charges or earnings." :
        mixed ? "Only work done on the InfiniteGPU network is billed. Your PCs run for free." :
        receipt.rateVersion ? "Uploads, queue time, retries and result transfers are free." : "This request uses the rate in effect when it was created."}
      containerClassName="!max-w-4xl" contentWrapperClassName="max-sm:!p-4">
      {!personal && <dl className="grid grid-cols-2 gap-3 text-sm text-slate-600 sm:grid-cols-4 dark:text-slate-300">
        {[[pending ? "Reserved" : "Charged", pending ? receipt.reservedUsd : receipt.chargedUsd],
          ["Maximum", receipt.maximumUsd], ["Provider earnings", receipt.providerUsd], ["Platform", receipt.feeUsd]]
          .map(([label, amount]) => <div key={label}>
            <dt className={hintStyle}>{label}</dt>
            <dd className="break-all font-semibold tabular-nums">{taskCost(Number(amount))}</dd>
          </div>)}
      </dl>}
      {training && <p className="text-sm font-medium">{training}</p>}
      {receipt.lines.length > 0 ? <ul className="divide-y divide-slate-200 dark:divide-slate-700">
        {receipt.lines.map(line => {
          const node = plan.byId.get(line.subtaskId);
          return <li key={line.subtaskId} className="grid grid-cols-2 gap-3 py-3 text-sm sm:grid-cols-4">
            <div className="font-medium">{node ? `S${node.ordinal} · ${node.pc ?? "Completed"}` : line.subtaskId.slice(0, 8)}
              <p className={hintStyle}>{line.engine?.toUpperCase()} · {line.phase}</p></div>
            <div>{formatDuration(line.activeSeconds)} active
              <p className={hintStyle}>{formatDuration(line.normalizedSeconds)} normalized</p></div>
            <div>{memory(line.ramBytes)} RAM<p className={hintStyle}>{memory(line.videoBytes)} accelerator</p></div>
            <div className="tabular-nums sm:text-right">{personal ? "No charge" : line.ownDevice ? "My PCs · No charge" : taskCost(Number(line.chargedUsd))}
              {maxTrainingSteps == null && receipt.unit === "token" &&
                <p className={hintStyle}>{line.inputUnits ?? 0} in · {line.outputUnits ?? 0} out</p>}</div>
          </li>;
        })}
      </ul> : <p className={hintStyle}>{personal ? "Compute details appear when a result is accepted." :
        "Charges appear here when the results are accepted."}</p>}
      {!personal && receipt.rateVersion && <p className={hintStyle}>Normalized time is the reference time for the work delivered. A slower PC cannot raise your bill. Memory is limited to the agreed budget.</p>}
    </DialogShell>}
  </div>;
}
