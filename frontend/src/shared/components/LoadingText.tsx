export function LoadingText({ children, className = "" }: { children: string; className?: string }) {
  return <p role="status" className={`text-sm text-slate-600 dark:text-slate-300 ${className}`}>{children}</p>;
}
