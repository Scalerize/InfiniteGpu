import type { ReactNode } from "react";

interface ListPanelProps {
  children: ReactNode;
  busy?: boolean;
}

export function ListPanel({ children, busy }: ListPanelProps) {
  return (
    <div aria-busy={busy}
      className="min-w-0 overflow-hidden rounded-xl border border-slate-200 bg-white text-slate-700 shadow-sm dark:border-slate-700 dark:bg-slate-900 dark:text-slate-200">
      {children}
    </div>
  );
}
