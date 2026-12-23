import type { ReactNode } from "react";
import type { LucideIcon } from "lucide-react";

interface EmptyStateProps {
  icon: LucideIcon;
  title: string;
  description: string;
  compact?: boolean;
  children?: ReactNode;
}

/** For an empty result after a successful load. Keep loading and request errors separate. */
export function EmptyState({ icon: Icon, title, description, compact, children }: EmptyStateProps) {
  return (
    <div className={`flex flex-col items-center gap-3 px-5 text-center ${compact ? "py-5" : "py-10 sm:py-14"}`}>
      <Icon aria-hidden size={26} className="text-indigo-500 dark:text-indigo-400" />
      <h3 className="text-base font-semibold text-slate-900 [overflow-wrap:anywhere] dark:text-slate-100">{title}</h3>
      <p className="max-w-sm text-xs leading-relaxed text-slate-600 dark:text-slate-400">{description}</p>
      {children}
    </div>
  );
}
