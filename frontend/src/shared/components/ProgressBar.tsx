import "./progress-bar.css";

interface ProgressBarProps {
  label: string;
  value?: number;
  className: string;
}

export function ProgressBar({ label, value, className }: ProgressBarProps) {
  const percent = value != null && Number.isFinite(value)
    ? Math.max(0, Math.min(100, value))
    : undefined;

  return (
    <span
      role="progressbar"
      aria-label={label}
      aria-valuemin={0}
      aria-valuemax={100}
      aria-valuenow={percent}
      className={`block overflow-hidden rounded-full bg-slate-200 dark:bg-slate-700 forced-colors:outline forced-colors:outline-1 ${className}`}
    >
      <span
        key={percent == null ? "unknown" : "known"}
        aria-hidden="true"
        className={`block h-full rounded-full bg-indigo-600 dark:bg-indigo-400 forced-colors:forced-color-adjust-none forced-colors:bg-[Highlight] ${percent == null
          ? "mx-auto w-1/3 ig-progress-indeterminate"
          : "motion-safe:transition-[width] motion-safe:duration-200"}`}
        style={percent == null ? undefined : { width: `${percent}%` }}
      />
    </span>
  );
}
