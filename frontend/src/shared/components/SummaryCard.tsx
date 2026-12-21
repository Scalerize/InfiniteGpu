import type { ReactNode } from "react";

interface SummaryCardProps {
  icon: ReactNode;
  title: string;
  value: string;
  helper: string;
  action?: ReactNode;
}

export function SummaryCard({ icon, title, value, helper, action }: SummaryCardProps) {
  return (
    <div className="flex min-w-0 flex-col gap-1 rounded-xl border border-slate-200 bg-white p-3 shadow-sm sm:gap-4 sm:p-5 dark:border-slate-700 dark:bg-slate-900">
      <div className="flex items-center justify-between gap-2">
        <div className="hidden size-10 shrink-0 items-center justify-center rounded-full bg-indigo-50 xl:flex dark:bg-indigo-950/50">
          {icon}
        </div>
        <span className="text-xs font-medium uppercase text-slate-600 dark:text-slate-300">{title}</span>
      </div>
      <div className="max-sm:flex max-sm:flex-wrap max-sm:items-baseline max-sm:gap-x-3 sm:space-y-1">
        <p className="text-lg font-semibold tabular-nums text-slate-900 [overflow-wrap:anywhere] sm:text-2xl dark:text-slate-100">{value}</p>
        <p className="text-xs text-slate-600 dark:text-slate-400">{helper}</p>
      </div>
      {action && <div className="mt-auto">{action}</div>}
    </div>
  );
}
