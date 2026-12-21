import type { ReactNode, Ref } from "react";
import { CircleAlert, CircleCheck, Info, TriangleAlert } from "lucide-react";

const styles = {
  danger: {
    Icon: CircleAlert,
    colors: "border-rose-200 bg-rose-50 text-rose-800 dark:border-rose-900/80 dark:bg-rose-950/50 dark:text-rose-200",
  },
  warning: {
    Icon: TriangleAlert,
    colors: "border-amber-200 bg-amber-50 text-amber-900 dark:border-amber-900/80 dark:bg-amber-950/50 dark:text-amber-200",
  },
  success: {
    Icon: CircleCheck,
    colors: "border-emerald-200 bg-emerald-50 text-emerald-800 dark:border-emerald-900/80 dark:bg-emerald-950/50 dark:text-emerald-200",
  },
  info: {
    Icon: Info,
    colors: "border-indigo-200 bg-indigo-50 text-indigo-900 dark:border-indigo-900/80 dark:bg-indigo-950/50 dark:text-indigo-200",
  },
};

export type MessageVariant = keyof typeof styles;

interface MessageProps {
  variant: MessageVariant;
  children: ReactNode;
  compact?: boolean;
  className?: string;
  /** Historical entries in a table should not all be announced together. */
  announce?: boolean;
  ref?: Ref<HTMLDivElement>;
}

export function Message({ variant, children, compact, className = "", announce = true, ref }: MessageProps) {
  const { Icon, colors } = styles[variant];
  const layout = compact ? "gap-1.5 rounded-lg px-2.5 py-2 text-xs leading-5"
    : "gap-2.5 rounded-xl px-4 py-3 text-sm leading-5";
  return (
    <div
      ref={ref}
      tabIndex={ref ? -1 : undefined}
      role={announce ? (variant === "danger" ? "alert" : "status") : "note"}
      data-variant={variant}
      className={`flex min-w-0 items-start border text-left outline-none ${layout} ${colors} ${className}`}
    >
      <Icon aria-hidden="true" size={compact ? 15 : 17} className={`shrink-0 ${compact ? "mt-0.5" : "mt-px"}`} />
      <div className="min-w-0 flex-1 whitespace-normal [overflow-wrap:anywhere]">{children}</div>
    </div>
  );
}
