import { host } from "../../../shared/host";
import type { ReactNode } from "react";
import { Landmark, Plus, Wallet } from "lucide-react";
import { taskCost } from "../../../shared/utils/taskDisplay";
import { paymentMode, type FinanceSummary } from "../api/financeApi";

interface WalletSummaryProps {
  summary: FinanceSummary;
  stale: boolean;
  onTopUp: () => void;
  onWithdraw: () => void;
}

interface WalletSectionProps {
  title: string;
  amount: number;
  icon: ReactNode;
  action: ReactNode;
  details: [label: string, value: number | null][];
  helper: string;
}

function WalletSection({ title, amount, icon, action, details, helper }: WalletSectionProps) {
  return (
    <section aria-label={title} className="min-w-0 p-4 sm:p-6">
      <h3 className="flex items-center gap-2 text-sm font-medium text-slate-700 dark:text-slate-200">
        {icon}
        {title}
      </h3>
      <div className="mt-2 flex flex-wrap items-center justify-between gap-2">
        <p className="select-text text-2xl font-semibold tabular-nums text-slate-900 [overflow-wrap:anywhere] sm:text-3xl dark:text-white">
          {taskCost(amount)}
        </p>
        {action}
      </div>
      <dl className="mt-4 space-y-2 border-t border-slate-100 pt-4 text-sm text-slate-600 dark:border-slate-800 dark:text-slate-300">
        {details.map(([label, value]) => (
          <div key={label} className="flex flex-wrap items-baseline justify-between gap-x-3 gap-y-1">
            <dt>{label}</dt>
            <dd className="select-text font-medium tabular-nums text-slate-900 [overflow-wrap:anywhere] dark:text-slate-100">
              {value === null ? "None scheduled" : taskCost(value)}
            </dd>
          </div>
        ))}
      </dl>
      <p className="mt-3 text-xs leading-5 text-slate-600 dark:text-slate-400">{helper}</p>
    </section>
  );
}

const actionStyle = "inline-flex min-h-9 items-center gap-1.5 rounded-lg px-3 text-sm font-medium transition focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-indigo-500 disabled:cursor-not-allowed disabled:opacity-50";

export function WalletSummary({ summary, stale, onTopUp, onWithdraw }: WalletSummaryProps) {
  const { balance, minimumSettlementUsd, withdrawableBalance, nextPayout } = summary;
  // Older servers only returned the total. A zero from the new API is authoritative.
  const reserved = summary.reservedUsd ?? 0;
  const available = summary.availableBalance ?? (balance - reserved);
  const settlement = !host.mobile && host.acceptsMethod("OpenStripeConnect");
  const canWithdraw = Number.isFinite(withdrawableBalance) && Number.isFinite(minimumSettlementUsd) &&
    withdrawableBalance >= minimumSettlementUsd;

  return (
    <div className="grid divide-y divide-slate-200 rounded-xl border border-slate-200 bg-white shadow-sm md:grid-cols-2 md:divide-x md:divide-y-0 dark:divide-slate-700 dark:border-slate-700 dark:bg-slate-900">
      <WalletSection
        title="Available balance"
        amount={available}
        icon={<Wallet aria-hidden className="size-5 shrink-0 text-indigo-600 dark:text-indigo-400" />}
        action={!host.mobile &&
          <button type="button" onClick={onTopUp} disabled={stale || !Number.isFinite(available)}
            className={`${actionStyle} bg-indigo-600 text-white hover:bg-indigo-700`}>
            <Plus aria-hidden className="size-4" /> Top Up
          </button>
        }
        details={[["Total balance", balance], ["Reserved for tasks", reserved]]}
        helper="We reserve each active task’s maximum cost and release unused funds."
      />
      <WalletSection
        title="Eligible for withdrawal"
        amount={withdrawableBalance}
        icon={<Landmark aria-hidden className="size-5 shrink-0 text-emerald-600 dark:text-emerald-400" />}
        action={settlement &&
          <button type="button" onClick={onWithdraw} disabled={stale || !canWithdraw}
            className={`${actionStyle} border border-slate-300 text-slate-800 hover:bg-slate-50 dark:border-slate-600 dark:text-slate-100 dark:hover:bg-slate-800`}>
            New Settlement
          </button>
        }
        details={[["Minimum withdrawal", minimumSettlementUsd], ["Next payout", nextPayout?.amount ?? null]]}
        helper={!settlement ? "Payments and withdrawals are unavailable on this device." : paymentMode === "test" ? "Test mode. Top-ups and withdrawals simulate payments." :
          "You can withdraw settled earnings. Top-ups fund future tasks."}
      />
    </div>
  );
}
