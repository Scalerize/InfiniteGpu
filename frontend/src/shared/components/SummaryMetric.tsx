import type { ReactNode } from "react";

interface SummaryMetricProps {
  label: ReactNode;
  value: string;
  helper?: string;
}

export function SummaryMetric({ label, value, helper }: SummaryMetricProps) {
  return <div className="max-w-full border-l-2 border-slate-300 pl-2.5 first:border-indigo-600 @md:pl-3 dark:border-slate-700 dark:first:border-indigo-400">
    <dt className="text-xs text-slate-600 @md:text-[13px] dark:text-slate-300">{label}</dt>
    <dd className="mt-1 text-lg font-semibold tabular-nums [overflow-wrap:anywhere] @md:text-xl">{value}</dd>
    {helper && <dd className="sr-only mt-0.5 text-xs text-slate-600 @xl:not-sr-only dark:text-slate-400">{helper}</dd>}
  </div>;
}
