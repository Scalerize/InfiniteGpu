import type { ReactNode } from "react";

const tones = {
  online: "text-emerald-700 dark:text-emerald-300",
  active: "text-indigo-700 dark:text-indigo-300",
  muted: "text-slate-600 dark:text-slate-400",
  failed: "text-rose-700 dark:text-rose-300",
};

export function StatusLabel({ tone, children }: { tone: keyof typeof tones; children: ReactNode }) {
  return <span className={`inline-flex items-center gap-1.5 text-xs font-semibold @md:text-[13px] ${tones[tone]}`}>
    <span className="size-1.5 shrink-0 rounded-full bg-current" aria-hidden />
    {children}
  </span>;
}
