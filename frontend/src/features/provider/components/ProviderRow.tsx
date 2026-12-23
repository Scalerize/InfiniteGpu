import { ChevronRight } from "lucide-react";
import { useId, type ReactNode } from "react";

export { StatusLabel as ProviderStatus } from "../../../shared/components/StatusLabel";

export const rowHeading = "hidden @2xl:grid items-center gap-4 border-b border-slate-200 bg-slate-50 px-5 py-2.5 text-xs font-medium text-slate-600 dark:border-slate-700 dark:bg-slate-800 dark:text-slate-300";
export const detailLink = "inline-flex max-w-full items-center gap-1 rounded text-sm font-semibold text-indigo-700 hover:underline focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-indigo-500 dark:text-indigo-300";

interface ProviderRowProps {
  columns: string;
  open: boolean;
  onToggle: () => void;
  summary: ReactNode;
  children: ReactNode;
}

export function ProviderRow({ columns, open, onToggle, summary, children }: ProviderRowProps) {
  const id = useId();
  return (
    <div className="border-b border-slate-200 last:border-0 dark:border-slate-700">
      <button type="button" aria-expanded={open} aria-controls={open ? id : undefined} onClick={onToggle}
        className={`grid w-full items-center gap-2 px-3 py-3.5 text-left text-sm text-slate-800 hover:bg-slate-50 focus-visible:outline-2 focus-visible:-outline-offset-2 focus-visible:outline-indigo-500 aria-expanded:bg-indigo-50/60 @md:gap-4 @md:px-5 dark:text-slate-100 dark:hover:bg-slate-800 dark:aria-expanded:bg-indigo-950/50 ${columns}`}>
        {summary}
        <ChevronRight className={`size-4 text-slate-500 motion-safe:transition-transform dark:text-slate-400 ${open ? "rotate-90" : ""}`} aria-hidden />
      </button>
      {open && <div id={id} className="space-y-4 border-t border-slate-100 bg-slate-50/60 px-3 py-4 text-sm break-words select-text @md:px-5 dark:border-slate-800 dark:bg-slate-950/30">
        {children}
      </div>}
    </div>
  );
}
